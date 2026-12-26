using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AutoTestMonitor;

namespace AutoTestMonitor;

public static class Program
{
    // 缓存配置反序列化选项，避免每次读取配置时重复创建 JsonSerializerOptions 实例（CA1869）
    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }

        try
        {
            return await RunAsync(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] 自动测试监控器异常: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        string? configPath = null;
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--config", StringComparison.OrdinalIgnoreCase))
            {
                configPath = NextValue(args, ref i, arg);
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                overrides[arg] = NextValue(args, ref i, arg);
            }
            else
            {
                Console.Error.WriteLine($"[ERROR] 无法识别的参数: {arg}");
                PrintUsage();
                return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(configPath))
        {
            Console.Error.WriteLine("[ERROR] 必须通过 --config 指定配置文件。");
            PrintUsage();
            return 2;
        }

        var fullConfigPath = Path.GetFullPath(configPath);
        if (!File.Exists(fullConfigPath))
        {
            Console.Error.WriteLine($"[ERROR] 配置文件不存在: {fullConfigPath}");
            return 2;
        }

        var config = JsonSerializer.Deserialize<MonitorConfig>(File.ReadAllText(fullConfigPath), ConfigJsonOptions)
            ?? throw new InvalidOperationException("配置文件内容为空或格式无效。");

        config.Target ??= new TargetConfig();
        config.Monitor ??= new MonitorOptions();
        config.Retry ??= new RetryOptions();
        config.Report ??= new ReportOptions();
        config.Logging ??= new LoggingOptions();

        // 命令行覆盖（路径类参数相对当前工作目录解析）
        if (overrides.TryGetValue("--target", out var targetOverride)) config.Target.Executable = Path.GetFullPath(targetOverride);
        if (overrides.TryGetValue("--args", out var argsOverride)) config.Target.Arguments = argsOverride;
        if (overrides.TryGetValue("--working-dir", out var wdOverride)) config.Target.WorkingDirectory = Path.GetFullPath(wdOverride);
        if (overrides.TryGetValue("--report-dir", out var reportOverride)) config.Report.OutputDirectory = Path.GetFullPath(reportOverride);
        if (overrides.TryGetValue("--log-dir", out var logOverride)) config.Logging.LogDirectory = Path.GetFullPath(logOverride);
        if (overrides.TryGetValue("--attempts", out var attemptsOverride) && int.TryParse(attemptsOverride, out var attempts)) config.Retry.MaxAttempts = attempts;
        if (overrides.TryGetValue("--delay", out var delayOverride) && double.TryParse(delayOverride, out var delay)) config.Retry.DelaySeconds = delay;
        if (overrides.TryGetValue("--duration", out var durationOverride) && double.TryParse(durationOverride, out var duration)) config.Target.TestDurationSeconds = duration;
        if (overrides.TryGetValue("--min-run", out var minRunOverride) && double.TryParse(minRunOverride, out var minRun)) config.Target.MinRunSeconds = minRun;
        if (overrides.TryGetValue("--max-runtime", out var maxRuntimeOverride) && double.TryParse(maxRuntimeOverride, out var maxRuntime)) config.Target.MaxRuntimeSeconds = maxRuntime;
        if (overrides.TryGetValue("--url", out var urlOverride)) config.Target.HealthCheckUrl = urlOverride;
        if (overrides.TryGetValue("--echo-target", out var echoOverride)) config.Logging.EchoTargetOutput = string.Equals(echoOverride, "true", StringComparison.OrdinalIgnoreCase) || echoOverride == "1";

        var configDirectory = Path.GetDirectoryName(fullConfigPath) ?? Environment.CurrentDirectory;
        config.Target.Executable = ResolvePath(configDirectory, config.Target.Executable);
        if (string.IsNullOrWhiteSpace(config.Target.Executable))
        {
            Console.Error.WriteLine("[ERROR] 配置缺少 target.executable。");
            return 2;
        }
        if (string.IsNullOrWhiteSpace(config.Target.WorkingDirectory))
        {
            config.Target.WorkingDirectory = Path.GetDirectoryName(config.Target.Executable) ?? configDirectory;
        }
        else
        {
            config.Target.WorkingDirectory = ResolvePath(configDirectory, config.Target.WorkingDirectory);
        }

        if (config.Target.ExpectedExitCodes is null || config.Target.ExpectedExitCodes.Count == 0)
        {
            config.Target.ExpectedExitCodes = [0];
        }
        config.Retry.MaxAttempts = Math.Max(1, config.Retry.MaxAttempts);
        config.Retry.DelaySeconds = Math.Max(0, config.Retry.DelaySeconds);
        config.Target.MinRunSeconds = Math.Max(0, config.Target.MinRunSeconds);
        config.Target.MaxRuntimeSeconds = Math.Max(0, config.Target.MaxRuntimeSeconds);
        config.Target.TestDurationSeconds = Math.Max(0, config.Target.TestDurationSeconds);
        config.Target.ReadyTimeoutSeconds = Math.Max(0, config.Target.ReadyTimeoutSeconds);
        config.Target.HealthPollIntervalMs = Math.Max(100, config.Target.HealthPollIntervalMs);
        config.Monitor.PollIntervalMs = Math.Max(50, config.Monitor.PollIntervalMs);
        config.Monitor.HeartbeatSeconds = Math.Max(1, config.Monitor.HeartbeatSeconds);
        config.Monitor.OutputTailLines = Math.Max(0, config.Monitor.OutputTailLines);

        var reportRoot = ResolvePath(configDirectory, string.IsNullOrWhiteSpace(config.Report.OutputDirectory) ? "test-reports" : config.Report.OutputDirectory);
        var logRoot = ResolvePath(configDirectory, string.IsNullOrWhiteSpace(config.Logging.LogDirectory) ? "test-logs" : config.Logging.LogDirectory);
        var runId = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var runLogDirectory = Path.Combine(logRoot, $"run-{runId}");
        var runReportDirectory = Path.Combine(reportRoot, $"run-{runId}");
        Directory.CreateDirectory(runLogDirectory);

        using var logger = new TestLogger(runLogDirectory);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            logger.Warn("SYSTEM", "收到 Ctrl+C 取消信号，正在终止目标进程并生成最终摘要...");
            try { cts.Cancel(); } catch { }
        };

        logger.Info("SYSTEM", $"配置文件: {fullConfigPath}");
        logger.Info("SYSTEM", $"日志目录: {runLogDirectory}");
        logger.Info("SYSTEM", $"报告目录: {runReportDirectory}");

        using var runner = new MonitorRunner(config, runId, runReportDirectory, runLogDirectory, logger);
        TestReport report;
        try
        {
            report = await runner.RunAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            logger.Warn("SYSTEM", "测试已取消。");
            return 130;
        }

        return report.FinalStatus switch
        {
            "Passed" => 0,
            "Cancelled" => 130,
            _ => 1
        };
    }

    private static string NextValue(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"参数 {optionName} 缺少取值。");
        }
        index++;
        return args[index];
    }

    private static string ResolvePath(string baseDirectory, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        return Path.IsPathRooted(expanded)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(Path.Combine(baseDirectory, expanded));
    }

    private static void PrintUsage()
    {
        Console.WriteLine("AutoTestMonitor - 带进程监控、失败报告与重试机制的自动测试系统");
        Console.WriteLine();
        Console.WriteLine("用法:");
        Console.WriteLine("  AutoTestMonitor --config <config.json> [选项]");
        Console.WriteLine();
        Console.WriteLine("选项:");
        Console.WriteLine("  --config <path>       测试配置文件路径（必填，示例见 sample-config.json）");
        Console.WriteLine("  --target <exe>        覆盖 target.executable");
        Console.WriteLine("  --args <args>         覆盖 target.arguments");
        Console.WriteLine("  --working-dir <dir>   覆盖 target.workingDirectory");
        Console.WriteLine("  --attempts <n>        覆盖 retry.maxAttempts（总尝试次数，含首次）");
        Console.WriteLine("  --delay <seconds>     覆盖 retry.delaySeconds");
        Console.WriteLine("  --duration <seconds>  覆盖 target.testDurationSeconds");
        Console.WriteLine("  --min-run <seconds>   覆盖 target.minRunSeconds");
        Console.WriteLine("  --max-runtime <sec>   覆盖 target.maxRuntimeSeconds");
        Console.WriteLine("  --url <url>           覆盖 target.healthCheckUrl");
        Console.WriteLine("  --report-dir <dir>    覆盖 report.outputDirectory");
        Console.WriteLine("  --log-dir <dir>       覆盖 logging.logDirectory");
        Console.WriteLine("  --echo-target <bool>  覆盖 logging.echoTargetOutput（true/false）");
        Console.WriteLine("  --help                显示帮助");
        Console.WriteLine();
        Console.WriteLine("退出码: 0=测试通过, 1=测试失败, 2=配置/参数错误, 130=用户取消");
    }
}
