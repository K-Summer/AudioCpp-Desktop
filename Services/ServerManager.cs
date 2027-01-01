using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AudioCppDesktop.Models;

namespace AudioCppDesktop.Services;

public sealed class ServerManager : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    // 复用版本字符串分隔符集合，避免每次探测版本时分配数组（CA1861/CA1870）
    private static readonly SearchValues<char> VersionSeparators = SearchValues.Create(" \t(");
    // 缓存缩进序列化选项，避免每次写入配置时重复创建 JsonSerializerOptions（CA1869）
    // 后台常驻槽位控制器：轮询 /v1/models 并按 TTS/ASR 上限卸载多余模型
    private readonly ModelSlotManager _slotManager;
    private Process? _process;
    private Process? _tempAsrProcess;
    private LocalPortForwarder? _forwarder;
    private int _internalPort;
    // 当前生效的分类型常驻上限，用于在切换模型前主动释放同类型旧模型
    private int _maxLoadedTts;
    private int _maxLoadedAsr;
    private readonly TtsGenerationWatchdog _generationWatchdog;
    // 记录最近一次成功启动服务时的参数，供生成超时后自动重启并恢复模型使用
    private string? _lastStartRoot;
    private string? _lastStartModelsDir;
    private string? _lastStartVoiceDir;
    private GuiSettings? _lastStartSettings;
    private readonly object _lock = new();

    // 后端 audio.cpp 仅监听回环内部端口，该端口供桌面端直接调用与健康探测使用
    public int ActiveInternalPort => Volatile.Read(ref _internalPort);

    public const int DefaultIdleUnloadMinutes = 5;
    // 环境变量：AUDIOCPP_SERVER_PATH 指定 exe/目录，AUDIOCPP_ROOT / AUDIOCPP_HOME 指定运行根目录
    public const string EnvServerPath = "AUDIOCPP_SERVER_PATH";
    public const string EnvRoot = "AUDIOCPP_ROOT";
    public const string EnvHome = "AUDIOCPP_HOME";
    // 独立的数据目录环境变量：模型目录与参考音频目录不再绑定后端运行根目录
    public const string EnvModelsDir = "AUDIOCPP_MODELS_DIR";
    public const string EnvVoiceDir = "AUDIOCPP_VOICE_DIR";
    public const string EnvReferenceDir = "AUDIOCPP_REFERENCE_DIR";

    public ServerManager()
    {
        DeviceUsage = new DeviceUsageService();
        ModelCallStats = new ModelCallStatsService();
        _slotManager = new ModelSlotManager(_http, line => LogReceived?.Invoke(line));
        _generationWatchdog = new TtsGenerationWatchdog(
            ModelCallStats,
            line => LogReceived?.Invoke(line),
            RecoverFromGenerationTimeoutAsync);
    }

    /// <summary>公共 API 入口的设备用量统计服务（按客户端 IP 归并，按天滚动持久化）。</summary>
    public DeviceUsageService DeviceUsage { get; }

    /// <summary>模型调用统计服务（记录每次 TTS/ASR 调用的模型、token、耗时与成功状态）。</summary>
    public ModelCallStatsService ModelCallStats { get; }

    // 新版独立上限为空时回退到旧版 MaxLoadedModels，并限制在合理范围（0 表示不限制）
    public static int ResolveMaxLoadedTts(GuiSettings settings)
    {
        return Math.Clamp(settings.MaxLoadedTtsModels ?? settings.MaxLoadedModels, 0, 16);
    }

    public static int ResolveMaxLoadedAsr(GuiSettings settings)
    {
        return Math.Clamp(settings.MaxLoadedAsrModels ?? settings.MaxLoadedModels, 0, 16);
    }

    public static int ResolveIdleUnloadMinutes(GuiSettings settings)
    {
        return Math.Clamp(settings.IdleUnloadMinutes ?? DefaultIdleUnloadMinutes, 0, 1440);
    }

    public event Action<string>? LogReceived;
    public event Action<bool>? RunningStateChanged;

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _process is { HasExited: false };
            }
        }
    }

    /// <summary>
    /// 归一化目录或文件路径：展开环境变量、解析相对路径并去除末尾分隔符。
    /// 不要求路径必须已经存在，便于模型/参考音频目录指向待创建的新目录。
    /// </summary>
    public static string? NormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var value = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(value)) return null;

        try
        {
            if (!Path.IsPathRooted(value))
            {
                value = Path.Combine(AppContext.BaseDirectory, value);
            }
            var full = Path.GetFullPath(value);
            var root = Path.GetPathRoot(full) ?? string.Empty;
            return full.Length <= root.Length
                ? full
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 将用户/环境变量提供的路径归一化为 audio.cpp 运行根目录：
    /// 支持根目录（含 bin\audiocpp_server.exe）、bin 目录或 audiocpp_server.exe 文件本身。
    /// 归一化后可能为“含 bin\audiocpp_server.exe 的根目录”，也可能是“直接包含 exe 的目录”。
    /// </summary>
    public static string? NormalizePortableRoot(string? path)
    {
        var value = NormalizeDirectoryPath(path);
        if (value is null) return null;

        try
        {
            if (File.Exists(value))
            {
                if (!string.Equals(Path.GetFileName(value), "audiocpp_server.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var exeDir = Path.GetDirectoryName(value);
                if (string.IsNullOrWhiteSpace(exeDir)) return null;
                // 标准布局是 <root>\bin\audiocpp_server.exe，这里回退到 bin 的上一级作为根目录
                if (string.Equals(Path.GetFileName(exeDir), "bin", StringComparison.OrdinalIgnoreCase)
                    && Directory.GetParent(exeDir) is { } parent)
                {
                    return parent.FullName;
                }
                return exeDir;
            }

            if (Directory.Exists(value))
            {
                if (File.Exists(Path.Combine(value, "bin", "audiocpp_server.exe")))
                {
                    return value;
                }
                if (File.Exists(Path.Combine(value, "audiocpp_server.exe")))
                {
                    // 传入的是 bin 目录时仍以 <root> 作为运行根目录
                    if (string.Equals(Path.GetFileName(value), "bin", StringComparison.OrdinalIgnoreCase)
                        && Directory.GetParent(value) is { } parent)
                    {
                        return parent.FullName;
                    }
                    return value;
                }
            }
        }
        catch
        {
            // 非法路径按未配置处理
        }
        return null;
    }

    /// <summary>
    /// 从环境变量解析 audio.cpp 运行根目录；AUDIOCPP_SERVER_PATH 优先于 AUDIOCPP_ROOT / AUDIOCPP_HOME。
    /// </summary>
    public static string? DetectEnvironmentPortableRoot()
    {
        foreach (var name in new[] { EnvServerPath, EnvRoot, EnvHome })
        {
            var raw = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var normalized = NormalizePortableRoot(raw);
            if (normalized is not null) return normalized;
        }
        return null;
    }

    /// <summary>
    /// 从独立环境变量读取模型/参考音频目录；目录允许尚未创建，后续使用时会自动创建。
    /// </summary>
    private static string? DetectEnvironmentDirectory(params string[] names)
    {
        foreach (var name in names)
        {
            var raw = Environment.GetEnvironmentVariable(name);
            var normalized = NormalizeDirectoryPath(raw);
            if (normalized is not null) return normalized;
        }
        return null;
    }

    public static string? DetectEnvironmentModelsDir()
        => DetectEnvironmentDirectory(EnvModelsDir, "AUDIOCPP_MODEL_DIR");

    public static string? DetectEnvironmentVoiceDir()
        => DetectEnvironmentDirectory(EnvVoiceDir, EnvReferenceDir, "AUDIOCPP_VOICES_DIR");

    public static string? ResolveServerExePath(string? portableRoot)
    {
        var root = NormalizePortableRoot(portableRoot);
        if (root is null) return null;
        var binExe = Path.Combine(root, "bin", "audiocpp_server.exe");
        if (File.Exists(binExe)) return Path.GetFullPath(binExe);
        var rootExe = Path.Combine(root, "audiocpp_server.exe");
        return File.Exists(rootExe) ? Path.GetFullPath(rootExe) : null;
    }

    /// <summary>
    /// 解析工作目录：任意已存在的目录均可作为工作目录，不再要求其中包含 audio.cpp / server。
    /// 未配置或配置目录不存在时回退到程序所在目录。
    /// </summary>
    public static string ResolveWorkspaceDir(string? savedWorkspaceDir, string? appBaseDir = null)
    {
        var saved = NormalizeDirectoryPath(savedWorkspaceDir);
        if (saved is not null && Directory.Exists(saved)) return saved;

        var appBase = NormalizeDirectoryPath(appBaseDir) ?? NormalizeDirectoryPath(AppContext.BaseDirectory);
        return appBase ?? AppContext.BaseDirectory;
    }

    /// <summary>
    /// 解析后端运行根目录（服务程序所在目录），与工作目录、模型目录、参考音频目录相互独立。
    /// 优先级：环境变量 > 工作目录（若包含 server）> 程序所在目录 > 当前工作目录 > 系统 PATH。
    /// </summary>
    public static string? ResolveServerRoot(string? workspaceDir, string? appBaseDir = null)
    {
        var envRoot = DetectEnvironmentPortableRoot();
        if (envRoot is not null) return envRoot;

        var appBase = NormalizeDirectoryPath(appBaseDir) ?? NormalizeDirectoryPath(AppContext.BaseDirectory);
        foreach (var candidate in new[] { workspaceDir, appBase, Environment.CurrentDirectory })
        {
            var normalized = NormalizePortableRoot(candidate);
            if (normalized is not null) return normalized;
        }

        // 最后遍历系统 PATH 查找 audio.cpp server 可执行文件并返回其所在运行根目录
        var pathExe = FindServerExecutableInPath();
        return pathExe is null ? null : NormalizePortableRoot(pathExe);
    }

    /// <summary>
    /// 返回 PATH 中需要查找的 audio.cpp server 可执行文件候选名（兼容 Windows 与类 Unix 命名）。
    /// </summary>
    public static IReadOnlyList<string> GetServerExecutableFileNames()
    {
        return OperatingSystem.IsWindows()
            ? ["audiocpp_server.exe", "audiocpp_server", "audio.cpp server.exe", "audio.cpp server"]
            : new[] { "audiocpp_server", "audiocpp_server.exe", "audio.cpp server", "audio.cpp server.exe" };
    }

    /// <summary>
    /// 读取系统 PATH 环境变量并遍历其中所有目录，查找名为 audio.cpp server 的可执行文件，
    /// 返回其绝对路径；未找到时返回 null。使用 Path.PathSeparator 兼容 Windows 的 ';' 与 Unix 的 ':'。
    /// </summary>
    public static string? FindServerExecutableInPath()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;

        var fileNames = GetServerExecutableFileNames();
        foreach (var rawEntry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = NormalizePathEntry(rawEntry);
            if (directory is null) continue;

            foreach (var fileName in fileNames)
            {
                try
                {
                    var fullPath = Path.GetFullPath(Path.Combine(directory, fileName));
                    if (IsExecutableFile(fullPath)) return fullPath;
                }
                catch
                {
                    // 忽略非法路径或不可访问的 PATH 目录
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 在系统 PATH 中查找 audio.cpp server 可执行文件；失败时返回明确的未找到提示。
    /// </summary>
    public static bool TryFindServerExecutableInPath(out string? executablePath, out string message)
    {
        executablePath = FindServerExecutableInPath();
        if (executablePath is not null)
        {
            message = $"已通过 PATH 找到 audio.cpp server 可执行文件：{executablePath}";
            return true;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        message = string.IsNullOrWhiteSpace(pathEnv)
            ? "未找到 audio.cpp server：系统 PATH 环境变量为空或未设置。"
            : "未找到 audio.cpp server：已遍历系统 PATH 中的所有目录，未找到 audiocpp_server(.exe) 或 audio.cpp server 可执行文件。";
        return false;
    }

    private static string? NormalizePathEntry(string rawEntry)
    {
        var entry = rawEntry.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(entry)) return null;
        entry = Environment.ExpandEnvironmentVariables(entry);

        // 兼容类 Unix 环境中的 ~ / ~/bin 写法
        if (entry == "~" || entry.StartsWith("~/", StringComparison.Ordinal) || entry.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) return null;
            entry = entry.Length == 1 ? home : Path.Combine(home, entry[2..]);
        }

        try
        {
            return Path.GetFullPath(entry);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsExecutableFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return true;
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode executeMask = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (mode & executeMask) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static string? DetectPortableRoot(string? savedRoot)
    {
        // 优先级：环境变量指定路径 -> 已保存/历史选择目录 -> 程序所在目录 -> 当前工作目录
        return ResolveServerRoot(savedRoot);
    }

    public static bool IsValidPortableRoot(string? dir)
    {
        return NormalizePortableRoot(dir) is not null;
    }

    public sealed record ResourceDirectoryCandidate(string Path, int ResourceCount);

    private static readonly string[] ModelDirectoryNames = ["models", "model", "models-gguf", "gguf"];
    private static readonly string[] VoiceDirectoryNames = ["voice-library", "voices", "voice", "reference-audio", "references", "reference"];
    private static readonly HashSet<string> ScanSkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".idea", "node_modules", "bin", "obj", "packages",
        "$RECYCLE.BIN", "System Volume Information", "Windows", "Program Files", "Program Files (x86)"
    };

    /// <summary>
    /// 汇总自动扫描候选根目录：工作目录、程序目录、当前工作目录、后端根目录。
    /// 工作目录与程序目录优先，结果去重并只保留存在的目录；不再向上扫描父目录，避免误扫其他项目目录。
    /// </summary>
    public static IReadOnlyList<string> GetDataScanRoots(string? workspaceDir, string? serverRoot, string? appBaseDir = null)
    {
        var roots = new List<string>();
        var normalizedWorkspace = NormalizeDirectoryPath(workspaceDir);
        var normalizedAppBase = NormalizeDirectoryPath(appBaseDir) ?? NormalizeDirectoryPath(AppContext.BaseDirectory);
        var normalizedCwd = NormalizeDirectoryPath(Environment.CurrentDirectory);
        var normalizedServerRoot = NormalizePortableRoot(serverRoot);

        foreach (var dir in new[] { normalizedWorkspace, normalizedAppBase, normalizedCwd, normalizedServerRoot })
        {
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                roots.Add(dir);
            }
        }

        return [.. roots.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists)];
    }

    /// <summary>
    /// 在若干候选根目录下自动扫描包含可用模型（GGUF）的目录并返回最优结果。
    /// </summary>
    public static ResourceDirectoryCandidate? DiscoverModelsDir(IReadOnlyList<string> scanRoots)
        => DiscoverResourceDirectory(scanRoots, isModel: true);

    /// <summary>
    /// 在若干候选根目录下自动扫描包含参考音频（.wav）的目录并返回最优结果。
    /// </summary>
    public static ResourceDirectoryCandidate? DiscoverVoiceDir(IReadOnlyList<string> scanRoots)
        => DiscoverResourceDirectory(scanRoots, isModel: false);

    private static ResourceDirectoryCandidate? DiscoverResourceDirectory(IReadOnlyList<string> scanRoots, bool isModel)
    {
        var pattern = isModel ? "*.gguf" : "*.wav";
        var preferredNames = isModel ? ModelDirectoryNames : VoiceDirectoryNames;
        ResourceDirectoryCandidate? best = null;
        var bestScore = long.MinValue;
        var visited = 0;

        for (var rootIndex = 0; rootIndex < scanRoots.Count; rootIndex++)
        {
            var root = NormalizeDirectoryPath(scanRoots[rootIndex]);
            if (root is null || !Directory.Exists(root)) continue;

            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var directCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            visited = 0;
            WalkResourceDirectory(root, pattern, 0, counts, directCounts, ref visited);

            foreach (var (dir, count) in counts)
            {
                if (count <= 0) continue;
                var isNamed = preferredNames.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase);
                var hasDirect = directCounts.TryGetValue(dir, out var direct) && direct > 0;

                // 参考音频目录必须直接包含 .wav 文件，否则后端无法按 voice 名称找到参考音频；
                // 模型目录允许命名目录（如 models）通过模型包子目录递归包含 GGUF。
                if (!hasDirect && !(isModel && isNamed)) continue;

                // 命名资源目录优先；其次直接包含资源文件的目录；避免选中仅聚合子目录资源的父目录
                var effectiveCount = isNamed ? count : (hasDirect ? direct : 0);
                var score = (isNamed ? 1_000_000_000L : 0L)
                    + effectiveCount * 1000L
                    + (string.Equals(dir, root, StringComparison.OrdinalIgnoreCase) ? 0 : 10)
                    + (hasDirect ? 1 : 0);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new ResourceDirectoryCandidate(dir, count);
                }
            }
        }
        return best;
    }

    private static int WalkResourceDirectory(
        string dir,
        string pattern,
        int depth,
        Dictionary<string, int> counts,
        Dictionary<string, int> directCounts,
        ref int visited)
    {
        if (depth > 2 || visited >= 2000) return 0;
        visited++;

        var total = 0;
        try
        {
            var files = Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly);
            if (files.Length > 0)
            {
                directCounts[dir] = files.Length;
                total += files.Length;
            }

            if (depth < 2 && visited < 2000)
            {
                foreach (var subDir in Directory.GetDirectories(dir))
                {
                    var name = Path.GetFileName(subDir);
                    if (string.IsNullOrEmpty(name) || name.StartsWith('.') || ScanSkippedDirectories.Contains(name)) continue;
                    var attributes = File.GetAttributes(subDir);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    total += WalkResourceDirectory(subDir, pattern, depth + 1, counts, directCounts, ref visited);
                }
            }
        }
        catch
        {
            // 无权限或不可读目录跳过
        }

        if (total > 0)
        {
            counts[dir] = total;
        }
        return total;
    }

    /// <summary>
    /// 解析模型目录，优先级：AUDIOCPP_MODELS_DIR 环境变量 > 界面保存目录 > 自动扫描 > 工作目录下 models。
    /// 与后端运行目录环境变量（AUDIOCPP_ROOT 等）完全独立。
    /// </summary>
    public static string ResolveModelsDir(string? workspaceDir, string? savedModelsDir, string? appBaseDir = null, string? serverRoot = null)
    {
        var envDir = DetectEnvironmentModelsDir();
        if (envDir is not null) return envDir;

        var saved = NormalizeDirectoryPath(savedModelsDir);
        if (saved is not null) return saved;

        var roots = GetDataScanRoots(workspaceDir, serverRoot, appBaseDir);
        var discovered = DiscoverModelsDir(roots);
        if (discovered is not null) return Path.GetFullPath(discovered.Path);

        var workspace = ResolveWorkspaceDir(workspaceDir, appBaseDir);
        return Path.GetFullPath(Path.Combine(workspace, "models"));
    }

    /// <summary>
    /// 解析参考音频（音色）目录，优先级与模型目录一致：
    /// AUDIOCPP_VOICE_DIR / AUDIOCPP_REFERENCE_DIR 环境变量 > 界面保存目录 > 自动扫描 > 工作目录下 voice-library。
    /// </summary>
    public static string ResolveVoiceDir(string? workspaceDir, string? savedVoiceDir, string? appBaseDir = null, string? serverRoot = null)
    {
        var envDir = DetectEnvironmentVoiceDir();
        if (envDir is not null) return envDir;

        var saved = NormalizeDirectoryPath(savedVoiceDir);
        if (saved is not null) return saved;

        var roots = GetDataScanRoots(workspaceDir, serverRoot, appBaseDir);
        var discovered = DiscoverVoiceDir(roots);
        if (discovered is not null) return Path.GetFullPath(discovered.Path);

        var workspace = ResolveWorkspaceDir(workspaceDir, appBaseDir);
        return Path.GetFullPath(Path.Combine(workspace, "voice-library"));
    }

    /// <summary>
    /// 通过执行 `audiocpp_server.exe --version` 探测已部署后端版本，用于界面提示版本过旧。
    /// 超时或解析失败时返回 null，不影响正常启动。
    /// </summary>
    public static string? DetectBackendVersion(string portableRoot)
    {
        var exePath = ResolveServerExePath(portableRoot);
        if (exePath is null) return null;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--version",
                WorkingDirectory = portableRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            var text = (stdoutTask.GetAwaiter().GetResult() + "\n" + stderrTask.GetAwaiter().GetResult());
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("audio.cpp ", StringComparison.OrdinalIgnoreCase))
                {
                    var version = line["audio.cpp ".Length..].Trim();
                    var sep = version.AsSpan().IndexOfAny(VersionSeparators);
                    if (sep > 0) version = version[..sep];
                    return version.TrimStart('v', 'V');
                }
            }
        }
        catch
        {
            // 版本探测为尽力而为，失败时返回 null
        }

        return null;
    }

    public static bool IsBackendOlderThan(string? detectedVersion, string expectedVersion)
    {
        // 仅比较主版本号数字部分，无法解析时视为不低于期望版本
        if (string.IsNullOrWhiteSpace(detectedVersion) || string.IsNullOrWhiteSpace(expectedVersion)) return false;
        if (!Version.TryParse(ExtractNumericVersion(detectedVersion), out var detected)) return false;
        if (!Version.TryParse(ExtractNumericVersion(expectedVersion), out var expected)) return false;
        return detected < expected;
    }

    private static string ExtractNumericVersion(string value)
    {
        // 从 "audio.cpp 0.9.9" 或 "v0.9.9-rc1" 中截取前导数字与点号部分
        var trimmed = value.Trim().TrimStart('v', 'V');
        var end = 0;
        while (end < trimmed.Length && (char.IsDigit(trimmed[end]) || trimmed[end] == '.')) end++;
        return trimmed[..end].TrimEnd('.');
    }

    public static string GetLanIpAddress()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var name = ni.Name;
                if (name.Contains("Loopback", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("WSL", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("VMware", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Meta", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (!ip.StartsWith("169.254.") && !IPAddress.IsLoopback(ua.Address))
                    {
                        return ip;
                    }
                }
            }
        }
        catch
        {
            // Fallback below
        }
        return "127.0.0.1";
    }

    /// <summary>
    /// 获取本机可用的局域网 IPv6 地址（优先全局单播，其次 ULA；跳过回环/链路本地/组播/Teredo/6to4）。
    /// 未找到时返回 null。
    /// </summary>
    public static string? GetLanIpv6Address()
    {
        string? best = null;
        var bestScore = -1;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var name = ni.Name;
                if (name.Contains("Loopback", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("WSL", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("VMware", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Meta", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Teredo", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("ISATAP", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetworkV6) continue;
                    var addr = ua.Address;
                    if (IPAddress.IsLoopback(addr) || addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal
                        || addr.IsIPv6Multicast || addr.IsIPv4MappedToIPv6)
                    {
                        continue;
                    }
                    var text = addr.ToString();
                    if (text.StartsWith("2001:0:", StringComparison.OrdinalIgnoreCase)
                        || text.StartsWith("2002:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue; // 跳过 Teredo / 6to4 隧道地址
                    }
                    var firstByte = addr.GetAddressBytes()[0];
                    var score = (firstByte & 0xE0) == 0x20 ? 3 : (firstByte & 0xFE) == 0xFC ? 2 : 1;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = text;
                    }
                }
            }
        }
        catch
        {
            // 无法枚举网络接口时视为无可用局域网 IPv6
        }
        return best;
    }

    /// <summary>
    /// 生成 HTTP URL，自动为 IPv6 字面量地址添加方括号（如 http://[::1]:18080）。
    /// </summary>
    public static string FormatHttpUrl(string host, int port, string path = "")
    {
        var normalized = (host ?? string.Empty).Trim();
        if (normalized.StartsWith('[') && normalized.EndsWith(']'))
        {
            return $"http://{normalized}:{port}{path}";
        }
        return normalized.Contains(':')
            ? $"http://[{normalized}]:{port}{path}"
            : $"http://{normalized}:{port}{path}";
    }

    /// <summary>
    /// 桌面端生成的 server.json 统一写入独立可写目录，不再写入 audio.cpp 运行根目录，
    /// 避免环境变量指向的系统级/只读/共享目录无法写入或覆盖用户已有配置。
    /// </summary>
    public static string ResolveRuntimeConfigDir()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir)) baseDir = AppContext.BaseDirectory;
        var preferred = Path.Combine(baseDir, "AudioCppDesktop");
        try
        {
            Directory.CreateDirectory(preferred);
            return preferred;
        }
        catch
        {
            var fallback = Path.Combine(Path.GetTempPath(), "AudioCppDesktop");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    private static Dictionary<string, object> BuildEffectiveRequestOptions(InstalledModelInfo model, GuiSettings settings)
    {
        var opts = new Dictionary<string, object>(model.DefaultRequestOptions);
        if (settings.CrossLingualMode)
        {
            if (string.Equals(model.Family, "qwen3_tts", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(model.Id, "qwen3-clone", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(model.Id, "qwen3-1.7b", StringComparison.OrdinalIgnoreCase)))
            {
                opts["x_vector_only_mode"] = true;
            }
            else if (string.Equals(model.Family, "cosyvoice3", StringComparison.OrdinalIgnoreCase))
            {
                opts["template_name"] = "cross_lingual";
            }
        }
        return opts;
    }

    private static Dictionary<string, object> BuildBackendConfig(
        int port,
        string backend,
        int threads,
        bool ui,
        bool uiManagement,
        int maxLoadedModels,
        int? idleUnloadMs,
        string voiceDirPosix,
        List<Dictionary<string, object>> models)
    {
        var config = new Dictionary<string, object>
        {
            ["host"] = "127.0.0.1",
            ["port"] = port,
            ["backend"] = backend,
            ["device"] = 0,
            ["threads"] = Math.Max(1, threads),
            ["lazy_load"] = true,
            ["max_loaded_models"] = maxLoadedModels
        };
        if (idleUnloadMs is { } idle) config["idle_unload_ms"] = idle;
        config["ui"] = ui;
        config["ui_management"] = uiManagement;
        config["voice_dir"] = voiceDirPosix;
        config["models"] = models;
        return config;
    }

    private static Dictionary<string, object> BuildModelEntry(
        InstalledModelInfo model, Dictionary<string, object> requestOptions)
    {
        return new Dictionary<string, object>
        {
            ["id"] = model.Id,
            ["family"] = model.Family,
            ["path"] = Path.GetFullPath(model.FullPath).Replace('\\', '/'),
            ["task"] = model.Task,
            ["mode"] = string.IsNullOrWhiteSpace(model.Mode) ? "offline" : model.Mode,
            ["default_request_options"] = requestOptions
        };
    }

    public static string WriteServerConfig(string modelsDir, string voiceDir, GuiSettings settings, List<InstalledModelInfo> models, int? listenPort = null)
    {
        var voiceDirPosix = Path.GetFullPath(voiceDir).Replace('\\', '/');
        Directory.CreateDirectory(voiceDir);
        Directory.CreateDirectory(modelsDir);

        var ttsLimit = ResolveMaxLoadedTts(settings);
        var asrLimit = ResolveMaxLoadedAsr(settings);
        var idleMinutes = ResolveIdleUnloadMinutes(settings);
        // 两类均设置上限时，用两者之和作为后端全局硬上限；
        // 若任一类型不限（0），全局上限也设为 0，避免后端全局 LRU 误驱逐另一类型。
        var globalLimit = ttsLimit > 0 && asrLimit > 0 ? ttsLimit + asrLimit : 0;
        // 启用分类型槽位控制时需开启 ui_management，以便调用 /v1/models/unload 接口
        var needsSlotManagement = ttsLimit > 0 || asrLimit > 0;

        // 生成主站配置：audio.cpp 仅监听本机回环内部端口，公共端口由桌面端双栈 IPv4/IPv6 转发器负责
        var configObj = BuildBackendConfig(
            listenPort ?? settings.Port,
            settings.Backend,
            settings.Threads,
            ui: true,
            uiManagement: needsSlotManagement,
            maxLoadedModels: globalLimit,
            idleUnloadMs: idleMinutes > 0 ? idleMinutes * 60_000 : 0,
            voiceDirPosix,
            models.Select(m => BuildModelEntry(m, BuildEffectiveRequestOptions(m, settings))).ToList());

        // 配置写入桌面端独立目录，保持与运行根目录解耦
        var configPath = Path.Combine(ResolveRuntimeConfigDir(), "server.json");
        WriteConfigJson(configPath, configObj);
        return configPath;
    }

    private static void WriteConfigJson(string path, object configObj)
    {
        JsonFileStorage.WriteText(path, JsonSerializer.Serialize(configObj, JsonFileStorage.Indented));
    }

    public static bool IsTcpPortInUse(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(ep => ep.Port == port);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> StartAsync(string portableRoot, string modelsDir, string voiceDir, GuiSettings settings, CancellationToken ct = default)
    {
        if (IsRunning) return true;

        if (IsTcpPortInUse(settings.Port))
        {
            LogReceived?.Invoke($"[ERROR] 端口 {settings.Port} 已被其他进程占用，请先关闭占用该端口的程序或在设置中更换监听端口。");
            return false;
        }

        // 兼容 <root>\bin\audiocpp_server.exe 与 <root>\audiocpp_server.exe 两种布局，
        // 若传入的是普通工作目录则通过环境变量/程序目录继续解析服务程序位置
        var runtimeRoot = NormalizePortableRoot(portableRoot) ?? ResolveServerRoot(portableRoot);
        if (runtimeRoot is null)
        {
            TryFindServerExecutableInPath(out _, out var pathMessage);
            LogReceived?.Invoke($"[ERROR] {pathMessage}（已检查路径 {portableRoot}，也可通过环境变量 {EnvRoot} / {EnvServerPath} 指定 audio.cpp 目录）");
            return false;
        }
        var exePath = ResolveServerExePath(runtimeRoot);
        if (exePath is null)
        {
            LogReceived?.Invoke($"[ERROR] 未找到服务程序: {Path.Combine(runtimeRoot, "bin", "audiocpp_server.exe")}（也可通过环境变量 {EnvRoot} / {EnvServerPath} 指定 audio.cpp 目录）");
            return false;
        }

        // 清理上次异常退出遗留的同程序服务进程，避免其继续占用显存/内存导致模型分配失败
        CleanupStaleServerProcesses(exePath);

        var models = ModelCatalog.ScanInstalledModels(modelsDir);
        if (models.Count == 0)
        {
            LogReceived?.Invoke($"[ERROR] 模型目录 ({modelsDir}) 中还没有已识别的 .gguf 模型，请先在「模型管理」中下载或更换模型目录。");
            return false;
        }

        // audio.cpp 上游仅支持 IPv4 绑定；这里由桌面端在公共端口启动 IPv4+IPv6 双栈转发器，
        // 后端只监听本机回环内部端口，从而对 IPv6 客户端提供完整的 OpenAI 兼容 API。
        var internalPort = GetFreeLocalPort();
        LocalPortForwarder forwarder;
        try
        {
            forwarder = new LocalPortForwarder(
                settings.Port,
                new IPEndPoint(IPAddress.Loopback, internalPort),
                line => LogReceived?.Invoke(line),
                runtimeRoot,
                DeviceUsage,
                ModelCallStats,
                _generationWatchdog);
        }
        catch (Exception ex)
        {
            LogReceived?.Invoke($"[ERROR] 无法监听公共端口 {settings.Port}（IPv4/IPv6）：{ex.Message}");
            return false;
        }

        string configPath;
        try
        {
            configPath = WriteServerConfig(modelsDir, voiceDir, settings, models, internalPort);
        }
        catch (Exception ex)
        {
            forwarder.Dispose();
            LogReceived?.Invoke($"[ERROR] 无法写入服务配置：{ex.Message}");
            return false;
        }

        lock (_lock)
        {
            _forwarder = forwarder;
            _internalPort = internalPort;
            _lastStartRoot = runtimeRoot;
            _lastStartModelsDir = modelsDir;
            _lastStartVoiceDir = voiceDir;
            _lastStartSettings = settings;
        }

        var ttsLimit = ResolveMaxLoadedTts(settings);
        var asrLimit = ResolveMaxLoadedAsr(settings);
        Volatile.Write(ref _maxLoadedTts, ttsLimit);
        Volatile.Write(ref _maxLoadedAsr, asrLimit);

        LogReceived?.Invoke(
            $"[INFO] 已生成配置: {configPath} ({models.Count} 个模型, 后端={settings.Backend.ToUpperInvariant()}, " +
            $"公共端口={settings.Port}（{(forwarder.DualStack ? "IPv4+IPv6 双栈" : "仅 IPv4（系统未启用 IPv6）")}）, 后端内部端口={internalPort}, " +
            $"TTS上限={ttsLimit}, ASR上限={asrLimit}, 空闲卸载={ResolveIdleUnloadMinutes(settings)}分钟" +
            $"{(settings.CrossLingualMode ? ", 跨语种模式=开启" : string.Empty)})");

        // PATH 需包含 exe 实际所在目录，兼容 exe 位于根目录或 bin 子目录的两种运行包
        var binDir = Path.GetDirectoryName(exePath) ?? runtimeRoot;
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"--config \"{configPath}\" --log",
            WorkingDirectory = runtimeRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        psi.Environment["PATH"] = $"{binDir};{existingPath}";

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null && !IsNoisyTraceLine(e.Data)) LogReceived?.Invoke(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null && !IsNoisyTraceLine(e.Data)) LogReceived?.Invoke(e.Data); };
        proc.Exited += (_, _) =>
        {
            // 服务进程退出后停止槽位轮询与公共端口转发，避免继续访问已关闭的端口
            _slotManager.Stop();
            StopForwarder();
            LogReceived?.Invoke($"[INFO] audiocpp_server 已退出 (code={proc.ExitCode})");
            RunningStateChanged?.Invoke(false);
        };

        lock (_lock)
        {
            _process = proc;
        }

        if (!proc.Start())
        {
            lock (_lock)
            {
                _process = null;
            }
            StopForwarder();
            LogReceived?.Invoke("[ERROR] 无法启动 audiocpp_server.exe");
            RunningStateChanged?.Invoke(false);
            return false;
        }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        // 服务就绪前启动槽位监控；轮询请求失败会自动重试，不阻塞就绪检测
        RunningStateChanged?.Invoke(true);
        _slotManager.Start(internalPort, ttsLimit, asrLimit);

        // Wait up to 15s for HTTP readiness（直接探测本地内部端口）
        var probeUrl = $"http://127.0.0.1:{internalPort}/v1/models";
        for (var i = 0; i < 30; i++)
        {
            if (ct.IsCancellationRequested || proc.HasExited)
            {
                StopForwarder();
                return false;
            }
            try
            {
                using var resp = await _http.GetAsync(probeUrl, ct);
                if ((int)resp.StatusCode < 500)
                {
                    var readyParts = new List<string> { $"本地: {FormatHttpUrl("127.0.0.1", settings.Port)}" };
                    if (forwarder.DualStack) readyParts.Add($"IPv6本地: {FormatHttpUrl("::1", settings.Port)}");
                    readyParts.Add($"局域网IPv4: {FormatHttpUrl(GetLanIpAddress(), settings.Port)}");
                    var lanIpv6 = GetLanIpv6Address();
                    if (lanIpv6 is not null) readyParts.Add($"局域网IPv6: {FormatHttpUrl(lanIpv6, settings.Port)}");
                    LogReceived?.Invoke($"[READY] 服务已就绪: {string.Join(" | ", readyParts)}");
                    return true;
                }
            }
            catch
            {
                // Keep polling while server binds socket
            }
            await Task.Delay(500, ct);
        }

        LogReceived?.Invoke("[WARN] 服务进程已启动，但端口响应较慢，请留意下方日志输出。");
        return !proc.HasExited;
    }

    private void StopForwarder()
    {
        LocalPortForwarder? forwarder;
        lock (_lock)
        {
            forwarder = _forwarder;
            _forwarder = null;
            _internalPort = 0;
        }
        try { forwarder?.Dispose(); } catch { }
    }

    public void Stop(bool silent = false)
    {
        // 停止主服务前先终止槽位监控与公共端口转发，避免端口继续对外接受连接
        _slotManager.Stop();
        StopForwarder();
        Process? proc;
        lock (_lock)
        {
            proc = _process;
            _process = null;
        }

        if (proc is null) return;
        try
        {
            proc.EnableRaisingEvents = false;
            if (!proc.HasExited)
            {
                if (!silent) LogReceived?.Invoke("[INFO] 正在停止 audiocpp_server 并释放显存...");
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch (Exception ex)
        {
            if (!silent) LogReceived?.Invoke($"[WARN] 停止进程时异常: {ex.Message}");
        }
        finally
        {
            try { proc.Dispose(); } catch { }
            if (!silent) RunningStateChanged?.Invoke(false);
        }
    }

    public async Task<byte[]> SynthesizeTestAudioAsync(int port, string modelId, string voiceName, string text, string responseFormat = MediaConverter.WavFormat, CancellationToken ct = default)
    {
        var format = string.Equals(responseFormat, MediaConverter.Mp3Format, StringComparison.OrdinalIgnoreCase)
            ? MediaConverter.Mp3Format
            : MediaConverter.WavFormat;
        var payload = new Dictionary<string, object>
        {
            ["model"] = modelId,
            ["input"] = text,
            ["voice"] = voiceName,
            ["response_format"] = format
        };
        var payloadJson = JsonSerializer.Serialize(payload);
        var url = $"http://127.0.0.1:{port}/v1/audio/speech";
        // 切换模型前先按分类型上限卸载同类型旧模型，避免两个 TTS 模型同时驻留导致显存/内存不足
        await EnsureModelCapacityAsync(port, modelId, ct);
        for (var attempt = 0; ; attempt++)
        {
            LogReceived?.Invoke($"[HTTP->] POST {url} payload={FormatPayloadForLog(payloadJson)}");
            var sw = Stopwatch.StartNew();
            using var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, ct);
            var status = $"{(int)resp.StatusCode} {resp.ReasonPhrase}";
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct);
                LogReceived?.Invoke($"[HTTP<-] {status} error={FormatPayloadForLog(errBody)} ({sw.ElapsedMilliseconds} ms)");
                var isOom = IsOutOfMemoryResponse(errBody);
                if (isOom && attempt == 0)
                {
                    // 首次遇到内存分配失败时尝试卸载其他常驻模型并重试一次
                    LogReceived?.Invoke(L10n.Get("msg.oom_retry"));
                    if (await UnloadOtherLoadedModelsAsync(port, modelId, ct))
                    {
                        continue;
                    }
                }
                throw new InvalidOperationException(isOom
                    ? $"HTTP {(int)resp.StatusCode}: {L10n.Format("msg.oom_hint", errBody)}"
                    : $"HTTP {(int)resp.StatusCode}: {errBody}");
            }
            var audioBytes = await resp.Content.ReadAsByteArrayAsync(ct);
            var contentType = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            LogReceived?.Invoke(
                $"[HTTP<-] {status} contentType={contentType} bytes={audioBytes.Length} ({audioBytes.Length / 1024.0:F1} KB) ({sw.ElapsedMilliseconds} ms)");
            return audioBytes;
        }
    }

    /// <summary>
    /// 生成超时后的自动恢复流程：重启后端服务、等待端口就绪，
    /// 再用触发超时的模型与短文本进行一次内部测试以重新加载模型并验证推理链路。
    /// </summary>
    private async Task RecoverFromGenerationTimeoutAsync(string? modelId, string? probePayloadJson)
    {
        string? root, modelsDir, voiceDir;
        GuiSettings? settings;
        lock (_lock)
        {
            root = _lastStartRoot;
            modelsDir = _lastStartModelsDir;
            voiceDir = _lastStartVoiceDir;
            settings = _lastStartSettings;
        }
        if (root is null || modelsDir is null || voiceDir is null || settings is null)
        {
            LogReceived?.Invoke(L10n.Get("msg.watchdog_no_start_args"));
            return;
        }

        var modelLabel = string.IsNullOrWhiteSpace(modelId) ? "unknown" : modelId;
        LogReceived?.Invoke(L10n.Format("msg.watchdog_restarting", modelLabel));
        try
        {
            Stop(silent: true);
            await Task.Delay(300).ConfigureAwait(false);
            var ok = await StartAsync(root, modelsDir, voiceDir, settings).ConfigureAwait(false);
            if (!ok || !IsRunning)
            {
                RunningStateChanged?.Invoke(false);
                LogReceived?.Invoke(L10n.Get("msg.watchdog_restart_failed"));
                return;
            }
            if (string.IsNullOrWhiteSpace(modelId) || string.IsNullOrWhiteSpace(probePayloadJson))
            {
                LogReceived?.Invoke(L10n.Get("msg.watchdog_test_skipped"));
                return;
            }
            await RunRecoveryProbeAsync(modelId, probePayloadJson).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogReceived?.Invoke(L10n.Format("msg.watchdog_recovery_failed", ex.Message));
        }
    }

    /// <summary>
    /// 直接请求后端内部端口执行恢复测试：使用与原请求相同的模型/音色等参数和短文本，
    /// 成功后模型已重新加载，同时把测试记录写入模型调用统计。
    /// </summary>
    private async Task RunRecoveryProbeAsync(string modelId, string probePayloadJson)
    {
        var port = ActiveInternalPort;
        if (port <= 0)
        {
            LogReceived?.Invoke(L10n.Get("msg.watchdog_test_skipped"));
            return;
        }

        var url = $"http://127.0.0.1:{port}/v1/audio/speech";
        var sw = Stopwatch.StartNew();
        LogReceived?.Invoke(L10n.Format("msg.watchdog_test_start", modelId));

        long probeInputTokens = 0;
        try
        {
            using var doc = JsonDocument.Parse(probePayloadJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("input", out var inputElement)
                && inputElement.ValueKind == JsonValueKind.String)
            {
                probeInputTokens = ModelCallTokenEstimator.EstimateTextTokens(inputElement.GetString());
            }
        }
        catch
        {
            // 测试载荷解析失败不影响后续请求，token 按 0 记录
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            using var content = new StringContent(probePayloadJson, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, timeout.Token).ConfigureAwait(false);
            var audioBytes = await resp.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            var elapsedMs = sw.Elapsed.TotalMilliseconds;
            if (!resp.IsSuccessStatusCode)
            {
                LogReceived?.Invoke(L10n.Format("msg.watchdog_test_failed", modelId, (int)resp.StatusCode, sw.Elapsed.TotalSeconds));
                ModelCallStats.Add(modelId, ModelCallStatsService.EndpointSpeech,
                    probeInputTokens, 0, elapsedMs, success: false);
                return;
            }

            var audioSeconds = 0.0;
            if (WavDurationInspector.TryGetDurationSeconds(audioBytes, out var seconds) && seconds > 0)
            {
                audioSeconds = seconds;
            }
            LogReceived?.Invoke(L10n.Format(
                "msg.watchdog_test_ok", modelId, audioBytes.Length / 1024.0, sw.Elapsed.TotalSeconds, audioSeconds));
            ModelCallStats.Add(modelId, ModelCallStatsService.EndpointSpeech,
                probeInputTokens, ModelCallTokenEstimator.EstimateAudioTokens(audioSeconds), elapsedMs, success: true);
        }
        catch (OperationCanceledException)
        {
            LogReceived?.Invoke(L10n.Format("msg.watchdog_test_failed", modelId, 0, sw.Elapsed.TotalSeconds));
            ModelCallStats.Add(modelId, ModelCallStatsService.EndpointSpeech,
                probeInputTokens, 0, sw.Elapsed.TotalMilliseconds, success: false);
        }
        catch (Exception ex)
        {
            LogReceived?.Invoke(L10n.Format("msg.watchdog_test_failed_detail", modelId, ex.Message));
            ModelCallStats.Add(modelId, ModelCallStatsService.EndpointSpeech,
                probeInputTokens, 0, sw.Elapsed.TotalMilliseconds, success: false);
        }
    }

    private void CleanupStaleServerProcesses(string exePath)
    {
        var fullExe = Path.GetFullPath(exePath);
        HashSet<int> protectedIds;
        lock (_lock)
        {
            protectedIds = [];
            if (_process is { HasExited: false }) protectedIds.Add(_process.Id);
            if (_tempAsrProcess is { HasExited: false }) protectedIds.Add(_tempAsrProcess.Id);
        }

        foreach (var proc in Process.GetProcessesByName("audiocpp_server"))
        {
            using (proc)
            {
                try
                {
                    if (proc.HasExited || protectedIds.Contains(proc.Id)) continue;
                    var procPath = proc.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(procPath)) continue;
                    if (!string.Equals(Path.GetFullPath(procPath), fullExe, StringComparison.OrdinalIgnoreCase)) continue;

                    var pid = proc.Id;
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1500);
                    LogReceived?.Invoke(L10n.Format("msg.stale_server_killed", pid));
                }
                catch
                {
                    // 进程可能已退出或无法访问，忽略后继续启动
                }
            }
        }
    }

    private async Task EnsureModelCapacityAsync(int port, string modelId, CancellationToken ct)
    {
        var statuses = await FetchModelStatusesAsync(port, ct);
        var target = statuses.Find(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
        if (target is null || target.Loaded) return;

        var limit = IsAsrTask(target.Task)
            ? Volatile.Read(ref _maxLoadedAsr)
            : Volatile.Read(ref _maxLoadedTts);
        if (limit <= 0) return;

        var sameTypeLoaded = statuses
            .Where(m => m.Loaded
                && !string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase)
                && IsSameTaskGroup(m.Task, target.Task))
            .ToList();
        if (sameTypeLoaded.Count < limit) return;

        var unloaded = new List<string>();
        foreach (var victim in sameTypeLoaded)
        {
            if (sameTypeLoaded.Count - unloaded.Count < limit) break;
            if (await UnloadModelAsync(port, victim.Id, ct)) unloaded.Add(victim.Id);
        }
        if (unloaded.Count > 0)
        {
            LogReceived?.Invoke(L10n.Format("msg.pre_unload", modelId, string.Join(", ", unloaded)));
        }
    }

    private async Task<bool> UnloadOtherLoadedModelsAsync(int port, string modelId, CancellationToken ct)
    {
        var statuses = await FetchModelStatusesAsync(port, ct);
        var anyUnloaded = false;
        foreach (var entry in statuses.Where(m => m.Loaded && !string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase)))
        {
            if (await UnloadModelAsync(port, entry.Id, ct)) anyUnloaded = true;
        }
        return anyUnloaded;
    }

    private async Task<bool> UnloadModelAsync(int port, string modelId, CancellationToken ct)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object> { ["id"] = modelId });
            var url = $"http://127.0.0.1:{port}/v1/models/unload";
            LogReceived?.Invoke($"[HTTP->] POST {url} payload={payload}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, timeout.Token);
            var respBody = (await resp.Content.ReadAsStringAsync(timeout.Token)).Replace("\r", "").Replace("\n", " ");
            if (respBody.Length > 1000) respBody = respBody[..1000] + "…";
            if (resp.IsSuccessStatusCode)
            {
                LogReceived?.Invoke($"[HTTP<-] {(int)resp.StatusCode} {resp.ReasonPhrase} body={respBody}");
                return true;
            }
            LogReceived?.Invoke($"[HTTP<-] {(int)resp.StatusCode} {resp.ReasonPhrase} error={respBody}");
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<List<ModelStatus>> FetchModelStatusesAsync(int port, CancellationToken ct)
    {
        var result = new List<ModelStatus>();
        try
        {
            using var resp = await _http.GetAsync($"http://127.0.0.1:{port}/v1/models", ct);
            if (!resp.IsSuccessStatusCode) return result;
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return result;
            }
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                    ? idProp.GetString()
                    : null;
                var task = item.TryGetProperty("task", out var taskProp) && taskProp.ValueKind == JsonValueKind.String
                    ? taskProp.GetString()
                    : string.Empty;
                var loaded = item.TryGetProperty("loaded", out var loadedProp) && loadedProp.ValueKind == JsonValueKind.True;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    result.Add(new ModelStatus(id, task ?? string.Empty, loaded));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 服务未就绪或响应异常时跳过预检
        }
        return result;
    }

    private static bool IsAsrTask(string task)
        => task.Trim().Equals("asr", StringComparison.OrdinalIgnoreCase);

    private static bool IsSameTaskGroup(string left, string right)
        => IsAsrTask(left) == IsAsrTask(right);

    private static bool IsOutOfMemoryResponse(string body)
        => body.Contains("bad allocation", StringComparison.OrdinalIgnoreCase)
        || body.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase)
        || body.Contains("out of memory", StringComparison.OrdinalIgnoreCase);

    private sealed record ModelStatus(string Id, string Task, bool Loaded);

    private static bool IsNoisyTraceLine(string line)
    {
        // 过滤 audio.cpp --log 输出的 TRACE 与内部轮询产生的 HTTP 调试噪声，避免日志区被周期性刷屏
        return line.StartsWith("[TRACE ", StringComparison.OrdinalIgnoreCase)
            || line.Contains("runtime.model.contract_spec", StringComparison.OrdinalIgnoreCase)
            || line.Contains("SERVER_HTTP_DEBUG", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatPayloadForLog(string? body, int maxLength = 2000)
    {
        if (string.IsNullOrEmpty(body)) return string.Empty;
        var singleLine = body.Replace("\r", "").Replace("\n", " ");
        return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength] + "…";
    }

    private static int GetFreeLocalPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public sealed class TemporaryAsrSession : IDisposable
    {
        private readonly ServerManager _owner;
        private readonly Process _process;
        private readonly string _configPath;
        private bool _disposed;

        public int Port { get; }

        internal TemporaryAsrSession(ServerManager owner, Process process, string configPath, int port)
        {
            _owner = owner;
            _process = process;
            _configPath = configPath;
            Port = port;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner.CleanupTemporaryAsrProcess(_process, _configPath, silent: false);
        }
    }

    private void CleanupTemporaryAsrProcess(Process? proc, string? configPath, bool silent)
    {
        lock (_lock)
        {
            if (proc is not null && ReferenceEquals(_tempAsrProcess, proc))
            {
                _tempAsrProcess = null;
            }
        }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1500);
                }
            }
            catch
            {
                // Ignore cleanup exceptions
            }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        if (!string.IsNullOrWhiteSpace(configPath))
        {
            try
            {
                if (File.Exists(configPath)) File.Delete(configPath);
            }
            catch
            {
                // Ignore temp file cleanup errors
            }
        }

        if (!silent)
        {
            LogReceived?.Invoke("[ASR] 临时语音识别实例已关闭并释放显存。");
        }
    }

    public async Task<TemporaryAsrSession> StartTemporaryAsrSessionAsync(
        string portableRoot,
        string voiceDir,
        GuiSettings settings,
        InstalledModelInfo asrModel,
        CancellationToken ct = default)
    {
        // 临时 ASR 实例同样解析环境变量/运行根目录，兼容标准 bin 布局与根目录直接放 exe
        var runtimeRoot = NormalizePortableRoot(portableRoot)
            ?? ResolveServerRoot(portableRoot)
            ?? throw new FileNotFoundException($"未找到 audiocpp_server.exe，请设置环境变量 {EnvRoot} / {EnvServerPath} 或将其放在程序目录中。");
        var exePath = ResolveServerExePath(runtimeRoot) ?? throw new FileNotFoundException($"未找到服务程序: {Path.Combine(runtimeRoot, "bin", "audiocpp_server.exe")}");
        var port = GetFreeLocalPort();
        var voiceDirPosix = Path.GetFullPath(voiceDir).Replace('\\', '/');
        Directory.CreateDirectory(voiceDir);

        var configObj = BuildBackendConfig(
            port,
            settings.Backend,
            settings.Threads,
            ui: false,
            uiManagement: false,
            maxLoadedModels: 1,
            idleUnloadMs: null,
            voiceDirPosix,
            new List<Dictionary<string, object>>
            {
                BuildModelEntry(asrModel, asrModel.DefaultRequestOptions)
            });

        var configPath = Path.Combine(Path.GetTempPath(), $"audiocpp_asr_tmp_{Guid.NewGuid():N}.json");
        WriteConfigJson(configPath, configObj);

        var binDir = Path.GetDirectoryName(exePath) ?? runtimeRoot;
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"--config \"{configPath}\" --log",
            WorkingDirectory = runtimeRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        psi.Environment["PATH"] = $"{binDir};{existingPath}";

        var lastErrorLine = string.Empty;
        var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null && !IsNoisyTraceLine(e.Data)) LogReceived?.Invoke($"[ASR-TMP] {e.Data}");
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null && !IsNoisyTraceLine(e.Data))
            {
                lastErrorLine = e.Data;
                LogReceived?.Invoke($"[ASR-TMP] {e.Data}");
            }
        };

        LogReceived?.Invoke($"[ASR] 主服务未运行，正在后台启动临时 ASR 实例 ({asrModel.Id}, 后端={settings.Backend.ToUpperInvariant()}, 临时端口={port})...");

        if (!proc.Start())
        {
            CleanupTemporaryAsrProcess(proc, configPath, silent: true);
            throw new InvalidOperationException("无法启动临时 audiocpp_server.exe 实例。");
        }

        lock (_lock)
        {
            _tempAsrProcess = proc;
        }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        var probeUrl = $"http://127.0.0.1:{port}/v1/models";
        try
        {
            for (var i = 0; i < 30; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                {
                    var detail = string.IsNullOrWhiteSpace(lastErrorLine) ? $"exit code={proc.ExitCode}" : lastErrorLine;
                    throw new InvalidOperationException($"临时 ASR 实例提前退出: {detail}");
                }

                try
                {
                    using var resp = await _http.GetAsync(probeUrl, ct);
                    if ((int)resp.StatusCode < 500)
                    {
                        LogReceived?.Invoke($"[ASR] 临时 ASR 实例已就绪 (port={port})。");
                        return new TemporaryAsrSession(this, proc, configPath, port);
                    }
                }
                catch
                {
                    // Keep polling while server binds socket
                }
                await Task.Delay(500, ct);
            }

            throw new TimeoutException("临时 ASR 实例启动超时，请查看底部实时服务日志。");
        }
        catch
        {
            CleanupTemporaryAsrProcess(proc, configPath, silent: true);
            throw;
        }
    }

    public async Task<string> TranscribeWavAsync(int port, string asrModelId, string wavPath, CancellationToken ct = default)
    {
        // 与语音合成一致：识别前按 ASR 常驻上限预卸载同类型旧模型
        await EnsureModelCapacityAsync(port, asrModelId, ct);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(asrModelId), "model");
        var bytes = await File.ReadAllBytesAsync(wavPath, ct);
        var fileName = Path.GetFileName(wavPath);
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", fileName);

        var url = $"http://127.0.0.1:{port}/v1/audio/transcriptions";
        LogReceived?.Invoke(
            $"[HTTP->] POST {url} multipart(model={asrModelId}, file={fileName}, bytes={bytes.Length}, {bytes.Length / 1024.0:F1} KB)");
        var sw = Stopwatch.StartNew();
        var inputTokens = WavDurationInspector.TryGetDurationSeconds(bytes, out var inputSeconds)
            ? ModelCallTokenEstimator.EstimateAudioTokens(inputSeconds)
            : 0;
        var statsRecorded = false;
        void RecordCall(bool success, long outputTokens, long? usageInput = null)
        {
            if (statsRecorded) return;
            statsRecorded = true;
            ModelCallStats.Add(
                asrModelId,
                ModelCallStatsService.EndpointTranscription,
                usageInput is > 0 ? usageInput.Value : inputTokens,
                outputTokens,
                sw.Elapsed.TotalMilliseconds,
                success);
        }
        try
        {
            using var resp = await _http.PostAsync(url, form, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var status = $"{(int)resp.StatusCode} {resp.ReasonPhrase}";
            if (!resp.IsSuccessStatusCode)
            {
                LogReceived?.Invoke($"[HTTP<-] {status} error={FormatPayloadForLog(body)} ({sw.ElapsedMilliseconds} ms)");
                RecordCall(false, 0);
                throw new InvalidOperationException(IsOutOfMemoryResponse(body)
                    ? $"HTTP {(int)resp.StatusCode}: {L10n.Format("msg.oom_hint", body)}"
                    : $"HTTP {(int)resp.StatusCode}: {body}");
            }
            LogReceived?.Invoke($"[HTTP<-] {status} body={FormatPayloadForLog(body)} ({sw.ElapsedMilliseconds} ms)");

            long outputTokens = 0;
            long? usageInput = null;
            string? resultText = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (ModelCallTokenEstimator.TryParseUsage(root, out var usageIn, out var usageOut))
                {
                    if (usageIn > 0) usageInput = usageIn;
                    outputTokens = usageOut;
                }
                if (root.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                {
                    resultText = (textProp.GetString() ?? string.Empty).Trim();
                    if (outputTokens <= 0) outputTokens = ModelCallTokenEstimator.EstimateTextTokens(resultText);
                }
            }
            catch
            {
                // Fallback to raw response text
            }
            if (resultText is null && outputTokens <= 0)
            {
                outputTokens = ModelCallTokenEstimator.EstimateTextTokens(body.Trim());
            }
            RecordCall(true, outputTokens, usageInput);
            return resultText ?? body.Trim();
        }
        catch (Exception)
        {
            RecordCall(false, 0);
            throw;
        }
    }

    public void Dispose()
    {
        // 释放槽位控制器后停止并清理主服务与临时 ASR 进程
        _slotManager.Dispose();
        Stop(silent: true);
        try { DeviceUsage.Dispose(); } catch { }
        try { ModelCallStats.Dispose(); } catch { }
        Process? tempProc;
        lock (_lock)
        {
            tempProc = _tempAsrProcess;
            _tempAsrProcess = null;
        }
        if (tempProc is not null)
        {
            CleanupTemporaryAsrProcess(tempProc, null, silent: true);
        }
        _http.Dispose();
    }
}
