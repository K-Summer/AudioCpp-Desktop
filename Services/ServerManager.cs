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
    // 后台常驻槽位控制器：轮询 /v1/models 并按 TTS/ASR 上限卸载多余模型
    private readonly ModelSlotManager _slotManager;
    private Process? _process;
    private Process? _tempAsrProcess;
    private readonly object _lock = new();

    public const int DefaultIdleUnloadMinutes = 5;
    // 环境变量：AUDIOCPP_SERVER_PATH 指定 exe/目录，AUDIOCPP_ROOT / AUDIOCPP_HOME 指定运行根目录
    public const string EnvServerPath = "AUDIOCPP_SERVER_PATH";
    public const string EnvRoot = "AUDIOCPP_ROOT";
    public const string EnvHome = "AUDIOCPP_HOME";

    public ServerManager()
    {
        _slotManager = new ModelSlotManager(_http, line => LogReceived?.Invoke(line));
    }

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
    /// 将用户/环境变量提供的路径归一化为 audio.cpp 运行根目录：
    /// 支持根目录（含 bin\audiocpp_server.exe）、bin 目录或 audiocpp_server.exe 文件本身。
    /// 归一化后可能为“含 bin\audiocpp_server.exe 的根目录”，也可能是“直接包含 exe 的目录”。
    /// </summary>
    public static string? NormalizePortableRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var value = path.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(value)) return null;

        try
        {
            if (File.Exists(value))
            {
                if (!string.Equals(Path.GetFileName(value), "audiocpp_server.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var exeDir = Path.GetDirectoryName(Path.GetFullPath(value));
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
                var full = Path.GetFullPath(value);
                if (File.Exists(Path.Combine(full, "bin", "audiocpp_server.exe")))
                {
                    return full;
                }
                if (File.Exists(Path.Combine(full, "audiocpp_server.exe")))
                {
                    // 传入的是 bin 目录时仍以 <root> 作为运行根目录
                    if (string.Equals(Path.GetFileName(full), "bin", StringComparison.OrdinalIgnoreCase)
                        && Directory.GetParent(full) is { } parent)
                    {
                        return parent.FullName;
                    }
                    return full;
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

    public static string? ResolveServerExePath(string? portableRoot)
    {
        var root = NormalizePortableRoot(portableRoot);
        if (root is null) return null;
        var binExe = Path.Combine(root, "bin", "audiocpp_server.exe");
        if (File.Exists(binExe)) return Path.GetFullPath(binExe);
        var rootExe = Path.Combine(root, "audiocpp_server.exe");
        return File.Exists(rootExe) ? Path.GetFullPath(rootExe) : null;
    }

    public static string? DetectPortableRoot(string? savedRoot)
    {
        // 优先级：环境变量指定路径 -> 已保存/历史选择目录 -> 程序所在目录 -> 当前工作目录
        var candidates = new List<string>();
        var envRoot = DetectEnvironmentPortableRoot();
        if (!string.IsNullOrWhiteSpace(envRoot)) candidates.Add(envRoot);
        if (!string.IsNullOrWhiteSpace(savedRoot)) candidates.Add(savedRoot);
        candidates.Add(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        candidates.Add(Environment.CurrentDirectory);

        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var normalized = NormalizePortableRoot(dir);
            if (normalized is not null) return normalized;
        }
        return null;
    }

    public static bool IsValidPortableRoot(string? dir)
    {
        return NormalizePortableRoot(dir) is not null;
    }

    public static string ResolveModelsDir(string portableRoot, string? savedModelsDir)
    {
        if (!string.IsNullOrWhiteSpace(savedModelsDir) && Directory.Exists(savedModelsDir))
            return Path.GetFullPath(savedModelsDir);

        var local = Path.Combine(portableRoot, "models");
        if (Directory.Exists(local) && Directory.GetFiles(local, "*.gguf").Length > 0)
            return Path.GetFullPath(local);

        var parent = Directory.GetParent(portableRoot)?.FullName;
        if (!string.IsNullOrWhiteSpace(parent))
        {
            var sibling = Path.Combine(parent, "models");
            if (Directory.Exists(sibling) && Directory.GetFiles(sibling, "*.gguf").Length > 0)
                return Path.GetFullPath(sibling);
        }

        return Path.GetFullPath(local);
    }

    public static string ResolveVoiceDir(string portableRoot, string? savedVoiceDir)
    {
        if (!string.IsNullOrWhiteSpace(savedVoiceDir) && Directory.Exists(savedVoiceDir))
            return Path.GetFullPath(savedVoiceDir);

        var local = Path.Combine(portableRoot, "voice-library");
        if (Directory.Exists(local) && Directory.GetFiles(local, "*.wav").Length > 0)
            return Path.GetFullPath(local);

        var parent = Directory.GetParent(portableRoot)?.FullName;
        if (!string.IsNullOrWhiteSpace(parent))
        {
            var sibling = Path.Combine(parent, "voice-library");
            if (Directory.Exists(sibling) && Directory.GetFiles(sibling, "*.wav").Length > 0)
                return Path.GetFullPath(sibling);
        }

        return Path.GetFullPath(local);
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
                    var sep = version.IndexOfAny(new[] { ' ', '\t', '(' });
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

    public string WriteServerConfig(string portableRoot, string modelsDir, string voiceDir, GuiSettings settings, List<InstalledModelInfo> models)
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

        // 生成主站配置：包含 TTS/ASR 分类型常驻上限、空闲卸载与模型实际运行模式
        var configObj = new Dictionary<string, object>
        {
            ["host"] = "0.0.0.0",
            ["port"] = settings.Port,
            ["backend"] = settings.Backend,
            ["device"] = 0,
            ["threads"] = Math.Max(1, settings.Threads),
            ["lazy_load"] = true,
            ["max_loaded_models"] = globalLimit,
            ["idle_unload_ms"] = idleMinutes > 0 ? idleMinutes * 60_000 : 0,
            ["ui"] = true,
            ["ui_management"] = needsSlotManagement,
            ["voice_dir"] = voiceDirPosix,
            ["models"] = models.Select(m => new Dictionary<string, object>
            {
                ["id"] = m.Id,
                ["family"] = m.Family,
                ["path"] = Path.GetFullPath(m.FullPath).Replace('\\', '/'),
                ["task"] = m.Task,
                ["mode"] = string.IsNullOrWhiteSpace(m.Mode) ? "offline" : m.Mode,
                ["default_request_options"] = m.DefaultRequestOptions
            }).ToList()
        };

        var json = JsonSerializer.Serialize(configObj, new JsonSerializerOptions { WriteIndented = true });
        var configPath = Path.Combine(portableRoot, "server.json");
        File.WriteAllText(configPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return configPath;
    }

    public async Task<bool> StartAsync(string portableRoot, string modelsDir, string voiceDir, GuiSettings settings, CancellationToken ct = default)
    {
        if (IsRunning) return true;

        // 兼容 <root>\bin\audiocpp_server.exe 与 <root>\audiocpp_server.exe 两种布局
        var runtimeRoot = NormalizePortableRoot(portableRoot) ?? portableRoot;
        var exePath = ResolveServerExePath(runtimeRoot);
        if (exePath is null)
        {
            LogReceived?.Invoke($"[ERROR] 未找到服务程序: {Path.Combine(portableRoot, "bin", "audiocpp_server.exe")}（也可通过环境变量 {EnvRoot} / {EnvServerPath} 指定 audio.cpp 目录）");
            return false;
        }

        var models = ModelCatalog.ScanInstalledModels(modelsDir);
        if (models.Count == 0)
        {
            LogReceived?.Invoke($"[ERROR] 模型目录 ({modelsDir}) 中还没有已识别的 .gguf 模型，请先在「模型管理」中下载或更换模型目录。");
            return false;
        }

        var configPath = WriteServerConfig(runtimeRoot, modelsDir, voiceDir, settings, models);
        LogReceived?.Invoke(
            $"[INFO] 已生成配置: {configPath} ({models.Count} 个模型, 后端={settings.Backend.ToUpperInvariant()}, 端口={settings.Port}, " +
            $"TTS上限={ResolveMaxLoadedTts(settings)}, ASR上限={ResolveMaxLoadedAsr(settings)}, 空闲卸载={ResolveIdleUnloadMinutes(settings)}分钟)");

        // PATH 需包含 exe 实际所在目录，兼容 exe 位于根目录或 bin 子目录的两种运行包
        var binDir = Path.GetDirectoryName(exePath) ?? runtimeRoot;
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"--config \"{configPath}\"",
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
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) LogReceived?.Invoke(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) LogReceived?.Invoke(e.Data); };
        proc.Exited += (_, _) =>
        {
            // 服务进程退出后停止槽位轮询，避免继续访问已关闭的端口
            _slotManager.Stop();
            LogReceived?.Invoke($"[INFO] audiocpp_server 已退出 (code={proc.ExitCode})");
            RunningStateChanged?.Invoke(false);
        };

        lock (_lock)
        {
            _process = proc;
        }

        if (!proc.Start())
        {
            LogReceived?.Invoke("[ERROR] 无法启动 audiocpp_server.exe");
            RunningStateChanged?.Invoke(false);
            return false;
        }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        // 服务就绪前启动槽位监控；轮询请求失败会自动重试，不阻塞就绪检测
        RunningStateChanged?.Invoke(true);
        _slotManager.Start(settings.Port, ResolveMaxLoadedTts(settings), ResolveMaxLoadedAsr(settings));

        // Wait up to 15s for HTTP readiness
        var probeUrl = $"http://127.0.0.1:{settings.Port}/v1/models";
        for (var i = 0; i < 30; i++)
        {
            if (ct.IsCancellationRequested || proc.HasExited) return false;
            try
            {
                using var resp = await _http.GetAsync(probeUrl, ct);
                if ((int)resp.StatusCode < 500)
                {
                    LogReceived?.Invoke($"[READY] 服务已就绪: http://127.0.0.1:{settings.Port} (局域网: http://{GetLanIpAddress()}:{settings.Port})");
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

    public void Stop(bool silent = false)
    {
        // 停止主服务前先终止槽位监控，防止轮询在进程退出后继续触发卸载请求
        _slotManager.Stop();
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

    public async Task<byte[]> SynthesizeTestWavAsync(int port, string modelId, string voiceName, string text, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = modelId,
            ["input"] = text,
            ["voice"] = voiceName,
            ["response_format"] = "wav"
        };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"http://127.0.0.1:{port}/v1/audio/speech", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {errBody}");
        }
        return await resp.Content.ReadAsByteArrayAsync(ct);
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
        var runtimeRoot = NormalizePortableRoot(portableRoot) ?? portableRoot;
        var exePath = ResolveServerExePath(runtimeRoot);
        if (exePath is null)
        {
            throw new FileNotFoundException($"未找到服务程序: {Path.Combine(runtimeRoot, "bin", "audiocpp_server.exe")}");
        }

        var port = GetFreeLocalPort();
        var voiceDirPosix = Path.GetFullPath(voiceDir).Replace('\\', '/');
        Directory.CreateDirectory(voiceDir);

        var configObj = new Dictionary<string, object>
        {
            ["host"] = "127.0.0.1",
            ["port"] = port,
            ["backend"] = settings.Backend,
            ["device"] = 0,
            ["threads"] = Math.Max(1, settings.Threads),
            ["lazy_load"] = true,
            ["max_loaded_models"] = 1,
            ["ui"] = false,
            ["ui_management"] = false,
            ["voice_dir"] = voiceDirPosix,
            ["models"] = new List<Dictionary<string, object>>
            {
                new()
                {
                    ["id"] = asrModel.Id,
                    ["family"] = asrModel.Family,
                    ["path"] = Path.GetFullPath(asrModel.FullPath).Replace('\\', '/'),
                    ["task"] = asrModel.Task,
                    ["mode"] = string.IsNullOrWhiteSpace(asrModel.Mode) ? "offline" : asrModel.Mode,
                    ["default_request_options"] = asrModel.DefaultRequestOptions
                }
            }
        };

        var configPath = Path.Combine(Path.GetTempPath(), $"audiocpp_asr_tmp_{Guid.NewGuid():N}.json");
        var json = JsonSerializer.Serialize(configObj, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(configPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var binDir = Path.GetDirectoryName(exePath) ?? runtimeRoot;
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"--config \"{configPath}\"",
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
            if (e.Data is not null) LogReceived?.Invoke($"[ASR-TMP] {e.Data}");
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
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
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(asrModelId), "model");
        var bytes = await File.ReadAllBytesAsync(wavPath, ct);
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", Path.GetFileName(wavPath));

        using var resp = await _http.PostAsync($"http://127.0.0.1:{port}/v1/audio/transcriptions", form, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {body}");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
            {
                return (textProp.GetString() ?? string.Empty).Trim();
            }
        }
        catch
        {
            // Fallback to raw response text
        }
        return body.Trim();
    }

    public void Dispose()
    {
        // 释放槽位控制器后停止并清理主服务与临时 ASR 进程
        _slotManager.Dispose();
        Stop(silent: true);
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
