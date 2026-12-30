using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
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
    private const int MaxTranscriptionBodyBytes = 64 * 1024 * 1024;
    private const int MaxTranscriptionResponseBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private delegate void ReadOnlySpanAction(ReadOnlySpan<byte> data);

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
        DeviceUsageService? usage,
        string? deviceIp,
        ModelCallStatsService? modelStats,
        CancellationToken ct)
    {
        var traffic = new ConnectionTraffic(usage, deviceIp);
        try
        {
            await HandleConnectionCoreAsync(
                client, upstream, log, ffmpegRoot, usage, deviceIp, modelStats, traffic, ct).ConfigureAwait(false);
        }
        finally
        {
            traffic.Flush();
        }
    }

    private static async Task HandleConnectionCoreAsync(
        Socket client,
        Socket upstream,
        Action<string>? log,
        string? ffmpegRoot,
        DeviceUsageService? usage,
        string? deviceIp,
        ModelCallStatsService? modelStats,
        ConnectionTraffic traffic,
        CancellationToken ct)
    {
        var connectionSw = Stopwatch.StartNew();
        byte[]? headerData;
        try
        {
            headerData = await ReadHeadersAsync(client, traffic, ct).ConfigureAwait(false);
        }
        catch
        {
            return;
        }
        if (headerData is null || headerData.Length == 0) return;

        var headerEnd = IndexOfHeaderEnd(headerData);
        if (headerEnd < 0 || !TryParseRequest(headerData.AsSpan(0, headerEnd), out var request))
        {
            await ForwardRawAsync(client, upstream, headerData, traffic, null, null, ct).ConfigureAwait(false);
            return;
        }

        if (IsTranscriptionRequest(request))
        {
            await HandleTranscriptionRequestAsync(
                client, upstream, headerData, headerEnd, request, log, usage, deviceIp, modelStats, traffic, connectionSw, ct).ConfigureAwait(false);
            return;
        }

        if (!IsSpeechRequest(request))
        {
            var otherCall = usage is not null && !string.IsNullOrWhiteSpace(deviceIp)
                ? new OtherCallContext(usage, deviceIp, NormalizeEndpointPath(request.Target), connectionSw)
                : null;
            var otherTap = otherCall is null ? null : new StatusResponseTap(otherCall);
            Action? otherSendFailed = otherCall is null ? null : otherCall.RecordSendFailed;
            await ForwardRawAsync(client, upstream, headerData, traffic, otherTap, otherSendFailed, ct).ConfigureAwait(false);
            return;
        }

        // 仅对 /v1/audio/speech 请求统计 TTS 调用；连接级流量在 finally 中统一写入
        var call = !string.IsNullOrWhiteSpace(deviceIp) || modelStats is not null
            ? new TtsCallContext(usage, modelStats, deviceIp, connectionSw)
            : null;

        async Task WriteSpeechErrorAsync(
            int statusCode, string errorType, string code, string? param, string message)
        {
            await WriteOpenAiErrorAsync(
                client, statusCode, errorType, code, param, message, traffic, ct).ConfigureAwait(false);
            call?.RecordFailure(code, statusCode);
        }

        // 仅处理非流式语音合成请求；请求体必须有明确的 Content-Length
        if (request.Chunked || request.ContentLength < 0)
        {
            await WriteSpeechErrorAsync(
                400, "invalid_request_error", "invalid_request_body", null,
                "Content-Length header is required for /v1/audio/speech requests.").ConfigureAwait(false);
            return;
        }
        if (request.ContentLength > MaxBodyBytes)
        {
            await WriteSpeechErrorAsync(
                413, "invalid_request_error", "request_too_large", null,
                $"Request body exceeds the {MaxBodyBytes / (1024 * 1024)} MiB limit.").ConfigureAwait(false);
            return;
        }

        byte[] body;
        try
        {
            body = await ReadRequestBodyAsync(
                client, headerData, headerEnd + 4, request.ContentLength, traffic, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await WriteSpeechErrorAsync(
                408, "invalid_request_error", "request_timeout", null,
                "Timed out while reading the request body.").ConfigureAwait(false);
            return;
        }
        catch
        {
            call?.RecordFailure("request_body_read_failed");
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

        string? model = null;
        string? inputText = null;
        if (json is not null)
        {
            model = TryGetJsonString(json, "model");
            inputText = TryGetJsonString(json, "input") ?? TryGetJsonString(json, "text");
        }
        call?.ConfigureModel(model, ModelCallTokenEstimator.EstimateTextTokens(inputText));
        call?.SetFormat(format);

        if (json is null || format != MediaConverter.Mp3Format)
        {
            var responseTap = call is not null ? new SpeechResponseTap(call, format) : null;
            Action? sendFailed = call is null ? null : () => call.RecordFailure("upstream_send_failed");
            // 透传时统一改写为 Connection: close，避免后端与客户端 keep-alive 导致连接长期挂起、流量统计延迟写入
            var outgoingHead = BuildUpstreamRequestHead(headerData, headerEnd, body.Length);
            await ForwardRawRequestAsync(
                client, upstream, outgoingHead, outgoingHead.Length, body,
                responseTap, sendFailed, traffic, ct).ConfigureAwait(false);
            return;
        }

        if (IsStreamingRequest(json))
        {
            await WriteSpeechErrorAsync(
                400, "invalid_request_error", "mp3_streaming_unsupported", "response_format",
                "response_format=mp3 only supports non-streaming /v1/audio/speech requests; use response_format=pcm or wav for streaming.").ConfigureAwait(false);
            return;
        }

        if (MediaConverter.FindFfmpeg(ffmpegRoot) is null)
        {
            log?.Invoke("[MP3] 请求 response_format=mp3，但本机未找到 ffmpeg.exe，无法编码 MP3");
            await WriteSpeechErrorAsync(
                503, "server_error", "mp3_encoder_unavailable", "response_format",
                "MP3 output is unavailable because ffmpeg.exe (with libmp3lame) was not found. Install ffmpeg or add it to PATH, or use response_format=wav.").ConfigureAwait(false);
            return;
        }

        json["response_format"] = MediaConverter.WavFormat;
        var upstreamBody = Encoding.UTF8.GetBytes(json.ToJsonString(JsonOptions));
        var requestHead = BuildUpstreamRequestHead(headerData, headerEnd, upstreamBody.Length);

        UpstreamResponse upstreamResponse;
        var sw = Stopwatch.StartNew();
        try
        {
            await SendAllAsync(upstream, requestHead, null, ct).ConfigureAwait(false);
            await SendAllAsync(upstream, upstreamBody, null, ct).ConfigureAwait(false);
            upstreamResponse = await ReadUpstreamResponseAsync(upstream, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[MP3] 后端响应读取失败: {ex.Message}");
            await WriteSpeechErrorAsync(
                502, "server_error", "mp3_upstream_error", "response_format",
                "Failed to read the WAV response from the speech backend.").ConfigureAwait(false);
            return;
        }

        if (upstreamResponse.StatusCode is < 200 or >= 300)
        {
            var contentType = FindHeader(upstreamResponse.Headers, "Content-Type") ?? "application/json";
            await WriteResponseAsync(
                client, upstreamResponse.StatusCode, upstreamResponse.Reason,
                upstreamResponse.Headers, upstreamResponse.Body, contentType, null, traffic, ct).ConfigureAwait(false);
            call?.RecordFailure("upstream_error", upstreamResponse.StatusCode);
            return;
        }

        if (!MediaConverter.IsWav(upstreamResponse.Body))
        {
            log?.Invoke($"[MP3] 后端未返回 WAV（status={upstreamResponse.StatusCode}, bytes={upstreamResponse.Body.Length}）");
            await WriteSpeechErrorAsync(
                502, "server_error", "mp3_upstream_invalid_response", "response_format",
                "The speech backend returned an unexpected non-WAV payload for the MP3 request.").ConfigureAwait(false);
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
                await WriteSpeechErrorAsync(
                    503, "server_error", "mp3_encoder_unavailable", "response_format",
                    "MP3 output is unavailable: ffmpeg with the libmp3lame encoder could not be used.").ConfigureAwait(false);
            }
            else
            {
                await WriteSpeechErrorAsync(
                    500, "server_error", "mp3_encoding_failed", "response_format",
                    $"Failed to encode the synthesized audio as MP3: {ex.Message}").ConfigureAwait(false);
            }
            return;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[MP3] MP3 编码异常: {ex.Message}");
            await WriteSpeechErrorAsync(
                500, "server_error", "mp3_encoding_failed", "response_format",
                "Failed to encode the synthesized audio as MP3.").ConfigureAwait(false);
            return;
        }

        double mp3DurationSeconds = 0;
        var summary = "MP3";
        if (Mp3Inspector.TryParse(mp3Bytes, out var info) && info is not null)
        {
            summary = info.Summary;
            mp3DurationSeconds = info.DurationSeconds;
        }
        var headerDurationSeconds = ParseAudioDurationHeader(upstreamResponse.Headers);
        if (headerDurationSeconds > mp3DurationSeconds) mp3DurationSeconds = headerDurationSeconds;
        log?.Invoke(
            $"[MP3] /v1/audio/speech response_format=mp3 -> audio/mpeg " +
            $"wav={upstreamResponse.Body.Length} bytes, mp3={mp3Bytes.Length} bytes, {sw.ElapsedMilliseconds} ms, {summary}");

        await WriteResponseAsync(
            client, 200, "OK", upstreamResponse.Headers, mp3Bytes,
            MediaConverter.Mp3MimeType, [("X-Audio-Format", MediaConverter.Mp3Format)], traffic, ct).ConfigureAwait(false);
        call?.RecordSuccess(MediaConverter.Mp3Format, mp3DurationSeconds, mp3Bytes.Length);
    }

    private static bool IsSpeechRequest(ParsedRequest request)
    {
        if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)) return false;
        var path = NormalizeEndpointPath(request.Target);
        return string.Equals(path, "/v1/audio/speech", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTranscriptionRequest(ParsedRequest request)
    {
        if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)) return false;
        var path = NormalizeEndpointPath(request.Target);
        return string.Equals(path, "/v1/audio/transcriptions", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeEndpointPath(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return "/";
        var query = target.IndexOf('?');
        var path = query >= 0 ? target[..query] : target;
        return string.IsNullOrWhiteSpace(path) ? "/" : path;
    }

    /// <summary>
    /// 处理 POST /v1/audio/transcriptions：解析 multipart 请求体中的模型名与音频时长用于统计，
    /// 随后将请求原样转发，并通过响应观察器读取 JSON text 与状态码记录模型调用与设备调用历史。
    /// </summary>
    private static async Task HandleTranscriptionRequestAsync(
        Socket client,
        Socket upstream,
        byte[] headerData,
        int headerEnd,
        ParsedRequest request,
        Action<string>? log,
        DeviceUsageService? usage,
        string? deviceIp,
        ModelCallStatsService? modelStats,
        ConnectionTraffic traffic,
        Stopwatch connectionSw,
        CancellationToken ct)
    {
        var canRecordDeviceCall = usage is not null && !string.IsNullOrWhiteSpace(deviceIp);
        if (modelStats is null && !canRecordDeviceCall)
        {
            await ForwardRawAsync(client, upstream, headerData, traffic, null, null, ct).ConfigureAwait(false);
            return;
        }

        var call = new TranscriptionCallContext(usage, modelStats, deviceIp, connectionSw);

        async Task WriteErrorAsync(int statusCode, string errorType, string code, string message)
        {
            await WriteOpenAiErrorAsync(
                client, statusCode, errorType, code, null, message, traffic, ct).ConfigureAwait(false);
            call.RecordFailure(code, statusCode);
        }

        if (!request.Chunked && (request.ContentLength < 0 || request.ContentLength > MaxTranscriptionBodyBytes))
        {
            if (request.ContentLength > MaxTranscriptionBodyBytes)
            {
                await WriteErrorAsync(
                    413, "invalid_request_error", "request_too_large",
                    $"Request body exceeds the {MaxTranscriptionBodyBytes / (1024 * 1024)} MiB limit.").ConfigureAwait(false);
                return;
            }
            // 无 Content-Length 且非 chunked：直接透传，不做统计
            await ForwardRawAsync(client, upstream, headerData, traffic, null, null, ct).ConfigureAwait(false);
            return;
        }

        byte[] body;
        try
        {
            body = request.Chunked
                ? await ReadChunkedRequestBodyAsync(client, headerData, headerEnd + 4, traffic, ct).ConfigureAwait(false)
                : await ReadRequestBodyAsync(client, headerData, headerEnd + 4, request.ContentLength, traffic, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await WriteErrorAsync(
                408, "invalid_request_error", "request_timeout",
                "Timed out while reading the request body.").ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            if (ex is IOException && ex.Message.Contains("limit", StringComparison.OrdinalIgnoreCase))
            {
                await WriteErrorAsync(
                    413, "invalid_request_error", "request_too_large",
                    $"Request body exceeds the {MaxTranscriptionBodyBytes / (1024 * 1024)} MiB limit.").ConfigureAwait(false);
            }
            else
            {
                call.RecordFailure("request_body_read_failed");
            }
            return;
        }

        var contentType = FindRequestHeader(headerData, headerEnd, "Content-Type");
        string? model = null;
        byte[]? audioFile = null;
        try
        {
            ParseTranscriptionMultipart(body, contentType, out model, out audioFile);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[ASR] multipart 解析失败: {ex.Message}");
        }

        long inputTokens = 0;
        double audioSeconds = 0;
        if (audioFile is not null && WavDurationInspector.TryGetDurationSeconds(audioFile, out var parsedSeconds))
        {
            audioSeconds = parsedSeconds;
            inputTokens = ModelCallTokenEstimator.EstimateAudioTokens(parsedSeconds);
        }
        call.Configure(model, inputTokens, audioSeconds);

        var responseTap = new TranscriptionResponseTap(call);
        Action sendFailed = () => call.RecordFailure("upstream_send_failed");

        var rebuiltHead = BuildUpstreamRequestHead(headerData, headerEnd, body.Length);
        await ForwardRawRequestAsync(
            client, upstream, rebuiltHead, rebuiltHead.Length, body,
            responseTap, sendFailed, traffic, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadChunkedRequestBodyAsync(
        Socket client,
        byte[] headerData,
        int bodyStart,
        ConnectionTraffic traffic,
        CancellationToken ct)
    {
        var decoder = new ChunkedBodyDecoder();
        using var ms = new MemoryStream();

        var buffered = Math.Max(0, headerData.Length - bodyStart);
        if (buffered > 0)
        {
            if (FeedChunkedRequestBody(decoder, ms, headerData, bodyStart, buffered))
            {
                throw new IOException("Chunked request body exceeds limit.");
            }
        }

        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (!decoder.IsComplete)
            {
                var read = await client.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(60), ct)
                    .ConfigureAwait(false);
                if (read <= 0) throw new EndOfStreamException("Client closed the connection before sending the full request body.");
                traffic.AddReceived(read);
                if (FeedChunkedRequestBody(decoder, ms, buffer, 0, read))
                {
                    throw new IOException("Chunked request body exceeds limit.");
                }
            }
            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool FeedChunkedRequestBody(
        ChunkedBodyDecoder decoder, MemoryStream output, byte[] data, int offset, int count)
    {
        var exceeded = false;
        void OnData(ReadOnlySpan<byte> chunk)
        {
            if (exceeded || chunk.Length == 0) return;
            if (output.Length + chunk.Length > MaxTranscriptionBodyBytes)
            {
                exceeded = true;
                return;
            }
            output.Write(chunk);
        }
        ReadOnlySpanAction onData = OnData;
        decoder.Feed(data.AsSpan(offset, count), onData);
        return exceeded;
    }

    private static string? FindRequestHeader(byte[] headerData, int headerEnd, string name)
    {
        var text = Encoding.Latin1.GetString(headerData, 0, headerEnd);
        var lines = text.Split("\r\n", StringSplitOptions.None);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) break;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (string.Equals(line[..colon].Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }
        return null;
    }

    private static void ParseTranscriptionMultipart(
        byte[] body, string? contentType, out string? model, out byte[]? audioFile)
    {
        model = null;
        audioFile = null;
        var boundary = ExtractBoundary(contentType);
        if (string.IsNullOrEmpty(boundary) || body.Length == 0) return;

        var delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        var separator = "\r\n\r\n"u8.ToArray();
        var pos = IndexOfBytes(body, delimiter, 0);
        if (pos < 0) return;
        pos += delimiter.Length;

        while (pos < body.Length)
        {
            // 结束标记 "--"
            if (pos + 1 < body.Length && body[pos] == '-' && body[pos + 1] == '-') break;
            if (pos + 1 < body.Length && body[pos] == '\r' && body[pos + 1] == '\n') pos += 2;
            else if (pos < body.Length && body[pos] == '\n') pos += 1;

            var headerEnd = IndexOfBytes(body, separator, pos);
            if (headerEnd < 0) break;
            var headersText = Encoding.UTF8.GetString(body, pos, headerEnd - pos);
            var contentStart = headerEnd + separator.Length;

            var nextMarker = Encoding.ASCII.GetBytes("\r\n--" + boundary);
            var next = IndexOfBytes(body, nextMarker, contentStart);
            var contentEnd = next >= 0 ? next : body.Length;
            var contentLength = Math.Max(0, contentEnd - contentStart);

            ParseContentDisposition(headersText, out var fieldName, out var hasFileName);
            if (!hasFileName && string.Equals(fieldName, "model", StringComparison.OrdinalIgnoreCase))
            {
                model = Encoding.UTF8.GetString(body, contentStart, contentLength).Trim();
            }
            else if (audioFile is null
                     && (hasFileName
                         || string.Equals(fieldName, "file", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(fieldName, "audio", StringComparison.OrdinalIgnoreCase)))
            {
                audioFile = new byte[contentLength];
                if (contentLength > 0) Buffer.BlockCopy(body, contentStart, audioFile, 0, contentLength);
            }

            if (next < 0) break;
            pos = next + nextMarker.Length;
        }
    }

    private static void ParseContentDisposition(string headersText, out string? name, out bool hasFileName)
    {
        name = null;
        hasFileName = false;
        var lines = headersText.Split("\r\n", StringSplitOptions.None);
        foreach (var line in lines)
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (!string.Equals(line[..colon].Trim(), "Content-Disposition", StringComparison.OrdinalIgnoreCase)) continue;
            var value = line[(colon + 1)..];
            name = ExtractQuotedParameter(value, "name");
            var fileName = ExtractQuotedParameter(value, "filename");
            hasFileName = !string.IsNullOrEmpty(fileName);
            return;
        }
    }

    private static string? ExtractBoundary(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return null;
        return ExtractParameter(contentType, "boundary");
    }

    private static string? ExtractQuotedParameter(string headerValue, string parameter)
    {
        var value = ExtractParameter(headerValue, parameter);
        return value;
    }

    private static string? ExtractParameter(string headerValue, string parameter)
    {
        var index = 0;
        while (true)
        {
            var found = headerValue.IndexOf(parameter, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return null;
            // 确保匹配的是参数名而非子串（前面是 ';' 或空白）
            if (found > 0)
            {
                var prev = headerValue[found - 1];
                if (prev != ';' && prev != ' ' && prev != '\t') { index = found + parameter.Length; continue; }
            }
            var afterName = found + parameter.Length;
            while (afterName < headerValue.Length && char.IsWhiteSpace(headerValue[afterName])) afterName++;
            if (afterName >= headerValue.Length || headerValue[afterName] != '=') { index = afterName; continue; }
            afterName++;
            while (afterName < headerValue.Length && char.IsWhiteSpace(headerValue[afterName])) afterName++;
            if (afterName >= headerValue.Length) return null;
            if (headerValue[afterName] == '"')
            {
                var start = afterName + 1;
                var end = headerValue.IndexOf('"', start);
                if (end < 0) return headerValue[start..].Trim();
                return headerValue[start..end].Trim();
            }
            var valueEnd = afterName;
            while (valueEnd < headerValue.Length && headerValue[valueEnd] != ';'
                   && !char.IsWhiteSpace(headerValue[valueEnd]))
            {
                valueEnd++;
            }
            return headerValue[afterName..valueEnd].Trim();
        }
    }

    private static int IndexOfBytes(byte[] data, ReadOnlySpan<byte> pattern, int start)
    {
        if (pattern.Length == 0 || start < 0) return -1;
        if (start > data.Length) return -1;
        var span = data.AsSpan(start);
        var offset = span.IndexOf(pattern);
        return offset >= 0 ? start + offset : -1;
    }

    private static string? TryGetJsonString(JsonObject json, string key)
    {
        if (!json.TryGetPropertyValue(key, out var node) || node is not JsonValue value) return null;
        return value.TryGetValue<string>(out var text) ? text : null;
    }

    private static double ParseAudioDurationHeader(List<HttpHeader> headers)
    {
        var value = FindHeader(headers, "X-AudioCPP-Audio-Duration-Ms");
        if (!string.IsNullOrWhiteSpace(value)
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var durationMs)
            && durationMs > 0)
        {
            return durationMs / 1000.0;
        }
        return 0;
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

    private static async Task<byte[]?> ReadHeadersAsync(Socket client, ConnectionTraffic traffic, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var ms = new MemoryStream();
            while (ms.Length <= MaxHeaderBytes)
            {
                var read = await client.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                if (read <= 0) break;
                traffic.AddReceived(read);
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
        ConnectionTraffic traffic,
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
            traffic.AddReceived(read);
            total += read;
        }
        return body;
    }

    private static async Task ForwardRawAsync(
        Socket client, Socket upstream, byte[] initial, ConnectionTraffic traffic,
        ResponseTap? responseTap, Action? sendFailed, CancellationToken ct)
    {
        try
        {
            var outgoing = BuildOutgoingInitialBytes(initial);
            await SendAllAsync(upstream, outgoing, null, ct).ConfigureAwait(false);
        }
        catch
        {
            sendFailed?.Invoke();
            return;
        }
        await PumpBothWaysAsync(client, upstream, traffic, responseTap, ct).ConfigureAwait(false);
        responseTap?.Complete();
    }

    /// <summary>
    /// 将客户端原始请求头改写为 Connection: close（保留已随首包到达的请求体字节），
    /// 防止后端保持长连接导致网关转发一直不结束、连接级流量统计延迟。
    /// </summary>
    private static byte[] BuildOutgoingInitialBytes(byte[] initial)
    {
        var headerEnd = IndexOfHeaderEnd(initial);
        if (headerEnd < 0) return initial;
        if (!TryParseRequest(initial.AsSpan(0, headerEnd), out var request)) return initial;
        if (request.Chunked || request.ContentLength < 0) return initial;

        var rebuiltHead = BuildUpstreamRequestHead(initial, headerEnd, request.ContentLength);
        var bodyStart = headerEnd + 4;
        var bufferedBody = Math.Min(Math.Max(0, initial.Length - bodyStart), request.ContentLength);
        if (bufferedBody <= 0) return rebuiltHead;

        var result = new byte[rebuiltHead.Length + bufferedBody];
        Buffer.BlockCopy(rebuiltHead, 0, result, 0, rebuiltHead.Length);
        Buffer.BlockCopy(initial, bodyStart, result, rebuiltHead.Length, bufferedBody);
        return result;
    }

    private static async Task ForwardRawRequestAsync(
        Socket client,
        Socket upstream,
        byte[] headerData,
        int bodyStart,
        byte[] body,
        ResponseTap? responseTap,
        Action? sendFailed,
        ConnectionTraffic traffic,
        CancellationToken ct)
    {
        try
        {
            await SendAllAsync(upstream, headerData.AsMemory(0, bodyStart), null, ct).ConfigureAwait(false);
            await SendAllAsync(upstream, body, null, ct).ConfigureAwait(false);
        }
        catch
        {
            sendFailed?.Invoke();
            return;
        }
        await PumpBothWaysAsync(client, upstream, traffic, responseTap, ct).ConfigureAwait(false);
        responseTap?.Complete();
    }

    private static async Task PumpBothWaysAsync(
        Socket client, Socket upstream, ConnectionTraffic traffic, ResponseTap? responseTap, CancellationToken ct)
    {
        var forward = PumpAsync(client, upstream, traffic, sourceIsClient: true, responseTap: null, ct);
        var backward = PumpAsync(upstream, client, traffic, sourceIsClient: false, responseTap: responseTap, ct);
        await Task.WhenAny(forward, backward).ConfigureAwait(false);
        try { client.Shutdown(SocketShutdown.Both); } catch { }
        try { upstream.Shutdown(SocketShutdown.Both); } catch { }
        await Task.WhenAll(forward, backward).ConfigureAwait(false);
    }

    private static async Task PumpAsync(
        Socket source,
        Socket destination,
        ConnectionTraffic traffic,
        bool sourceIsClient,
        ResponseTap? responseTap,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var flushedAtResponseEnd = false;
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
                if (sourceIsClient)
                {
                    traffic.AddReceived(read);
                }
                else
                {
                    responseTap?.OnUpstreamData(buffer.AsSpan(0, read));
                }

                var offset = 0;
                while (offset < read && !ct.IsCancellationRequested)
                {
                    try
                    {
                        var sent = await destination.SendAsync(
                            buffer.AsMemory(offset, read - offset), SocketFlags.None, ct).ConfigureAwait(false);
                        if (sent <= 0) return;
                        if (!sourceIsClient) traffic.AddSent(sent);
                        offset += sent;
                    }
                    catch
                    {
                        return;
                    }
                }
                // 响应已完整送达客户端：立即写入已发送字节，无需等待连接关闭或 keep-alive 超时
                if (!sourceIsClient && !flushedAtResponseEnd && responseTap?.IsFinished == true)
                {
                    traffic.Flush();
                    flushedAtResponseEnd = true;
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
        IReadOnlyList<(string Name, string Value)>? extraHeaders,
        ConnectionTraffic traffic,
        CancellationToken ct)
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
            await SendAllAsync(client, Encoding.ASCII.GetBytes(sb.ToString()), traffic, ct).ConfigureAwait(false);
            if (body.Length > 0)
            {
                await SendAllAsync(client, body, traffic, ct).ConfigureAwait(false);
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
        ConnectionTraffic traffic,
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
            "application/json; charset=utf-8", null, traffic, ct).ConfigureAwait(false);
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

    private static async Task SendAllAsync(
        Socket socket, ReadOnlyMemory<byte> data, ConnectionTraffic? sentTraffic, CancellationToken ct)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            var sent = await socket.SendAsync(data[offset..], SocketFlags.None, ct).ConfigureAwait(false);
            if (sent <= 0) throw new IOException("Socket send failed.");
            sentTraffic?.AddSent(sent);
            offset += sent;
        }
    }

    /// <summary>
    /// 单条客户端连接的 HTTP 流量计数：received = 客户端 → 网关，sent = 网关 → 客户端。
    /// 支持在响应完成时增量写入统计服务，连接结束时再补齐剩余字节，避免长连接导致流量长期不更新。
    /// </summary>
    private sealed class ConnectionTraffic(DeviceUsageService? usage, string? deviceIp)
    {
        private readonly object _flushLock = new();
        private long _received;
        private long _sent;
        private long _flushedReceived;
        private long _flushedSent;

        public long ReceivedBytes => Interlocked.Read(ref _received);
        public long SentBytes => Interlocked.Read(ref _sent);

        public void AddReceived(int bytes)
        {
            if (bytes > 0) Interlocked.Add(ref _received, bytes);
        }

        public void AddSent(int bytes)
        {
            if (bytes > 0) Interlocked.Add(ref _sent, bytes);
        }

        /// <summary>将上次写入后新增的收发字节增量写入设备用量统计。</summary>
        public void Flush()
        {
            if (usage is null || string.IsNullOrWhiteSpace(deviceIp)) return;
            lock (_flushLock)
            {
                var received = Interlocked.Read(ref _received);
                var sent = Interlocked.Read(ref _sent);
                var deltaReceived = received - _flushedReceived;
                var deltaSent = sent - _flushedSent;
                if (deltaReceived <= 0 && deltaSent <= 0) return;
                _flushedReceived = received;
                _flushedSent = sent;
                usage.RecordTraffic(deviceIp, deltaReceived, deltaSent);
            }
        }
    }

    /// <summary>
    /// 单次 TTS 调用的统计上下文：保证成功/失败只记录一次，并携带网关端到端耗时。
    /// 同时写入设备用量统计与模型调用统计。
    /// </summary>
    private sealed class TtsCallContext(
        DeviceUsageService? usage, ModelCallStatsService? modelStats, string? deviceIp, Stopwatch stopwatch)
    {
        private volatile string _format = MediaConverter.WavFormat;
        private volatile string? _model;
        private long _inputTokens;
        private int _completed;

        public void SetFormat(string? format)
        {
            if (!string.IsNullOrWhiteSpace(format)) _format = format.Trim().ToLowerInvariant();
        }

        public void ConfigureModel(string? model, long inputTokens)
        {
            _model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
            _inputTokens = Math.Max(0, inputTokens);
        }

        public void RecordSuccess(string? format = null, double audioSeconds = 0, long fileSizeBytes = 0)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            var finalFormat = string.IsNullOrWhiteSpace(format) ? _format : format;
            var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
            if (usage is not null && !string.IsNullOrWhiteSpace(deviceIp))
            {
                usage.RecordTtsSuccess(deviceIp, finalFormat, audioSeconds, elapsedMs, _model, fileSizeBytes);
            }
            modelStats?.Add(
                _model,
                ModelCallStatsService.EndpointSpeech,
                _inputTokens,
                ModelCallTokenEstimator.EstimateAudioTokens(audioSeconds),
                elapsedMs,
                success: true);
        }

        public void RecordFailure(string? error = null, int statusCode = 0)
        {
            if (Interlocked.Exchange(ref _completed, 2) != 0) return;
            var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
            if (usage is not null && !string.IsNullOrWhiteSpace(deviceIp))
            {
                usage.RecordTtsFailure(deviceIp, error, statusCode, _model, _format, elapsedMs);
            }
            modelStats?.Add(
                _model,
                ModelCallStatsService.EndpointSpeech,
                _inputTokens,
                0,
                elapsedMs,
                success: false);
        }
    }

    /// <summary>
    /// 单次 ASR 调用的统计上下文：成功时允许以响应 usage 覆盖估算的输入 token。
    /// 同时写入设备调用历史与模型调用统计。
    /// </summary>
    private sealed class TranscriptionCallContext(
        DeviceUsageService? usage, ModelCallStatsService? modelStats, string? deviceIp, Stopwatch stopwatch)
    {
        private volatile string? _model;
        private long _inputTokens;
        private double _audioSeconds;
        private int _completed;

        public void Configure(string? model, long inputTokens, double audioSeconds = 0)
        {
            _model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
            _inputTokens = Math.Max(0, inputTokens);
            _audioSeconds = double.IsFinite(audioSeconds) && audioSeconds > 0 ? audioSeconds : 0;
        }

        public void RecordSuccess(long outputTokens, long? inputTokensOverride = null)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
            if (usage is not null && !string.IsNullOrWhiteSpace(deviceIp))
            {
                usage.RecordTranscriptionSuccess(deviceIp, _audioSeconds, elapsedMs, _model);
            }
            var finalInput = inputTokensOverride.HasValue && inputTokensOverride.Value > 0
                ? inputTokensOverride.Value
                : _inputTokens;
            modelStats?.Add(
                _model,
                ModelCallStatsService.EndpointTranscription,
                finalInput,
                Math.Max(0, outputTokens),
                elapsedMs,
                success: true);
        }

        public void RecordFailure(string? error = null, int statusCode = 0)
        {
            if (Interlocked.Exchange(ref _completed, 2) != 0) return;
            var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
            if (usage is not null && !string.IsNullOrWhiteSpace(deviceIp))
            {
                usage.RecordTranscriptionFailure(deviceIp, error, statusCode, _model, elapsedMs);
            }
            modelStats?.Add(
                _model,
                ModelCallStatsService.EndpointTranscription,
                _inputTokens,
                0,
                elapsedMs,
                success: false);
        }
    }

    /// <summary>
    /// 其他 HTTP 请求的调用记录上下文：根据响应状态码记录成功/失败与耗时。
    /// </summary>
    private sealed class OtherCallContext(
        DeviceUsageService usage, string deviceIp, string endpoint, Stopwatch stopwatch)
    {
        private int _completed;

        public void RecordSendFailed()
        {
            if (Interlocked.Exchange(ref _completed, 2) != 0) return;
            usage.RecordOtherCall(deviceIp, endpoint, success: false, statusCode: 0,
                stopwatch.Elapsed.TotalMilliseconds, "upstream_send_failed");
        }

        public void RecordResponse(int statusCode)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            var success = statusCode is >= 200 and < 300;
            usage.RecordOtherCall(
                deviceIp, endpoint, success, statusCode, stopwatch.Elapsed.TotalMilliseconds,
                success ? null : statusCode > 0 ? "http_error" : "incomplete_response");
        }
    }

    /// <summary>透传路径的通用响应观察器基类。</summary>
    private abstract class ResponseTap
    {
        public abstract bool IsFinished { get; }
        public abstract void OnUpstreamData(ReadOnlySpan<byte> data);
        public abstract void Complete();
    }

    /// <summary>
    /// 透传路径的响应观察器：在不改变原始字节流转发的前提下解析 HTTP 响应状态、长度，
    /// 并在成功响应时透传解析 WAV 数据块时长；不完整的/错误响应记为失败。
    /// </summary>
    private sealed class SpeechResponseTap(LocalHttpMp3Proxy.TtsCallContext call, string format) : ResponseTap
    {
        private readonly string _format = string.IsNullOrWhiteSpace(format) ? MediaConverter.WavFormat : format;
        private readonly MemoryStream _headBuffer = new();
        private readonly ChunkedBodyDecoder _chunkedDecoder = new();
        private readonly WavDurationTap _wavTap = new();
        private bool _headerParsed;
        private bool _finished;
        private bool _chunked;
        private long _contentLength = -1;
        private long _bodyBytesObserved;
        private int _statusCode;
        private double _headerDurationSeconds;

        public override bool IsFinished => _finished;

        public override void OnUpstreamData(ReadOnlySpan<byte> data)
        {
            if (_finished || data.Length == 0) return;
            if (!_headerParsed)
            {
                _headBuffer.Write(data);
                var buffer = _headBuffer.GetBuffer();
                var length = (int)_headBuffer.Length;
                var headerEnd = IndexOfHeaderEnd(buffer, length);
                if (headerEnd < 0)
                {
                    if (length > MaxHeaderBytes) FinishFailure("response_header_too_large");
                    return;
                }
                _headerParsed = true;
                if (!TryParseResponseHead(buffer.AsSpan(0, headerEnd)))
                {
                    FinishFailure("invalid_response");
                    return;
                }
                if (_statusCode is < 200 or >= 300)
                {
                    FinishFailure("http_error");
                    return;
                }
                if (!_chunked && _contentLength == 0)
                {
                    FinishSuccess();
                    return;
                }
                var bodyStart = headerEnd + 4;
                var bodyLength = length - bodyStart;
                if (bodyLength > 0)
                {
                    HandleBody(buffer.AsSpan(bodyStart, bodyLength));
                }
                _headBuffer.SetLength(0);
                return;
            }
            HandleBody(data);
        }

        public override void Complete()
        {
            if (_finished) return;
            if (_headerParsed && _statusCode is >= 200 and < 300)
            {
                FinishSuccess();
            }
            else
            {
                FinishFailure(_headerParsed ? "incomplete_response" : "invalid_response");
            }
        }

        private bool TryParseResponseHead(ReadOnlySpan<byte> headerBytes)
        {
            var text = Encoding.Latin1.GetString(headerBytes);
            var lines = text.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0) return false;
            var statusParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (statusParts.Length < 2 || !int.TryParse(statusParts[1], out _statusCode)) return false;
            if (_statusCode is < 200 or >= 300) return true;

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
                    if (long.TryParse(value, out var contentLength) && contentLength >= 0)
                    {
                        _contentLength = contentLength;
                    }
                }
                else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                         && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    _chunked = true;
                }
                else if (name.Equals("X-AudioCPP-Audio-Duration-Ms", StringComparison.OrdinalIgnoreCase)
                         && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var durationMs)
                         && durationMs > 0)
                {
                    _headerDurationSeconds = durationMs / 1000.0;
                }
            }
            return true;
        }

        private void HandleBody(ReadOnlySpan<byte> data)
        {
            if (_finished || data.Length == 0) return;
            if (_chunked)
            {
                _chunkedDecoder.Feed(data, FeedDecodedBody);
                if (_chunkedDecoder.IsComplete) FinishSuccess();
            }
            else
            {
                FeedDecodedBody(data);
                if (_contentLength > 0 && _bodyBytesObserved >= _contentLength) FinishSuccess();
            }
        }

        private void FeedDecodedBody(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0) return;
            _bodyBytesObserved += data.Length;
            if (_format == MediaConverter.WavFormat) _wavTap.Feed(data);
        }

        private void FinishSuccess()
        {
            if (_finished) return;
            _finished = true;
            var durationSeconds = _format == MediaConverter.WavFormat ? _wavTap.GetDurationSeconds() : 0;
            if (durationSeconds <= 0) durationSeconds = _headerDurationSeconds;
            call.RecordSuccess(_format, durationSeconds, _bodyBytesObserved);
        }

        private void FinishFailure(string? error = null)
        {
            if (_finished) return;
            _finished = true;
            call.RecordFailure(error, _statusCode);
        }
    }

    /// <summary>
    /// ASR 透传路径的响应观察器：收集 JSON 响应体，成功时解析 text 与可选 usage 计算输出 token。
    /// </summary>
    private sealed class TranscriptionResponseTap(LocalHttpMp3Proxy.TranscriptionCallContext call) : ResponseTap
    {
        private readonly MemoryStream _headBuffer = new();
        private readonly ChunkedBodyDecoder _chunkedDecoder = new();
        private readonly MemoryStream _body = new();
        private bool _headerParsed;
        private bool _finished;
        private bool _chunked;
        private long _contentLength = -1;
        private long _bodyBytesObserved;
        private int _statusCode;

        public override bool IsFinished => _finished;

        public override void OnUpstreamData(ReadOnlySpan<byte> data)
        {
            if (_finished || data.Length == 0) return;
            if (!_headerParsed)
            {
                _headBuffer.Write(data);
                var buffer = _headBuffer.GetBuffer();
                var length = (int)_headBuffer.Length;
                var headerEnd = IndexOfHeaderEnd(buffer, length);
                if (headerEnd < 0)
                {
                    if (length > MaxHeaderBytes) FinishFailure("response_header_too_large");
                    return;
                }
                _headerParsed = true;
                if (!TryParseResponseHead(buffer.AsSpan(0, headerEnd)))
                {
                    FinishFailure("invalid_response");
                    return;
                }
                if (_statusCode is < 200 or >= 300)
                {
                    FinishFailure("http_error");
                    return;
                }
                if (!_chunked && _contentLength == 0)
                {
                    FinishSuccess();
                    return;
                }
                var bodyStart = headerEnd + 4;
                var bodyLength = length - bodyStart;
                if (bodyLength > 0)
                {
                    HandleBody(buffer.AsSpan(bodyStart, bodyLength));
                }
                _headBuffer.SetLength(0);
                return;
            }
            HandleBody(data);
        }

        public override void Complete()
        {
            if (_finished) return;
            if (_headerParsed && _statusCode is >= 200 and < 300)
            {
                FinishSuccess();
            }
            else
            {
                FinishFailure(_headerParsed ? "incomplete_response" : "invalid_response");
            }
        }

        private bool TryParseResponseHead(ReadOnlySpan<byte> headerBytes)
        {
            var text = Encoding.Latin1.GetString(headerBytes);
            var lines = text.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0) return false;
            var statusParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (statusParts.Length < 2 || !int.TryParse(statusParts[1], out _statusCode)) return false;
            if (_statusCode is < 200 or >= 300) return true;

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
                    if (long.TryParse(value, out var contentLength) && contentLength >= 0)
                    {
                        _contentLength = contentLength;
                    }
                }
                else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                         && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    _chunked = true;
                }
            }
            return true;
        }

        private void HandleBody(ReadOnlySpan<byte> data)
        {
            if (_finished || data.Length == 0) return;
            if (_chunked)
            {
                _chunkedDecoder.Feed(data, FeedDecodedBody);
                if (_chunkedDecoder.IsComplete) FinishSuccess();
            }
            else
            {
                FeedDecodedBody(data);
                if (_contentLength > 0 && _bodyBytesObserved >= _contentLength) FinishSuccess();
            }
        }

        private void FeedDecodedBody(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0) return;
            _bodyBytesObserved += data.Length;
            if (_body.Length + data.Length <= MaxTranscriptionResponseBytes)
            {
                _body.Write(data);
            }
        }

        private void FinishSuccess()
        {
            if (_finished) return;
            _finished = true;
            long outputTokens = 0;
            long? usageInput = null;
            try
            {
                var raw = _body.ToArray();
                if (raw.Length > 0)
                {
                    using var document = JsonDocument.Parse(raw);
                    var root = document.RootElement;
                    if (ModelCallTokenEstimator.TryParseUsage(root, out var usageIn, out var usageOut))
                    {
                        if (usageIn > 0) usageInput = usageIn;
                        outputTokens = usageOut;
                    }
                    if (outputTokens <= 0
                        && root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty("text", out var textElement)
                        && textElement.ValueKind == JsonValueKind.String)
                    {
                        outputTokens = ModelCallTokenEstimator.EstimateTextTokens(textElement.GetString());
                    }
                }
            }
            catch
            {
                // 响应不是预期 JSON 时仍记为成功调用，token 采用估算/零值
            }
            call.RecordSuccess(outputTokens, usageInput);
        }

        private void FinishFailure(string? error = null)
        {
            if (_finished) return;
            _finished = true;
            call.RecordFailure(error, _statusCode);
        }
    }

    /// <summary>
    /// 其他请求透传路径的响应观察器：仅解析上游响应状态行，记录调用结果与状态码。
    /// </summary>
    private sealed class StatusResponseTap(OtherCallContext call) : ResponseTap
    {
        private readonly MemoryStream _headBuffer = new();
        private bool _finished;

        public override bool IsFinished => _finished;

        public override void OnUpstreamData(ReadOnlySpan<byte> data)
        {
            if (_finished || data.Length == 0) return;
            _headBuffer.Write(data);
            var buffer = _headBuffer.GetBuffer();
            var length = (int)_headBuffer.Length;
            var headerEnd = IndexOfHeaderEnd(buffer, length);
            if (headerEnd < 0)
            {
                if (length > MaxHeaderBytes)
                {
                    _finished = true;
                    call.RecordResponse(0);
                }
                return;
            }
            _finished = true;
            var statusCode = 0;
            var text = Encoding.Latin1.GetString(buffer, 0, headerEnd);
            var lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
            var statusLine = lineEnd >= 0 ? text[..lineEnd] : text;
            var parts = statusLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                _ = int.TryParse(parts[1], out statusCode);
            }
            call.RecordResponse(statusCode);
            _headBuffer.SetLength(0);
        }

        public override void Complete()
        {
            if (_finished) return;
            _finished = true;
            call.RecordResponse(0);
        }
    }

    /// <summary>
    /// 增量解码 HTTP/1.1 chunked 响应体，仅用于统计侧识别响应结束并向 WAV 解析器喂入纯音频数据。
    /// </summary>
    private sealed class ChunkedBodyDecoder
    {
        private enum DecodeState
        {
            ReadingSizeLine,
            ReadingData,
            ReadingDataCrlf,
            ReadingTrailers
        }

        private readonly StringBuilder _sizeLine = new();
        private DecodeState _state = DecodeState.ReadingSizeLine;
        private long _remaining;
        private int _dataCrlfBytes;
        private bool _trailerLineHasContent;

        public bool IsComplete { get; private set; }

        public void Feed(ReadOnlySpan<byte> data, ReadOnlySpanAction onData)
        {
            if (IsComplete) return;
            var index = 0;
            while (index < data.Length && !IsComplete)
            {
                switch (_state)
                {
                    case DecodeState.ReadingSizeLine:
                    {
                        var b = data[index++];
                        if (b == '\n')
                        {
                            var line = _sizeLine.ToString().Trim();
                            _sizeLine.Clear();
                            var semicolon = line.IndexOf(';');
                            if (semicolon >= 0) line = line[..semicolon].Trim();
                            if (!long.TryParse(line, System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture, out _remaining)
                                || _remaining < 0)
                            {
                                IsComplete = true;
                                return;
                            }
                            if (_remaining == 0)
                            {
                                _state = DecodeState.ReadingTrailers;
                                _trailerLineHasContent = false;
                            }
                            else
                            {
                                _state = DecodeState.ReadingData;
                            }
                        }
                        else if (b != '\r')
                        {
                            if (_sizeLine.Length < 64) _sizeLine.Append((char)b);
                        }
                        break;
                    }
                    case DecodeState.ReadingData:
                    {
                        var take = (int)Math.Min(_remaining, data.Length - index);
                        if (take > 0)
                        {
                            onData(data.Slice(index, take));
                            index += take;
                            _remaining -= take;
                        }
                        if (_remaining == 0)
                        {
                            _state = DecodeState.ReadingDataCrlf;
                            _dataCrlfBytes = 0;
                        }
                        break;
                    }
                    case DecodeState.ReadingDataCrlf:
                    {
                        var b = data[index++];
                        if (b == '\r' || b == '\n')
                        {
                            _dataCrlfBytes++;
                            if (_dataCrlfBytes >= 2)
                            {
                                _state = DecodeState.ReadingSizeLine;
                                _dataCrlfBytes = 0;
                            }
                        }
                        else
                        {
                            IsComplete = true;
                            return;
                        }
                        break;
                    }
                    case DecodeState.ReadingTrailers:
                    {
                        var b = data[index++];
                        if (b == '\n')
                        {
                            if (!_trailerLineHasContent)
                            {
                                IsComplete = true;
                                return;
                            }
                            _trailerLineHasContent = false;
                        }
                        else if (b != '\r')
                        {
                            _trailerLineHasContent = true;
                        }
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// 顺序扫描 WAV 头部的 fmt/data 块并按 byteRate 计算时长，支持流式输入。
    /// </summary>
    private sealed class WavDurationTap
    {
        private const int MaxHeaderScanBytes = 1024 * 1024;
        private byte[] _buffer = new byte[4096];
        private int _length;
        private bool _done;
        private bool _invalid;
        private int _byteRate;
        private long _dataStartOffset = -1;
        private long _declaredDataSize = -1;
        private long _totalBytesSeen;

        public void Feed(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0) return;
            _totalBytesSeen += data.Length;
            if (_done || _invalid) return;
            if (_length + data.Length > MaxHeaderScanBytes)
            {
                _invalid = true;
                return;
            }
            if (_length + data.Length > _buffer.Length)
            {
                var newSize = Math.Min(MaxHeaderScanBytes, Math.Max(_buffer.Length * 2, _length + data.Length));
                Array.Resize(ref _buffer, newSize);
            }
            data.CopyTo(_buffer.AsSpan(_length));
            _length += data.Length;
            TryParseHeader();
        }

        private void TryParseHeader()
        {
            if (_length < 12) return;
            if (_buffer[0] != 'R' || _buffer[1] != 'I' || _buffer[2] != 'F' || _buffer[3] != 'F'
                || _buffer[8] != 'W' || _buffer[9] != 'A' || _buffer[10] != 'V' || _buffer[11] != 'E')
            {
                _invalid = true;
                return;
            }

            var pos = 12;
            while (pos + 8 <= _length)
            {
                var chunkId = Encoding.ASCII.GetString(_buffer, pos, 4);
                var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(pos + 4, 4));
                var dataStart = pos + 8;
                if (chunkId == "fmt " && chunkSize >= 16)
                {
                    if (dataStart + 16 > _length) return;
                    var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(dataStart + 4, 4));
                    _byteRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(dataStart + 8, 4));
                    if (_byteRate <= 0)
                    {
                        var blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(dataStart + 12, 2));
                        _byteRate = (int)(sampleRate * blockAlign);
                    }
                }
                else if (chunkId == "data")
                {
                    _dataStartOffset = dataStart;
                    _declaredDataSize = chunkSize;
                    _done = true;
                    return;
                }

                var advance = (long)chunkSize + (chunkSize & 1);
                if (advance <= 0 || advance > MaxHeaderScanBytes)
                {
                    _invalid = true;
                    return;
                }
                if (dataStart + advance > _length) return;
                pos = (int)(dataStart + advance);
            }
        }

        public double GetDurationSeconds()
        {
            if (!_done || _byteRate <= 0 || _dataStartOffset < 0) return 0;
            var available = Math.Max(0, _totalBytesSeen - _dataStartOffset);
            long dataBytes;
            if (_declaredDataSize > 0 && _declaredDataSize != uint.MaxValue)
            {
                dataBytes = available > 0 ? Math.Min(_declaredDataSize, available) : _declaredDataSize;
            }
            else
            {
                dataBytes = available;
            }
            return dataBytes > 0 ? dataBytes / (double)_byteRate : 0;
        }
    }
}
