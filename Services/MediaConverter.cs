using System.Diagnostics;
using System.IO;


namespace AudioCppDesktop.Services;

/// <summary>音频转码失败的错误类别，用于 API 与桌面端统一映射错误码。</summary>
public enum MediaErrorKind
{
    FfmpegNotFound,
    Mp3EncoderUnavailable,
    InvalidMp3Input,
    InvalidWavInput,
    TranscodeFailed,
    Timeout
}

public sealed class MediaConversionException(MediaErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public MediaErrorKind Kind { get; } = kind;
}

/// <summary>
/// 统一的音频转码服务：API 网关与桌面端共用同一套 ffmpeg 参数与错误语义。
/// MP3 输出固定为 MPEG-2 Layer III、24 kHz、单声道、128 kbps CBR、ID3v2.3 标签；
/// 非 WAV 输入（MP3/MPEG-1/2/2.5 Layer III、m4a/flac/ogg 等）统一转码为 24 kHz 单声道 PCM16 WAV。
/// </summary>
public static class MediaConverter
{
    public const string WavFormat = "wav";
    public const string Mp3Format = "mp3";
    public const int WavSampleRate = 24000;
    public const int WavChannels = 1;
    public const int Mp3SampleRate = 24000;
    public const int Mp3Channels = 1;
    public const int Mp3BitrateKbps = 128;
    public const int Mp3Bitrate = Mp3BitrateKbps * 1000;
    public const string Mp3MimeType = "audio/mpeg";
    public const string WavMimeType = "audio/wav";

    private static readonly SemaphoreSlim ConversionGate =
        new(Math.Clamp(Environment.ProcessorCount, 1, 4));

    /// <summary>查找 ffmpeg：程序目录 → 指定运行目录 → PATH。</summary>
    public static string? FindFfmpeg(string? portableRoot = null)
    {
        return FindExecutable("ffmpeg.exe", portableRoot);
    }

    /// <summary>查找 ffprobe：程序目录 → 指定运行目录 → PATH。</summary>
    public static string? FindFfprobe(string? portableRoot = null)
    {
        return FindExecutable("ffprobe.exe", portableRoot);
    }

    private static string? FindExecutable(string exeName, string? portableRoot)
    {
        var candidates = new List<string>();
        var appBase = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(appBase, exeName));
        candidates.Add(Path.Combine(appBase, "bin", exeName));
        if (!string.IsNullOrWhiteSpace(portableRoot))
        {
            candidates.Add(Path.Combine(portableRoot, exeName));
            candidates.Add(Path.Combine(portableRoot, "bin", exeName));
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidate)) return candidate;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim().Trim('"');
            if (trimmed.Length == 0) continue;
            var candidate = Path.Combine(trimmed, exeName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static string RequireFfmpeg(string? portableRoot = null)
    {
        var path = FindFfmpeg(portableRoot);
        return path is null
            ? throw new MediaConversionException(
                MediaErrorKind.FfmpegNotFound,
                "未检测到 ffmpeg.exe，无法执行 MP3 编解码。请安装 ffmpeg（含 libmp3lame）并将其加入 PATH，或放到程序目录后重试。")
            : path;
    }

    /// <summary>将内存中的 WAV 转为 MP3（标准输出通过管道返回，不落临时文件）。</summary>
    public static async Task<byte[]> WavToMp3Async(
        byte[] wavBytes,
        string? portableRoot = null,
        CancellationToken ct = default)
    {
        if (wavBytes.Length < 44 || !IsWav(wavBytes))
        {
            throw new MediaConversionException(
                MediaErrorKind.InvalidWavInput,
                "待转码的 WAV 数据无效（缺少 RIFF/WAVE 头）。");
        }

        var ffmpeg = RequireFfmpegOrThrow(portableRoot);
        var args =
            $"-hide_banner -loglevel error -f wav -i pipe:0 -vn -ac {Mp3Channels} -ar {Mp3SampleRate} " +
            $"-c:a libmp3lame -b:a {Mp3BitrateKbps}k -id3v2_version 3 -f mp3 pipe:1";
        var result = await RunPipeAsync(ffmpeg, args, wavBytes, TimeSpan.FromMinutes(5), ct);
        if (result.Output.Length == 0)
        {
            throw new MediaConversionException(MediaErrorKind.TranscodeFailed, "ffmpeg 未输出 MP3 数据。");
        }
        if (!Mp3Inspector.TryParse(result.Output, out _))
        {
            throw new MediaConversionException(MediaErrorKind.TranscodeFailed, "ffmpeg 输出的 MP3 数据无法通过格式校验。");
        }
        return result.Output;
    }

    /// <summary>将内存中的 MP3 解码为 24 kHz 单声道 PCM16 WAV。</summary>
    public static async Task<byte[]> Mp3ToWavAsync(
        byte[] mp3Bytes,
        string? portableRoot = null,
        CancellationToken ct = default)
    {
        if (mp3Bytes.Length == 0 || mp3Bytes.Length > 64 * 1024 * 1024)
        {
            throw new MediaConversionException(MediaErrorKind.InvalidMp3Input, "MP3 数据为空或超出大小限制。");
        }

        var ffmpeg = RequireFfmpegOrThrow(portableRoot);
        var args =
            $"-hide_banner -loglevel error -f mp3 -i pipe:0 -vn -ac {WavChannels} -ar {WavSampleRate} " +
            "-c:a pcm_s16le -f wav pipe:1";
        var result = await RunPipeAsync(ffmpeg, args, mp3Bytes, TimeSpan.FromMinutes(5), ct);
        if (result.Output.Length == 0 || !IsWav(result.Output))
        {
            throw new MediaConversionException(MediaErrorKind.TranscodeFailed, "ffmpeg 未能将 MP3 解码为 WAV。");
        }
        return result.Output;
    }

    /// <summary>将任意受支持的音频文件（含 MP3）解码并转码为 24 kHz 单声道 PCM16 WAV。</summary>
    public static async Task<string> TranscodeAudioFileToWavAsync(
        string? portableRoot,
        string sourcePath,
        string targetWavPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            throw new FileNotFoundException("源音频文件不存在。", sourcePath);
        }

        var ffmpeg = RequireFfmpeg(portableRoot);
        var outputDir = Path.GetDirectoryName(Path.GetFullPath(targetWavPath));
        if (!string.IsNullOrWhiteSpace(outputDir)) Directory.CreateDirectory(outputDir);

        await ConversionGate.WaitAsync(ct);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments =
                    $"-y -hide_banner -loglevel error -i \"{sourcePath}\" -vn -ac {WavChannels} -ar {WavSampleRate} " +
                    $"-c:a pcm_s16le \"{targetWavPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi)
                ?? throw new MediaConversionException(MediaErrorKind.TranscodeFailed, "无法启动 ffmpeg 转码进程。");
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new MediaConversionException(MediaErrorKind.Timeout, "ffmpeg 转码超时。");
            }
            var err = await errTask;
            if (proc.ExitCode != 0 || !File.Exists(targetWavPath))
            {
                var detail = err.Trim();
                var kind = detail.Contains("Unknown encoder", StringComparison.OrdinalIgnoreCase)
                    ? MediaErrorKind.Mp3EncoderUnavailable
                    : MediaErrorKind.TranscodeFailed;
                throw new MediaConversionException(kind, $"ffmpeg 转码失败 (exit={proc.ExitCode}): {detail}");
            }
        }
        finally
        {
            ConversionGate.Release();
        }
        return targetWavPath;
    }

    private static string RequireFfmpegOrThrow(string? portableRoot)
    {
        var ffmpeg = FindFfmpeg(portableRoot);
        return ffmpeg is null
            ? throw new MediaConversionException(
                MediaErrorKind.FfmpegNotFound,
                "ffmpeg.exe 未找到，无法执行 MP3 转码。")
            : ffmpeg;
    }

    public static bool IsWav(ReadOnlySpan<byte> data)
    {
        return data.Length >= 12
            && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
            && data[8] == 'W' && data[9] == 'A' && data[10] == 'V' && data[11] == 'E';
    }

    private sealed record PipeResult(byte[] Output, string Error);

    private static async Task<PipeResult> RunPipeAsync(
        string ffmpeg,
        string args,
        byte[] input,
        TimeSpan timeout,
        CancellationToken ct)
    {
        await ConversionGate.WaitAsync(ct);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi)
                ?? throw new MediaConversionException(MediaErrorKind.TranscodeFailed, "无法启动 ffmpeg 转码进程。");

            using var output = new MemoryStream();
            var stdoutTask = Task.Run(async () =>
            {
                try
                {
                    await proc.StandardOutput.BaseStream.CopyToAsync(output, ct);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            }, ct);
            var stderrTask = Task.Run(async () =>
            {
                try
                {
                    return await proc.StandardError.ReadToEndAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    return string.Empty;
                }
            }, ct);

            try
            {
                await proc.StandardInput.BaseStream.WriteAsync(input, ct);
                await proc.StandardInput.BaseStream.FlushAsync(ct);
                proc.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // ffmpeg 提前退出时忽略管道写入失败，由退出码与 stderr 给出最终错误
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new MediaConversionException(MediaErrorKind.Timeout, "ffmpeg 转码超时。");
            }

            await Task.WhenAll(stdoutTask, stderrTask);
            var stderr = (await stderrTask).Trim();
            if (proc.ExitCode != 0)
            {
                var kind = stderr.Contains("Unknown encoder", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("libmp3lame", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("Encoder not found", StringComparison.OrdinalIgnoreCase)
                    ? MediaErrorKind.Mp3EncoderUnavailable
                    : MediaErrorKind.TranscodeFailed;
                throw new MediaConversionException(
                    kind,
                    $"ffmpeg 转码失败 (exit={proc.ExitCode}): {Truncate(stderr, 600)}");
            }
            return new PipeResult(output.ToArray(), stderr);
        }
        finally
        {
            ConversionGate.Release();
        }
    }

    private static string Truncate(string value, int max)
    {
        return value.Length <= max ? value : value[..max] + "...";
    }
}
