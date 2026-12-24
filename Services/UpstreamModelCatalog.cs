using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AudioCppDesktop.Services;

// 上游模型目录快照：schema 递增用于在字段结构变化时自动使旧本地缓存失效
public sealed class UpstreamCatalogDocument
{
    public int Schema { get; set; } = 5;
    public string EngineVersion { get; set; } = string.Empty;
    public DateTime? GeneratedUtc { get; set; }
    public List<UpstreamModelFamily> Families { get; set; } = new();

    [JsonIgnore]
    public int PackageCount => Families.Sum(f => f.Packages.Count);
}

public sealed class UpstreamModelFamily
{
    public string Family { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public List<string> Tasks { get; set; } = new();
    public List<string> Modes { get; set; } = new();
    // 语言列表与参考类型能力标记，用于 GUI 分类展示与筛选
    public List<string> Languages { get; set; } = new();
    public bool SupportsSpeakerReference { get; set; }
    public bool SupportsBuiltinVoices { get; set; }
    public bool SupportsVoiceDesign { get; set; }
    public List<UpstreamModelPackage> Packages { get; set; } = new();
}

public sealed class UpstreamModelPackage
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Precision { get; set; } = string.Empty;

    [JsonPropertyName("default")]
    public bool IsDefault { get; set; }

    // 安装布局与下载来源：TargetDirectory/StripPrefix/Files 决定落盘相对路径
    public string TargetDirectory { get; set; } = string.Empty;
    public List<string> Files { get; set; } = new();
    public string? StripPrefix { get; set; }
    public string Repo { get; set; } = string.Empty;
    public string Revision { get; set; } = "main";
    // 仓库文件实际字节总和（展示为 MB/GB）与是否完整同步到 ModelScope 镜像
    public long? SizeBytes { get; set; }
    public bool MsAvailable { get; set; }
}

/// <summary>
/// 上游 audio.cpp 模型目录服务：加载内嵌快照、从 GitHub 拉取最新 model_specs 进行刷新，
/// 补齐文件大小/ModelScope 镜像可用性并缓存最近一次成功结果。
/// </summary>
public static class UpstreamModelCatalog
{
    private const string RepoApiBase = "https://api.github.com/repos/0xShug0/audio.cpp";
    private const string RawBase = "https://raw.githubusercontent.com/0xShug0/audio.cpp";
    private const string JsDelivrBase = "https://cdn.jsdelivr.net/gh/0xShug0/audio.cpp";
    private const string CatalogCacheFileName = "upstream_catalog_cache.json";
    private const int MaxConcurrentDownloads = 6;

    private static readonly Regex ModelSpecPathRegex =
        new(@"^model_specs/[^/]+\.json$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly HttpClient Http = CreateHttpClient();
    // 内嵌中文特点说明映射（family -> 中文描述），按需加载
    private static readonly Lazy<Dictionary<string, string>> ChineseDescriptions = new(LoadChineseDescriptions);

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AudioCpp-Desktop/0.1.1");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    public static string? GetChineseDescription(string family)
    {
        // 动态模型在中文界面优先使用此处的中文说明
        if (string.IsNullOrWhiteSpace(family)) return null;
        return ChineseDescriptions.Value.TryGetValue(family.Trim(), out var text) && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;
    }

    private static Dictionary<string, string> LoadChineseDescriptions()
    {
        // 从程序集内嵌资源 upstream_descriptions_zh.json 读取中文说明
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resource = asm.GetManifestResourceNames()
                .FirstOrDefault(name => name.EndsWith("upstream_descriptions_zh.json", StringComparison.OrdinalIgnoreCase));
            if (resource is null) return result;
            using var stream = asm.GetManifestResourceStream(resource);
            if (stream is null) return result;
            using var reader = new StreamReader(stream);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd());
            if (map is not null)
            {
                foreach (var kv in map) result[kv.Key] = kv.Value;
            }
        }
        catch
        {
            // 中文说明为可选资源，读取失败时回退英文描述
        }
        return result;
    }

    public static bool IsFresh(UpstreamCatalogDocument? doc)
    {
        // 在线目录缓存有效期为 24 小时
        if (doc?.GeneratedUtc is null) return false;
        return DateTime.UtcNow - doc.GeneratedUtc.Value < TimeSpan.FromHours(24);
    }

    public static UpstreamCatalogDocument? LoadEmbedded()
    {
        // 加载内嵌 v0.9.9 快照（含大小、语言、参考能力与镜像标记），保证离线也可用
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resource = asm.GetManifestResourceNames()
                .FirstOrDefault(name => name.EndsWith("upstream_catalog.json", StringComparison.OrdinalIgnoreCase));
            if (resource is null) return null;

            using var stream = asm.GetManifestResourceStream(resource);
            if (stream is null) return null;
            using var reader = new StreamReader(stream);
            return Normalize(JsonSerializer.Deserialize<UpstreamCatalogDocument>(reader.ReadToEnd(), JsonOptions));
        }
        catch
        {
            return null;
        }
    }

    public static UpstreamCatalogDocument? LoadCache()
    {
        foreach (var path in GetCacheCandidatePaths())
        {
            if (!File.Exists(path)) continue;
            try
            {
                var doc = JsonSerializer.Deserialize<UpstreamCatalogDocument>(File.ReadAllText(path), JsonOptions);
                // 低于当前 schema 的旧缓存缺少大小/语言/能力字段，直接忽略以强制回退新快照
                if (doc is null || doc.Schema < 5) continue;
                var normalized = Normalize(doc);
                if (normalized is not null && normalized.Families.Count > 0) return normalized;
            }
            catch
            {
                // 缓存损坏时尝试下一个候选路径
            }
        }
        return null;
    }

    public static void SaveCache(UpstreamCatalogDocument doc)
    {
        try
        {
            var json = JsonSerializer.Serialize(doc, JsonOptions);
            foreach (var path in GetCacheCandidatePaths())
            {
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path, json);
                    return;
                }
                catch
                {
                    // 便携目录只读时尝试回退到用户本地应用数据目录
                }
            }
        }
        catch
        {
            // 缓存写入为尽力而为，失败不影响本次目录使用
        }
    }

    public static UpstreamCatalogDocument MergeWithFallback(
        UpstreamCatalogDocument primary,
        UpstreamCatalogDocument? fallback)
    {
        // 在线结果缺失的家族从内嵌快照补齐；同时继承两边已知的文件大小，避免新目录无体积列
        if (fallback is null) return primary;

        var familySet = new HashSet<string>(
            primary.Families.Select(f => f.Family),
            StringComparer.OrdinalIgnoreCase);
        var merged = new UpstreamCatalogDocument
        {
            Schema = primary.Schema,
            EngineVersion = primary.EngineVersion,
            GeneratedUtc = primary.GeneratedUtc,
            Families = primary.Families.Select(CloneFamily).ToList()
        };
        foreach (var family in fallback.Families)
        {
            if (!familySet.Contains(family.Family))
            {
                merged.Families.Add(CloneFamily(family));
            }
        }

        var knownSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in new[] { fallback, primary })
        {
            foreach (var family in doc.Families)
            {
                foreach (var pkg in family.Packages)
                {
                    if (pkg.SizeBytes is > 0) knownSizes[pkg.Id] = pkg.SizeBytes.Value;
                }
            }
        }
        foreach (var family in merged.Families)
        {
            foreach (var pkg in family.Packages)
            {
                if (!pkg.SizeBytes.HasValue && knownSizes.TryGetValue(pkg.Id, out var size))
                {
                    pkg.SizeBytes = size;
                }
            }
        }

        return Normalize(merged) ?? primary;
    }

    private static UpstreamModelFamily CloneFamily(UpstreamModelFamily f) => new()
    {
        Family = f.Family,
        DisplayName = f.DisplayName,
        Description = f.Description,
        Category = f.Category,
        Status = f.Status,
        Tasks = new List<string>(f.Tasks),
        Modes = new List<string>(f.Modes),
        Languages = new List<string>(f.Languages),
        SupportsSpeakerReference = f.SupportsSpeakerReference,
        SupportsBuiltinVoices = f.SupportsBuiltinVoices,
        SupportsVoiceDesign = f.SupportsVoiceDesign,
        Packages = f.Packages.Select(p => new UpstreamModelPackage
        {
            Id = p.Id,
            DisplayName = p.DisplayName,
            Description = p.Description,
            Precision = p.Precision,
            IsDefault = p.IsDefault,
            TargetDirectory = p.TargetDirectory,
            Files = new List<string>(p.Files),
            StripPrefix = p.StripPrefix,
            Repo = p.Repo,
            Revision = p.Revision,
            SizeBytes = p.SizeBytes,
            MsAvailable = p.MsAvailable
        }).ToList()
    };

    private static UpstreamCatalogDocument? Normalize(UpstreamCatalogDocument? doc)
    {
        // 统一修正 schema、空集合与非法大小，并过滤仅保留 TTS/ASR 相关家族
        if (doc is null) return null;
        doc.Schema = doc.Schema <= 0 ? 5 : Math.Max(doc.Schema, 5);
        doc.Families ??= new List<UpstreamModelFamily>();
        doc.Families = doc.Families.Where(IsSpeechModelFamily).ToList();
        foreach (var family in doc.Families)
        {
            family.Tasks ??= new List<string>();
            family.Modes ??= new List<string>();
            family.Languages ??= new List<string>();
            family.Packages ??= new List<UpstreamModelPackage>();
            foreach (var pkg in family.Packages)
            {
                pkg.Files ??= new List<string>();
                pkg.Revision = string.IsNullOrWhiteSpace(pkg.Revision) ? "main" : pkg.Revision.Trim();
                if (pkg.SizeBytes is <= 0) pkg.SizeBytes = null;
            }
        }
        return doc;
    }

    private static bool IsSpeechModelFamily(UpstreamModelFamily family)
    {
        var category = (family.Category ?? string.Empty).Trim().ToLowerInvariant();
        if (category is not ("" or "tts" or "asr" or "community"))
        {
            return false;
        }

        var tasks = family.Tasks ?? new List<string>();
        return tasks.Any(task =>
        {
            var t = task.Trim().ToLowerInvariant();
            return t is "tts" or "clone" or "cloning" or "clon" or "design" or "vdes" or "asr";
        });
    }

    public static string? GetCachePathForDisplay()
    {
        return GetCacheCandidatePaths().FirstOrDefault(File.Exists);
    }

    private static IEnumerable<string> GetCacheCandidatePaths()
    {
        yield return Path.Combine(AppContext.BaseDirectory, CatalogCacheFileName);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
        {
            yield return Path.Combine(local, "AudioCppDesktop", CatalogCacheFileName);
        }
    }

    public static async Task<UpstreamCatalogDocument?> FetchLatestAsync(
        IEnumerable<string> fallbackFamilies,
        UpstreamCatalogDocument? existingCatalog = null,
        CancellationToken ct = default)
    {
        // 整体超时 110 秒，避免单个慢请求拖住启动时的后台目录刷新
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overallCts.CancelAfter(TimeSpan.FromSeconds(110));
        var token = overallCts.Token;

        string? tag = null;
        try
        {
            tag = await GetLatestReleaseTagAsync(token);
        }
        catch
        {
            tag = null;
        }

        var refName = string.IsNullOrWhiteSpace(tag) ? "main" : tag;
        List<string> specPaths;
        try
        {
            specPaths = await GetSpecPathsAsync(refName, token);
        }
        catch
        {
            specPaths = new List<string>();
        }

        if (specPaths.Count == 0)
        {
            // GitHub 目录列举失败时，按当前已知家族名构造 spec 路径作为兜底
            specPaths = fallbackFamilies
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(f => $"model_specs/{f.Trim().ToLowerInvariant()}.json")
                .ToList();
        }
        if (specPaths.Count == 0) return null;

        // 并发拉取并解析各家族 spec，单个失败不影响其它家族
        var families = new ConcurrentBag<UpstreamModelFamily>();
        using var gate = new SemaphoreSlim(MaxConcurrentDownloads);
        var tasks = specPaths.Select(async path =>
        {
            try
            {
                await gate.WaitAsync(token);
            }
            catch
            {
                return;
            }

            try
            {
                var text = await FetchTextWithFallbackAsync(path, string.IsNullOrWhiteSpace(tag) ? null : tag, token);
                if (string.IsNullOrWhiteSpace(text)) return;
                var family = ParseSpec(text);
                if (family is not null) families.Add(family);
            }
            catch
            {
                // 跳过失败家族的 spec，其余模型目录仍正常加载
            }
            finally
            {
                gate.Release();
            }
        });

        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            // 各任务内部已捕获异常
        }

        if (families.Count == 0) return null;

        var document = new UpstreamCatalogDocument
        {
            Schema = 5,
            EngineVersion = string.IsNullOrWhiteSpace(tag) ? "latest" : tag.TrimStart('v', 'V'),
            GeneratedUtc = DateTime.UtcNow,
            Families = families
                .OrderBy(f => f.Family, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        // 先继承已有大小，再仅为缺失大小的新包查询仓库元数据
        if (existingCatalog is not null)
        {
            InheritKnownSizes(document, existingCatalog);
        }
        try
        {
            await FillMissingSizesAsync(document, token);
        }
        catch
        {
            // 体积补齐为尽力而为，失败不影响目录下载功能
        }
        try
        {
            await FillModelScopeAvailabilityAsync(document, existingCatalog, token);
        }
        catch
        {
            // 镜像可用性检查失败时沿用已有标记
        }
        return document;
    }

    /// <summary>
    /// 读取 ModelScope 国内镜像仓库文件列表，按包内文件是否全部存在来标记 MsAvailable；
    /// 镜像请求失败时沿用 incoming existingCatalog 中的旧标记。
    /// </summary>
    private static async Task FillModelScopeAvailabilityAsync(
        UpstreamCatalogDocument document,
        UpstreamCatalogDocument? existingCatalog,
        CancellationToken ct)
    {
        HashSet<string>? mirrorFiles = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var url = "https://modelscope.cn/api/v1/models/HereIsMark/audio.cpp-gguf/repo/files?Revision=master&Recursive=true";
            using var resp = await Http.GetAsync(url, timeout.Token);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(timeout.Token);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("Data", out var data)
                    && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("Files", out var files)
                    && files.ValueKind == JsonValueKind.Array)
                {
                    mirrorFiles = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var file in files.EnumerateArray())
                    {
                        if (file.ValueKind != JsonValueKind.Object) continue;
                        if (file.TryGetProperty("Type", out var type) && type.ValueKind == JsonValueKind.String
                            && !string.Equals(type.GetString(), "blob", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (file.TryGetProperty("Path", out var path) && path.ValueKind == JsonValueKind.String)
                        {
                            var value = path.GetString();
                            if (!string.IsNullOrEmpty(value)) mirrorFiles.Add(value);
                        }
                    }
                }
            }
        }
        catch
        {
            mirrorFiles = null;
        }

        // 仅主仓库 audio-cpp/audio.cpp-gguf 的包会出现在该 ModelScope 镜像中
        var existingAvailability = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (existingCatalog is not null)
        {
            foreach (var family in existingCatalog.Families)
            {
                foreach (var pkg in family.Packages)
                {
                    existingAvailability[pkg.Id] = pkg.MsAvailable;
                }
            }
        }

        foreach (var family in document.Families)
        {
            foreach (var pkg in family.Packages)
            {
                if (mirrorFiles is not null)
                {
                    pkg.MsAvailable = string.Equals(pkg.Repo, "audio-cpp/audio.cpp-gguf", StringComparison.OrdinalIgnoreCase)
                        && pkg.Files.Count > 0
                        && pkg.Files.All(mirrorFiles.Contains);
                }
                else if (existingAvailability.TryGetValue(pkg.Id, out var known))
                {
                    pkg.MsAvailable = known;
                }
            }
        }
    }

    private static void InheritKnownSizes(UpstreamCatalogDocument primary, UpstreamCatalogDocument existing)
    {
        // 按 package id 复用旧目录中已获取的字节大小，减少刷新时的网络请求
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in existing.Families)
        {
            foreach (var pkg in family.Packages)
            {
                if (pkg.SizeBytes is > 0) sizes[pkg.Id] = pkg.SizeBytes.Value;
            }
        }
        foreach (var family in primary.Families)
        {
            foreach (var pkg in family.Packages)
            {
                if (!pkg.SizeBytes.HasValue && sizes.TryGetValue(pkg.Id, out var size))
                {
                    pkg.SizeBytes = size;
                }
            }
        }
    }

    private static async Task FillMissingSizesAsync(UpstreamCatalogDocument doc, CancellationToken ct)
    {
        // 按 仓库@修订 分组并发查询文件树，同一仓库只请求一次
        var missingPackages = doc.Families
            .SelectMany(f => f.Packages)
            .Where(p => !p.SizeBytes.HasValue)
            .ToList();
        if (missingPackages.Count == 0) return;

        var repoKeys = missingPackages
            .Select(p => $"{p.Repo}@{p.Revision}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var repoSizeMaps = new ConcurrentDictionary<string, Dictionary<string, long>?>(StringComparer.OrdinalIgnoreCase);
        using var gate = new SemaphoreSlim(6);
        var tasks = repoKeys.Select(async key =>
        {
            try
            {
                await gate.WaitAsync(ct);
            }
            catch
            {
                return;
            }
            try
            {
                var parts = key.Split('@', 2);
                var repo = parts[0];
                var rev = parts.Length > 1 ? parts[1] : "main";
                var map = await FetchRepoFileSizesAsync(repo, rev, ct);
                repoSizeMaps[key] = map;
            }
            catch
            {
                // 查询失败时保留未知大小，后续刷新再补齐
            }
            finally
            {
                gate.Release();
            }
        });
        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            return;
        }

        // 仅当包内全部文件都能查到大小且总和有效时，才写入 SizeBytes
        foreach (var pkg in missingPackages)
        {
            if (!repoSizeMaps.TryGetValue($"{pkg.Repo}@{pkg.Revision}", out var map) || map is null) continue;
            long total = 0;
            var complete = true;
            foreach (var file in pkg.Files)
            {
                if (!map.TryGetValue(file, out var size) || size <= 0)
                {
                    complete = false;
                    break;
                }
                total += size;
            }
            if (complete && total > 0) pkg.SizeBytes = total;
        }
    }

    private static async Task<Dictionary<string, long>?> FetchRepoFileSizesAsync(string repo, string revision, CancellationToken ct)
    {
        // 优先使用国内可访问的 hf-mirror.com，失败再回退 HuggingFace 官方 API
        var bases = new[] { "https://hf-mirror.com", "https://huggingface.co" };
        foreach (var baseUrl in bases)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var url = $"{baseUrl}/api/models/{repo}/tree/{Uri.EscapeDataString(revision)}?recursive=true";
                using var resp = await Http.GetAsync(url, timeout.Token);
                if (!resp.IsSuccessStatusCode) continue;
                var json = await resp.Content.ReadAsStringAsync(timeout.Token);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;

                var map = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (!item.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String
                        || !string.Equals(typeProp.GetString(), "file", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!item.TryGetProperty("path", out var pathProp) || pathProp.ValueKind != JsonValueKind.String) continue;
                    var path = pathProp.GetString();
                    if (string.IsNullOrEmpty(path)) continue;

                    long size = 0;
                    // LFS 文件的真实大小在 lfs.size 中，普通文件取 size 字段
                    if (item.TryGetProperty("lfs", out var lfs) && lfs.ValueKind == JsonValueKind.Object
                        && lfs.TryGetProperty("size", out var lfsSize) && lfsSize.ValueKind == JsonValueKind.Number
                        && lfsSize.TryGetInt64(out var lfsValue))
                    {
                        size = lfsValue;
                    }
                    else if (item.TryGetProperty("size", out var sizeProp) && sizeProp.ValueKind == JsonValueKind.Number
                             && sizeProp.TryGetInt64(out var sizeValue))
                    {
                        size = sizeValue;
                    }
                    map[path] = size;
                }
                return map;
            }
            catch
            {
                // 当前端点失败时尝试下一个镜像
            }
        }
        return null;
    }

    private static async Task<string?> GetLatestReleaseTagAsync(CancellationToken ct)
    {
        // 查询最新 release tag；失败时调用方回退到 main 分支
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var resp = await Http.GetAsync($"{RepoApiBase}/releases/latest", timeout.Token);
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync(timeout.Token);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String)
        {
            return tag.GetString();
        }
        return null;
    }

    private static async Task<List<string>> GetSpecPathsAsync(string refName, CancellationToken ct)
    {
        var paths = new List<string>();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var url = $"{RepoApiBase}/git/trees/{Uri.EscapeDataString(refName)}?recursive=1";
            using var resp = await Http.GetAsync(url, timeout.Token);
            if (!resp.IsSuccessStatusCode) return paths;
            var json = await resp.Content.ReadAsStringAsync(timeout.Token);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tree", out var tree) || tree.ValueKind != JsonValueKind.Array)
            {
                return paths;
            }

            foreach (var item in tree.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("path", out var pathProp) || pathProp.ValueKind != JsonValueKind.String) continue;
                var path = pathProp.GetString();
                if (!string.IsNullOrWhiteSpace(path) && ModelSpecPathRegex.IsMatch(path))
                {
                    paths.Add(path);
                }
            }
        }
        catch
        {
            // 列举失败时由调用方按已知家族名回退
        }
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<string?> FetchTextWithFallbackAsync(string path, string? tag, CancellationToken ct)
    {
        var refs = new List<string>();
        if (!string.IsNullOrWhiteSpace(tag)) refs.Add(tag);
        refs.Add("main");

        foreach (var gitRef in refs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var urls = new[]
            {
                $"{JsDelivrBase}@{Uri.EscapeDataString(gitRef)}/{path}",
                $"{RawBase}/{Uri.EscapeDataString(gitRef)}/{path}"
            };
            foreach (var url in urls)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(14));
                    using var resp = await Http.GetAsync(url, timeout.Token);
                    if (!resp.IsSuccessStatusCode) continue;
                    var text = await resp.Content.ReadAsStringAsync(timeout.Token);
                    if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith('{'))
                    {
                        return text;
                    }
                }
                catch
                {
                    // 当前镜像失败时尝试下一个镜像
                }
            }
        }
        return null;
    }

    private static UpstreamModelFamily? ParseSpec(string json)
    {
        // 解析 model_specs/*.json：仅保留 GGUF 格式、非 gated 且来自 HuggingFace snapshot 的包，
        // 并同步读取 languages 与 capabilities 用于 GUI 分类
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var familyName = GetString(root, "family");
            if (string.IsNullOrWhiteSpace(familyName)) return null;

            var defaultDownload = ParseDownload(
                root.TryGetProperty("package_defaults", out var defaults)
                    && defaults.ValueKind == JsonValueKind.Object
                    && defaults.TryGetProperty("download", out var defDl)
                    ? defDl
                    : default);

            var packages = new List<UpstreamModelPackage>();
            if (root.TryGetProperty("packages", out var pkgArray) && pkgArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pkgArray.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    var format = GetString(p, "format");
                    if (!string.Equals(format, "gguf", StringComparison.OrdinalIgnoreCase)) continue;

                    var pkgDownload = p.TryGetProperty("download", out var pd) && pd.ValueKind == JsonValueKind.Object
                        ? ParseDownload(pd, defaultDownload)
                        : defaultDownload;
                    if (pkgDownload is null
                        || !string.Equals(pkgDownload.Kind, "huggingface_snapshot", StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrWhiteSpace(pkgDownload.Repo)
                        || pkgDownload.Gated)
                    {
                        continue;
                    }

                    var files = ReadStringArray(p, "files")
                        .Select(f => f.Replace('\\', '/'))
                        .Where(IsSafeRelativeFilePath)
                        .ToList();
                    if (files.Count == 0 || !files.Any(f => f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var id = GetString(p, "id");
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    packages.Add(new UpstreamModelPackage
                    {
                        Id = id.Trim(),
                        DisplayName = FirstNonEmpty(GetString(p, "display_name")) ?? id.Trim(),
                        Description = FirstNonEmpty(GetString(p, "description")),
                        Precision = GetString(p, "precision") ?? string.Empty,
                        IsDefault = TryGetBool(p, "default"),
                        TargetDirectory = NormalizeRelativeDirectory(GetString(p, "target_directory")),
                        Files = files,
                        StripPrefix = NormalizeRelativeDirectory(GetString(p, "strip_prefix")),
                        Repo = pkgDownload.Repo.Trim(),
                        Revision = string.IsNullOrWhiteSpace(pkgDownload.Revision) ? "main" : pkgDownload.Revision.Trim()
                    });
                }
            }

            if (packages.Count == 0) return null;

            var capabilityFlags = ReadCapabilityFlags(root);
            var family = new UpstreamModelFamily
            {
                Family = familyName.Trim().ToLowerInvariant(),
                DisplayName = FirstNonEmpty(GetString(root, "display_name")) ?? familyName.Trim(),
                Description = GetString(root, "description") ?? string.Empty,
                Category = GetString(root, "category") ?? string.Empty,
                Status = GetString(root, "status") ?? string.Empty,
                Tasks = ReadStringArray(root, "tasks"),
                Modes = ReadStringArray(root, "modes"),
                Languages = ReadStringArray(root, "languages"),
                SupportsSpeakerReference = capabilityFlags.Contains("speaker_reference"),
                SupportsBuiltinVoices = capabilityFlags.Contains("built_in_voices"),
                SupportsVoiceDesign = capabilityFlags.Contains("voice_design"),
                Packages = packages
            };
            return IsSpeechModelFamily(family) ? family : null;
        }
        catch
        {
            return null;
        }
    }

    private sealed record SpecDownload(string Kind, string Repo, string Revision, bool Gated);

    private static SpecDownload? ParseDownload(JsonElement value, SpecDownload? fallback = null)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return fallback;
        }

        var kind = GetString(value, "kind");
        var repo = GetString(value, "repo");
        var revision = GetString(value, "revision");
        bool? gated = value.TryGetProperty("gated", out var g) && (g.ValueKind == JsonValueKind.True || g.ValueKind == JsonValueKind.False)
            ? g.GetBoolean()
            : null;

        if (fallback is not null)
        {
            kind = string.IsNullOrWhiteSpace(kind) ? fallback.Kind : kind;
            repo = string.IsNullOrWhiteSpace(repo) ? fallback.Repo : repo;
            revision = string.IsNullOrWhiteSpace(revision) ? fallback.Revision : revision;
            gated ??= fallback.Gated;
        }

        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(repo))
        {
            return fallback;
        }

        return new SpecDownload(
            kind.Trim(),
            repo.Trim(),
            string.IsNullOrWhiteSpace(revision) ? "main" : revision.Trim(),
            gated ?? false);
    }

    private static bool IsSafeRelativeFilePath(string path)
    {
        // 防止 spec 中的路径包含绝对路径或 .. 越出安装目录
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.StartsWith('/') || path.StartsWith('\\')) return false;
        if (path.Length >= 2 && path[1] == ':') return false;
        var segments = path.Split('/');
        return segments.All(s => s.Length > 0 && s != "." && s != "..");
    }

    private static string NormalizeRelativeDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var normalized = value.Replace('\\', '/').Trim('/');
        return IsSafeRelativeFilePath(normalized) ? normalized : string.Empty;
    }

    private static HashSet<string> ReadCapabilityFlags(JsonElement root)
    {
        // 汇总所有任务下的 capabilities 字符串，得到 speaker_reference / built_in_voices / voice_design 等标记
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("capabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Object)
        {
            return flags;
        }
        foreach (var task in capabilities.EnumerateObject())
        {
            if (task.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in task.Value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var value = item.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) flags.Add(value.Trim());
                }
            }
        }
        return flags;
    }

    private static List<string> ReadStringArray(JsonElement obj, string name)
    {
        var result = new List<string>();
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value)) result.Add(value.Trim());
            }
        }
        return result;
    }

    private static bool TryGetBool(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out var prop)
            && (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False)
            && prop.GetBoolean();
    }

    private static string? GetString(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }
}
