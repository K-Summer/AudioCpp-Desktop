using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;

namespace AutoTestMonitor;

public sealed class MonitorRunner(MonitorConfig config, string runId, string reportDirectory, string logDirectory, TestLogger logger) : IDisposable
{
    private readonly MonitorConfig _config = config;
    private readonly TestLogger _logger = logger;
    private readonly string _runId = runId;
    private readonly string _reportDir = reportDirectory;
    private readonly string _logDir = logDirectory;
    private readonly HttpClient _healthHttp = new() { Timeout = TimeSpan.FromSeconds(2) };

    public async Task<TestReport> RunAsync(CancellationToken ct)
    {
        var startedAt = DateTime.UtcNow;
        var maxAttempts = Math.Max(1, _config.Retry.MaxAttempts);
        var report = new TestReport
        {
            RunId = _runId,
            StartedAtUtc = startedAt,
            MaxAttempts = maxAttempts,
            Target = BuildTargetSummary(),
            LogDirectory = _logDir,
            MonitorLogPath = _logger.LogFilePath,
            ReportDirectory = _reportDir
        };

        _logger.Info("TEST", $"开始自动测试 RunId={_runId}");
        _logger.Info("TEST", $"目标: {_config.Target.Executable} {_config.Target.Arguments} (工作目录: {_config.Target.WorkingDirectory})");
        _logger.Info("TEST", $"最大尝试次数={maxAttempts}, 重试间隔={_config.Retry.DelaySeconds:F1}s, 轮询间隔={_config.Monitor.PollIntervalMs}ms");

        for (var attemptNumber = 1; attemptNumber <= maxAttempts; attemptNumber++)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var attempt = await RunAttemptAsync(attemptNumber, maxAttempts, ct);
            report.Attempts.Add(attempt);
            report.TotalAttempts++;
            report.StateTimeline.AddRange(attempt.States);

            if (attempt.Status == "Passed")
            {
                report.PassedAttempt = attemptNumber;
                _logger.Info("RESULT", $"尝试 #{attemptNumber} 通过：closeReason={attempt.ExitReason}, exitCode={(attempt.ExitCode is null ? "无" : ReportWriter.FormatExitCode(attempt.ExitCode.Value))}, duration={attempt.DurationSeconds:F3}s");
                PrintAttemptSummary(attempt, maxAttempts, null);
                break;
            }

            if (attempt.Status == "Cancelled")
            {
                _logger.Warn("RESULT", $"尝试 #{attemptNumber} 已取消");
                PrintAttemptSummary(attempt, maxAttempts, null);
                break;
            }

            var failure = new FailureItem
            {
                AttemptNumber = attemptNumber,
                TimestampUtc = attempt.ExitedAtUtc ?? DateTime.UtcNow,
                Category = attempt.FailureCategory,
                Reason = attempt.ExitReason,
                Detail = attempt.FailureDetail,
                ExitCode = attempt.ExitCode,
                DurationSeconds = attempt.DurationSeconds
            };
            report.FailureItems.Add(failure);
            _logger.Error("FAILURE", $"发现失败项：尝试 #{attemptNumber}，类别={failure.Category}，原因={failure.Reason}，退出码={(attempt.ExitCode is null ? "无" : ReportWriter.FormatExitCode(attempt.ExitCode.Value))}，详情={failure.Detail}");

            var canRetry = attemptNumber < maxAttempts && !ct.IsCancellationRequested && ShouldRetry(attempt.FailureCategory);
            string retryText;
            if (canRetry)
            {
                report.RetryCount++;
                retryText = $"将在 {Math.Max(0, _config.Retry.DelaySeconds):F1} 秒后重新启动测试（第 {attemptNumber + 1}/{maxAttempts} 次尝试）";
                attempt.RetryDecision = retryText;
                _logger.Warn("RETRY", $"目标意外关闭，已安排重试：{retryText}");
            }
            else
            {
                retryText = attemptNumber >= maxAttempts
                    ? "不重试：已达到最大尝试次数"
                    : "不重试：当前失败类型未启用重试或测试已取消";
                attempt.RetryDecision = retryText;
                _logger.Warn("RETRY", retryText);
            }

            PrintAttemptSummary(attempt, maxAttempts, retryText);

            if (_config.Report.GenerateAttemptFailureReport)
            {
                var failureReport = ReportWriter.BuildAttemptFailureReport(report, attempt, failure);
                var failurePaths = ReportWriter.WriteReport(failureReport, _reportDir, $"attempt-{attemptNumber}-failure-report");
                _logger.Error("REPORT", $"尝试 #{attemptNumber} 异常退出报告已生成: {failurePaths.MarkdownPath} | {failurePaths.JsonPath}");
                Console.WriteLine($"  [报告] 异常退出报告: {failurePaths.MarkdownPath}");
            }

            if (!canRetry)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, _config.Retry.DelaySeconds)), ct);
        }

        report.FinishedAtUtc = DateTime.UtcNow;
        report.TotalDurationSeconds = (report.FinishedAtUtc - report.StartedAtUtc).TotalSeconds;
        report.FinalStatus = report.PassedAttempt is not null
            ? "Passed"
            : (ct.IsCancellationRequested && report.Attempts.All(a => a.Status == "Cancelled") ? "Cancelled" : "Failed");
        report.FinalReason = BuildFinalReason(report);

        report.JsonReportPath = Path.Combine(_reportDir, "test-report.json");
        report.MarkdownReportPath = Path.Combine(_reportDir, "test-report.md");
        var finalPaths = ReportWriter.WriteReport(report, _reportDir, "test-report");
        report.JsonReportPath = finalPaths.JsonPath;
        report.MarkdownReportPath = finalPaths.MarkdownPath;

        _logger.Info("REPORT", $"最终测试报告已生成: {finalPaths.MarkdownPath} | {finalPaths.JsonPath}");
        PrintFinalSummary(report, finalPaths);
        return report;
    }

    private async Task<AttemptResult> RunAttemptAsync(int attemptNumber, int maxAttempts, CancellationToken ct)
    {
        var target = _config.Target;
        var attempt = new AttemptResult
        {
            AttemptNumber = attemptNumber,
            StartedAtUtc = DateTime.UtcNow,
            StdoutLogPath = Path.Combine(_logDir, $"attempt-{attemptNumber}.stdout.log"),
            StderrLogPath = Path.Combine(_logDir, $"attempt-{attemptNumber}.stderr.log")
        };

        _logger.Info("ATTEMPT", $"尝试 {attemptNumber}/{maxAttempts} 启动被测进程");
        AddState(attempt, "Starting", $"executable={target.Executable}");

        if (!File.Exists(target.Executable))
        {
            return FailStartAttempt(attempt, $"目标可执行文件不存在: {target.Executable}");
        }

        var psi = new ProcessStartInfo
        {
            FileName = target.Executable,
            Arguments = target.Arguments,
            WorkingDirectory = target.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var kv in target.Environment)
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        StreamWriter? stdoutWriter = null;
        StreamWriter? stderrWriter = null;
        var outputLock = new object();
        var tailLimit = Math.Max(0, _config.Monitor.OutputTailLines);

        void HandleTargetLine(string? line, StreamWriter? writer, string streamName)
        {
            if (line is null) return;
            lock (outputLock)
            {
                try
                {
                    writer?.WriteLine(line);
                    writer?.Flush();
                }
                catch
                {
                    // 日志写入失败不影响监控主流程
                }
                if (tailLimit > 0)
                {
                    attempt.OutputTail.Add(line);
                    if (attempt.OutputTail.Count > tailLimit)
                    {
                        attempt.OutputTail.RemoveAt(0);
                    }
                }
            }
            if (_config.Logging.EchoTargetOutput)
            {
                _logger.Info(streamName, line);
            }
        }

        Process? proc = null;
        var processStarted = false;
        var startTime = DateTime.UtcNow;
        var ready = string.IsNullOrWhiteSpace(target.HealthCheckUrl);
        var healthUrl = target.HealthCheckUrl?.Trim() ?? "";
        var maxRuntimeMarkedTimeout = false;
        var stoppedByHarness = false;
        var terminalReason = "";
        var failureCategory = "";
        var failureDetail = "";

        try
        {
            stdoutWriter = new StreamWriter(attempt.StdoutLogPath, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
            stderrWriter = new StreamWriter(attempt.StderrLogPath, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };

            proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => HandleTargetLine(e.Data, stdoutWriter, "TARGET-OUT");
            proc.ErrorDataReceived += (_, e) => HandleTargetLine(e.Data, stderrWriter, "TARGET-ERR");

            if (!proc.Start())
            {
                return FailStartAttempt(attempt, "Process.Start 返回 false");
            }

            startTime = DateTime.UtcNow;
            processStarted = true;
            attempt.ProcessId = proc.Id;
            attempt.StartedAtUtc = startTime;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            AddState(attempt, "Running", $"pid={proc.Id}");
            _logger.Info("PROCESS", $"进程已启动 pid={proc.Id}, state=Running");

            DateTime? readyDeadline = ready ? null : startTime.AddSeconds(Math.Max(0, target.ReadyTimeoutSeconds));
            var nextHealthCheck = startTime;
            var lastHeartbeat = startTime;
            var heartbeatSeconds = Math.Max(1, _config.Monitor.HeartbeatSeconds);
            var pollMs = Math.Max(50, _config.Monitor.PollIntervalMs);

            if (ready)
            {
                attempt.ReadyAtUtc = startTime;
                AddState(attempt, "Ready", "未配置健康检查，启动即视为就绪");
            }

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                if (proc.HasExited)
                {
                    var detectedAt = DateTime.UtcNow;
                    proc.WaitForExit();
                    var exitAt = detectedAt;
                    try { exitAt = proc.ExitTime.ToUniversalTime(); } catch { }
                    attempt.ExitedAtUtc = exitAt;
                    attempt.ExitCode = proc.ExitCode;
                    attempt.DurationSeconds = Math.Max(0, (exitAt - startTime).TotalSeconds);
                    if (attempt.DurationSeconds <= 0)
                    {
                        attempt.DurationSeconds = Math.Max(0, (detectedAt - startTime).TotalSeconds);
                    }

                    var exitDescription = ReportWriter.FormatExitCode(proc.ExitCode);
                    AddState(attempt, "Exited", $"exitCode={exitDescription}, closeTimeUtc={exitAt:yyyy-MM-dd HH:mm:ss.fff}, duration={attempt.DurationSeconds:F3}s");
                    _logger.Info("PROCESS", $"检测到目标进程已关闭 pid={proc.Id}, exitCode={exitDescription}, closeTimeUtc={exitAt:yyyy-MM-dd HH:mm:ss.fff}, duration={attempt.DurationSeconds:F3}s");

                    var expectedCode = target.ExpectedExitCodes.Contains(proc.ExitCode);
                    if (!ready)
                    {
                        failureCategory = "ExitFailure";
                        terminalReason = "ExitedBeforeReady";
                        failureDetail = $"目标进程在健康检查就绪前关闭（退出码={exitDescription}）";
                    }
                    else if (!expectedCode)
                    {
                        failureCategory = "ExitFailure";
                        terminalReason = proc.ExitCode < 0
                            ? $"CrashExit(0x{unchecked((uint)proc.ExitCode):X8})"
                            : $"UnexpectedExitCode({proc.ExitCode})";
                        failureDetail = $"退出码 {exitDescription} 不在期望退出码列表 [{string.Join(", ", target.ExpectedExitCodes)}] 中";
                    }
                    else if (attempt.DurationSeconds < target.MinRunSeconds)
                    {
                        failureCategory = "ExitFailure";
                        terminalReason = "EarlyExit";
                        failureDetail = $"进程仅运行 {attempt.DurationSeconds:F3} 秒，小于最短运行时间 {target.MinRunSeconds:F1} 秒";
                    }
                    else
                    {
                        terminalReason = "ExpectedExit";
                    }
                    break;
                }

                var now = DateTime.UtcNow;
                var elapsed = (now - startTime).TotalSeconds;

                if (!ready && readyDeadline is not null)
                {
                    if (now >= readyDeadline.Value)
                    {
                        failureCategory = "Timeout";
                        terminalReason = "ReadinessTimeout";
                        failureDetail = $"健康检查在 {target.ReadyTimeoutSeconds:F1} 秒内未就绪: {healthUrl}";
                        stoppedByHarness = true;
                        AddState(attempt, "ReadinessTimeout", failureDetail);
                        _logger.Error("PROCESS", failureDetail);
                        break;
                    }

                    if (now >= nextHealthCheck)
                    {
                        nextHealthCheck = now.AddMilliseconds(Math.Max(100, target.HealthPollIntervalMs));
                        if (await IsHealthyAsync(healthUrl, ct))
                        {
                            ready = true;
                            attempt.ReadyAtUtc = now;
                            AddState(attempt, "Ready", $"健康检查通过: {healthUrl}");
                            _logger.Info("HEALTH", $"健康检查就绪（耗时 {elapsed:F2}s）: {healthUrl}");
                        }
                    }
                }

                if (target.TestDurationSeconds > 0 && elapsed >= target.TestDurationSeconds)
                {
                    stoppedByHarness = true;
                    terminalReason = "CompletedDuration";
                    failureCategory = "";
                    AddState(attempt, "StoppingByHarness", $"已达到测试持续时间 {target.TestDurationSeconds:F1}s，监控器将停止目标进程");
                    _logger.Info("PROCESS", $"已达到测试持续时间 {target.TestDurationSeconds:F1}s，准备停止目标进程 pid={proc.Id}");
                    break;
                }

                if (target.MaxRuntimeSeconds > 0 && elapsed >= target.MaxRuntimeSeconds)
                {
                    stoppedByHarness = true;
                    maxRuntimeMarkedTimeout = true;
                    failureCategory = "Timeout";
                    terminalReason = "MaxRuntimeExceeded";
                    failureDetail = $"目标进程运行超过最大允许时间 {target.MaxRuntimeSeconds:F1} 秒";
                    AddState(attempt, "Timeout", failureDetail);
                    _logger.Error("PROCESS", failureDetail);
                    break;
                }

                if ((now - lastHeartbeat).TotalSeconds >= heartbeatSeconds)
                {
                    lastHeartbeat = now;
                    var wsMb = 0.0;
                    try { wsMb = proc.WorkingSet64 / 1048576.0; } catch { }
                    _logger.Info("HEARTBEAT", $"state={(ready ? "Ready" : "Running")} pid={proc.Id} elapsed={elapsed:F1}s workingSet={wsMb:F1}MB");
                }

                await Task.Delay(pollMs, ct);
            }
        }
        catch (OperationCanceledException)
        {
            stoppedByHarness = true;
            attempt.Status = "Cancelled";
            attempt.ExitReason = "CancelledByUser";
            attempt.FailureDetail = "收到取消信号，监控器已终止测试";
            AddState(attempt, "Cancelled", attempt.FailureDetail);
            _logger.Warn("PROCESS", attempt.FailureDetail);
        }
        catch (Exception ex)
        {
            failureCategory = "ExitFailure";
            terminalReason = "MonitorError";
            failureDetail = ex.Message;
            AddState(attempt, "MonitorError", ex.Message);
            _logger.Error("MONITOR", $"监控过程异常: {ex.Message}");
        }
        finally
        {
            if (proc is not null && processStarted)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        _logger.Info("PROCESS", $"正在停止目标进程 pid={proc.Id}...");
                        proc.Kill(target.KillProcessTree);
                        if (!proc.WaitForExit(5000))
                        {
                            _logger.Warn("PROCESS", $"目标进程 pid={proc.Id} 未在 5 秒内退出");
                        }
                        else
                        {
                            _logger.Info("PROCESS", $"目标进程已终止 pid={proc.Id} exitCode={ReportWriter.FormatExitCode(proc.ExitCode)}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn("PROCESS", $"停止目标进程时异常: {ex.Message}");
                }

                try { await Task.Delay(80, CancellationToken.None); } catch { }

                if (attempt.ExitedAtUtc is null && proc.HasExited)
                {
                    var detectedAt = DateTime.UtcNow;
                    var exitAt = detectedAt;
                    try { exitAt = proc.ExitTime.ToUniversalTime(); } catch { }
                    attempt.ExitedAtUtc = exitAt;
                    attempt.ExitCode = proc.ExitCode;
                    attempt.DurationSeconds = Math.Max(0, (exitAt - startTime).TotalSeconds);
                    if (attempt.DurationSeconds <= 0)
                    {
                        attempt.DurationSeconds = Math.Max(0, (detectedAt - startTime).TotalSeconds);
                    }
                    if (stoppedByHarness)
                    {
                        AddState(attempt, maxRuntimeMarkedTimeout ? "KilledAfterTimeout" : "StoppedByHarness",
                            $"exitCode={ReportWriter.FormatExitCode(proc.ExitCode)}, closeTimeUtc={exitAt:yyyy-MM-dd HH:mm:ss.fff}, duration={attempt.DurationSeconds:F3}s");
                        _logger.Info("PROCESS", $"目标已由监控器停止 pid={proc.Id}, exitCode={ReportWriter.FormatExitCode(proc.ExitCode)}, closeTimeUtc={exitAt:yyyy-MM-dd HH:mm:ss.fff}, duration={attempt.DurationSeconds:F3}s");
                    }
                }
            }

            lock (outputLock)
            {
                try { stdoutWriter?.Dispose(); } catch { }
                try { stderrWriter?.Dispose(); } catch { }
            }
            try { proc?.Dispose(); } catch { }
        }

        attempt.StoppedByHarness = stoppedByHarness;
        if (attempt.Status == "Cancelled")
        {
            return attempt;
        }

        if (!string.IsNullOrWhiteSpace(failureCategory))
        {
            attempt.Status = "Failed";
            attempt.ExitReason = terminalReason;
            attempt.FailureCategory = failureCategory;
            attempt.FailureDetail = failureDetail;
            attempt.ExitedAtUtc ??= DateTime.UtcNow;
            AddState(attempt, "Failed", $"{terminalReason}: {failureDetail}");
            var exitText = attempt.ExitCode is null ? "无" : ReportWriter.FormatExitCode(attempt.ExitCode.Value);
            _logger.Error("PROCESS", $"测试失败：closeTimeUtc={attempt.ExitedAtUtc:yyyy-MM-dd HH:mm:ss.fff}, exitCode={exitText}, reason={terminalReason}, detail={failureDetail}, duration={attempt.DurationSeconds:F3}s");
            return attempt;
        }

        attempt.Status = "Passed";
        attempt.ExitReason = string.IsNullOrWhiteSpace(terminalReason) ? "ExpectedExit" : terminalReason;
        attempt.ExitedAtUtc ??= DateTime.UtcNow;
        AddState(attempt, "Passed", attempt.ExitReason);
        var passedExitText = attempt.ExitCode is null ? "无" : ReportWriter.FormatExitCode(attempt.ExitCode.Value);
        _logger.Info("PROCESS", $"测试通过：closeTimeUtc={attempt.ExitedAtUtc:yyyy-MM-dd HH:mm:ss.fff}, exitCode={passedExitText}, reason={attempt.ExitReason}, duration={attempt.DurationSeconds:F3}s");
        return attempt;
    }

    private AttemptResult FailStartAttempt(AttemptResult attempt, string message)
    {
        attempt.Status = "Failed";
        attempt.ExitReason = "StartFailed";
        attempt.FailureCategory = "StartFailed";
        attempt.FailureDetail = message;
        attempt.ExitedAtUtc = DateTime.UtcNow;
        attempt.DurationSeconds = Math.Max(0, (attempt.ExitedAtUtc.Value - attempt.StartedAtUtc).TotalSeconds);
        AddState(attempt, "StartFailed", message);
        _logger.Error("PROCESS", $"目标启动失败: {message}");
        return attempt;
    }

    private async Task<bool> IsHealthyAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await _healthHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private void AddState(AttemptResult attempt, string state, string detail)
    {
        var ev = new ProcessStateEvent
        {
            TimestampUtc = DateTime.UtcNow,
            State = state,
            Detail = detail
        };
        attempt.States.Add(ev);
        _logger.Info("STATE", $"attempt={attempt.AttemptNumber} state={state} {detail}");
    }

    private bool ShouldRetry(string failureCategory)
    {
        return failureCategory switch
        {
            "StartFailed" => _config.Retry.RetryOnStartFailure,
            "Timeout" => _config.Retry.RetryOnTimeout,
            "ExitFailure" => _config.Retry.RetryOnExitFailure,
            _ => false
        };
    }

    private static void PrintAttemptSummary(AttemptResult attempt, int maxAttempts, string? retryText)
    {
        var statusLabel = attempt.Status switch
        {
            "Passed" => "PASSED（通过）",
            "Failed" => "FAILED（失败）",
            "Cancelled" => "CANCELLED（已取消）",
            _ => attempt.Status
        };
        var exitCode = attempt.ExitCode is null ? "无" : ReportWriter.FormatExitCode(attempt.ExitCode.Value);
        var closeTime = attempt.ExitedAtUtc?.ToString("yyyy-MM-dd HH:mm:ss.fff") ?? "未关闭";
        Console.WriteLine("----------------------------------------");
        Console.WriteLine($"[尝试 {attempt.AttemptNumber}/{maxAttempts}] 状态: {statusLabel}");
        Console.WriteLine($"  进程: pid={(attempt.ProcessId?.ToString() ?? "未启动")}, exitCode={exitCode}, closeTimeUtc={closeTime}, duration={attempt.DurationSeconds:F3}s");
        Console.WriteLine($"  关闭原因: {attempt.ExitReason}");
        if (!string.IsNullOrWhiteSpace(attempt.FailureDetail))
        {
            Console.WriteLine($"  失败详情: {attempt.FailureDetail}");
        }
        if (!string.IsNullOrWhiteSpace(retryText))
        {
            Console.WriteLine($"  重试处理: {retryText}");
        }
        Console.WriteLine("----------------------------------------");
    }

    private void PrintFinalSummary(TestReport report, ReportPaths paths)
    {
        Console.WriteLine();
        Console.WriteLine("========================================");
        Console.WriteLine("自动测试状态摘要");
        Console.WriteLine($"最终状态: {report.FinalStatus}");
        Console.WriteLine($"运行 ID: {report.RunId}");
        Console.WriteLine($"尝试次数: {report.TotalAttempts}/{report.MaxAttempts}（重试 {report.RetryCount} 次）");
        Console.WriteLine($"总耗时: {report.TotalDurationSeconds:F3} 秒");
        Console.WriteLine($"最终说明: {report.FinalReason}");
        Console.WriteLine(report.FailureItems.Count == 0 ? "失败项: 无" : "失败项:");
        foreach (var f in report.FailureItems)
        {
            var exitCode = f.ExitCode is null ? "无" : ReportWriter.FormatExitCode(f.ExitCode.Value);
            Console.WriteLine($"  - [失败] 尝试 #{f.AttemptNumber} {f.Category}/{f.Reason}: {f.Detail} (exitCode={exitCode}, duration={f.DurationSeconds:F3}s, timeUtc={f.TimestampUtc:yyyy-MM-dd HH:mm:ss.fff})");
        }
        Console.WriteLine($"日志目录: {_logDir}");
        Console.WriteLine($"监控日志: {_logger.LogFilePath}");
        Console.WriteLine($"报告目录: {_reportDir}");
        Console.WriteLine($"Markdown 报告: {paths.MarkdownPath}");
        Console.WriteLine($"JSON 报告: {paths.JsonPath}");
        Console.WriteLine("========================================");

        _logger.Info("SUMMARY", $"最终状态={report.FinalStatus}; 尝试={report.TotalAttempts}/{report.MaxAttempts}; 重试={report.RetryCount}; 总耗时={report.TotalDurationSeconds:F3}s; 失败项={report.FailureItems.Count}; 说明={report.FinalReason}");
    }

    private static string BuildFinalReason(TestReport report)
    {
        if (report.PassedAttempt is not null)
        {
            var passed = report.Attempts.FirstOrDefault(a => a.AttemptNumber == report.PassedAttempt);
            var retryPart = report.RetryCount > 0 ? $"（经历 {report.RetryCount} 次重试后成功）" : "";
            return $"尝试 #{report.PassedAttempt} 通过，关闭原因: {passed?.ExitReason} {retryPart}".Trim();
        }
        if (report.FinalStatus == "Cancelled")
        {
            return "测试被用户取消";
        }
        var last = report.Attempts.LastOrDefault();
        if (last is null)
        {
            return report.FinalStatus == "Failed" ? "未执行任何测试尝试" : "未知";
        }
        return $"全部 {report.TotalAttempts} 次尝试均失败，最后一次原因: {last.ExitReason} - {last.FailureDetail}";
    }

    private TargetSummary BuildTargetSummary()
    {
        var target = _config.Target;
        return new TargetSummary
        {
            Executable = target.Executable,
            Arguments = target.Arguments,
            WorkingDirectory = target.WorkingDirectory,
            ExpectedExitCodes = target.ExpectedExitCodes,
            MinRunSeconds = target.MinRunSeconds,
            MaxRuntimeSeconds = target.MaxRuntimeSeconds,
            TestDurationSeconds = target.TestDurationSeconds,
            HealthCheckUrl = target.HealthCheckUrl,
            ReadyTimeoutSeconds = target.ReadyTimeoutSeconds,
            PollIntervalMs = _config.Monitor.PollIntervalMs,
            HeartbeatSeconds = _config.Monitor.HeartbeatSeconds
        };
    }

    public void Dispose()
    {
        _healthHttp.Dispose();
    }
}
