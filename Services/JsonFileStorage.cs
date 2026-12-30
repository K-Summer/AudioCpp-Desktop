using System.IO;
using System.Text;
using System.Text.Json;

namespace AudioCppDesktop.Services;

/// <summary>
/// 统计与配置文件共用的 JSON 序列化选项与 UTF-8（无 BOM）写入辅助。
/// </summary>
internal static class JsonFileStorage
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>直接覆盖写入文本文件（不创建目录、不做临时文件替换）。</summary>
    public static void WriteText(string path, string content)
    {
        File.WriteAllText(path, content, Utf8NoBom);
    }

    /// <summary>创建目录后通过临时文件 + 原子替换写入目标文件。</summary>
    public static void WriteAtomic(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, content, Utf8NoBom);
        File.Move(tempPath, path, overwrite: true);
    }
}
