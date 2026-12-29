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
/// - 保留最近 30 天、最多 5000 条记录，持久化到 %LOCALAPPDATA%\AudioCppDesktop\model-call-stats.json。
/// </summary>
public sealed class ModelCallStatsService : IDisposable
{
    public const int DefaultRetentionDays = 30;
    public const int DefaultMaxRecords = 5000;
    public const string EndpointSpeech = "speech";
    public const string EndpointTranscription = "transcription";
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly object _ioLock = new();
    private readonly List<ModelCallRecord> _records = [];
    private readonly string _storagePath;
    private readonly int _retentionDays;
    private readonly int _maxRecords;
    private readonly System.Threading.Timer? _saveTimer;
    private long _nextId = 1;
    private bool _disposed;

    /// <summary>有新的调用记录时触发（可能来自连接处理线程，订阅方需自行切换到 UI 线程）。</summary>
    public event Action? Updated;

    public string StoragePath => _storagePath;
    public int RetentionDays => _retentionDays;
    public int MaxRecords => _maxRecords;

    public ModelCallStatsService(
        string? storagePath = null,
        int retentionDays = DefaultRetentionDays,
        int maxRecords = DefaultMaxRecords)
    {
        _retentionDays = retentionDays >= 1 ? retentionDays : DefaultRetentionDays;
        _maxRecords = maxRecords >= 100 ? maxRecords : DefaultMaxRecords;
        _storagePath = string.IsNullOrWhiteSpace(storagePath) ? ResolveDefaultStoragePath() : storagePath;
        LoadPersisted();
        _saveTimer = new System.Threading.Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
    }

    private static string ResolveDefaultStoragePath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir)) baseDir = AppContext.BaseDirectory;
        try
        {
            var dir = Path.Combine(baseDir, "AudioCppDesktop");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "model-call-stats.json");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "AudioCppDesktop-model-call-stats.json");
        }
    }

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

        lock (_lock)
        {
            if (_disposed) return;
            var record = new ModelCallRecord(
                _nextId++, timestamp, normalizedModel, normalizedEndpoint,
                inputTokens, outputTokens, latencyMs, success);
            _records.Add(record);
            PruneLocked(DateTime.UtcNow);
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

    /// <summary>清空全部模型调用记录并立即持久化。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _records.Clear();
        }
        SaveNow();
        Updated?.Invoke();
    }

    private static string NormalizeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return "unknown";
        return model.Trim();
    }

    private void PruneLocked(DateTime nowUtc)
    {
        var cutoff = nowUtc.AddDays(-_retentionDays);
        if (_records.Count > 0)
        {
            _records.RemoveAll(record => record.TimestampUtc < cutoff);
        }
        if (_records.Count > _maxRecords)
        {
            _records.RemoveRange(0, _records.Count - _maxRecords);
        }
    }

    private void LoadPersisted()
    {
        try
        {
            if (!File.Exists(_storagePath)) return;
            var json = File.ReadAllText(_storagePath, Encoding.UTF8);
            var state = JsonSerializer.Deserialize<PersistedState>(json);
            if (state?.Calls is null || state.Calls.Count == 0) return;

            var now = DateTime.UtcNow;
            var cutoff = now.AddDays(-_retentionDays);
            var loaded = new List<ModelCallRecord>();
            long maxId = 0;
            foreach (var item in state.Calls)
            {
                var timestamp = DateTime.SpecifyKind(item.TimestampUtc, DateTimeKind.Utc);
                if (timestamp < cutoff) continue;
                var id = item.Id > 0 ? item.Id : maxId + 1;
                maxId = Math.Max(maxId, id);
                loaded.Add(new ModelCallRecord(
                    id,
                    timestamp,
                    NormalizeModel(item.Model),
                    string.IsNullOrWhiteSpace(item.Endpoint) ? EndpointSpeech : item.Endpoint.Trim().ToLowerInvariant(),
                    Math.Max(0, item.InputTokens),
                    Math.Max(0, item.OutputTokens),
                    double.IsFinite(item.LatencyMs) && item.LatencyMs >= 0 ? item.LatencyMs : 0,
                    item.Success));
            }
            loaded.Sort(static (a, b) =>
            {
                var cmp = a.TimestampUtc.CompareTo(b.TimestampUtc);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
            if (loaded.Count > _maxRecords)
            {
                loaded.RemoveRange(0, loaded.Count - _maxRecords);
            }
            _records.AddRange(loaded);
            _nextId = maxId + 1;
        }
        catch
        {
            // 统计文件损坏或无法读取时忽略历史数据
            _records.Clear();
            _nextId = 1;
        }
    }

    private void ScheduleSave()
    {
        try { _saveTimer?.Change(1000, Timeout.Infinite); } catch { }
    }

    private void SaveNow()
    {
        lock (_ioLock)
        {
            PersistedState snapshot;
            lock (_lock)
            {
                PruneLocked(DateTime.UtcNow);
                snapshot = new PersistedState
                {
                    Version = 1,
                    Calls = _records.Select(record => new PersistedCall
                    {
                        Id = record.Id,
                        TimestampUtc = record.TimestampUtc,
                        Model = record.Model,
                        Endpoint = record.Endpoint,
                        InputTokens = record.InputTokens,
                        OutputTokens = record.OutputTokens,
                        LatencyMs = record.LatencyMs,
                        Success = record.Success
                    }).ToList()
                };
            }

            try
            {
                var directory = Path.GetDirectoryName(_storagePath);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                var json = JsonSerializer.Serialize(snapshot, IndentedJsonOptions);
                var tempPath = _storagePath + ".tmp";
                File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, _storagePath, overwrite: true);
            }
            catch
            {
                // 持久化失败不应影响实时统计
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
