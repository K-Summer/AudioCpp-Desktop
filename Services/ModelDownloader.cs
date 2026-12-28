using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace AudioCppDesktop.Services;

// 单个待下载文件描述：ValidateGguf 仅对主模型 GGUF 开启文件头校验，sidecar 文件只要求非空
public sealed record ModelDownloadFile(string Url, string DestinationPath, bool ValidateGguf);

public sealed class ModelDownloader
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.None
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public Task DownloadAsync(
        string url,
        string destinationPath,
        Action<double, string> onProgress,
        CancellationToken ct)
    {
        return DownloadSingleAsync(url, destinationPath, validateGguf: true, onProgress, ct);
    }

    /// <summary>
    /// 顺序下载多文件模型包（主 GGUF 与 embeddings/tokenizer 等 sidecar），
    /// 将各文件进度按数量折算为整体进度，并跳过已完整存在的文件以支持断点重试。
    /// </summary>
    public async Task DownloadFilesAsync(
        IReadOnlyList<ModelDownloadFile> files,
        Action<double, string> onProgress,
        CancellationToken ct)
    {
        if (files.Count == 0) return;

        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var index = i;

            // 已下载完成的文件直接跳过；GGUF 额外校验文件头，防止残留损坏文件被误判为已完成
            if (File.Exists(file.DestinationPath) && new FileInfo(file.DestinationPath).Length > 0)
            {
                var existingOk = !file.ValidateGguf || HasGgufMagic(file.DestinationPath);
                if (existingOk)
                {
                    var donePct = files.Count == 1 ? 100 : Math.Min(99.9, (index + 1) * 100.0 / files.Count);
                    onProgress(donePct, files.Count == 1 ? L10n.Get("models.status_installed") : $"[{index + 1}/{files.Count}] 已存在: {Path.GetFileName(file.DestinationPath)}");
                    continue;
                }
            }

            Action<double, string> callback;
            if (files.Count == 1)
            {
                callback = onProgress;
            }
            else
            {
                // 单文件进度按 [当前文件已完成比例 / 文件总数] 映射为整体百分比
                callback = (pct, msg) =>
                {
                    var overall = Math.Min(99.9, ((index + pct / 100.0) / files.Count) * 100.0);
                    onProgress(overall, $"[{index + 1}/{files.Count}] {Path.GetFileName(file.DestinationPath)} - {msg}");
                };
            }

            await DownloadSingleAsync(file.Url, file.DestinationPath, file.ValidateGguf, callback, ct);
        }

        onProgress(100, L10n.Get("models.status_installed"));
    }

    private static bool HasGgufMagic(string path)
    {
        // 仅读取前 4 字节校验 GGUF 魔数，避免加载整个模型文件
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[4];
            return fs.Read(magic) == 4
                && magic[0] == (byte)'G'
                && magic[1] == (byte)'G'
                && magic[2] == (byte)'U'
                && magic[3] == (byte)'F';
        }
        catch
        {
            return false;
        }
    }

    private async Task DownloadSingleAsync(
        string url,
        string destinationPath,
        bool validateGguf,
        Action<double, string> onProgress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var partPath = destinationPath + ".part";
        long existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("AudioCpp-Desktop/0.1.1");
        if (existingBytes > 0)
        {
            req.Headers.Range = new RangeHeaderValue(existingBytes, null);
        }

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            existingBytes = 0;
        }
        else if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"下载失败: HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})");
        }

        bool isPartial = resp.StatusCode == HttpStatusCode.PartialContent;
        long totalBytes = isPartial && resp.Content.Headers.ContentRange?.Length is long fullLen
            ? fullLen
            : (resp.Content.Headers.ContentLength ?? -1);

        if (!isPartial) existingBytes = 0;

        var mode = isPartial ? FileMode.Append : FileMode.Create;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = new FileStream(partPath, mode, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true))
        {
            var buffer = new byte[256 * 1024];
            long downloaded = existingBytes;
            long sessionBytes = 0;
            var sw = Stopwatch.StartNew();
            var lastUi = TimeSpan.Zero;

            while (true)
            {
                int read = await src.ReadAsync(buffer, ct);
                if (read == 0) break;
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                downloaded += read;
                sessionBytes += read;

                if (sw.Elapsed - lastUi >= TimeSpan.FromMilliseconds(250))
                {
                    lastUi = sw.Elapsed;
                    double speedMb = sessionBytes / 1024.0 / 1024.0 / Math.Max(sw.Elapsed.TotalSeconds, 0.1);
                    double pct = totalBytes > 0 ? Math.Min(99.9, downloaded * 100.0 / totalBytes) : 0;
                    string text = totalBytes > 0
                        ? $"下载中 {pct:F1}% ({downloaded / 1024.0 / 1024.0:F0}/{totalBytes / 1024.0 / 1024.0:F0} MB, {speedMb:F1} MB/s)"
                        : $"下载中 {downloaded / 1024.0 / 1024.0:F1} MB ({speedMb:F1} MB/s)";
                    onProgress(pct, text);
                }
            }
        }

        // 落盘前校验：GGUF 文件检查魔数，其它 sidecar 文件只要求非空
        if (validateGguf)
        {
            var magicBuf = new byte[4];
            await using (var check = File.OpenRead(partPath))
            {
                if (await check.ReadAsync(magicBuf, ct) < 4 || Encoding.ASCII.GetString(magicBuf) != "GGUF")
                {
                    throw new InvalidDataException("文件头校验失败：下载内容不是有效的 GGUF 模型文件。");
                }
            }
        }
        else if (new FileInfo(partPath).Length <= 0)
        {
            throw new InvalidDataException("下载内容为空。");
        }

        if (File.Exists(destinationPath)) File.Delete(destinationPath);
        File.Move(partPath, destinationPath);
        onProgress(100, L10n.Get("models.status_installed"));
    }
}
