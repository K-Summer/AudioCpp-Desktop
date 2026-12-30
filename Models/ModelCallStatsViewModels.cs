using System.Globalization;
using AudioCppDesktop.Services;

namespace AudioCppDesktop.Models;

/// <summary>
/// 模型汇总表的行视图模型：格式化为界面文本，并计算可视化对比条的宽度。
/// </summary>
public sealed class ModelSummaryRow : ObservableRow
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
        CallsText = StatsFormat.Count(summary.Calls);
        SuccessFailuresText = $"{StatsFormat.Count(summary.SuccessCalls)} / {StatsFormat.Count(summary.FailureCalls)}";
        InputTokensText = StatsFormat.Count(summary.InputTokens);
        OutputTokensText = StatsFormat.Count(summary.OutputTokens);
        TotalTokensText = StatsFormat.Count(summary.TotalTokens);
        AvgLatencyText = StatsFormat.Latency(summary.AverageLatencyMs, summary.SuccessCalls > 0);
        SuccessRateText = StatsFormat.Rate(summary.SuccessRate);
        CallsLabel = L10n.Get("modelstats.bar.calls");
        TokensLabel = L10n.Get("modelstats.bar.tokens");
        CallsShareText = L10n.Format("modelstats.bar.calls_meta",
            StatsFormat.Count(summary.Calls), StatsFormat.Percent(summary.Calls, totalCalls));
        TokensShareText = L10n.Format("modelstats.bar.tokens_meta",
            StatsFormat.Count(summary.TotalTokens), StatsFormat.Percent(summary.TotalTokens, totalTokens));
        SpeedText = L10n.Format("modelstats.bar.speed_meta", AvgLatencyText, SuccessRateText);
    }

    public void UpdateBars(double maxCalls, long maxTokens)
    {
        var callsWidth = maxCalls > 0 ? Calls / maxCalls * BarMaxWidth : 0;
        CallsBarWidth = Calls > 0 ? Math.Max(3, callsWidth) : 0;
        var tokensWidth = maxTokens > 0 ? TotalTokens / (double)maxTokens * BarMaxWidth : 0;
        TokensBarWidth = TotalTokens > 0 ? Math.Max(3, tokensWidth) : 0;
    }

}

/// <summary>
/// 最近调用明细表的行视图模型。
/// </summary>
public sealed class ModelCallRow : ObservableRow
{
    private string _timeText = string.Empty;
    private string _endpointText = string.Empty;
    private string _inputTokensText = string.Empty;
    private string _outputTokensText = string.Empty;
    private string _totalTokensText = string.Empty;
    private string _latencyText = string.Empty;
    private string _statusText = string.Empty;
    private bool _isSuccess;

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
        InputTokensText = StatsFormat.Count(record.InputTokens);
        OutputTokensText = StatsFormat.Count(record.OutputTokens);
        TotalTokensText = StatsFormat.Count(record.TotalTokens);
        LatencyText = StatsFormat.Latency(record.LatencyMs, true);
        IsSuccess = record.Success;
        StatusText = L10n.Get(record.Success ? "modelstats.status.success" : "modelstats.status.failure");
    }

}
