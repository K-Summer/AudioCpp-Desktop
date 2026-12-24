using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AudioCppDesktop.Services;

public sealed record GgufModelSpec
{
    public string Family { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public IReadOnlyList<string> Tasks { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Modes { get; init; } = Array.Empty<string>();
    public IReadOnlySet<string> RequestOptions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public bool HasEmbeddedSpec { get; init; }
}

/// <summary>
/// 从 GGUF 元数据中读取 audio.cpp 内嵌模型说明（audiocpp.model_spec.*），
/// 使任意后端可加载的模型都能被自动识别；无内嵌说明时回退读取同目录
/// model_spec.json / config.json 侧车文件。
/// </summary>
public static class GgufModelInspector
{
    // GGUF 元数据类型编号，用于顺序跳过非目标字段
    private const uint GgufTypeUint8 = 0;
    private const uint GgufTypeInt8 = 1;
    private const uint GgufTypeUint16 = 2;
    private const uint GgufTypeInt16 = 3;
    private const uint GgufTypeUint32 = 4;
    private const uint GgufTypeInt32 = 5;
    private const uint GgufTypeFloat32 = 6;
    private const uint GgufTypeBool = 7;
    private const uint GgufTypeString = 8;
    private const uint GgufTypeArray = 9;
    private const uint GgufTypeUint64 = 10;
    private const uint GgufTypeInt64 = 11;
    private const uint GgufTypeFloat64 = 12;

    // 解析上限，防止损坏文件构造超长字符串/超多 KV 导致内存或耗时异常
    private const int MaxKeyBytes = 4096;
    private const int MaxSpecBytes = 8 * 1024 * 1024;
    private const long MaxKvCount = 1_000_000;

    private sealed record CacheEntry(long Length, long LastWriteUtcTicks, GgufModelSpec? Spec);

    // 按文件路径+大小+修改时间缓存解析结果，避免扫描目录时重复读取每个 GGUF
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 识别模型文件的 spec：优先使用 GGUF 内嵌 spec，其次读取所在目录的侧车配置。
    /// </summary>
    public static GgufModelSpec? TryReadForModelFile(string ggufPath)
    {
        var embedded = TryReadGguf(ggufPath);
        if (embedded is not null && !string.IsNullOrWhiteSpace(embedded.Family))
        {
            return embedded;
        }

        var dir = Directory.Exists(ggufPath) ? ggufPath : Path.GetDirectoryName(ggufPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            var sidecar = TryReadSidecarSpec(dir, ggufPath);
            if (sidecar is not null && !string.IsNullOrWhiteSpace(sidecar.Family))
            {
                return sidecar;
            }
        }

        return embedded;
    }

    /// <summary>
    /// 仅读取 GGUF 内嵌音频模型 spec，不读取侧车文件；用于多 GGUF 包挑选主模型。
    /// </summary>
    public static GgufModelSpec? TryReadEmbeddedSpec(string ggufPath)
    {
        return TryReadGguf(ggufPath);
    }

    private static GgufModelSpec? TryReadGguf(string ggufPath)
    {
        // 目录不是 GGUF 文件；文件大小或修改时间变化时使缓存失效
        if (Directory.Exists(ggufPath)) return null;
        FileInfo info;
        try
        {
            info = new FileInfo(ggufPath);
            if (!info.Exists) return null;
        }
        catch
        {
            return null;
        }

        if (Cache.TryGetValue(ggufPath, out var cached)
            && cached.Length == info.Length
            && cached.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks)
        {
            return cached.Spec;
        }

        GgufModelSpec? spec = null;
        try
        {
            spec = ReadGgufInternal(ggufPath);
        }
        catch
        {
            // 损坏或非 GGUF 文件直接忽略，后续仍可走文件名启发式识别
            spec = null;
        }

        Cache[ggufPath] = new CacheEntry(info.Length, info.LastWriteTimeUtc.Ticks, spec);
        return spec;
    }

    private static GgufModelSpec? ReadGgufInternal(string path)
    {
        // 以只读共享方式打开，避免与后端加载或其它扫描并发冲突
        using var fs = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        var fileLength = fs.Length;

        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
        var magic = br.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != (byte)'G' || magic[1] != (byte)'G'
            || magic[2] != (byte)'U' || magic[3] != (byte)'F')
        {
            return null;
        }

        var version = br.ReadUInt32();
        if (version < 2)
        {
            // audio.cpp 发布版仅提供 GGUF v2/v3 读取器
            return null;
        }

        br.ReadUInt64(); // tensor_count（仅扫描元数据，不需要张量数量）
        var kvCount = br.ReadUInt64();
        if (kvCount > MaxKvCount)
        {
            return null;
        }

        // 顺序读取 KV 区，只保留 spec 家族名、完整 spec JSON 与 general.name
        string? embeddedFamily = null;
        string? embeddedJson = null;
        string? generalName = null;

        for (ulong i = 0; i < kvCount; i++)
        {
            var key = ReadString(br, fileLength, MaxKeyBytes);
            if (key is null)
            {
                return null;
            }

            var type = br.ReadUInt32();
            var interesting = key is "audiocpp.model_spec.family"
                or "audiocpp.model_spec.json"
                or "general.name";

            if (interesting && type == GgufTypeString)
            {
                var maxBytes = key == "audiocpp.model_spec.json" ? MaxSpecBytes : MaxKeyBytes;
                var value = ReadString(br, fileLength, maxBytes);
                if (value is null)
                {
                    return null;
                }

                switch (key)
                {
                    case "audiocpp.model_spec.family": embeddedFamily = value; break;
                    case "audiocpp.model_spec.json": embeddedJson = value; break;
                    case "general.name": generalName = value; break;
                }
            }
            else
            {
                // 无关字段按类型跳过，保持文件指针正确前进
                SkipValue(br, type, fileLength);
            }
        }

        GgufModelSpec? fromJson = null;
        if (!string.IsNullOrWhiteSpace(embeddedJson))
        {
            fromJson = ParseSpecJson(embeddedJson, embeddedFamily, hasEmbeddedSpec: true);
        }

        if (fromJson is not null && !string.IsNullOrWhiteSpace(fromJson.Family))
        {
            return fromJson;
        }

        var family = FirstNonEmpty(embeddedFamily);
        if (family is null)
        {
            return null;
        }

        return new GgufModelSpec
        {
            Family = family,
            DisplayName = FirstNonEmpty(generalName) ?? family,
            Description = string.Empty,
            HasEmbeddedSpec = true
        };
    }

    private static GgufModelSpec? TryReadSidecarSpec(string dir, string ggufPath)
    {
        // 侧车回退顺序：model_spec.json -> config.json 中的 audiocpp 字段/内联 spec
        try
        {
            var modelSpecPath = Path.Combine(dir, "model_spec.json");
            if (File.Exists(modelSpecPath))
            {
                var parsed = ParseSpecFile(modelSpecPath);
                if (parsed is not null)
                {
                    return parsed;
                }
            }

            var configPath = Path.Combine(dir, "config.json");
            if (!File.Exists(configPath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? family = GetString(root, "audiocpp_family");
            string? specRef = GetString(root, "audiocpp_model_spec");

            if (root.TryGetProperty("audiocpp", out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                family ??= GetString(nested, "family");
                specRef ??= GetString(nested, "model_spec") ?? GetString(nested, "package_spec");
            }

            if (!string.IsNullOrWhiteSpace(specRef))
            {
                var resolved = ResolveRelativePath(dir, specRef);
                if (resolved is not null)
                {
                    var fromRef = ParseSpecFile(resolved);
                    if (fromRef is not null)
                    {
                        return string.IsNullOrWhiteSpace(fromRef.Family) && !string.IsNullOrWhiteSpace(family)
                            ? fromRef with { Family = family }
                            : fromRef;
                    }
                }
                else if (specRef.TrimStart().StartsWith('{'))
                {
                    var inline = ParseSpecJson(specRef, family, hasEmbeddedSpec: false);
                    if (inline is not null)
                    {
                        return inline;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(family))
            {
                return null;
            }

            return new GgufModelSpec
            {
                Family = family.Trim().ToLowerInvariant(),
                DisplayName = Path.GetFileNameWithoutExtension(ggufPath),
                HasEmbeddedSpec = false
            };
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveRelativePath(string baseDir, string relativeOrJson)
    {
        var text = relativeOrJson.Trim();
        if (text.Length == 0 || text.StartsWith('{'))
        {
            return null;
        }

        try
        {
            var candidate = Path.IsPathRooted(text) ? text : Path.Combine(baseDir, text);
            var full = Path.GetFullPath(candidate);
            return File.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    private static GgufModelSpec? ParseSpecFile(string path)
    {
        try
        {
            return ParseSpecJson(File.ReadAllText(path), null, hasEmbeddedSpec: false);
        }
        catch
        {
            return null;
        }
    }

    private static GgufModelSpec? ParseSpecJson(string json, string? familyOverride, bool hasEmbeddedSpec)
    {
        // 只提取扫描/注册需要的字段：family、展示名、描述、任务列表与请求选项名
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var family = FirstNonEmpty(GetString(root, "family"), familyOverride);
        if (family is null)
        {
            return null;
        }

        var tasks = ReadStringArray(root, "tasks");
        var modes = ReadStringArray(root, "modes");
        var requestOptions = ReadRequestOptionNames(root);

        var displayName = FirstNonEmpty(GetString(root, "display_name")) ?? family;
        var description = GetString(root, "description") ?? string.Empty;
        var category = GetString(root, "category") ?? string.Empty;

        return new GgufModelSpec
        {
            Family = family.Trim().ToLowerInvariant(),
            DisplayName = displayName.Trim(),
            Description = description.Trim(),
            Category = category.Trim().ToLowerInvariant(),
            Tasks = tasks,
            Modes = modes,
            RequestOptions = requestOptions,
            HasEmbeddedSpec = hasEmbeddedSpec
        };
    }

    private static HashSet<string> ReadRequestOptionNames(JsonElement root)
    {
        // 仅收集 options.request[].name，用于判断某个模型支持哪些请求参数
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Object)
        {
            return names;
        }

        if (!options.TryGetProperty("request", out var request) || request.ValueKind != JsonValueKind.Array)
        {
            return names;
        }

        foreach (var row in request.EnumerateArray())
        {
            if (row.ValueKind == JsonValueKind.Object)
            {
                var name = GetString(row, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name.Trim());
                }
            }
        }

        return names;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement root, string name)
    {
        var result = new List<string>();
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    result.Add(value.Trim());
                }
            }
        }

        return result;
    }

    private static string? GetString(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }
        return null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    private static string? ReadString(BinaryReader br, long fileLength, int maxBytes)
    {
        // GGUF 字符串格式：uint64 长度 + UTF-8 字节；长度越界或超上限视为损坏
        ulong len = br.ReadUInt64();
        var remaining = fileLength - br.BaseStream.Position;
        if (remaining < 0 || len > (ulong)remaining || len > (ulong)maxBytes)
        {
            return null;
        }

        var bytes = br.ReadBytes((int)len);
        if (bytes.Length != (int)len)
        {
            return null;
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static void SkipString(BinaryReader br, long fileLength)
    {
        ulong len = br.ReadUInt64();
        var remaining = fileLength - br.BaseStream.Position;
        if (remaining < 0 || len > (ulong)remaining)
        {
            throw new InvalidDataException("Invalid GGUF string length.");
        }
        br.BaseStream.Seek((long)len, SeekOrigin.Current);
    }

    private static void SkipFixed(BinaryReader br, ulong count, ulong size, long fileLength)
    {
        if (size != 0 && count > ulong.MaxValue / size)
        {
            throw new InvalidDataException("Invalid GGUF value size.");
        }
        ulong total = count * size;
        var remaining = fileLength - br.BaseStream.Position;
        if (remaining < 0 || total > (ulong)remaining)
        {
            throw new InvalidDataException("GGUF value exceeds file length.");
        }
        br.BaseStream.Seek((long)total, SeekOrigin.Current);
    }

    private static void SkipValue(BinaryReader br, uint type, long fileLength)
    {
        // 标量按 GGUF 类型宽度直接跳过，数组递归读取元素类型与数量后跳过
        switch (type)
        {
            case GgufTypeUint8:
            case GgufTypeInt8:
            case GgufTypeBool:
                SkipFixed(br, 1, 1, fileLength);
                break;
            case GgufTypeUint16:
            case GgufTypeInt16:
                SkipFixed(br, 1, 2, fileLength);
                break;
            case GgufTypeUint32:
            case GgufTypeInt32:
            case GgufTypeFloat32:
                SkipFixed(br, 1, 4, fileLength);
                break;
            case GgufTypeUint64:
            case GgufTypeInt64:
            case GgufTypeFloat64:
                SkipFixed(br, 1, 8, fileLength);
                break;
            case GgufTypeString:
                SkipString(br, fileLength);
                break;
            case GgufTypeArray:
                SkipArray(br, fileLength);
                break;
            default:
                throw new InvalidDataException($"Unknown GGUF metadata type: {type}");
        }
    }

    private static void SkipArray(BinaryReader br, long fileLength)
    {
        var elementType = br.ReadUInt32();
        var count = br.ReadUInt64();

        switch (elementType)
        {
            case GgufTypeUint8:
            case GgufTypeInt8:
            case GgufTypeBool:
                SkipFixed(br, count, 1, fileLength);
                break;
            case GgufTypeUint16:
            case GgufTypeInt16:
                SkipFixed(br, count, 2, fileLength);
                break;
            case GgufTypeUint32:
            case GgufTypeInt32:
            case GgufTypeFloat32:
                SkipFixed(br, count, 4, fileLength);
                break;
            case GgufTypeUint64:
            case GgufTypeInt64:
            case GgufTypeFloat64:
                SkipFixed(br, count, 8, fileLength);
                break;
            case GgufTypeString:
            {
                var remaining = fileLength - br.BaseStream.Position;
                if (remaining < 0 || count > (ulong)remaining / sizeof(ulong))
                {
                    throw new InvalidDataException("Invalid GGUF string array length.");
                }
                for (ulong i = 0; i < count; i++)
                {
                    SkipString(br, fileLength);
                }
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported GGUF array element type: {elementType}");
        }
    }
}
