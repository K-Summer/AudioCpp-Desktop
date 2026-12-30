using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AudioCppDesktop.Services;

/// <summary>
/// 设备用量统计快照（不可变）：包含本次运行的设备列表与最近 N 天的每日汇总。
/// </summary>
public sealed record DeviceUsageSnapshot(
    DateTime GeneratedAtUtc,
    int TotalDevices,
    int OnlineDevices,
    long TotalSuccessCalls,
    long TotalFailureCalls,
    long TotalWavCalls,
    long TotalMp3Calls,
    long TotalOtherCalls,
    double TotalAudioSeconds,
    double TotalGenerationMs,
    long TotalReceivedBytes,
    long TotalSentBytes,
    int TotalCallsPerMinute,
    IReadOnlyList<DeviceUsageItem> Devices,
    IReadOnlyList<DailyUsageItem> Days);

/// <summary>
/// 单台设备（按客户端 IP 归并）本次运行的使用数据。
/// </summary>
public sealed record DeviceUsageItem(
    string DeviceId,
    bool IsOnline,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    long SuccessCalls,
    long FailureCalls,
    long WavCalls,
    long Mp3Calls,
    long OtherCalls,
    double AudioSeconds,
    double GenerationMs,
    long ReceivedBytes,
    long SentBytes,
    int CallsPerMinute)
{
    public double AverageGenerationMs => SuccessCalls > 0 ? GenerationMs / SuccessCalls : 0;
    public double WavShare => SuccessCalls > 0 ? (double)WavCalls / SuccessCalls : 0;
    public double Mp3Share => SuccessCalls > 0 ? (double)Mp3Calls / SuccessCalls : 0;
}

/// <summary>
/// 某一天的每日汇总（持久化，按本地日期滚动保留）。
/// </summary>
public sealed record DailyUsageItem(
    string DateKey,
    long SuccessCalls,
    long FailureCalls,
    long WavCalls,
    long Mp3Calls,
    long OtherCalls,
    double AudioSeconds,
    double GenerationMs,
    long ReceivedBytes,
    long SentBytes);

/// <summary>
/// 单台设备的一条调用历史记录（不可变）：包含调用时间、类型、端点、结果与耗时等关键信息。
/// </summary>
public sealed record DeviceCallRecord(
    long Id,
    DateTime TimestampUtc,
    string DeviceId,
    string CallType,
    string Endpoint,
    bool Success,
    string? Model,
    string? Format,
    double LatencyMs,
    double AudioSeconds,
    long FileSizeBytes,
    int StatusCode,
    string? Error);

/// <summary>
/// 设备调用历史的分页查询结果。
/// </summary>
public sealed record DeviceCallPage(
    string DeviceId,
    IReadOnlyList<DeviceCallRecord> Items,
    int Total,
    int Offset,
    int Limit,
    bool HasMore);

/// <summary>
/// 已连接设备用量统计服务：
/// - 按客户端 IP 归并设备，最近 5 分钟内有请求视为在线，设备列表保留本次运行历史；
/// - 仅成功 /v1/audio/speech 请求计入调用次数、音频时长、生成耗时与 WAV/MP3 占比，失败请求单独计数；
/// - 记录每台设备的完整调用历史（TTS / ASR / 其他请求的时间、类型、结果、耗时、音频时长、错误原因等），
///   支持按时间升序/降序分页查询；
/// - 接收/发送用量为网关与设备之间的 HTTP 双向字节数（包含非 TTS 请求与错误响应）；
/// - 每日汇总按本地日期滚动保留最近 7 天，调用历史与每日汇总一起持久化到 %LOCALAPPDATA%\AudioCppDesktop\device-usage.json。
/// </summary>
public sealed class DeviceUsageService : IDisposable
{
    public const int DefaultRetentionDays = 7;
    public const int DefaultCallPageSize = 50;
    public const int MaxCallPageSize = 500;
    public const string CallTypeSpeech = "speech";
    public const string CallTypeTranscription = "transcription";
    public const string CallTypeOther = "other";
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FrequencyWindow = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private const string DateKeyFormat = "yyyy-MM-dd";
    private const string EndpointSpeech = "/v1/audio/speech";
    private const string EndpointTranscription = "/v1/audio/transcriptions";

    private readonly object _lock = new();
    private readonly object _ioLock = new();
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DailyState> _daily = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeviceCallRecord>> _calls = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _storagePath;
    private readonly int _retentionDays;
    private readonly System.Threading.Timer? _saveTimer;
    private long _callIdCounter;
    private bool _disposed;

    /// <summary>任意设备数据发生变化时触发（可能来自连接处理线程，订阅方需自行切换到 UI 线程）。</summary>
    public event Action? Updated;

    public string StoragePath => _storagePath;
    public int RetentionDays => _retentionDays;

    public DeviceUsageService(string? storagePath = null, int retentionDays = DefaultRetentionDays)
    {
        _retentionDays = retentionDays >= 1 ? retentionDays : DefaultRetentionDays;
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
            return Path.Combine(dir, "device-usage.json");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "AudioCppDesktop-device-usage.json");
        }
    }

    /// <summary>记录一次连接双向流量：receivedBytes 为设备→网关，sentBytes 为网关→设备。</summary>
    public void RecordTraffic(string? deviceIp, long receivedBytes, long sentBytes)
    {
        var ip = NormalizeDeviceId(deviceIp);
        if (ip is null) return;
        if (receivedBytes <= 0 && sentBytes <= 0) return;

        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_disposed) return;
            var device = GetOrCreateDevice(ip, now);
            device.LastSeenUtc = now;
            if (receivedBytes > 0) device.ReceivedBytes += receivedBytes;
            if (sentBytes > 0) device.SentBytes += sentBytes;
            var day = GetOrCreateDaily(GetLocalDateKey(now));
            if (receivedBytes > 0) day.ReceivedBytes += receivedBytes;
            if (sentBytes > 0) day.SentBytes += sentBytes;
        }
        ScheduleSave();
        Updated?.Invoke();
    }

    /// <summary>记录一次成功的 /v1/audio/speech 请求（含音频时长、生成耗时与生成文件大小）。</summary>
    public void RecordTtsSuccess(
        string? deviceIp, string? format, double audioSeconds, double generationMs, string? model = null,
        long fileSizeBytes = 0)
    {
        var ip = NormalizeDeviceId(deviceIp);
        if (ip is null) return;
        if (!double.IsFinite(audioSeconds) || audioSeconds < 0) audioSeconds = 0;
        if (!double.IsFinite(generationMs) || generationMs < 0) generationMs = 0;
        if (fileSizeBytes < 0) fileSizeBytes = 0;

        var now = DateTime.UtcNow;
        var normalizedFormat = string.IsNullOrWhiteSpace(format)
            ? MediaConverter.WavFormat
            : format.Trim().ToLowerInvariant();
        var isMp3 = normalizedFormat == MediaConverter.Mp3Format;
        var isWav = normalizedFormat == MediaConverter.WavFormat;

        lock (_lock)
        {
            if (_disposed) return;
            var device = GetOrCreateDevice(ip, now);
            device.LastSeenUtc = now;
            device.SuccessCalls++;
            if (isMp3) device.Mp3Calls++;
            else if (isWav) device.WavCalls++;
            else device.OtherCalls++;
            device.AudioSeconds += audioSeconds;
            device.GenerationMs += generationMs;
            device.RecentSuccessTicks.Enqueue(now.Ticks);
            PruneFrequency(device, now);
            var day = GetOrCreateDaily(GetLocalDateKey(now));
            day.SuccessCalls++;
            if (isMp3) day.Mp3Calls++;
            else if (isWav) day.WavCalls++;
            else day.OtherCalls++;
            day.AudioSeconds += audioSeconds;
            day.GenerationMs += generationMs;
            AppendCallLocked(ip, now, CallTypeSpeech, EndpointSpeech, success: true,
                model, normalizedFormat, generationMs, audioSeconds, fileSizeBytes, 200, null);
        }
        ScheduleSave();
        Updated?.Invoke();
    }

    /// <summary>记录一次失败的 TTS 请求（HTTP 非 2xx 或网关/转码错误），失败请求单独计数。</summary>
    public void RecordTtsFailure(
        string? deviceIp, string? error = null, int statusCode = 0, string? model = null,
        string? format = null, double latencyMs = 0)
    {
        var ip = NormalizeDeviceId(deviceIp);
        if (ip is null) return;
        if (!double.IsFinite(latencyMs) || latencyMs < 0) latencyMs = 0;

        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_disposed) return;
            var device = GetOrCreateDevice(ip, now);
            device.LastSeenUtc = now;
            device.FailureCalls++;
            var day = GetOrCreateDaily(GetLocalDateKey(now));
            day.FailureCalls++;
            AppendCallLocked(ip, now, CallTypeSpeech, EndpointSpeech, success: false,
                model, format, latencyMs, 0, 0, statusCode, error);
        }
        ScheduleSave();
        Updated?.Invoke();
    }

    /// <summary>记录一次成功的 /v1/audio/transcriptions 请求（仅计入调用历史，不计入 TTS 用量计数）。</summary>
    public void RecordTranscriptionSuccess(
        string? deviceIp, double audioSeconds, double latencyMs, string? model = null, int statusCode = 200)
    {
        var ip = NormalizeDeviceId(deviceIp);
        if (ip is null) return;
        if (!double.IsFinite(audioSeconds) || audioSeconds < 0) audioSeconds = 0;
        if (!double.IsFinite(latencyMs) || latencyMs < 0) latencyMs = 0;

        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_disposed) return;
            var device = GetOrCreateDevice(ip, now);
            device.LastSeenUtc = now;
            AppendCallLocked(ip, now, CallTypeTranscription, EndpointTranscription, success: true,
                model, null, latencyMs, audioSeconds, 0, statusCode, null);
        }
        ScheduleSave();
        Updated?.Invoke();
    }

    /// <summary>记录一次失败的 /v1/audio/transcriptions 请求（仅计入调用历史）。</summary>
    public void RecordTranscriptionFailure(
        string? deviceIp, string? error = null, int statusCode = 0, string? model = null, double latencyMs = 0)
    {
        var ip = NormalizeDeviceId(deviceIp);
        if (ip is null) return;
        if (!double.IsFinite(latencyMs) || latencyMs < 0) latencyMs = 0;

        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_disposed) return;
            var device = GetOrCreateDevice(ip, now);
            device.LastSeenUtc = now;
            AppendCallLocked(ip, now, CallTypeTranscription, EndpointTranscription, success: false,
                model, null, latencyMs, 0, 0, statusCode, error);
        }
        ScheduleSave();
        Updated?.Invoke();
    }

    /// <summary>记录一次其他 HTTP 请求（非 speech / transcriptions），仅写入调用历史。</summary>
    public void RecordOtherCall(
        string? deviceIp, string? endpoint, bool success, int statusCode, double latencyMs, string? error = null)
    {
        var ip = NormalizeDeviceId(deviceIp);
        if (ip is null) return;
        if (!double.IsFinite(latencyMs) || latencyMs < 0) latencyMs = 0;
        endpoint ??= "/";
        var queryIndex = endpoint.IndexOf('?');
        if (queryIndex >= 0) endpoint = endpoint[..queryIndex];
        var normalizedEndpoint = string.IsNullOrWhiteSpace(endpoint) ? "/" : endpoint.Trim();

        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_disposed) return;
            var device = GetOrCreateDevice(ip, now);
            device.LastSeenUtc = now;
            AppendCallLocked(ip, now, CallTypeOther, normalizedEndpoint, success,
                null, null, latencyMs, 0, 0, statusCode, error);
        }
        ScheduleSave();
        Updated?.Invoke();
    }

    /// <summary>
    /// 按设备分页查询调用历史：descending=true 为最新在前，false 为最早在前。
    /// 同一设备内按时间排序（时间相同按写入顺序），切换设备时仅返回该设备自己的记录。
    /// </summary>
    public DeviceCallPage QueryDeviceCalls(
        string? deviceId, int offset = 0, int limit = DefaultCallPageSize, bool descending = true)
    {
        var ip = NormalizeDeviceId(deviceId);
        if (ip is null)
        {
            return new DeviceCallPage(string.Empty, [], 0, 0, 0, false);
        }
        offset = Math.Max(0, offset);
        limit = limit <= 0 ? DefaultCallPageSize : Math.Min(limit, MaxCallPageSize);

        lock (_lock)
        {
            if (!_calls.TryGetValue(ip, out var calls) || calls.Count == 0)
            {
                return new DeviceCallPage(ip, [], 0, offset, limit, false);
            }
            var total = calls.Count;
            var count = Math.Clamp(total - offset, 0, limit);
            var items = new DeviceCallRecord[count];
            for (var i = 0; i < count; i++)
            {
                var index = descending ? total - 1 - (offset + i) : offset + i;
                items[i] = calls[index];
            }
            return new DeviceCallPage(ip, items, total, offset, limit, offset + count < total);
        }
    }

    /// <summary>向指定设备的调用历史追加一条记录（调用方需持有 _lock）。</summary>
    private void AppendCallLocked(
        string deviceId, DateTime nowUtc, string callType, string endpoint, bool success,
        string? model, string? format, double latencyMs, double audioSeconds, long fileSizeBytes,
        int statusCode, string? error)
    {
        if (!_calls.TryGetValue(deviceId, out var calls))
        {
            calls = [];
            _calls[deviceId] = calls;
        }
        // 保持按时间升序：系统时钟回拨时沿用上一条记录的时间，配合递增 Id 维持稳定排序
        if (calls.Count > 0 && nowUtc < calls[^1].TimestampUtc)
        {
            nowUtc = calls[^1].TimestampUtc;
        }
        calls.Add(new DeviceCallRecord(
            ++_callIdCounter,
            nowUtc,
            deviceId,
            callType,
            endpoint,
            success,
            string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            string.IsNullOrWhiteSpace(format) ? null : format.Trim().ToLowerInvariant(),
            double.IsFinite(latencyMs) && latencyMs > 0 ? latencyMs : 0,
            double.IsFinite(audioSeconds) && audioSeconds > 0 ? audioSeconds : 0,
            fileSizeBytes > 0 ? fileSizeBytes : 0,
            statusCode,
            string.IsNullOrWhiteSpace(error) ? null : error.Trim()));
    }

    /// <summary>获取当前快照；设备列表按在线优先、调用频率/成功次数/最近活跃排序。</summary>
    public DeviceUsageSnapshot GetSnapshot(DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var nowTicks = now.Ticks;
        var frequencyTicks = FrequencyWindow.Ticks;
        var onlineTicks = OnlineWindow.Ticks;

        lock (_lock)
        {
            var devices = new List<DeviceUsageItem>(_devices.Count);
            long totalSuccess = 0, totalFailure = 0, totalWav = 0, totalMp3 = 0, totalOther = 0;
            double totalAudio = 0, totalGeneration = 0;
            long totalReceived = 0, totalSent = 0;
            int online = 0, totalFrequency = 0;

            foreach (var device in _devices.Values)
            {
                while (device.RecentSuccessTicks.Count > 0
                       && nowTicks - device.RecentSuccessTicks.Peek() > frequencyTicks)
                {
                    device.RecentSuccessTicks.Dequeue();
                }
                var callsPerMinute = device.RecentSuccessTicks.Count;
                var isOnline = nowTicks - device.LastSeenUtc.Ticks <= onlineTicks;
                if (isOnline) online++;
                totalFrequency += callsPerMinute;
                totalSuccess += device.SuccessCalls;
                totalFailure += device.FailureCalls;
                totalWav += device.WavCalls;
                totalMp3 += device.Mp3Calls;
                totalOther += device.OtherCalls;
                totalAudio += device.AudioSeconds;
                totalGeneration += device.GenerationMs;
                totalReceived += device.ReceivedBytes;
                totalSent += device.SentBytes;
                devices.Add(new DeviceUsageItem(
                    device.DeviceId,
                    isOnline,
                    device.FirstSeenUtc,
                    device.LastSeenUtc,
                    device.SuccessCalls,
                    device.FailureCalls,
                    device.WavCalls,
                    device.Mp3Calls,
                    device.OtherCalls,
                    device.AudioSeconds,
                    device.GenerationMs,
                    device.ReceivedBytes,
                    device.SentBytes,
                    callsPerMinute));
            }

            devices.Sort(static (a, b) =>
            {
                var cmp = b.IsOnline.CompareTo(a.IsOnline);
                if (cmp != 0) return cmp;
                cmp = b.CallsPerMinute.CompareTo(a.CallsPerMinute);
                if (cmp != 0) return cmp;
                cmp = b.SuccessCalls.CompareTo(a.SuccessCalls);
                if (cmp != 0) return cmp;
                cmp = b.LastSeenUtc.CompareTo(a.LastSeenUtc);
                if (cmp != 0) return cmp;
                return StringComparer.OrdinalIgnoreCase.Compare(a.DeviceId, b.DeviceId);
            });

            // 最近 N 天（含今日）：没有记录的日期补零，便于展示连续趋势
            var localToday = now.ToLocalTime().Date;
            var days = new List<DailyUsageItem>(_retentionDays);
            for (var i = 0; i < _retentionDays; i++)
            {
                var dateKey = localToday.AddDays(-i).ToString(DateKeyFormat, CultureInfo.InvariantCulture);
                if (_daily.TryGetValue(dateKey, out var day))
                {
                    days.Add(new DailyUsageItem(
                        dateKey, day.SuccessCalls, day.FailureCalls, day.WavCalls, day.Mp3Calls,
                        day.OtherCalls, day.AudioSeconds, day.GenerationMs, day.ReceivedBytes, day.SentBytes));
                }
                else
                {
                    days.Add(new DailyUsageItem(dateKey, 0, 0, 0, 0, 0, 0, 0, 0, 0));
                }
            }

            return new DeviceUsageSnapshot(
                now, _devices.Count, online,
                totalSuccess, totalFailure, totalWav, totalMp3, totalOther,
                totalAudio, totalGeneration, totalReceived, totalSent, totalFrequency,
                devices, days);
        }
    }

    /// <summary>清空本次运行的设备记录、调用历史与全部每日汇总，并立即持久化。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _devices.Clear();
            _daily.Clear();
            _calls.Clear();
        }
        SaveNow();
        Updated?.Invoke();
    }

    private static string? NormalizeDeviceId(string? deviceIp)
    {
        if (string.IsNullOrWhiteSpace(deviceIp)) return null;
        return deviceIp.Trim();
    }

    private static string GetLocalDateKey(DateTime utcNow)
        => utcNow.ToLocalTime().ToString(DateKeyFormat, CultureInfo.InvariantCulture);

    private DeviceState GetOrCreateDevice(string deviceId, DateTime nowUtc)
    {
        if (!_devices.TryGetValue(deviceId, out var device))
        {
            device = new DeviceState { DeviceId = deviceId, FirstSeenUtc = nowUtc, LastSeenUtc = nowUtc };
            _devices[deviceId] = device;
        }
        return device;
    }

    private DailyState GetOrCreateDaily(string dateKey)
    {
        if (!_daily.TryGetValue(dateKey, out var day))
        {
            day = new DailyState();
            _daily[dateKey] = day;
        }
        return day;
    }

    private static void PruneFrequency(DeviceState device, DateTime nowUtc)
    {
        var cutoff = nowUtc.Ticks - FrequencyWindow.Ticks;
        while (device.RecentSuccessTicks.Count > 0 && device.RecentSuccessTicks.Peek() < cutoff)
        {
            device.RecentSuccessTicks.Dequeue();
        }
    }

    private void LoadPersisted()
    {
        try
        {
            if (!File.Exists(_storagePath)) return;
            var json = File.ReadAllText(_storagePath, Encoding.UTF8);
            var state = JsonSerializer.Deserialize<PersistedState>(json);
            if (state is null) return;

            if (state.Days is not null)
            {
                var today = DateTime.Today;
                var cutoff = today.AddDays(-(_retentionDays - 1));
                foreach (var item in state.Days)
                {
                    if (string.IsNullOrWhiteSpace(item.Date)) continue;
                    if (!DateTime.TryParseExact(item.Date, DateKeyFormat, CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var date)) continue;
                    if (date < cutoff || date > today) continue;
                    _daily[item.Date] = new DailyState
                    {
                        SuccessCalls = item.SuccessCalls,
                        FailureCalls = item.FailureCalls,
                        WavCalls = item.WavCalls,
                        Mp3Calls = item.Mp3Calls,
                        OtherCalls = item.OtherCalls,
                        AudioSeconds = item.AudioSeconds,
                        GenerationMs = item.GenerationMs,
                        ReceivedBytes = item.ReceivedBytes,
                        SentBytes = item.SentBytes
                    };
                }
            }

            // 兼容旧版本统计文件（没有 Calls 字段）：只加载每日汇总，调用历史为空
            if (state.Calls is { Count: > 0 })
            {
                var loaded = new List<DeviceCallRecord>(state.Calls.Count);
                foreach (var item in state.Calls)
                {
                    var deviceId = NormalizeDeviceId(item.DeviceId);
                    if (deviceId is null) continue;
                    if (string.IsNullOrWhiteSpace(item.CallType)) continue;
                    if (item.TimestampUtc == default) continue;
                    var timestampUtc = item.TimestampUtc.Kind switch
                    {
                        DateTimeKind.Utc => item.TimestampUtc,
                        DateTimeKind.Local => item.TimestampUtc.ToUniversalTime(),
                        _ => DateTime.SpecifyKind(item.TimestampUtc, DateTimeKind.Utc)
                    };
                    loaded.Add(new DeviceCallRecord(
                        item.Id > 0 ? item.Id : long.MaxValue,
                        timestampUtc,
                        deviceId,
                        item.CallType.Trim(),
                        string.IsNullOrWhiteSpace(item.Endpoint) ? "/" : item.Endpoint.Trim(),
                        item.Success,
                        string.IsNullOrWhiteSpace(item.Model) ? null : item.Model.Trim(),
                        string.IsNullOrWhiteSpace(item.Format) ? null : item.Format.Trim().ToLowerInvariant(),
                        double.IsFinite(item.LatencyMs) && item.LatencyMs > 0 ? item.LatencyMs : 0,
                        double.IsFinite(item.AudioSeconds) && item.AudioSeconds > 0 ? item.AudioSeconds : 0,
                        item.FileSizeBytes > 0 ? item.FileSizeBytes : 0,
                        item.StatusCode,
                        string.IsNullOrWhiteSpace(item.Error) ? null : item.Error.Trim()));
                }
                // 按时间（同时间按原 Id）全局排序后重建连续 Id，保证各设备内部时间有序且 Id 唯一
                loaded.Sort(static (a, b) =>
                {
                    var cmp = a.TimestampUtc.CompareTo(b.TimestampUtc);
                    return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
                });
                long nextId = 0;
                foreach (var record in loaded)
                {
                    var normalized = record with { Id = ++nextId };
                    if (!_calls.TryGetValue(normalized.DeviceId, out var list))
                    {
                        list = [];
                        _calls[normalized.DeviceId] = list;
                    }
                    list.Add(normalized);
                }
                _callIdCounter = nextId;
            }
        }
        catch
        {
            // 统计文件损坏或无法读取时忽略历史数据，不影响本次运行统计
            _daily.Clear();
            _calls.Clear();
            _callIdCounter = 0;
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
                var today = DateTime.Today;
                var cutoff = today.AddDays(-(_retentionDays - 1));
                var expired = _daily.Keys
                    .Where(key => DateTime.TryParseExact(key, DateKeyFormat, CultureInfo.InvariantCulture,
                                      DateTimeStyles.None, out var date)
                                  && (date < cutoff || date > today))
                    .ToList();
                foreach (var key in expired) _daily.Remove(key);

                snapshot = new PersistedState
                {
                    Version = 2,
                    RetentionDays = _retentionDays,
                    Days = [.. _daily
                        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => new PersistedDay
                        {
                            Date = kv.Key,
                            SuccessCalls = kv.Value.SuccessCalls,
                            FailureCalls = kv.Value.FailureCalls,
                            WavCalls = kv.Value.WavCalls,
                            Mp3Calls = kv.Value.Mp3Calls,
                            OtherCalls = kv.Value.OtherCalls,
                            AudioSeconds = kv.Value.AudioSeconds,
                            GenerationMs = kv.Value.GenerationMs,
                            ReceivedBytes = kv.Value.ReceivedBytes,
                            SentBytes = kv.Value.SentBytes
                        })],
                    Calls = [.. _calls
                        .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                        .SelectMany(kv => kv.Value)
                        .Select(call => new PersistedCall
                        {
                            Id = call.Id,
                            TimestampUtc = call.TimestampUtc,
                            DeviceId = call.DeviceId,
                            CallType = call.CallType,
                            Endpoint = call.Endpoint,
                            Success = call.Success,
                            Model = call.Model,
                            Format = call.Format,
                            LatencyMs = call.LatencyMs,
                            AudioSeconds = call.AudioSeconds,
                            FileSizeBytes = call.FileSizeBytes,
                            StatusCode = call.StatusCode,
                            Error = call.Error
                        })]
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

    private sealed class DeviceState
    {
        public string DeviceId = string.Empty;
        public DateTime FirstSeenUtc;
        public DateTime LastSeenUtc;
        public long SuccessCalls;
        public long FailureCalls;
        public long WavCalls;
        public long Mp3Calls;
        public long OtherCalls;
        public double AudioSeconds;
        public double GenerationMs;
        public long ReceivedBytes;
        public long SentBytes;
        public readonly Queue<long> RecentSuccessTicks = new();
    }

    private sealed class DailyState
    {
        public long SuccessCalls;
        public long FailureCalls;
        public long WavCalls;
        public long Mp3Calls;
        public long OtherCalls;
        public double AudioSeconds;
        public double GenerationMs;
        public long ReceivedBytes;
        public long SentBytes;
    }

    private sealed class PersistedState
    {
        public int Version { get; set; }
        public int RetentionDays { get; set; }
        public List<PersistedDay> Days { get; set; } = [];
        public List<PersistedCall> Calls { get; set; } = [];
    }

    private sealed class PersistedCall
    {
        public long Id { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string DeviceId { get; set; } = string.Empty;
        public string CallType { get; set; } = string.Empty;
        public string Endpoint { get; set; } = string.Empty;
        public bool Success { get; set; }
        public string? Model { get; set; }
        public string? Format { get; set; }
        public double LatencyMs { get; set; }
        public double AudioSeconds { get; set; }
        public long FileSizeBytes { get; set; }
        public int StatusCode { get; set; }
        public string? Error { get; set; }
    }

    private sealed class PersistedDay
    {
        public string Date { get; set; } = string.Empty;
        public long SuccessCalls { get; set; }
        public long FailureCalls { get; set; }
        public long WavCalls { get; set; }
        public long Mp3Calls { get; set; }
        public long OtherCalls { get; set; }
        public double AudioSeconds { get; set; }
        public double GenerationMs { get; set; }
        public long ReceivedBytes { get; set; }
        public long SentBytes { get; set; }
    }
}
