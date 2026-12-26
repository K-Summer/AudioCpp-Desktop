using System.IO;
using System.Text;

namespace AutoTestMonitor;

public sealed class TestLogger : IDisposable
{
    private readonly object _lock = new();
    private readonly StreamWriter _writer;

    public string LogFilePath { get; }
    public string LogDirectory { get; }

    public TestLogger(string logDirectory, string fileName = "monitor.log")
    {
        LogDirectory = logDirectory;
        Directory.CreateDirectory(logDirectory);
        LogFilePath = Path.Combine(logDirectory, fileName);
        _writer = new StreamWriter(LogFilePath, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };
    }

    public void Info(string category, string message) => Write("INFO", category, message, null);
    public void Warn(string category, string message) => Write("WARN", category, message, ConsoleColor.Yellow);
    public void Error(string category, string message) => Write("ERROR", category, message, ConsoleColor.Red);

    private void Write(string level, string category, string message, ConsoleColor? color)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{category}] {message}";
        lock (_lock)
        {
            try { _writer.WriteLine(line); } catch { }
            var old = Console.ForegroundColor;
            if (color is not null) Console.ForegroundColor = color.Value;
            Console.WriteLine(line);
            if (color is not null) Console.ForegroundColor = old;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _writer.Dispose(); } catch { }
        }
    }
}
