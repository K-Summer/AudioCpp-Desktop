namespace AudioCppDesktop.Services;

/// <summary>
/// 单次非流式 TTS 请求的超时预测结果：
/// 依据最近若干次成功调用的输入 token、输出音频 token 与 RTF 预测本次生成耗时，
/// TimeoutMs 为最终生效的超时阈值（预测耗时 × 安全系数并限制在上下界内）。
/// </summary>
public sealed record GenerationTimeoutPlan(
    double PredictedMs,
    double TimeoutMs,
    double SafetyFactor,
    double MedianRtf,
    double MedianOutputInputRatio,
    int SampleCount);

/// <summary>
/// TTS 生成看门狗：近期成功调用统计预测超时阈值，超时后触发服务重启、模型恢复与自动测试。
/// 预测口径：输出音频 token ≈ 输入 token × 近期“输出/输入 token 比”中位数，
/// 预计耗时 = 音频时长 × 近期 RTF 中位数；实际允许时间 = 预计耗时 × 安全系数。
/// </summary>
public sealed class TtsGenerationWatchdog
{
    public const double DefaultSafetyFactor = 3.0;
    // 至少给 2 分钟余量，覆盖重启后首次模型加载与冷启动开销
    public const double MinTimeoutMs = 120_000;
    // 兜底上限，避免异常长尾请求长时间占用后端；正常请求远低于该值
    public const double MaxTimeoutMs = 15 * 60_000;
    // 缺少历史样本时（例如全新模型首次调用）的保守上限
    public const double FallbackTimeoutMs = 5 * 60_000;
    public const int SampleCount = 10;
    private static readonly TimeSpan RecoveryCooldown = TimeSpan.FromSeconds(15);

    private readonly ModelCallStatsService _stats;
    private readonly Action<string>? _log;
    private readonly Func<string?, string?, Task> _recoverAsync;
    private readonly object _gate = new();
    private bool _recovering;
    private DateTime _lastRecoveryStartedUtc = DateTime.MinValue;

    public TtsGenerationWatchdog(
        ModelCallStatsService stats,
        Action<string>? log,
        Func<string?, string?, Task> recoverAsync)
    {
        _stats = stats;
        _log = log;
        _recoverAsync = recoverAsync;
    }

    /// <summary>
    /// 根据同一模型最近成功调用记录预测本次输入 token 的预计生成耗时与超时阈值。
    /// 使用中位数聚合 RTF 与输出/输入 token 比，避免单次异常长尾记录污染后续预测。
    /// </summary>
    public GenerationTimeoutPlan CreatePlan(string? model, long inputTokens)
    {
        var samples = _stats.GetRecentSuccessfulSpeechCalls(model, SampleCount);
        if (samples.Count == 0)
        {
            return new GenerationTimeoutPlan(0, FallbackTimeoutMs, DefaultSafetyFactor, 0, 0, 0);
        }

        var rtfValues = new double[samples.Count];
        var ratioValues = new double[samples.Count];
        for (var i = 0; i < samples.Count; i++)
        {
            var record = samples[i];
            var audioMs = record.OutputTokens * (1000.0 / ModelCallTokenEstimator.AudioTokensPerSecond);
            rtfValues[i] = record.LatencyMs / audioMs;
            ratioValues[i] = record.OutputTokens / (double)record.InputTokens;
        }

        var medianRtf = Median(rtfValues);
        var medianRatio = Median(ratioValues);
        var tokens = Math.Max(1L, inputTokens);
        var predictedOutputTokens = tokens * medianRatio;
        var predictedMs = predictedOutputTokens * (1000.0 / ModelCallTokenEstimator.AudioTokensPerSecond) * medianRtf;
        if (!double.IsFinite(predictedMs) || predictedMs <= 0)
        {
            return new GenerationTimeoutPlan(0, FallbackTimeoutMs, DefaultSafetyFactor, medianRtf, medianRatio, samples.Count);
        }

        var timeoutMs = Math.Clamp(predictedMs * DefaultSafetyFactor, MinTimeoutMs, MaxTimeoutMs);
        return new GenerationTimeoutPlan(predictedMs, timeoutMs, DefaultSafetyFactor, medianRtf, medianRatio, samples.Count);
    }

    /// <summary>
    /// 记录一次超时并异步触发恢复流程（重启服务、预加载模型并自动测试）。
    /// 多个请求同时超时或恢复进行中时只执行一次恢复。
    /// </summary>
    public void NotifyTimeout(
        string? model,
        long inputTokens,
        GenerationTimeoutPlan plan,
        double elapsedMs,
        string? probePayloadJson)
    {
        var modelLabel = string.IsNullOrWhiteSpace(model) ? "unknown" : model;
        if (plan.SampleCount > 0)
        {
            _log?.Invoke(L10n.Format(
                "msg.watchdog_timeout",
                modelLabel,
                inputTokens,
                plan.PredictedMs / 1000.0,
                plan.TimeoutMs / 1000.0,
                elapsedMs / 1000.0,
                plan.MedianRtf,
                plan.SampleCount));
        }
        else
        {
            _log?.Invoke(L10n.Format(
                "msg.watchdog_timeout_fallback",
                modelLabel,
                inputTokens,
                plan.TimeoutMs / 1000.0,
                elapsedMs / 1000.0));
        }

        lock (_gate)
        {
            if (_recovering)
            {
                _log?.Invoke(L10n.Get("msg.watchdog_recovery_in_progress"));
                return;
            }
            var now = DateTime.UtcNow;
            if (now - _lastRecoveryStartedUtc < RecoveryCooldown)
            {
                _log?.Invoke(L10n.Get("msg.watchdog_recovery_cooldown"));
                return;
            }
            _recovering = true;
            _lastRecoveryStartedUtc = now;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // 等待代理先把超时错误响应写回客户端并关闭本次连接，再停止后端服务
                await Task.Delay(300).ConfigureAwait(false);
                await _recoverAsync(model, probePayloadJson).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke(L10n.Format("msg.watchdog_recovery_failed", ex.Message));
            }
            finally
            {
                lock (_gate)
                {
                    _recovering = false;
                }
            }
        });
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        var mid = values.Length / 2;
        return values.Length % 2 == 1
            ? values[mid]
            : (values[mid - 1] + values[mid]) / 2.0;
    }
}
