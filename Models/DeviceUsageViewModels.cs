using System.Globalization;
using AudioCppDesktop.Services;

namespace AudioCppDesktop.Models;

/// <summary>
/// 设备列表面板的行视图模型：将服务快照格式化为界面文本，并在数据变化时就地刷新。
/// </summary>
public sealed class DeviceUsageRow : ObservableRow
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
        FrequencyText = StatsFormat.Frequency(item.CallsPerMinute);
        CallsText = StatsFormat.Count(item.SuccessCalls);
        FailuresText = StatsFormat.Count(item.FailureCalls);
        WavSummaryText = StatsFormat.ShareCell(item.WavCalls, item.SuccessCalls);
        Mp3SummaryText = StatsFormat.ShareCell(item.Mp3Calls, item.SuccessCalls);
        AudioDurationText = StatsFormat.AudioDuration(item.AudioSeconds);
        GenerationTimeText = StatsFormat.DurationMs(item.GenerationMs);
        ReceivedText = StatsFormat.Bytes(item.ReceivedBytes);
        SentText = StatsFormat.Bytes(item.SentBytes);
        WavShare = item.WavShare;
        Mp3Share = item.Mp3Share;
        AvgGenerationText = StatsFormat.AverageGeneration(item.GenerationMs, item.SuccessCalls);
        WavLegendText = L10n.Format("devices.detail.wav_legend",
            StatsFormat.Count(item.WavCalls), StatsFormat.Percent(item.WavCalls, item.SuccessCalls));
        Mp3LegendText = L10n.Format("devices.detail.mp3_legend",
            StatsFormat.Count(item.Mp3Calls), StatsFormat.Percent(item.Mp3Calls, item.SuccessCalls));
        DetailMetaText = string.Format(
            CultureInfo.CurrentCulture,
            "{0} {1:yyyy-MM-dd HH:mm:ss} · {2} {3:yyyy-MM-dd HH:mm:ss}",
            L10n.Get("devices.first_seen"), item.FirstSeenUtc.ToLocalTime(),
            L10n.Get("devices.last_seen"), item.LastSeenUtc.ToLocalTime());
    }

}

/// <summary>
/// 每日汇总趋势表的行视图模型。
/// </summary>
public sealed class DailyUsageRow : ObservableRow
{
    private string _dateText = string.Empty;
    private string _callsFailuresText = string.Empty;
    private string _wavMp3Text = string.Empty;
    private string _audioDurationText = string.Empty;
    private string _generationTimeText = string.Empty;
    private string _receivedText = string.Empty;
    private string _sentText = string.Empty;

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
        CallsFailuresText = $"{StatsFormat.Count(item.SuccessCalls)} / {StatsFormat.Count(item.FailureCalls)}";
        WavMp3Text = $"{StatsFormat.Count(item.WavCalls)} / {StatsFormat.Count(item.Mp3Calls)}";
        AudioDurationText = StatsFormat.AudioDuration(item.AudioSeconds);
        GenerationTimeText = StatsFormat.DurationMs(item.GenerationMs);
        ReceivedText = StatsFormat.Bytes(item.ReceivedBytes);
        SentText = StatsFormat.Bytes(item.SentBytes);
    }

}

/// <summary>
/// 设备调用历史表的行视图模型：格式化调用时间、类型、结果、耗时与错误说明。
/// </summary>
public sealed class DeviceCallRow : ObservableRow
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
        LatencyText = StatsFormat.DurationMs(record.LatencyMs);
        AudioText = record.AudioSeconds > 0 ? StatsFormat.AudioDuration(record.AudioSeconds) : "—";
        FileSizeText = record.FileSizeBytes > 0 ? StatsFormat.Bytes(record.FileSizeBytes) : "—";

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

}
