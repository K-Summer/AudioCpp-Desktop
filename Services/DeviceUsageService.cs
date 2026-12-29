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
/// 已连接设备用量统计服务：
/// - 按客户端 IP 归并设备，最近 5 分钟内有请求视为在线，设备列表保留本次运行历史；
/// - 仅成功 /v1/audio/speech 请求计入调用次数、音频时长、生成耗时与 WAV/MP3 占比，失败请求单独计数；
/// - 接收/发送用量为网关与设备之间的 HTTP 双向字节数（包含非 TTS 请求与错误响应）；
/// - 每日汇总按本地日期滚动保留最近 7 天并持久化到 %LOCALAPPDATA%\AudioCppDesktop\device-usage.json。
/// </summary>
public sealed class DeviceUsageService : IDisposable
{
    public const int DefaultRetentionDays = 7;
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FrequencyWindow = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private const string DateKeyFormat = "yyyy-MM-dd";

    private readonly object _lock = new();
    private readonly object _ioLock = new();
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DailyState> _daily = new(StringComparer.Ordinal);
    private readonly string _storagePath;
    private readonly int _retentionDays;
    private readonly System.Threading.Timer? _saveTimer;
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

    /// <summary>记录一次成功的 /v1/audio/speech 请求（含音频时长与网关端到端生成耗时）。</summary>
    public void RecordTtsSuccess(string? deviceIp, string? format, double audioSeconds, double generationMs)
    {
        var ip = NormalizeDeviceId(deviceIp);
        if (ip is null) return;
        if (!double.IsFinite(audioSeconds) || audioSeconds < 0) audioSeconds = 0;
        if (!double.IsFinite(generationMs) || generationMs < 0) generationMs = 0;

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
        }
        ScheduleSave();
        Updated?.Invoke();
    }

    /// <summary>记录一次失败的 TTS 请求（HTTP 非 2xx 或网关/转码错误），失败请求单独计数。</summary>
    public void RecordTtsFailure(string? deviceIp)
    {
        var ip = NormalizeDeviceId(deviceIp);
        if (ip is null) return;

        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_disposed) return;
            var device = GetOrCreateDevice(ip, now);
            device.LastSeenUtc = now;
            device.FailureCalls++;
            var day = GetOrCreateDaily(GetLocalDateKey(now));
            day.FailureCalls++;
        }
        ScheduleSave();
        Updated?.Invoke();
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

    /// <summary>清空本次运行的设备记录与全部每日汇总，并立即持久化。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _devices.Clear();
            _daily.Clear();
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
            if (state?.Days is null || state.Days.Count == 0) return;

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
        catch
        {
            // 统计文件损坏或无法读取时忽略历史数据，不影响本次运行统计
            _daily.Clear();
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
                    Version = 1,
                    RetentionDays = _retentionDays,
                    Days = _daily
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
                        })
                        .ToList()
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
