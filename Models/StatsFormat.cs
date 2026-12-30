using System.Globalization;
using AudioCppDesktop.Services;

namespace AudioCppDesktop.Models;

/// <summary>
/// 统计面板的统一数值格式化（数量、百分比、字节、音频时长、耗时与成功率）。
/// </summary>
internal static class StatsFormat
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

    public static string DurationMs(double milliseconds)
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
        => successCalls <= 0 ? "—" : DurationMs(totalMilliseconds / successCalls);

    public static string Rate(double successRate)
    {
        if (!double.IsFinite(successRate) || successRate < 0) return "—";
        return successRate.ToString("0.#", Inv) + "%";
    }

    public static string Latency(double milliseconds, bool hasSuccess)
        => hasSuccess ? DurationMs(milliseconds) : "—";
}
