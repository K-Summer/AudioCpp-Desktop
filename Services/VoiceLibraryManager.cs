using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using AudioCppDesktop.Models;

namespace AudioCppDesktop.Services;

public sealed class ScannedAudioFile
{
    public required string FullPath { get; init; }
    public required string DisplayPath { get; init; }
    public required string SizeText { get; init; }
    public required string Extension { get; init; }
}

public static class VoiceLibraryManager
{
    public static readonly string[] SupportedAudioExtensions = [".wav", ".mp3", ".m4a", ".flac", ".ogg"];

    private static readonly HashSet<string> AudioScanSkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".idea", "node_modules", "bin", "obj", "packages",
        "$RECYCLE.BIN", "System Volume Information", "Windows", "Program Files", "Program Files (x86)"
    };

    /// <summary>程序所在目录下的默认参考音色库目录。</summary>
    public static string DefaultVoiceLibraryDirectory => Path.Combine(AppContext.BaseDirectory, "voice-library");

    /// <summary>确保程序目录下存在 voice-library 目录（首次启动时自动创建）。</summary>
    public static string EnsureDefaultVoiceLibrary()
    {
        var dir = DefaultVoiceLibraryDirectory;
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch
        {
            // 程序目录不可写时交由后续读取路径逻辑处理
        }
        return dir;
    }

    public static bool HasDirectAudioFiles(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return false;
            return Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .Any(f => SupportedAudioExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 自动扫描候选目录中的常见音频文件，跳过目标 voice-library 目录、常见构建/系统目录与符号链接。
    /// </summary>
    public static List<ScannedAudioFile> ScanAudioFiles(
        IEnumerable<string> scanRoots,
        string? excludeDirectory = null,
        int maxFiles = 300)
    {
        var results = new List<ScannedAudioFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludePrefix = string.IsNullOrWhiteSpace(excludeDirectory)
            ? null
            : Path.GetFullPath(excludeDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
              + Path.DirectorySeparatorChar;

        foreach (var rawRoot in scanRoots)
        {
            if (results.Count >= maxFiles) break;
            var root = ServerManager.NormalizeDirectoryPath(rawRoot);
            if (root is null || !Directory.Exists(root)) continue;
            ScanAudioDirectory(root, root, excludePrefix, results, seen, 0, maxFiles);
        }

        return results
            .OrderBy(f => f.DisplayPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ScanAudioDirectory(
        string root,
        string directory,
        string? excludePrefix,
        List<ScannedAudioFile> results,
        HashSet<string> seen,
        int depth,
        int maxFiles)
    {
        if (depth > 3 || results.Count >= maxFiles) return;
        try
        {
            var fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (excludePrefix is not null && fullDir.StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                if (results.Count >= maxFiles) break;
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (!SupportedAudioExtensions.Contains(ext)) continue;
                var fullPath = Path.GetFullPath(file);
                if (excludePrefix is not null && fullPath.StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!seen.Add(fullPath)) continue;

                var info = new FileInfo(fullPath);
                var relative = Path.GetRelativePath(root, fullPath);
                results.Add(new ScannedAudioFile
                {
                    FullPath = fullPath,
                    DisplayPath = string.IsNullOrWhiteSpace(relative) ? Path.GetFileName(fullPath) : relative,
                    SizeText = info.Length >= 1024 * 1024
                        ? $"{info.Length / 1024.0 / 1024.0:F2} MB"
                        : $"{info.Length / 1024.0:F0} KB",
                    Extension = ext
                });
            }

            if (depth >= 3) return;
            foreach (var subDir in Directory.GetDirectories(directory))
            {
                if (results.Count >= maxFiles) break;
                var name = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.') || AudioScanSkippedDirectories.Contains(name)) continue;
                var attributes = File.GetAttributes(subDir);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                ScanAudioDirectory(root, subDir, excludePrefix, results, seen, depth + 1, maxFiles);
            }
        }
        catch
        {
            // 目录不可读或文件被占用时跳过
        }
    }

    public static List<VoiceItem> LoadVoices(string voiceDir)
    {
        Directory.CreateDirectory(voiceDir);

        var promptMap = LoadPromptMap(Path.Combine(voiceDir, "prompt_text"));
        var items = new List<VoiceItem>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var wav in EnumerateWavFiles(voiceDir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(wav);
            // 嵌套子目录可能包含同名参考音频，名称用于 API voice 与 prompt_text 键，需保持唯一
            if (!usedNames.Add(name)) continue;
            var info = new FileInfo(wav);
            promptMap.TryGetValue(name, out var prompt);
            items.Add(new VoiceItem
            {
                Name = name,
                FilePath = wav,
                SizeText = info.Length >= 1024 * 1024
                    ? $"{info.Length / 1024.0 / 1024.0:F2} MB"
                    : $"{info.Length / 1024.0:F0} KB",
                PromptText = prompt ?? string.Empty
            });
        }

        return items;
    }

    private static IEnumerable<string> EnumerateWavFiles(string root)
    {
        var results = new List<string>();
        CollectWavFiles(root, results, 0);
        return results;
    }

    private static void CollectWavFiles(string dir, List<string> results, int depth)
    {
        if (depth > 2) return;
        try
        {
            results.AddRange(Directory.GetFiles(dir, "*.wav", SearchOption.TopDirectoryOnly));
            if (depth == 2) return;
            foreach (var subDir in Directory.GetDirectories(dir))
            {
                var name = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                var attributes = File.GetAttributes(subDir);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                CollectWavFiles(subDir, results, depth + 1);
            }
        }
        catch
        {
            // 子目录不可读时跳过
        }
    }

    public static Dictionary<string, string> LoadPromptMap(string promptFilePath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(promptFilePath)) return map;

        foreach (var rawLine in File.ReadAllLines(promptFilePath, Encoding.UTF8))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            var sep = line.IndexOf('|');
            if (sep <= 0) continue;
            var key = line[..sep].Trim();
            var val = line[(sep + 1)..].Trim();
            if (!string.IsNullOrEmpty(key)) map[key] = val;
        }
        return map;
    }

    public static void SavePromptText(string voiceDir, IEnumerable<VoiceItem> voices)
    {
        Directory.CreateDirectory(voiceDir);
        var promptFilePath = Path.Combine(voiceDir, "prompt_text");

        var sb = new StringBuilder();
        sb.AppendLine("# audio.cpp voice-library reference transcripts (format: voice_name|exact spoken text)");
        sb.AppendLine("# 注意: Qwen3-TTS / CosyVoice 3 / VoxCPM 2 / M5-TTS 必须逐字准确填写；IndexTTS 2.5 可留空");
        foreach (var v in voices)
        {
            if (!string.IsNullOrWhiteSpace(v.PromptText))
            {
                sb.AppendLine($"{v.Name}|{v.PromptText.Trim().Replace("\r", "").Replace("\n", " ")}");
            }
        }

        File.WriteAllText(promptFilePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static async Task<string> ImportAudioAsync(string? portableRoot, string voiceDir, string sourceAudioPath, bool avoidOverwrite = false)
    {
        Directory.CreateDirectory(voiceDir);

        var baseName = Path.GetFileNameWithoutExtension(sourceAudioPath);
        var ext = Path.GetExtension(sourceAudioPath).ToLowerInvariant();
        var targetWav = BuildTargetWavPath(voiceDir, baseName, avoidOverwrite);

        if (ext == ".wav")
        {
            File.Copy(sourceAudioPath, targetWav, overwrite: !avoidOverwrite);
            return targetWav;
        }

        var ffmpeg = FindFfmpeg(portableRoot);
        if (ffmpeg is null)
        {
            throw new InvalidOperationException(
                $"audio.cpp 仅识别 .wav 文件。当前文件为 {ext}，但本机未检测到 ffmpeg，无法自动转码。请先转为 .wav 后再导入。");
        }

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = $"-y -i \"{sourceAudioPath}\" -ac 1 -ar 24000 -c:a pcm_s16le \"{targetWav}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ffmpeg 转码进程。");
        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0 || !File.Exists(targetWav))
        {
            throw new InvalidOperationException($"ffmpeg 转码失败 (exit={proc.ExitCode}): {err}");
        }
        return targetWav;
    }

    private static string BuildTargetWavPath(string voiceDir, string baseName, bool avoidOverwrite)
    {
        var safeName = string.IsNullOrWhiteSpace(baseName) ? "voice" : baseName.Trim();
        var target = Path.Combine(voiceDir, safeName + ".wav");
        if (!avoidOverwrite || !File.Exists(target)) return target;

        for (var index = 2; index < 10000; index++)
        {
            var candidate = Path.Combine(voiceDir, $"{safeName} ({index}).wav");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(voiceDir, $"{safeName} ({Guid.NewGuid():N}).wav");
    }

    /// <summary>
    /// 重命名已添加的参考音频文件（保持在同一目录），返回新的完整路径；仅支持 .wav 音色文件。
    /// </summary>
    public static string RenameVoiceFile(string sourceWavPath, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw new ArgumentException("音色名称不能为空。");
        }

        newName = newName.Trim();
        if (newName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            newName = newName[..^4].Trim();
        }
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw new ArgumentException("音色名称不能为空。");
        }
        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || newName.Contains(Path.DirectorySeparatorChar)
            || newName.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new ArgumentException("音色名称包含无效字符。");
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(sourceWavPath))
            ?? throw new IOException("无法确定音色文件所在目录。");
        var oldName = Path.GetFileNameWithoutExtension(sourceWavPath);
        var targetPath = Path.Combine(directory, newName + ".wav");

        if (string.Equals(Path.GetFullPath(sourceWavPath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase)
            && string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return Path.GetFullPath(targetPath);
        }

        if (!string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase) && File.Exists(targetPath))
        {
            throw new IOException($"目标文件已存在: {Path.GetFileName(targetPath)}");
        }

        if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
        {
            // Windows 上大小写不敏感，先经临时文件完成仅大小写变化的重命名
            var tempPath = Path.Combine(directory, $".{Guid.NewGuid():N}.rename.tmp");
            File.Move(sourceWavPath, tempPath);
            try
            {
                File.Move(tempPath, targetPath);
            }
            catch
            {
                try { File.Move(tempPath, sourceWavPath); } catch { }
                throw;
            }
        }
        else
        {
            File.Move(sourceWavPath, targetPath);
        }
        return Path.GetFullPath(targetPath);
    }

    /// <summary>同步重命名 prompt_text 中对应音色的键名，保留参考文本内容。</summary>
    public static void RenamePromptEntry(string voiceDir, string oldName, string newName)
    {
        var promptPath = Path.Combine(voiceDir, "prompt_text");
        if (!File.Exists(promptPath)) return;

        var lines = File.ReadAllLines(promptPath, Encoding.UTF8);
        var changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            var sep = line.IndexOf('|');
            if (sep <= 0) continue;
            var key = line[..sep].Trim();
            if (!string.Equals(key, oldName, StringComparison.OrdinalIgnoreCase)) continue;
            var val = line[(sep + 1)..].Trim();
            lines[i] = $"{newName}|{val}";
            changed = true;
            break;
        }
        if (changed)
        {
            File.WriteAllLines(promptPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    private static string? FindFfmpeg(string? portableRoot)
    {
        // 优先查找程序自身目录与运行目录内的 ffmpeg，不依赖后端环境变量指定的安装目录
        var candidates = new List<string>();
        var appBase = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(appBase, "ffmpeg.exe"));
        candidates.Add(Path.Combine(appBase, "bin", "ffmpeg.exe"));
        if (!string.IsNullOrWhiteSpace(portableRoot))
        {
            candidates.Add(Path.Combine(portableRoot, "ffmpeg.exe"));
            candidates.Add(Path.Combine(portableRoot, "bin", "ffmpeg.exe"));
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidate)) return candidate;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
