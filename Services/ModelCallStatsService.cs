using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AudioCppDesktop.Services;

/// <summary>
/// 单次模型调用记录（不可变）。
/// </summary>
public sealed record ModelCallRecord(
    long Id,
    DateTime TimestampUtc,
    string Model,
    string Endpoint,
    long InputTokens,
    long OutputTokens,
    double LatencyMs,
    bool Success)
{
    public long TotalTokens => InputTokens + OutputTokens;
}

/// <summary>
/// 按模型维度聚合的统计结果。
/// </summary>
public sealed record ModelCallSummary(
    string Model,
    long Calls,
    long SuccessCalls,
    long FailureCalls,
    long InputTokens,
    long OutputTokens,
    double AverageLatencyMs,
    double SuccessRate)
{
    public long TotalTokens => InputTokens + OutputTokens;
}

/// <summary>
/// 按时间范围筛选后的模型调用统计快照：Models 为模型汇总，Calls 为最近明细（按时间倒序）。
/// </summary>
public sealed record ModelCallStatsSnapshot(
    DateTime GeneratedAtUtc,
    IReadOnlyList<ModelCallSummary> Models,
    IReadOnlyList<ModelCallRecord> Calls,
    int MatchedCalls,
    long SuccessCalls,
    long FailureCalls,
    long InputTokens,
    long OutputTokens,
    double AverageLatencyMs,
    double SuccessRate)
{
    public long TotalTokens => InputTokens + OutputTokens;
}

/// <summary>
/// audio.cpp 的音频接口不返回 token 计数时的统一估算器：
/// - 文本 token：CJK/全角字符按 1 字 1 token；连续字母/数字按每 4 个字符约 1 token；其余可见标点按 1 token；
/// - 音频 token：按音频时长 × 25 token/秒（40 ms 一个音频 token）估算。
/// 若响应 JSON 中包含标准 usage 字段（prompt_tokens/completion_tokens 或 input_tokens/output_tokens），优先采用后端返回值。
/// </summary>
public static class ModelCallTokenEstimator
{
    public const double AudioTokensPerSecond = 25.0;

    public static long EstimateTextTokens(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        long tokens = 0;
        var asciiRun = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var value = rune.Value;
            if (IsCjkOrFullWidth(value))
            {
                FlushAsciiRun();
                tokens++;
            }
            else if (Rune.IsWhiteSpace(rune))
            {
                FlushAsciiRun();
            }
            else if (Rune.IsLetterOrDigit(rune))
            {
                asciiRun++;
            }
            else
            {
                FlushAsciiRun();
                tokens++;
            }
        }
        FlushAsciiRun();
        return Math.Max(tokens, 1);

        void FlushAsciiRun()
        {
            if (asciiRun <= 0) return;
            tokens += (asciiRun + 3) / 4;
            asciiRun = 0;
        }
    }

    public static long EstimateAudioTokens(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return 0;
        return (long)Math.Ceiling(seconds * AudioTokensPerSecond);
    }

    public static bool TryParseUsage(JsonElement root, out long inputTokens, out long outputTokens)
    {
        inputTokens = 0;
        outputTokens = 0;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("usage", out var usage)
            || usage.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        var hasInput = TryReadLong(usage, "prompt_tokens", out inputTokens)
                       || TryReadLong(usage, "input_tokens", out inputTokens);
        var hasOutput = TryReadLong(usage, "completion_tokens", out outputTokens)
                        || TryReadLong(usage, "output_tokens", out outputTokens);
        if (!hasInput && !hasOutput && TryReadLong(usage, "total_tokens", out var total))
        {
            outputTokens = Math.Max(0, total);
            hasOutput = true;
        }
        return hasInput || hasOutput;
    }

    private static bool TryReadLong(JsonElement obj, string name, out long value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var property)) return false;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value))
        {
            return value >= 0;
        }
        return false;
    }

    private static bool IsCjkOrFullWidth(int codePoint)
    {
        return codePoint is >= 0x2E80 and <= 0x9FFF
            or >= 0xAC00 and <= 0xD7AF
            or >= 0xF900 and <= 0xFAFF
            or >= 0xFE30 and <= 0xFE4F
            or >= 0xFF00 and <= 0xFFEF
            or >= 0x20000 and <= 0x2FA1F;
    }
}

/// <summary>
/// 模型调用统计服务：
/// - 记录每次 TTS / ASR 模型调用的模型、时间、输入/输出 token、响应耗时与成功/失败；
/// - 支持按 UTC 时间范围查询，并生成模型维度汇总与最近调用明细；
/// - 调用记录不设上限（不按条数或天数裁剪），按本地日期分文件持久化到 %LOCALAPPDATA%\AudioCppDesktop\model-call-stats\yyyy-MM-dd.json。
/// </summary>
public sealed class ModelCallStatsService : IDisposable
{
    public const string EndpointSpeech = "speech";
    public const string EndpointTranscription = "transcription";
    private const string DayFileFormat = "yyyy-MM-dd";

    private readonly object _lock = new();
    private readonly object _ioLock = new();
    private readonly List<ModelCallRecord> _records = [];
    private readonly Dictionary<string, long> _dirtyDayVersions = new(StringComparer.Ordinal);
    private readonly string _storageDirectory;
    private readonly string _legacyFilePath;
    private readonly System.Threading.Timer? _saveTimer;
    private long _nextId = 1;
    private long _dayVersionCounter;
    private bool _resetPending;
    private bool _disposed;

    /// <summary>有新的调用记录时触发（可能来自连接处理线程，订阅方需自行切换到 UI 线程）。</summary>
    public event Action? Updated;

    /// <summary>按天记录文件所在目录（每个本地日期一个 yyyy-MM-dd.json）。</summary>
    public string StorageDirectory => _storageDirectory;

    public ModelCallStatsService(string? storageDirectory = null)
    {
        (_storageDirectory, _legacyFilePath) = ResolveStorageLocation(storageDirectory);
        LoadPersisted();
        _saveTimer = new System.Threading.Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
    }

    private static (string Directory, string LegacyFile) ResolveStorageLocation(string? storagePath)
    {
        if (!string.IsNullOrWhiteSpace(storagePath))
        {
            var trimmed = storagePath.Trim();
            if (trimmed.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var parent = Path.GetDirectoryName(trimmed);
                var dirName = Path.GetFileNameWithoutExtension(trimmed);
                var dir = string.IsNullOrWhiteSpace(parent) ? dirName : Path.Combine(parent, dirName);
                return (dir, trimmed);
            }
            return (trimmed, trimmed + ".json");
        }

        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir)) baseDir = AppContext.BaseDirectory;
        try
        {
            var root = Path.Combine(baseDir, "AudioCppDesktop");
            var dir = Path.Combine(root, "model-call-stats");
            Directory.CreateDirectory(dir);
            return (dir, Path.Combine(root, "model-call-stats.json"));
        }
        catch
        {
            var dir = Path.Combine(Path.GetTempPath(), "AudioCppDesktop-model-call-stats");
            return (dir, dir + ".json");
        }
    }

    private static string GetDayKey(DateTime timestampUtc)
        => timestampUtc.ToLocalTime().ToString(DayFileFormat, CultureInfo.InvariantCulture);

    /// <summary>记录一次模型调用（默认以当前 UTC 时间作为调用时间）。</summary>
    public void Add(
        string? model,
        string? endpoint,
        long inputTokens,
        long outputTokens,
        double latencyMs,
        bool success,
        DateTime? timestampUtc = null)
    {
        var normalizedModel = NormalizeModel(model);
        var normalizedEndpoint = string.IsNullOrWhiteSpace(endpoint)
            ? EndpointSpeech
            : endpoint.Trim().ToLowerInvariant();
        if (inputTokens < 0) inputTokens = 0;
        if (outputTokens < 0) outputTokens = 0;
        if (!double.IsFinite(latencyMs) || latencyMs < 0) latencyMs = 0;
        var timestamp = (timestampUtc ?? DateTime.UtcNow).ToUniversalTime();
        var dayKey = GetDayKey(timestamp);

        lock (_lock)
        {
            if (_disposed) return;
            var record = new ModelCallRecord(
                _nextId++, timestamp, normalizedModel, normalizedEndpoint,
                inputTokens, outputTokens, latencyMs, success);
            _records.Add(record);
            _dirtyDayVersions[dayKey] = ++_dayVersionCounter;
        }
        ScheduleSave();
        Updated?.Invoke();
    }

    /// <summary>
    /// 查询指定 UTC 时间范围 [fromUtc, toUtc) 内的汇总与最近明细；
    /// maxRecentCalls 限制返回的 Calls 条数（汇总统计仍基于全部匹配记录）。
    /// </summary>
    public ModelCallStatsSnapshot Query(DateTime? fromUtc = null, DateTime? toUtc = null, int maxRecentCalls = 300)
    {
        if (maxRecentCalls < 0) maxRecentCalls = 0;
        var from = fromUtc?.ToUniversalTime();
        var to = toUtc?.ToUniversalTime();

        lock (_lock)
        {
            var matched = new List<ModelCallRecord>();
            foreach (var record in _records)
            {
                if (from.HasValue && record.TimestampUtc < from.Value) continue;
                if (to.HasValue && record.TimestampUtc >= to.Value) continue;
                matched.Add(record);
            }

            var groups = new Dictionary<string, ModelGroupAccumulator>(StringComparer.OrdinalIgnoreCase);
            long totalSuccess = 0, totalFailure = 0, totalInput = 0, totalOutput = 0;
            double totalSuccessLatency = 0;

            foreach (var record in matched)
            {
                if (record.Success)
                {
                    totalSuccess++;
                    totalSuccessLatency += record.LatencyMs;
                }
                else
                {
                    totalFailure++;
                }
                totalInput += record.InputTokens;
                totalOutput += record.OutputTokens;

                if (!groups.TryGetValue(record.Model, out var group))
                {
                    group = new ModelGroupAccumulator { Model = record.Model };
                    groups[record.Model] = group;
                }
                group.Calls++;
                if (record.Success)
                {
                    group.SuccessCalls++;
                    group.SuccessLatencyMs += record.LatencyMs;
                }
                else
                {
                    group.FailureCalls++;
                }
                group.InputTokens += record.InputTokens;
                group.OutputTokens += record.OutputTokens;
            }

            var models = groups.Values
                .Select(group => new ModelCallSummary(
                    group.Model,
                    group.Calls,
                    group.SuccessCalls,
                    group.FailureCalls,
                    group.InputTokens,
                    group.OutputTokens,
                    group.SuccessCalls > 0 ? group.SuccessLatencyMs / group.SuccessCalls : 0,
                    group.Calls > 0 ? group.SuccessCalls * 100.0 / group.Calls : 0))
                .OrderByDescending(item => item.Calls)
                .ThenByDescending(item => item.TotalTokens)
                .ThenBy(item => item.Model, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var calls = matched
                .OrderByDescending(record => record.TimestampUtc)
                .ThenByDescending(record => record.Id)
                .Take(maxRecentCalls)
                .ToList();

            var totalCalls = matched.Count;
            var snapshot = new ModelCallStatsSnapshot(
                DateTime.UtcNow,
                models,
                calls,
                totalCalls,
                totalSuccess,
                totalFailure,
                totalInput,
                totalOutput,
                totalSuccess > 0 ? totalSuccessLatency / totalSuccess : 0,
                totalCalls > 0 ? totalSuccess * 100.0 / totalCalls : 0);
            return snapshot;
        }
    }

    /// <summary>
    /// 获取指定模型最近成功的 TTS 调用记录（时间倒序），供生成超时预测器估算下一次耗时。
    /// 仅返回输入/输出 token 与耗时均有效、可用于计算 RTF 的记录。
    /// </summary>
    public IReadOnlyList<ModelCallRecord> GetRecentSuccessfulSpeechCalls(string? model, int maxCount)
    {
        if (maxCount <= 0) return [];
        var normalizedModel = NormalizeModel(model);
        lock (_lock)
        {
            var result = new List<ModelCallRecord>(maxCount);
            for (var i = _records.Count - 1; i >= 0 && result.Count < maxCount; i--)
            {
                var record = _records[i];
                if (!record.Success
                    || !string.Equals(record.Endpoint, EndpointSpeech, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(record.Model, normalizedModel, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (record.InputTokens <= 0 || record.OutputTokens <= 0 || record.LatencyMs <= 0) continue;
                result.Add(record);
            }
            return result;
        }
    }

    /// <summary>清空全部模型调用记录并立即持久化。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _records.Clear();
            _dirtyDayVersions.Clear();
            _resetPending = true;
        }
        SaveNow();
        Updated?.Invoke();
    }

    private static string NormalizeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return "unknown";
        return model.Trim();
    }

    private void LoadPersisted()
    {
        try { Directory.CreateDirectory(_storageDirectory); } catch { }

        var loaded = new List<ModelCallRecord>();
        var hasDailyFiles = false;

        // 读取按天文件（每个本地日期一个 yyyy-MM-dd.json）
        try
        {
            if (Directory.Exists(_storageDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(_storageDirectory, "*.json"))
                {
                    try
                    {
                        var json = File.ReadAllText(file, Encoding.UTF8);
                        var state = JsonSerializer.Deserialize<PersistedDailyFile>(json);
                        if (state?.Calls is null) continue;
                        hasDailyFiles = true;
                        foreach (var item in state.Calls) AppendPersistedCall(loaded, item);
                    }
                    catch
                    {
                        // 单个日期文件损坏时忽略该文件
                    }
                }
            }
        }
        catch
        {
            // 目录无法读取时忽略历史数据
        }

        // 兼容旧版单文件存储：仅在没有按天文件时导入，随后重命名为 .migrated 避免重复导入
        var migrateLegacy = false;
        try
        {
            if (File.Exists(_legacyFilePath))
            {
                if (!hasDailyFiles)
                {
                    var legacyJson = File.ReadAllText(_legacyFilePath, Encoding.UTF8);
                    var legacyState = JsonSerializer.Deserialize<PersistedState>(legacyJson);
                    if (legacyState?.Calls is not null)
                    {
                        foreach (var item in legacyState.Calls) AppendPersistedCall(loaded, item);
                    }
                    migrateLegacy = true;
                }
                else
                {
                    try { File.Move(_legacyFilePath, _legacyFilePath + ".migrated", overwrite: true); } catch { }
                }
            }
        }
        catch
        {
            // 旧文件损坏或无法读取时忽略
        }

        loaded.Sort(static (a, b) =>
        {
            var cmp = a.TimestampUtc.CompareTo(b.TimestampUtc);
            return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
        });

        var dayKeys = new HashSet<string>(StringComparer.Ordinal);
        lock (_lock)
        {
            _records.Clear();
            long nextId = 1;
            foreach (var record in loaded)
            {
                var normalized = record with { Id = nextId++ };
                _records.Add(normalized);
                dayKeys.Add(GetDayKey(normalized.TimestampUtc));
            }
            _nextId = nextId;
            if (migrateLegacy)
            {
                foreach (var dayKey in dayKeys)
                {
                    _dirtyDayVersions[dayKey] = ++_dayVersionCounter;
                }
            }
        }

        if (migrateLegacy)
        {
            SaveNow();
            try { File.Move(_legacyFilePath, _legacyFilePath + ".migrated", overwrite: true); } catch { }
        }
    }

    private static void AppendPersistedCall(List<ModelCallRecord> loaded, PersistedCall item)
    {
        var timestamp = DateTime.SpecifyKind(item.TimestampUtc, DateTimeKind.Utc);
        loaded.Add(new ModelCallRecord(
            0,
            timestamp,
            NormalizeModel(item.Model),
            string.IsNullOrWhiteSpace(item.Endpoint) ? EndpointSpeech : item.Endpoint.Trim().ToLowerInvariant(),
            Math.Max(0, item.InputTokens),
            Math.Max(0, item.OutputTokens),
            double.IsFinite(item.LatencyMs) && item.LatencyMs >= 0 ? item.LatencyMs : 0,
            item.Success));
    }

    private static PersistedCall ToPersistedCall(ModelCallRecord record)
    {
        return new PersistedCall
        {
            Id = record.Id,
            TimestampUtc = record.TimestampUtc,
            Model = record.Model,
            Endpoint = record.Endpoint,
            InputTokens = record.InputTokens,
            OutputTokens = record.OutputTokens,
            LatencyMs = record.LatencyMs,
            Success = record.Success
        };
    }

    private void ScheduleSave()
    {
        try { _saveTimer?.Change(1000, Timeout.Infinite); } catch { }
    }

    private void SaveNow()
    {
        lock (_ioLock)
        {
            bool resetPending;
            lock (_lock) resetPending = _resetPending;
            if (resetPending)
            {
                try
                {
                    if (Directory.Exists(_storageDirectory))
                    {
                        foreach (var file in Directory.EnumerateFiles(_storageDirectory, "*.json"))
                        {
                            try { File.Delete(file); } catch { }
                        }
                    }
                    try { if (File.Exists(_legacyFilePath)) File.Delete(_legacyFilePath); } catch { }
                }
                catch
                {
                    // 清空失败时保留重置标记，等待下次写入重试
                }
                lock (_lock)
                {
                    _resetPending = false;
                }
            }

            var pending = new Dictionary<string, (long Version, List<PersistedCall> Calls)>(StringComparer.Ordinal);
            lock (_lock)
            {
                if (_dirtyDayVersions.Count == 0) return;
                foreach (var (dayKey, version) in _dirtyDayVersions)
                {
                    var dayCalls = _records
                        .Where(record => string.Equals(GetDayKey(record.TimestampUtc), dayKey, StringComparison.Ordinal))
                        .Select(ToPersistedCall)
                        .ToList();
                    pending[dayKey] = (version, dayCalls);
                }
            }

            var writtenKeys = new List<string>();
            try
            {
                Directory.CreateDirectory(_storageDirectory);
                foreach (var (dayKey, entry) in pending)
                {
                    var snapshot = new PersistedDailyFile
                    {
                        Version = 2,
                        Date = dayKey,
                        Calls = entry.Calls
                    };
                    var json = JsonSerializer.Serialize(snapshot, JsonFileStorage.Indented);
                    var path = Path.Combine(_storageDirectory, dayKey + ".json");
                    JsonFileStorage.WriteAtomic(path, json);
                    writtenKeys.Add(dayKey);
                }
            }
            catch
            {
                // 持久化失败不应影响实时统计；未成功写入的日期保留脏标记
                return;
            }

            lock (_lock)
            {
                foreach (var dayKey in writtenKeys)
                {
                    if (_dirtyDayVersions.TryGetValue(dayKey, out var currentVersion)
                        && currentVersion == pending[dayKey].Version)
                    {
                        _dirtyDayVersions.Remove(dayKey);
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        bool shouldDispose;
        lock (_lock)
        {
            shouldDispose = !_disposed;
            _disposed = true;
        }
        if (!shouldDispose) return;
        try { _saveTimer?.Dispose(); } catch { }
        SaveNow();
    }

    private sealed class ModelGroupAccumulator
    {
        public string Model = string.Empty;
        public long Calls;
        public long SuccessCalls;
        public long FailureCalls;
        public long InputTokens;
        public long OutputTokens;
        public double SuccessLatencyMs;
    }

    private sealed class PersistedState
    {
        public int Version { get; set; }
        public List<PersistedCall> Calls { get; set; } = [];
    }

    private sealed class PersistedDailyFile
    {
        public int Version { get; set; }
        public string Date { get; set; } = string.Empty;
        public List<PersistedCall> Calls { get; set; } = [];
    }

    private sealed class PersistedCall
    {
        public long Id { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string Model { get; set; } = string.Empty;
        public string Endpoint { get; set; } = EndpointSpeech;
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public double LatencyMs { get; set; }
        public bool Success { get; set; }
    }
}

/// <summary>
/// 从完整 WAV 字节中解析音频时长（供桌面端 ASR 调用直接统计输入音频 token）。
/// </summary>
public static class WavDurationInspector
{
    public static bool TryGetDurationSeconds(byte[] wavData, out double seconds)
    {
        seconds = 0;
        if (wavData.Length < 12
            || wavData[0] != 'R' || wavData[1] != 'I' || wavData[2] != 'F' || wavData[3] != 'F'
            || wavData[8] != 'W' || wavData[9] != 'A' || wavData[10] != 'V' || wavData[11] != 'E')
        {
            return false;
        }

        var pos = 12;
        var byteRate = 0;
        while (pos + 8 <= wavData.Length)
        {
            var chunkId = Encoding.ASCII.GetString(wavData, pos, 4);
            var chunkSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(wavData.AsSpan(pos + 4, 4));
            var dataStart = pos + 8;
            if (chunkId == "fmt " && chunkSize >= 16 && dataStart + 16 <= wavData.Length)
            {
                var sampleRate = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(wavData.AsSpan(dataStart + 4, 4));
                byteRate = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(wavData.AsSpan(dataStart + 8, 4));
                if (byteRate <= 0)
                {
                    var blockAlign = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(wavData.AsSpan(dataStart + 12, 2));
                    byteRate = (int)(sampleRate * blockAlign);
                }
            }
            else if (chunkId == "data")
            {
                if (byteRate <= 0) return false;
                long dataSize = chunkSize;
                if (dataSize == 0 || dataSize == uint.MaxValue || dataStart + dataSize > wavData.Length)
                {
                    dataSize = wavData.Length - dataStart;
                }
                if (dataSize <= 0) return false;
                seconds = dataSize / (double)byteRate;
                return true;
            }

            var advance = (long)chunkSize + (chunkSize & 1);
            if (advance <= 0 || dataStart + advance > wavData.Length) break;
            pos = (int)(dataStart + advance);
        }
        return false;
    }
}
