using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using AudioCppDesktop.Services;

namespace AudioCppDesktop.Models;

/// <summary>
/// 模型汇总表的行视图模型：格式化为界面文本，并计算可视化对比条的宽度。
/// </summary>
public sealed class ModelSummaryRow : INotifyPropertyChanged
{
    public const double BarMaxWidth = 240;

    private string _callsText = string.Empty;
    private string _successFailuresText = string.Empty;
    private string _inputTokensText = string.Empty;
    private string _outputTokensText = string.Empty;
    private string _totalTokensText = string.Empty;
    private string _avgLatencyText = string.Empty;
    private string _successRateText = string.Empty;
    private string _callsLabel = string.Empty;
    private string _tokensLabel = string.Empty;
    private string _callsShareText = string.Empty;
    private string _tokensShareText = string.Empty;
    private string _speedText = string.Empty;
    private double _callsBarWidth;
    private double _tokensBarWidth;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Model { get; }
    public long Calls { get; private set; }
    public long TotalTokens { get; private set; }

    public string CallsText { get => _callsText; private set => SetField(ref _callsText, value); }
    public string SuccessFailuresText { get => _successFailuresText; private set => SetField(ref _successFailuresText, value); }
    public string InputTokensText { get => _inputTokensText; private set => SetField(ref _inputTokensText, value); }
    public string OutputTokensText { get => _outputTokensText; private set => SetField(ref _outputTokensText, value); }
    public string TotalTokensText { get => _totalTokensText; private set => SetField(ref _totalTokensText, value); }
    public string AvgLatencyText { get => _avgLatencyText; private set => SetField(ref _avgLatencyText, value); }
    public string SuccessRateText { get => _successRateText; private set => SetField(ref _successRateText, value); }
    public string CallsLabel { get => _callsLabel; private set => SetField(ref _callsLabel, value); }
    public string TokensLabel { get => _tokensLabel; private set => SetField(ref _tokensLabel, value); }
    public string CallsShareText { get => _callsShareText; private set => SetField(ref _callsShareText, value); }
    public string TokensShareText { get => _tokensShareText; private set => SetField(ref _tokensShareText, value); }
    public string SpeedText { get => _speedText; private set => SetField(ref _speedText, value); }
    public double CallsBarWidth { get => _callsBarWidth; private set => SetField(ref _callsBarWidth, value); }
    public double TokensBarWidth { get => _tokensBarWidth; private set => SetField(ref _tokensBarWidth, value); }

    public ModelSummaryRow(ModelCallSummary summary, long totalCalls, long totalTokens)
    {
        Model = summary.Model;
        Update(summary, totalCalls, totalTokens);
    }

    public void Update(ModelCallSummary summary, long totalCalls, long totalTokens)
    {
        Calls = summary.Calls;
        TotalTokens = summary.TotalTokens;
        CallsText = ModelStatsFormat.Count(summary.Calls);
        SuccessFailuresText = $"{ModelStatsFormat.Count(summary.SuccessCalls)} / {ModelStatsFormat.Count(summary.FailureCalls)}";
        InputTokensText = ModelStatsFormat.Count(summary.InputTokens);
        OutputTokensText = ModelStatsFormat.Count(summary.OutputTokens);
        TotalTokensText = ModelStatsFormat.Count(summary.TotalTokens);
        AvgLatencyText = ModelStatsFormat.Latency(summary.AverageLatencyMs, summary.SuccessCalls > 0);
        SuccessRateText = ModelStatsFormat.Rate(summary.SuccessRate);
        CallsLabel = L10n.Get("modelstats.bar.calls");
        TokensLabel = L10n.Get("modelstats.bar.tokens");
        CallsShareText = L10n.Format("modelstats.bar.calls_meta",
            ModelStatsFormat.Count(summary.Calls), ModelStatsFormat.PercentOf(summary.Calls, totalCalls));
        TokensShareText = L10n.Format("modelstats.bar.tokens_meta",
            ModelStatsFormat.Count(summary.TotalTokens), ModelStatsFormat.PercentOf(summary.TotalTokens, totalTokens));
        SpeedText = L10n.Format("modelstats.bar.speed_meta", AvgLatencyText, SuccessRateText);
    }

    public void UpdateBars(double maxCalls, long maxTokens)
    {
        var callsWidth = maxCalls > 0 ? Calls / maxCalls * BarMaxWidth : 0;
        CallsBarWidth = Calls > 0 ? Math.Max(3, callsWidth) : 0;
        var tokensWidth = maxTokens > 0 ? TotalTokens / (double)maxTokens * BarMaxWidth : 0;
        TokensBarWidth = TotalTokens > 0 ? Math.Max(3, tokensWidth) : 0;
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// 最近调用明细表的行视图模型。
/// </summary>
public sealed class ModelCallRow : INotifyPropertyChanged
{
    private string _timeText = string.Empty;
    private string _endpointText = string.Empty;
    private string _inputTokensText = string.Empty;
    private string _outputTokensText = string.Empty;
    private string _totalTokensText = string.Empty;
    private string _latencyText = string.Empty;
    private string _statusText = string.Empty;
    private bool _isSuccess;

    public event PropertyChangedEventHandler? PropertyChanged;

    public long Id { get; }
    public string Model { get; }

    public string TimeText { get => _timeText; private set => SetField(ref _timeText, value); }
    public string EndpointText { get => _endpointText; private set => SetField(ref _endpointText, value); }
    public string InputTokensText { get => _inputTokensText; private set => SetField(ref _inputTokensText, value); }
    public string OutputTokensText { get => _outputTokensText; private set => SetField(ref _outputTokensText, value); }
    public string TotalTokensText { get => _totalTokensText; private set => SetField(ref _totalTokensText, value); }
    public string LatencyText { get => _latencyText; private set => SetField(ref _latencyText, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public bool IsSuccess { get => _isSuccess; private set => SetField(ref _isSuccess, value); }

    public ModelCallRow(ModelCallRecord record)
    {
        Id = record.Id;
        Model = record.Model;
        Update(record);
    }

    public void Update(ModelCallRecord record)
    {
        TimeText = record.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        EndpointText = record.Endpoint switch
        {
            ModelCallStatsService.EndpointTranscription => L10n.Get("modelstats.endpoint.transcription"),
            ModelCallStatsService.EndpointSpeech => L10n.Get("modelstats.endpoint.speech"),
            _ => record.Endpoint
        };
        InputTokensText = ModelStatsFormat.Count(record.InputTokens);
        OutputTokensText = ModelStatsFormat.Count(record.OutputTokens);
        TotalTokensText = ModelStatsFormat.Count(record.TotalTokens);
        LatencyText = ModelStatsFormat.Latency(record.LatencyMs, true);
        IsSuccess = record.Success;
        StatusText = L10n.Get(record.Success ? "modelstats.status.success" : "modelstats.status.failure");
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// 模型统计面板的统一数值格式化。
/// </summary>
internal static class ModelStatsFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Count(long value) => value.ToString("N0", Inv);

    public static string PercentOf(long part, long total)
    {
        if (total <= 0 || part <= 0) return "0%";
        return (part * 100.0 / total).ToString("0.#", Inv) + "%";
    }

    public static string Rate(double successRate)
    {
        if (!double.IsFinite(successRate) || successRate < 0) return "—";
        return successRate.ToString("0.#", Inv) + "%";
    }

    public static string Latency(double milliseconds, bool hasSuccess)
    {
        if (!hasSuccess) return "—";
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
}
