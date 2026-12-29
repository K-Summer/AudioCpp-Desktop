using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AudioCppDesktop.Services;

/// <summary>
/// 公共 HTTP 入口的 MP3 兼容网关：
/// WAV 与其他请求透传至 audio.cpp 后端；非流式 POST /v1/audio/speech 且 response_format=mp3 时，
/// 向后端改写为 wav 请求，读取完整 WAV 响应后用统一的 MediaConverter 转为 MP3 并返回 audio/mpeg。
/// 错误响应遵循 OpenAI 错误结构：{"error":{"message","type","param","code"}}。
/// </summary>
internal static class LocalHttpMp3Proxy
{
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxBodyBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly record struct HttpHeader(string Name, string Value);

    private sealed record ParsedRequest(
        string Method,
        string Target,
        int ContentLength,
        bool Chunked);

    private sealed record UpstreamResponse(
        int StatusCode,
        string Reason,
        List<HttpHeader> Headers,
        byte[] Body);

    public static async Task HandleConnectionAsync(
        Socket client,
        Socket upstream,
        Action<string>? log,
        string? ffmpegRoot,
        CancellationToken ct)
    {
        byte[]? headerData;
        try
        {
            headerData = await ReadHeadersAsync(client, ct).ConfigureAwait(false);
        }
        catch
        {
            return;
        }
        if (headerData is null || headerData.Length == 0) return;

        var headerEnd = IndexOfHeaderEnd(headerData);
        if (headerEnd < 0
            || !TryParseRequest(headerData.AsSpan(0, headerEnd), out var request)
            || !IsSpeechRequest(request))
        {
            await ForwardRawAsync(client, upstream, headerData, ct).ConfigureAwait(false);
            return;
        }

        // 仅处理非流式语音合成请求；请求体必须有明确的 Content-Length
        if (request.Chunked || request.ContentLength < 0)
        {
            await WriteOpenAiErrorAsync(
                client, 400, "invalid_request_error", "invalid_request_body", null,
                "Content-Length header is required for /v1/audio/speech requests.",
                ct).ConfigureAwait(false);
            return;
        }
        if (request.ContentLength > MaxBodyBytes)
        {
            await WriteOpenAiErrorAsync(
                client, 413, "invalid_request_error", "request_too_large", null,
                $"Request body exceeds the {MaxBodyBytes / (1024 * 1024)} MiB limit.",
                ct).ConfigureAwait(false);
            return;
        }

        byte[] body;
        try
        {
            body = await ReadRequestBodyAsync(
                client, headerData, headerEnd + 4, request.ContentLength, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await WriteOpenAiErrorAsync(
                client, 408, "invalid_request_error", "request_timeout", null,
                "Timed out while reading the request body.", ct).ConfigureAwait(false);
            return;
        }
        catch
        {
            return;
        }

        JsonObject? json = null;
        var format = MediaConverter.WavFormat;
        try
        {
            if (JsonNode.Parse(body) is JsonObject parsed)
            {
                json = parsed;
                if (parsed.TryGetPropertyValue("response_format", out var formatNode)
                    && formatNode is JsonValue formatValue
                    && formatValue.TryGetValue<string>(out var formatText))
                {
                    format = (formatText ?? string.Empty).Trim().ToLowerInvariant();
                }
                else if (parsed.ContainsKey("response_format"))
                {
                    // 非字符串格式交由后端按原样返回参数错误
                    format = MediaConverter.WavFormat;
                }
            }
        }
        catch (JsonException)
        {
            json = null;
        }

        if (json is null || format != MediaConverter.Mp3Format)
        {
            await ForwardRawRequestAsync(
                client, upstream, headerData, headerEnd + 4, body, ct).ConfigureAwait(false);
            return;
        }

        if (IsStreamingRequest(json))
        {
            await WriteOpenAiErrorAsync(
                client, 400, "invalid_request_error", "mp3_streaming_unsupported", "response_format",
                "response_format=mp3 only supports non-streaming /v1/audio/speech requests; use response_format=pcm or wav for streaming.",
                ct).ConfigureAwait(false);
            return;
        }

        if (MediaConverter.FindFfmpeg(ffmpegRoot) is null)
        {
            log?.Invoke("[MP3] 请求 response_format=mp3，但本机未找到 ffmpeg.exe，无法编码 MP3");
            await WriteOpenAiErrorAsync(
                client, 503, "server_error", "mp3_encoder_unavailable", "response_format",
                "MP3 output is unavailable because ffmpeg.exe (with libmp3lame) was not found. Install ffmpeg or add it to PATH, or use response_format=wav.",
                ct).ConfigureAwait(false);
            return;
        }

        json["response_format"] = MediaConverter.WavFormat;
        var upstreamBody = Encoding.UTF8.GetBytes(json.ToJsonString(JsonOptions));
        var requestHead = BuildUpstreamRequestHead(headerData, headerEnd, upstreamBody.Length);

        UpstreamResponse upstreamResponse;
        var sw = Stopwatch.StartNew();
        try
        {
            await SendAllAsync(upstream, requestHead, ct).ConfigureAwait(false);
            await SendAllAsync(upstream, upstreamBody, ct).ConfigureAwait(false);
            upstreamResponse = await ReadUpstreamResponseAsync(upstream, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[MP3] 后端响应读取失败: {ex.Message}");
            await WriteOpenAiErrorAsync(
                client, 502, "server_error", "mp3_upstream_error", "response_format",
                "Failed to read the WAV response from the speech backend.",
                ct).ConfigureAwait(false);
            return;
        }

        if (upstreamResponse.StatusCode is < 200 or >= 300)
        {
            var contentType = FindHeader(upstreamResponse.Headers, "Content-Type") ?? "application/json";
            await WriteResponseAsync(
                client, upstreamResponse.StatusCode, upstreamResponse.Reason,
                upstreamResponse.Headers, upstreamResponse.Body, contentType, ct).ConfigureAwait(false);
            return;
        }

        if (!MediaConverter.IsWav(upstreamResponse.Body))
        {
            log?.Invoke($"[MP3] 后端未返回 WAV（status={upstreamResponse.StatusCode}, bytes={upstreamResponse.Body.Length}）");
            await WriteOpenAiErrorAsync(
                client, 502, "server_error", "mp3_upstream_invalid_response", "response_format",
                "The speech backend returned an unexpected non-WAV payload for the MP3 request.",
                ct).ConfigureAwait(false);
            return;
        }

        byte[] mp3Bytes;
        try
        {
            mp3Bytes = await MediaConverter.WavToMp3Async(upstreamResponse.Body, ffmpegRoot, ct).ConfigureAwait(false);
        }
        catch (MediaConversionException ex)
        {
            log?.Invoke($"[MP3] MP3 编码失败: {ex.Message}");
            if (ex.Kind is MediaErrorKind.FfmpegNotFound or MediaErrorKind.Mp3EncoderUnavailable)
            {
                await WriteOpenAiErrorAsync(
                    client, 503, "server_error", "mp3_encoder_unavailable", "response_format",
                    "MP3 output is unavailable: ffmpeg with the libmp3lame encoder could not be used.",
                    ct).ConfigureAwait(false);
            }
            else
            {
                await WriteOpenAiErrorAsync(
                    client, 500, "server_error", "mp3_encoding_failed", "response_format",
                    $"Failed to encode the synthesized audio as MP3: {ex.Message}",
                    ct).ConfigureAwait(false);
            }
            return;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[MP3] MP3 编码异常: {ex.Message}");
            await WriteOpenAiErrorAsync(
                client, 500, "server_error", "mp3_encoding_failed", "response_format",
                "Failed to encode the synthesized audio as MP3.",
                ct).ConfigureAwait(false);
            return;
        }

        var summary = Mp3Inspector.TryParse(mp3Bytes, out var info) && info is not null
            ? info.Summary
            : "MP3";
        log?.Invoke(
            $"[MP3] /v1/audio/speech response_format=mp3 -> audio/mpeg " +
            $"wav={upstreamResponse.Body.Length} bytes, mp3={mp3Bytes.Length} bytes, {sw.ElapsedMilliseconds} ms, {summary}");

        await WriteResponseAsync(
            client, 200, "OK", upstreamResponse.Headers, mp3Bytes,
            MediaConverter.Mp3MimeType, ct, extraHeaders: [("X-Audio-Format", MediaConverter.Mp3Format)]).ConfigureAwait(false);
    }

    private static bool IsSpeechRequest(ParsedRequest request)
    {
        if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)) return false;
        var target = request.Target;
        var query = target.IndexOf('?');
        var path = query >= 0 ? target[..query] : target;
        return string.Equals(path, "/v1/audio/speech", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStreamingRequest(JsonObject json)
    {
        if (json.TryGetPropertyValue("stream", out var streamNode)
            && streamNode is JsonValue streamValue
            && streamValue.TryGetValue<bool>(out var stream)
            && stream)
        {
            return true;
        }
        return json.ContainsKey("stream_format");
    }

    private static byte[] BuildUpstreamRequestHead(byte[] headerData, int headerEnd, int bodyLength)
    {
        var headerText = Encoding.Latin1.GetString(headerData, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        if (lines.Length > 0) sb.Append(lines[0]).Append("\r\n");
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            if (IsRequestHopByHopOrBodyHeader(name)) continue;
            sb.Append(line).Append("\r\n");
        }
        sb.Append("Content-Length: ").Append(bodyLength).Append("\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Accept-Encoding: identity\r\n");
        sb.Append("\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static bool IsRequestHopByHopOrBodyHeader(string name)
    {
        return name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Expect", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsResponseSkippedHeader(string name)
    {
        return name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindHeader(List<HttpHeader> headers, string name)
    {
        foreach (var header in headers)
        {
            if (string.Equals(header.Name, name, StringComparison.OrdinalIgnoreCase)) return header.Value;
        }
        return null;
    }

    private static async Task<byte[]?> ReadHeadersAsync(Socket client, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var ms = new MemoryStream();
            while (ms.Length <= MaxHeaderBytes)
            {
                var read = await client.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                if (read <= 0) break;
                ms.Write(buffer, 0, read);
                if (IndexOfHeaderEnd(ms.GetBuffer(), (int)ms.Length) >= 0) break;
            }
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int IndexOfHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static int IndexOfHeaderEnd(byte[] data, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static bool TryParseRequest(ReadOnlySpan<byte> headerBytes, out ParsedRequest request)
    {
        request = null!;
        var text = Encoding.Latin1.GetString(headerBytes);
        var lines = text.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) return false;
        var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 3) return false;

        var contentLength = -1;
        var chunked = false;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) break;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value, out var parsed) && parsed >= 0) contentLength = parsed;
            }
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                     && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                chunked = true;
            }
        }

        request = new ParsedRequest(requestLine[0], requestLine[1], contentLength, chunked);
        return true;
    }

    private static async Task<byte[]> ReadRequestBodyAsync(
        Socket client,
        byte[] headerData,
        int bodyStart,
        int contentLength,
        CancellationToken ct)
    {
        var body = new byte[contentLength];
        var buffered = Math.Min(Math.Max(0, headerData.Length - bodyStart), contentLength);
        if (buffered > 0)
        {
            Buffer.BlockCopy(headerData, bodyStart, body, 0, buffered);
        }

        var total = buffered;
        while (total < contentLength)
        {
            var read = await client.ReceiveAsync(
                body.AsMemory(total, contentLength - total), SocketFlags.None, ct)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
                .ConfigureAwait(false);
            if (read <= 0) throw new EndOfStreamException("Client closed the connection before sending the full request body.");
            total += read;
        }
        return body;
    }

    private static async Task ForwardRawAsync(Socket client, Socket upstream, byte[] initial, CancellationToken ct)
    {
        try
        {
            await SendAllAsync(upstream, initial, ct).ConfigureAwait(false);
        }
        catch
        {
            return;
        }
        await PumpBothWaysAsync(client, upstream, ct).ConfigureAwait(false);
    }

    private static async Task ForwardRawRequestAsync(
        Socket client,
        Socket upstream,
        byte[] headerData,
        int bodyStart,
        byte[] body,
        CancellationToken ct)
    {
        try
        {
            await SendAllAsync(upstream, headerData.AsMemory(0, bodyStart), ct).ConfigureAwait(false);
            await SendAllAsync(upstream, body, ct).ConfigureAwait(false);
        }
        catch
        {
            return;
        }
        await PumpBothWaysAsync(client, upstream, ct).ConfigureAwait(false);
    }

    private static async Task PumpBothWaysAsync(Socket client, Socket upstream, CancellationToken ct)
    {
        var forward = PumpAsync(client, upstream, ct);
        var backward = PumpAsync(upstream, client, ct);
        await Task.WhenAny(forward, backward).ConfigureAwait(false);
        try { client.Shutdown(SocketShutdown.Both); } catch { }
        try { upstream.Shutdown(SocketShutdown.Both); } catch { }
        await Task.WhenAll(forward, backward).ConfigureAwait(false);
    }

    private static async Task PumpAsync(Socket source, Socket destination, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await source.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                if (read <= 0) break;

                var offset = 0;
                while (offset < read && !ct.IsCancellationRequested)
                {
                    try
                    {
                        var sent = await destination.SendAsync(
                            buffer.AsMemory(offset, read - offset), SocketFlags.None, ct).ConfigureAwait(false);
                        if (sent <= 0) return;
                        offset += sent;
                    }
                    catch
                    {
                        return;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<UpstreamResponse> ReadUpstreamResponseAsync(Socket upstream, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var ms = new MemoryStream();
            var headerEnd = -1;
            while (headerEnd < 0)
            {
                var read = await upstream.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                if (read <= 0) break;
                ms.Write(buffer, 0, read);
                headerEnd = IndexOfHeaderEnd(ms.GetBuffer(), (int)ms.Length);
                if (headerEnd < 0 && ms.Length > MaxHeaderBytes)
                {
                    throw new IOException("Upstream response headers exceed limit.");
                }
            }
            if (headerEnd < 0) throw new IOException("Upstream returned an incomplete HTTP response.");

            var rawHeaders = ms.ToArray();
            var headerText = Encoding.Latin1.GetString(rawHeaders, 0, headerEnd);
            var lines = headerText.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0) throw new IOException("Missing HTTP status line.");
            var statusParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (statusParts.Length < 2 || !int.TryParse(statusParts[1], out var statusCode))
            {
                throw new IOException("Invalid HTTP status line.");
            }
            var reason = statusParts.Length >= 3 ? statusParts[2] : string.Empty;

            var headers = new List<HttpHeader>();
            long contentLength = -1;
            var chunked = false;
            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Length == 0) break;
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                headers.Add(new HttpHeader(name, value));
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    && long.TryParse(value, out var cl) && cl >= 0)
                {
                    contentLength = cl;
                }
                else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                         && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    chunked = true;
                }
            }

            var bodyStart = headerEnd + 4;
            var initial = rawHeaders.AsSpan(bodyStart).ToArray();
            byte[] body;
            if (chunked)
            {
                var rawBody = await ReadToEndAsync(upstream, initial, ct).ConfigureAwait(false);
                body = DecodeChunked(rawBody);
            }
            else if (contentLength >= 0)
            {
                if (contentLength > 256L * 1024 * 1024) throw new IOException("Upstream body exceeds limit.");
                body = await ReadFixedBodyAsync(upstream, initial, (int)contentLength, ct).ConfigureAwait(false);
            }
            else
            {
                body = await ReadToEndAsync(upstream, initial, ct).ConfigureAwait(false);
            }

            return new UpstreamResponse(statusCode, reason, headers, body);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<byte[]> ReadToEndAsync(Socket socket, byte[] initial, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        if (initial.Length > 0) ms.Write(initial, 0, initial.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var read = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                if (read <= 0) break;
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<byte[]> ReadFixedBodyAsync(Socket socket, byte[] initial, int contentLength, CancellationToken ct)
    {
        var body = new byte[contentLength];
        var copied = Math.Min(initial.Length, contentLength);
        if (copied > 0)
        {
            Buffer.BlockCopy(initial, 0, body, 0, copied);
        }
        var total = copied;
        while (total < contentLength)
        {
            var read = await socket.ReceiveAsync(
                body.AsMemory(total, contentLength - total), SocketFlags.None, ct).ConfigureAwait(false);
            if (read <= 0) throw new IOException("Upstream response body ended early.");
            total += read;
        }
        return body;
    }

    private static byte[] DecodeChunked(byte[] raw)
    {
        using var output = new MemoryStream();
        var pos = 0;
        while (pos < raw.Length)
        {
            var lineEnd = FindCrlf(raw, pos);
            if (lineEnd < 0) throw new IOException("Invalid chunked response.");
            var line = Encoding.ASCII.GetString(raw, pos, lineEnd - pos);
            var semicolon = line.IndexOf(';');
            if (semicolon >= 0) line = line[..semicolon];
            line = line.Trim();
            if (line.Length == 0 || !int.TryParse(line, System.Globalization.NumberStyles.HexNumber, null, out var size))
            {
                throw new IOException("Invalid chunk size.");
            }
            pos = lineEnd + 2;
            if (size == 0) break;
            if (size < 0 || pos + size > raw.Length) throw new IOException("Truncated chunked response.");
            output.Write(raw, pos, size);
            pos += size;
            if (pos + 2 <= raw.Length && raw[pos] == '\r' && raw[pos + 1] == '\n') pos += 2;
        }
        return output.ToArray();
    }

    private static int FindCrlf(byte[] data, int start)
    {
        for (var i = start; i + 1 < data.Length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n') return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(
        Socket client,
        int statusCode,
        string reason,
        List<HttpHeader> headers,
        byte[] body,
        string contentType,
        CancellationToken ct,
        IReadOnlyList<(string Name, string Value)>? extraHeaders = null)
    {
        var sb = new StringBuilder();
        var reasonText = string.IsNullOrWhiteSpace(reason) ? DefaultReason(statusCode) : reason;
        sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reasonText).Append("\r\n");
        foreach (var header in headers)
        {
            if (IsResponseSkippedHeader(header.Name)) continue;
            sb.Append(header.Name).Append(": ").Append(header.Value).Append("\r\n");
        }
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        sb.Append("Connection: close\r\n");
        if (extraHeaders is not null)
        {
            foreach (var (name, value) in extraHeaders)
            {
                sb.Append(name).Append(": ").Append(value).Append("\r\n");
            }
        }
        sb.Append("\r\n");
        try
        {
            await SendAllAsync(client, Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
            if (body.Length > 0)
            {
                await SendAllAsync(client, body, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // 客户端提前断开时忽略
        }
    }

    private static async Task WriteOpenAiErrorAsync(
        Socket client,
        int statusCode,
        string errorType,
        string code,
        string? param,
        string message,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["error"] = new Dictionary<string, object?>
            {
                ["message"] = message,
                ["type"] = errorType,
                ["param"] = param,
                ["code"] = code
            }
        };
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var body = Encoding.UTF8.GetBytes(json);
        var headers = new List<HttpHeader>
        {
            new("Access-Control-Allow-Origin", "*")
        };
        await WriteResponseAsync(
            client, statusCode, DefaultReason(statusCode), headers, body,
            "application/json; charset=utf-8", ct).ConfigureAwait(false);
    }

    private static string DefaultReason(int statusCode)
    {
        return statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            408 => "Request Timeout",
            413 => "Payload Too Large",
            500 => "Internal Server Error",
            502 => "Bad Gateway",
            503 => "Service Unavailable",
            _ => "Error"
        };
    }

    private static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            var sent = await socket.SendAsync(data.Slice(offset), SocketFlags.None, ct).ConfigureAwait(false);
            if (sent <= 0) throw new IOException("Socket send failed.");
            offset += sent;
        }
    }
}
