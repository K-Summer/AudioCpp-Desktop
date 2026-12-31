namespace AudioCppDesktop.Models;

/// <summary>日志级别，数值越大显示的优先级越高，用于按最低级别过滤。</summary>
public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3
}

/// <summary>一条完整日志记录（时间戳、级别与原始日志内容）。</summary>
public sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Message);

/// <summary>日志级别解析、分类与显示标签拆分工具。</summary>
public static class LogLevels
{
    // 常见日志级别关键字（按较长形式优先，避免 WARNING/WARN 同时匹配时取错级别）
    private static readonly (string Word, LogLevel Level)[] LevelTokens =
    [
        ("WARNING", LogLevel.Warn),
        ("ERROR", LogLevel.Error),
        ("FATAL", LogLevel.Error),
        ("DEBUG", LogLevel.Debug),
        ("TRACE", LogLevel.Debug),
        ("WARN", LogLevel.Warn),
        ("INFO", LogLevel.Info)
    ];

    public static LogLevel ParseSetting(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "debug" or "trace" => LogLevel.Debug,
            "warn" or "warning" => LogLevel.Warn,
            "error" or "err" or "fatal" => LogLevel.Error,
            _ => LogLevel.Info
        };
    }

    public static string ToSettingValue(LogLevel level)
    {
        return level switch
        {
            LogLevel.Debug => "Debug",
            LogLevel.Warn => "Warn",
            LogLevel.Error => "Error",
            _ => "Info"
        };
    }

    public static string ToDisplayName(LogLevel level)
    {
        return level switch
        {
            LogLevel.Debug => "DEBUG",
            LogLevel.Warn => "WARN",
            LogLevel.Error => "ERROR",
            _ => "INFO"
        };
    }

    /// <summary>根据日志文本自动识别级别，无法识别时归类为 INFO。</summary>
    public static LogLevel Detect(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return LogLevel.Info;
        var trimmed = message.TrimStart();

        // 优先识别开头的方括号标签（桌面端自身输出的 [INFO]/[WARN]/[ERROR] 等）
        if (TryGetLeadingTag(trimmed, out var tag, out _) && MapTag(tag) is LogLevel mapped)
        {
            return mapped;
        }

        // 再扫描行首前缀中的级别单词（兼容后端 tracing 格式 "2026-... ERROR ..."）
        var prefix = trimmed.Length > 64 ? trimmed[..64] : trimmed;
        return FindLevelWord(prefix) ?? LogLevel.Info;
    }

    /// <summary>
    /// 生成级别徽标文本与剩余内容：若原始内容已以同级别标准标签开头则直接复用该标签，
    /// 否则前置 [LEVEL] 徽标并完整保留原始内容。
    /// </summary>
    public static (string Badge, string Remainder) SplitBadge(LogLevel level, string message)
    {
        var displayTag = $"[{ToDisplayName(level)}]";
        if (TryGetLeadingTag(message, out var tag, out var remainder)
            && string.Equals(tag, displayTag, StringComparison.OrdinalIgnoreCase))
        {
            return (tag, remainder);
        }
        return (displayTag, " " + message);
    }

    private static LogLevel? MapTag(string tag)
    {
        var normalized = tag.Trim().TrimStart('[').TrimEnd(']').ToUpperInvariant();
        return normalized switch
        {
            "ERROR" or "ERR" or "FATAL" => LogLevel.Error,
            "WARN" or "WARNING" => LogLevel.Warn,
            "DEBUG" or "TRACE" or "SERVER_HTTP_DEBUG" => LogLevel.Debug,
            "INFO" or "READY" or "HTTP->" or "HTTP<-" or "NET" or "SLOT" or "DL"
                or "TEST" or "VOICE" or "ASR" or "ASR-TMP" or "MODEL" or "CATALOG" => LogLevel.Info,
            _ => null
        };
    }

    private static bool TryGetLeadingTag(string message, out string tag, out string remainder)
    {
        tag = string.Empty;
        remainder = message;
        if (message.Length < 2 || message[0] != '[') return false;
        var close = message.IndexOf(']');
        if (close <= 1 || close > 48) return false;
        tag = message[..(close + 1)];
        remainder = message[(close + 1)..];
        return true;
    }

    private static LogLevel? FindLevelWord(string text)
    {
        LogLevel? matched = null;
        var bestIndex = int.MaxValue;
        foreach (var (word, level) in LevelTokens)
        {
            var index = 0;
            while (index < text.Length)
            {
                var found = text.IndexOf(word, index, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                var afterIndex = found + word.Length;
                var beforeOk = found == 0 || !char.IsLetter(text[found - 1]);
                var afterOk = afterIndex >= text.Length || !char.IsLetter(text[afterIndex]);
                if (beforeOk && afterOk)
                {
                    if (found < bestIndex)
                    {
                        bestIndex = found;
                        matched = level;
                    }
                    break;
                }
                index = found + 1;
            }
        }
        return matched;
    }
}
