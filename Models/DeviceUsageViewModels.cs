using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using AudioCppDesktop.Services;

namespace AudioCppDesktop.Models;

/// <summary>
/// 设备列表面板的行视图模型：将服务快照格式化为界面文本，并在数据变化时就地刷新。
/// </summary>
public sealed class DeviceUsageRow : INotifyPropertyChanged
{
    private bool _isOnline;
    private double _wavShare;
    private double _mp3Share;
    private string _statusText = string.Empty;
    private string _frequencyText = string.Empty;
    private string _callsText = string.Empty;
    private string _failuresText = string.Empty;
    private string _wavSummaryText = string.Empty;
    private string _mp3SummaryText = string.Empty;
    private string _audioDurationText = string.Empty;
    private string _generationTimeText = string.Empty;
    private string _receivedText = string.Empty;
    private string _sentText = string.Empty;
    private string _detailMetaText = string.Empty;
    private string _avgGenerationText = string.Empty;
    private string _wavLegendText = string.Empty;
    private string _mp3LegendText = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string DeviceId { get; }

    public bool IsOnline { get => _isOnline; private set => SetField(ref _isOnline, value); }
    public double WavShare { get => _wavShare; private set => SetField(ref _wavShare, value); }
    public double Mp3Share { get => _mp3Share; private set => SetField(ref _mp3Share, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public string FrequencyText { get => _frequencyText; private set => SetField(ref _frequencyText, value); }
    public string CallsText { get => _callsText; private set => SetField(ref _callsText, value); }
    public string FailuresText { get => _failuresText; private set => SetField(ref _failuresText, value); }
    public string WavSummaryText { get => _wavSummaryText; private set => SetField(ref _wavSummaryText, value); }
    public string Mp3SummaryText { get => _mp3SummaryText; private set => SetField(ref _mp3SummaryText, value); }
    public string AudioDurationText { get => _audioDurationText; private set => SetField(ref _audioDurationText, value); }
    public string GenerationTimeText { get => _generationTimeText; private set => SetField(ref _generationTimeText, value); }
    public string ReceivedText { get => _receivedText; private set => SetField(ref _receivedText, value); }
    public string SentText { get => _sentText; private set => SetField(ref _sentText, value); }
    public string DetailMetaText { get => _detailMetaText; private set => SetField(ref _detailMetaText, value); }
    public string AvgGenerationText { get => _avgGenerationText; private set => SetField(ref _avgGenerationText, value); }
    public string WavLegendText { get => _wavLegendText; private set => SetField(ref _wavLegendText, value); }
    public string Mp3LegendText { get => _mp3LegendText; private set => SetField(ref _mp3LegendText, value); }

    public DeviceUsageRow(DeviceUsageItem item)
    {
        DeviceId = item.DeviceId;
        Update(item);
    }

    public void Update(DeviceUsageItem item)
    {
        IsOnline = item.IsOnline;
        StatusText = L10n.Get(item.IsOnline ? "devices.online" : "devices.offline");
        FrequencyText = DeviceUsageFormat.Frequency(item.CallsPerMinute);
        CallsText = DeviceUsageFormat.Count(item.SuccessCalls);
        FailuresText = DeviceUsageFormat.Count(item.FailureCalls);
        WavSummaryText = DeviceUsageFormat.ShareCell(item.WavCalls, item.SuccessCalls);
        Mp3SummaryText = DeviceUsageFormat.ShareCell(item.Mp3Calls, item.SuccessCalls);
        AudioDurationText = DeviceUsageFormat.AudioDuration(item.AudioSeconds);
        GenerationTimeText = DeviceUsageFormat.GenerationTime(item.GenerationMs);
        ReceivedText = DeviceUsageFormat.Bytes(item.ReceivedBytes);
        SentText = DeviceUsageFormat.Bytes(item.SentBytes);
        WavShare = item.WavShare;
        Mp3Share = item.Mp3Share;
        AvgGenerationText = DeviceUsageFormat.AverageGeneration(item.GenerationMs, item.SuccessCalls);
        WavLegendText = L10n.Format("devices.detail.wav_legend",
            DeviceUsageFormat.Count(item.WavCalls), DeviceUsageFormat.Percent(item.WavCalls, item.SuccessCalls));
        Mp3LegendText = L10n.Format("devices.detail.mp3_legend",
            DeviceUsageFormat.Count(item.Mp3Calls), DeviceUsageFormat.Percent(item.Mp3Calls, item.SuccessCalls));
        DetailMetaText = string.Format(
            CultureInfo.CurrentCulture,
            "{0} {1:yyyy-MM-dd HH:mm:ss} · {2} {3:yyyy-MM-dd HH:mm:ss}",
            L10n.Get("devices.first_seen"), item.FirstSeenUtc.ToLocalTime(),
            L10n.Get("devices.last_seen"), item.LastSeenUtc.ToLocalTime());
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// 每日汇总趋势表的行视图模型。
/// </summary>
public sealed class DailyUsageRow : INotifyPropertyChanged
{
    private string _dateText = string.Empty;
    private string _callsFailuresText = string.Empty;
    private string _wavMp3Text = string.Empty;
    private string _audioDurationText = string.Empty;
    private string _generationTimeText = string.Empty;
    private string _receivedText = string.Empty;
    private string _sentText = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string DateKey { get; }

    public string DateText { get => _dateText; private set => SetField(ref _dateText, value); }
    public string CallsFailuresText { get => _callsFailuresText; private set => SetField(ref _callsFailuresText, value); }
    public string WavMp3Text { get => _wavMp3Text; private set => SetField(ref _wavMp3Text, value); }
    public string AudioDurationText { get => _audioDurationText; private set => SetField(ref _audioDurationText, value); }
    public string GenerationTimeText { get => _generationTimeText; private set => SetField(ref _generationTimeText, value); }
    public string ReceivedText { get => _receivedText; private set => SetField(ref _receivedText, value); }
    public string SentText { get => _sentText; private set => SetField(ref _sentText, value); }

    public DailyUsageRow(DailyUsageItem item)
    {
        DateKey = item.DateKey;
        Update(item);
    }

    public void Update(DailyUsageItem item)
    {
        DateText = item.DateKey;
        CallsFailuresText = $"{DeviceUsageFormat.Count(item.SuccessCalls)} / {DeviceUsageFormat.Count(item.FailureCalls)}";
        WavMp3Text = $"{DeviceUsageFormat.Count(item.WavCalls)} / {DeviceUsageFormat.Count(item.Mp3Calls)}";
        AudioDurationText = DeviceUsageFormat.AudioDuration(item.AudioSeconds);
        GenerationTimeText = DeviceUsageFormat.GenerationTime(item.GenerationMs);
        ReceivedText = DeviceUsageFormat.Bytes(item.ReceivedBytes);
        SentText = DeviceUsageFormat.Bytes(item.SentBytes);
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// 设备调用历史表的行视图模型：格式化调用时间、类型、结果、耗时与错误说明。
/// </summary>
public sealed class DeviceCallRow : INotifyPropertyChanged
{
    private string _timeText = string.Empty;
    private string _typeText = string.Empty;
    private string _endpointText = string.Empty;
    private string _statusText = string.Empty;
    private string _latencyText = string.Empty;
    private string _audioText = string.Empty;
    private string _fileSizeText = string.Empty;
    private string _detailText = string.Empty;
    private bool _isSuccess;

    public event PropertyChangedEventHandler? PropertyChanged;

    public long Id { get; }

    public string TimeText { get => _timeText; private set => SetField(ref _timeText, value); }
    public string TypeText { get => _typeText; private set => SetField(ref _typeText, value); }
    public string EndpointText { get => _endpointText; private set => SetField(ref _endpointText, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public string LatencyText { get => _latencyText; private set => SetField(ref _latencyText, value); }
    public string AudioText { get => _audioText; private set => SetField(ref _audioText, value); }
    public string FileSizeText { get => _fileSizeText; private set => SetField(ref _fileSizeText, value); }
    public string DetailText { get => _detailText; private set => SetField(ref _detailText, value); }
    public bool IsSuccess { get => _isSuccess; private set => SetField(ref _isSuccess, value); }

    public DeviceCallRow(DeviceCallRecord record)
    {
        Id = record.Id;
        Update(record);
    }

    public void Update(DeviceCallRecord record)
    {
        TimeText = record.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        TypeText = record.CallType switch
        {
            DeviceUsageService.CallTypeSpeech => string.IsNullOrWhiteSpace(record.Format)
                ? L10n.Get("devices.history.type.speech")
                : L10n.Format("devices.history.type.speech_format", record.Format.ToUpperInvariant()),
            DeviceUsageService.CallTypeTranscription => L10n.Get("devices.history.type.transcription"),
            DeviceUsageService.CallTypeOther => L10n.Get("devices.history.type.other"),
            _ => record.CallType
        };
        EndpointText = record.Endpoint;
        IsSuccess = record.Success;
        StatusText = L10n.Get(record.Success ? "devices.history.status.success" : "devices.history.status.failure");
        LatencyText = DeviceUsageFormat.GenerationTime(record.LatencyMs);
        AudioText = record.AudioSeconds > 0 ? DeviceUsageFormat.AudioDuration(record.AudioSeconds) : "—";
        FileSizeText = record.FileSizeBytes > 0 ? DeviceUsageFormat.Bytes(record.FileSizeBytes) : "—";

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(record.Model)) parts.Add(record.Model);
        if (!record.Success)
        {
            var errorText = record.StatusCode > 0 ? $"HTTP {record.StatusCode}" : string.Empty;
            if (!string.IsNullOrWhiteSpace(record.Error))
            {
                errorText = string.IsNullOrEmpty(errorText)
                    ? record.Error
                    : $"{errorText} · {record.Error}";
            }
            if (!string.IsNullOrEmpty(errorText)) parts.Add(errorText);
        }
        DetailText = parts.Count > 0 ? string.Join(" · ", parts) : "—";
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// 设备用量面板的统一数值格式化（字节、时长、耗时、占比）。
/// </summary>
internal static class DeviceUsageFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Count(long count) => count.ToString("N0", Inv);

    public static string Frequency(int callsPerMinute)
        => L10n.Format("devices.freq_value", callsPerMinute);

    public static string Percent(long part, long total)
    {
        if (total <= 0 || part <= 0) return "0%";
        var pct = part * 100.0 / total;
        return pct.ToString("0.#", Inv) + "%";
    }

    public static string ShareCell(long part, long total)
        => L10n.Format("devices.share_cell", Percent(part, total), Count(part));

    public static string Bytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes / 1024.0;
        string[] units = ["KB", "MB", "GB", "TB"];
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }
        var format = value >= 100 ? "0" : value >= 10 ? "0.0" : "0.00";
        return $"{value.ToString(format, Inv)} {units[index]}";
    }

    public static string AudioDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return "0 s";
        if (seconds < 60) return $"{seconds.ToString("0.0", Inv)} s";
        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours} h {span.Minutes:00} m {span.Seconds:00} s";
        }
        return $"{span.Minutes} m {span.Seconds:00} s";
    }

    public static string GenerationTime(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds <= 0) return "0 ms";
        if (milliseconds < 1000)
        {
            return $"{milliseconds.ToString("0", Inv)} ms";
        }
        if (milliseconds < 60000)
        {
            return $"{(milliseconds / 1000.0).ToString("0.##", Inv)} s";
        }
        var span = TimeSpan.FromMilliseconds(milliseconds);
        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours} h {span.Minutes:00} m {span.Seconds:00} s";
        }
        return $"{span.Minutes} m {span.Seconds:00} s";
    }

    public static string AverageGeneration(double totalMilliseconds, long successCalls)
    {
        if (successCalls <= 0) return "—";
        return GenerationTime(totalMilliseconds / successCalls);
    }
}
