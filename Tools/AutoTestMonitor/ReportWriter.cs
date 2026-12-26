using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutoTestMonitor;

public sealed record ReportPaths(string JsonPath, string MarkdownPath);

public static class ReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static ReportPaths WriteReport(TestReport report, string reportDirectory, string baseName)
    {
        Directory.CreateDirectory(reportDirectory);
        var jsonPath = Path.Combine(reportDirectory, baseName + ".json");
        var mdPath = Path.Combine(reportDirectory, baseName + ".md");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.WriteAllText(mdPath, BuildMarkdown(report), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return new ReportPaths(jsonPath, mdPath);
    }

    public static TestReport BuildAttemptFailureReport(TestReport baseInfo, AttemptResult attempt, FailureItem failure)
    {
        return new TestReport
        {
            RunId = baseInfo.RunId,
            FinalStatus = "Failed",
            StartedAtUtc = attempt.StartedAtUtc,
            FinishedAtUtc = attempt.ExitedAtUtc ?? DateTime.UtcNow,
            TotalDurationSeconds = attempt.DurationSeconds,
            TotalAttempts = 1,
            MaxAttempts = baseInfo.MaxAttempts,
            RetryCount = 0,
            PassedAttempt = null,
            FinalReason = $"Attempt #{attempt.AttemptNumber} failed: {attempt.ExitReason}",
            Target = baseInfo.Target,
            FailureItems = [failure],
            Attempts = [attempt],
            StateTimeline = attempt.States.ToList(),
            LogDirectory = baseInfo.LogDirectory,
            MonitorLogPath = baseInfo.MonitorLogPath,
            ReportDirectory = baseInfo.ReportDirectory
        };
    }

    private static string BuildMarkdown(TestReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 自动测试报告");
        sb.AppendLine();
        sb.AppendLine($"- **运行 ID**: `{report.RunId}`");
        sb.AppendLine($"- **最终状态**: **{StatusLabel(report.FinalStatus)}**");
        sb.AppendLine($"- **开始时间 (UTC)**: {report.StartedAtUtc:yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"- **结束时间 (UTC)**: {report.FinishedAtUtc:yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"- **总耗时**: {report.TotalDurationSeconds:F3} 秒");
        sb.AppendLine($"- **尝试次数**: {report.TotalAttempts} / {report.MaxAttempts}（重试 {report.RetryCount} 次）");
        if (report.PassedAttempt is not null) sb.AppendLine($"- **通过尝试**: #{report.PassedAttempt}");
        if (!string.IsNullOrWhiteSpace(report.FinalReason)) sb.AppendLine($"- **最终结果说明**: {Md(report.FinalReason)}");
        sb.AppendLine();

        sb.AppendLine("## 被测目标");
        sb.AppendLine();
        sb.AppendLine($"- **可执行文件**: `{report.Target.Executable}`");
        sb.AppendLine($"- **启动参数**: `{report.Target.Arguments}`");
        sb.AppendLine($"- **工作目录**: `{report.Target.WorkingDirectory}`");
        sb.AppendLine($"- **期望退出码**: {string.Join(", ", report.Target.ExpectedExitCodes)}");
        sb.AppendLine($"- **最短运行时间**: {report.Target.MinRunSeconds:F1} 秒");
        sb.AppendLine($"- **测试持续时间**: {(report.Target.TestDurationSeconds > 0 ? report.Target.TestDurationSeconds + " 秒" : "不自动停止（等待进程退出或超时）")}");
        sb.AppendLine($"- **最大运行时间**: {(report.Target.MaxRuntimeSeconds > 0 ? report.Target.MaxRuntimeSeconds + " 秒" : "不限制")}");
        sb.AppendLine($"- **健康检查 URL**: {(string.IsNullOrWhiteSpace(report.Target.HealthCheckUrl) ? "未配置" : report.Target.HealthCheckUrl)}");
        sb.AppendLine($"- **状态轮询间隔**: {report.Target.PollIntervalMs} ms，心跳日志间隔: {report.Target.HeartbeatSeconds:F1} 秒");
        sb.AppendLine();

        sb.AppendLine("## 失败项");
        sb.AppendLine();
        if (report.FailureItems.Count == 0)
        {
            sb.AppendLine("无异常退出或失败的测试项。");
        }
        else
        {
            foreach (var item in report.FailureItems)
            {
                var exitInfo = item.ExitCode is null ? "无退出码" : $"退出码 {FormatExitCode(item.ExitCode.Value)}";
                sb.AppendLine($"- [FAIL] **尝试 #{item.AttemptNumber}** `{Md(item.Category)}` / `{Md(item.Reason)}`：{Md(item.Detail)}（{exitInfo}，持续 {item.DurationSeconds:F3} 秒，时间 {item.TimestampUtc:yyyy-MM-dd HH:mm:ss.fff} UTC）");
            }
        }
        sb.AppendLine();

        sb.AppendLine("## 尝试记录");
        sb.AppendLine();
        if (report.Attempts.Count == 0)
        {
            sb.AppendLine("没有执行任何尝试。");
        }
        foreach (var attempt in report.Attempts)
        {
            sb.AppendLine($"### 尝试 #{attempt.AttemptNumber} — {StatusLabel(attempt.Status)}");
            sb.AppendLine();
            sb.AppendLine($"- **进程 ID**: {(attempt.ProcessId is null ? "未启动" : attempt.ProcessId.ToString())}");
            sb.AppendLine($"- **启动时间 (UTC)**: {attempt.StartedAtUtc:yyyy-MM-dd HH:mm:ss.fff}");
            sb.AppendLine($"- **就绪时间 (UTC)**: {(attempt.ReadyAtUtc is null ? "未就绪" : attempt.ReadyAtUtc.Value.ToString("yyyy-MM-dd HH:mm:ss.fff"))}");
            sb.AppendLine($"- **关闭时间 (UTC)**: {(attempt.ExitedAtUtc is null ? "尚未关闭" : attempt.ExitedAtUtc.Value.ToString("yyyy-MM-dd HH:mm:ss.fff"))}");
            sb.AppendLine($"- **退出码**: {(attempt.ExitCode is null ? "无" : FormatExitCode(attempt.ExitCode.Value))}");
            sb.AppendLine($"- **关闭原因**: `{Md(attempt.ExitReason)}`");
            sb.AppendLine($"- **持续时间**: {attempt.DurationSeconds:F3} 秒");
            sb.AppendLine($"- **由监控器终止**: {(attempt.StoppedByHarness ? "是" : "否")}");
            if (!string.IsNullOrWhiteSpace(attempt.FailureCategory))
                sb.AppendLine($"- **失败类别**: `{Md(attempt.FailureCategory)}`");
            if (!string.IsNullOrWhiteSpace(attempt.FailureDetail))
                sb.AppendLine($"- **失败详情**: {Md(attempt.FailureDetail)}");
            if (!string.IsNullOrWhiteSpace(attempt.RetryDecision))
                sb.AppendLine($"- **重试决策**: {Md(attempt.RetryDecision)}");
            sb.AppendLine($"- **标准输出日志**: `{attempt.StdoutLogPath}`");
            sb.AppendLine($"- **标准错误日志**: `{attempt.StderrLogPath}`");
            sb.AppendLine();

            sb.AppendLine("#### 进程状态变化");
            sb.AppendLine();
            if (attempt.States.Count == 0)
            {
                sb.AppendLine("无状态记录。");
            }
            else
            {
                sb.AppendLine("| 时间 (UTC) | 状态 | 详情 |");
                sb.AppendLine("| --- | --- | --- |");
                foreach (var ev in attempt.States)
                {
                    sb.AppendLine($"| {ev.TimestampUtc:yyyy-MM-dd HH:mm:ss.fff} | {Md(ev.State)} | {Md(ev.Detail)} |");
                }
            }
            sb.AppendLine();

            if (attempt.OutputTail.Count > 0)
            {
                sb.AppendLine("#### 目标输出尾部");
                sb.AppendLine();
                sb.AppendLine("```text");
                foreach (var line in attempt.OutputTail) sb.AppendLine(line);
                sb.AppendLine("```");
                sb.AppendLine();
            }
        }

        if (report.StateTimeline.Count > 0 && report.Attempts.Count > 1)
        {
            sb.AppendLine("## 全局状态时间线");
            sb.AppendLine();
            sb.AppendLine("| 时间 (UTC) | 状态 | 详情 |");
            sb.AppendLine("| --- | --- | --- |");
            foreach (var ev in report.StateTimeline)
            {
                sb.AppendLine($"| {ev.TimestampUtc:yyyy-MM-dd HH:mm:ss.fff} | {Md(ev.State)} | {Md(ev.Detail)} |");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## 日志与报告路径");
        sb.AppendLine();
        sb.AppendLine($"- 日志目录: `{report.LogDirectory}`");
        sb.AppendLine($"- 监控日志: `{report.MonitorLogPath}`");
        sb.AppendLine($"- 报告目录: `{report.ReportDirectory}`");
        sb.AppendLine($"- JSON 报告: `{report.JsonReportPath}`");
        sb.AppendLine($"- Markdown 报告: `{report.MarkdownReportPath}`");
        sb.AppendLine();
        return sb.ToString();
    }

    public static string FormatExitCode(int exitCode)
    {
        var unsigned = unchecked((uint)exitCode);
        return exitCode < 0 ? $"{exitCode} (0x{unsigned:X8})" : exitCode.ToString();
    }

    private static string StatusLabel(string status) => status switch
    {
        "Passed" => "PASSED（通过）",
        "Failed" => "FAILED（失败）",
        "Cancelled" => "CANCELLED（已取消）",
        _ => status
    };

    private static string Md(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|");
    }
}
