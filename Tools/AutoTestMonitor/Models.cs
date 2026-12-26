using System;
using System.Collections.Generic;

namespace AutoTestMonitor;

public sealed class MonitorConfig
{
    public TargetConfig Target { get; set; } = new();
    public MonitorOptions Monitor { get; set; } = new();
    public RetryOptions Retry { get; set; } = new();
    public ReportOptions Report { get; set; } = new();
    public LoggingOptions Logging { get; set; } = new();
}

public sealed class TargetConfig
{
    public string Executable { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public Dictionary<string, string> Environment { get; set; } = [];
    public List<int> ExpectedExitCodes { get; set; } = [0];
    public double MinRunSeconds { get; set; } = 0;
    public double MaxRuntimeSeconds { get; set; } = 0;
    public double TestDurationSeconds { get; set; } = 0;
    public string HealthCheckUrl { get; set; } = "";
    public double ReadyTimeoutSeconds { get; set; } = 10;
    public int HealthPollIntervalMs { get; set; } = 500;
    public bool KillProcessTree { get; set; } = true;
}

public sealed class MonitorOptions
{
    public int PollIntervalMs { get; set; } = 200;
    public double HeartbeatSeconds { get; set; } = 10;
    public int OutputTailLines { get; set; } = 200;
}

public sealed class RetryOptions
{
    public int MaxAttempts { get; set; } = 3;
    public double DelaySeconds { get; set; } = 2;
    public bool RetryOnExitFailure { get; set; } = true;
    public bool RetryOnStartFailure { get; set; } = true;
    public bool RetryOnTimeout { get; set; } = true;
}

public sealed class ReportOptions
{
    public string OutputDirectory { get; set; } = "test-reports";
    public bool GenerateAttemptFailureReport { get; set; } = true;
}

public sealed class LoggingOptions
{
    public string LogDirectory { get; set; } = "test-logs";
    public bool EchoTargetOutput { get; set; } = false;
}

public sealed class ProcessStateEvent
{
    public DateTime TimestampUtc { get; set; }
    public string State { get; set; } = "";
    public string Detail { get; set; } = "";
}

public sealed class AttemptResult
{
    public int AttemptNumber { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public DateTime? ReadyAtUtc { get; set; }
    public DateTime? ExitedAtUtc { get; set; }
    public int? ProcessId { get; set; }
    public string Status { get; set; } = "Running";
    public string ExitReason { get; set; } = "";
    public string FailureCategory { get; set; } = "";
    public string FailureDetail { get; set; } = "";
    public int? ExitCode { get; set; }
    public bool StoppedByHarness { get; set; }
    public double DurationSeconds { get; set; }
    public string StdoutLogPath { get; set; } = "";
    public string StderrLogPath { get; set; } = "";
    public List<ProcessStateEvent> States { get; set; } = [];
    public List<string> OutputTail { get; set; } = [];
    public string RetryDecision { get; set; } = "";
}

public sealed class FailureItem
{
    public int AttemptNumber { get; set; }
    public DateTime TimestampUtc { get; set; }
    public string Category { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Detail { get; set; } = "";
    public int? ExitCode { get; set; }
    public double DurationSeconds { get; set; }
}

public sealed class TestReport
{
    public string RunId { get; set; } = "";
    public string FinalStatus { get; set; } = "";
    public DateTime StartedAtUtc { get; set; }
    public DateTime FinishedAtUtc { get; set; }
    public double TotalDurationSeconds { get; set; }
    public int TotalAttempts { get; set; }
    public int MaxAttempts { get; set; }
    public int RetryCount { get; set; }
    public int? PassedAttempt { get; set; }
    public string FinalReason { get; set; } = "";
    public TargetSummary Target { get; set; } = new();
    public List<FailureItem> FailureItems { get; set; } = [];
    public List<AttemptResult> Attempts { get; set; } = [];
    public List<ProcessStateEvent> StateTimeline { get; set; } = [];
    public string LogDirectory { get; set; } = "";
    public string MonitorLogPath { get; set; } = "";
    public string ReportDirectory { get; set; } = "";
    public string JsonReportPath { get; set; } = "";
    public string MarkdownReportPath { get; set; } = "";
}

public sealed class TargetSummary
{
    public string Executable { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public List<int> ExpectedExitCodes { get; set; } = [];
    public double MinRunSeconds { get; set; }
    public double MaxRuntimeSeconds { get; set; }
    public double TestDurationSeconds { get; set; }
    public string HealthCheckUrl { get; set; } = "";
    public double ReadyTimeoutSeconds { get; set; }
    public int PollIntervalMs { get; set; }
    public double HeartbeatSeconds { get; set; }
}
