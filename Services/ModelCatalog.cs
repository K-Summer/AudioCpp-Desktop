using System.Globalization;
using System.IO;
using System.Text.Json;
using AudioCppDesktop.Models;

namespace AudioCppDesktop.Services;

public static class ModelCatalog
{
    public const string AuditedEngineVersion = "0.9.9";
    // 各下载源的仓库/加速地址：ModelScope 内置镜像、ModelScope 动态镜像、HuggingFace 官方与 hf-mirror
    public const string ModelScopeBase = "https://www.modelscope.cn/models/ziansoft/audiocpp-tts-gguf/resolve/master";
    public const string ModelScopeMirrorBase = "https://www.modelscope.cn/models/HereIsMark/audio.cpp-gguf/resolve/master";
    public const string HuggingFaceBase = "https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/main";
    public const string HfMirrorBase = "https://hf-mirror.com";

    // 内置精选模型的语言与参考能力元数据（与上游 spec 保持一致），用于语言/参考类型筛选
    private static readonly string[] LangM5 = ["zh", "yue", "zh-sichuan", "en", "de", "fr", "ja", "ko"];
    private static readonly string[] LangQwen3Tts = ["zh", "en", "ja", "ko", "de", "fr", "ru", "pt", "es", "it"];
    private static readonly string[] LangCosyVoice3 = ["zh", "en", "ja", "ko", "de", "es", "fr", "it", "ru", "yue"];
    private static readonly string[] LangVoxCpm2 = ["ar", "my", "zh", "zh dialects", "da", "nl", "en", "fi", "fr", "de", "el", "he", "hi", "id", "it", "ja", "km", "ko", "lo", "ms", "no", "pl", "pt", "ru", "es", "sw", "sv", "tl", "th", "tr", "vi"];
    private static readonly string[] LangIndexTts2 = ["zh", "en", "ja", "es", "ar"];
    private static readonly string[] LangFunAsr = ["auto", "zh", "en", "ja"];
    private static readonly string[] LangQwen3Asr = ["zh", "en", "yue", "ar", "de", "fr", "es", "pt", "id", "it", "ko", "ru", "th", "vi", "ja", "tr", "hi", "ms", "nl", "sv", "da", "fi", "pl", "cs", "fil", "fa", "el", "hu", "mk", "ro", "zh dialects"];

    public static List<ModelEntry> CreateDefaultCatalog() =>
    [
        new()
        {
            DisplayName = "M5-TTS 50M VoiceClone",
            ModelId = "m5-clone",
            FileName = "m5-tts-50m-voiceclone-q8_0.gguf",
            Family = "m5_tts",
            Task = "clon",
            HfSubDir = "M5-TTS-GGUF",
            SizeLabel = "895 MB",
            PromptTextReqKey = "models.req_exact",
            DescriptionKey = "models.desc.m5-clone",
            License = "Apache-2.0",
            Languages = LangM5,
            HasSpeakerReference = true,
            HasBuiltInVoices = true
        },
        new()
        {
            DisplayName = "Qwen3-TTS 0.6B Base",
            ModelId = "qwen3-clone",
            FileName = "qwen3-tts-12hz-0.6b-base-q8_0.gguf",
            Family = "qwen3_tts",
            Task = "tts",
            HfSubDir = "Qwen3-TTS-12Hz-0.6B-Base-GGUF",
            SizeLabel = "1.85 GB",
            PromptTextReqKey = "models.req_exact",
            DescriptionKey = "models.desc.qwen3-clone",
            License = "Apache-2.0",
            Languages = LangQwen3Tts,
            HasSpeakerReference = true,
            HasVoiceDesign = true
        },
        new()
        {
            DisplayName = "Qwen3-TTS 1.7B Base",
            ModelId = "qwen3-1.7b",
            FileName = "qwen3-tts-12hz-1.7b-base-q8_0_v2.gguf",
            Family = "qwen3_tts",
            Task = "tts",
            HfSubDir = "Qwen3-TTS-12Hz-1.7B-Base-GGUF",
            SizeLabel = "2.51 GB",
            PromptTextReqKey = "models.req_exact",
            DescriptionKey = "models.desc.qwen3-1.7b",
            License = "Apache-2.0",
            Languages = LangQwen3Tts,
            HasSpeakerReference = true,
            HasVoiceDesign = true
        },
        new()
        {
            DisplayName = "CosyVoice 3",
            ModelId = "cosyvoice-3",
            FileName = "cosyvoice3-q8_0.gguf",
            Family = "cosyvoice3",
            Task = "clon",
            HfSubDir = "CosyVoice3-GGUF",
            SizeLabel = "2.10 GB",
            PromptTextReqKey = "models.req_exact",
            DescriptionKey = "models.desc.cosyvoice-3",
            License = "Apache-2.0",
            Languages = LangCosyVoice3,
            HasSpeakerReference = true
        },
        new()
        {
            DisplayName = "VoxCPM 2",
            ModelId = "voxcpm-2",
            FileName = "voxcpm2-q8_0.gguf",
            Family = "voxcpm2",
            Task = "tts",
            HfSubDir = "VoxCPM2-GGUF",
            SizeLabel = "2.75 GB",
            PromptTextReqKey = "models.req_exact",
            DescriptionKey = "models.desc.voxcpm-2",
            License = "Apache-2.0",
            Languages = LangVoxCpm2,
            HasSpeakerReference = true,
            HasVoiceDesign = true
        },
        new()
        {
            DisplayName = "IndexTTS 2.5",
            ModelId = "indextts-2_5",
            FileName = "index-tts2_5-q8_0.gguf",
            Family = "index_tts2",
            Task = "tts",
            HfSubDir = "IndexTTS2.5-GGUF",
            SizeLabel = "3.26 GB",
            PromptTextReqKey = "models.req_none",
            DescriptionKey = "models.desc.indextts-2_5",
            License = "Upstream Non-Commercial",
            Languages = LangIndexTts2,
            HasSpeakerReference = true
        },
        new()
        {
            DisplayName = "Fun-ASR-Nano 2512 (ASR)",
            ModelId = "fun-asr-nano",
            FileName = "fun-asr-nano-2512-q8_0.gguf",
            Family = "fun_asr_nano",
            Task = "asr",
            HfSubDir = "Fun-ASR-Nano-2512-GGUF",
            SizeLabel = "997 MB",
            PromptTextReqKey = "models.req_asr",
            DescriptionKey = "models.desc.fun-asr-nano",
            License = "MIT / Apache-2.0",
            Languages = LangFunAsr
        },
        new()
        {
            DisplayName = "Qwen3-ASR 0.6B (ASR)",
            ModelId = "qwen3-asr",
            FileName = "qwen3-asr-0.6b-q8_0.gguf",
            Family = "qwen3_asr",
            Task = "asr",
            HfSubDir = "Qwen3-ASR-0.6B-GGUF",
            SizeLabel = "1.07 GB",
            PromptTextReqKey = "models.req_asr",
            DescriptionKey = "models.desc.qwen3-asr",
            License = "Apache-2.0",
            Languages = LangQwen3Asr
        }
    ];

    public static string BuildDownloadUrl(ModelEntry entry, string source)
    {
        // 内置单文件模型按下载源拼接地址：ModelScope / hf-mirror / HuggingFace 官方
        if (string.Equals(source, "huggingface", StringComparison.OrdinalIgnoreCase))
        {
            return $"{HuggingFaceBase}/{entry.HfSubDir}/{entry.FileName}";
        }
        if (string.Equals(source, "hfmirror", StringComparison.OrdinalIgnoreCase))
        {
            return $"{HfMirrorBase}/audio-cpp/audio.cpp-gguf/resolve/main/{entry.HfSubDir}/{entry.FileName}";
        }
        return $"{ModelScopeBase}/{entry.FileName}";
    }

    public static bool IsEntryAvailableForSource(ModelEntry entry, string? source)
    {
        // hf-mirror 与 HuggingFace 官方拥有完整目录；ModelScope 仅显示镜像已同步的模型
        if (string.Equals(source, "huggingface", StringComparison.OrdinalIgnoreCase)
            || string.Equals(source, "hfmirror", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return entry.SupportsModelScope;
    }

    public static string FormatSizeLabel(long? bytes)
    {
        // 体积展示统一为 MB/GB（与内置列表格式一致）；未知大小显示占位符
        if (bytes is null || bytes <= 0) return "—";
        const double gib = 1024d * 1024d * 1024d;
        const double mib = 1024d * 1024d;
        if (bytes.Value >= gib)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes.Value / gib:F2} GB");
        }
        var mb = Math.Max(1, Math.Round(bytes.Value / mib));
        return string.Create(CultureInfo.InvariantCulture, $"{mb:F0} MB");
    }

    public static List<ModelEntry> MergeCatalogs(IReadOnlyList<ModelEntry> baseCatalog, UpstreamCatalogDocument doc)
    {
        // 将上游目录转换为界面 ModelEntry：过滤非 TTS/ASR 任务、重复文件名与重复 package id，
        // 并补齐中文说明、真实大小、语言与参考类型能力
        var result = new List<ModelEntry>(baseCatalog);
        var existingFiles = new HashSet<string>(baseCatalog.Select(e => e.FileName), StringComparer.OrdinalIgnoreCase);
        var seenPackageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var family in doc.Families)
        {
            if (string.IsNullOrWhiteSpace(family.Family)) continue;

            var familyName = family.Family.Trim().ToLowerInvariant();
            var tokens = MapSpecTasks(family.Tasks);
            var primaryTask = tokens.Count > 0
                ? ChooseTask(tokens, family.Category)
                : InferTaskFromFamily(familyName);
            var promptReqKey = ChoosePromptReqKey(familyName, tokens);

            foreach (var pkg in family.Packages)
            {
                if (string.IsNullOrWhiteSpace(pkg.Id) || pkg.Files.Count == 0) continue;
                if (!seenPackageIds.Add(pkg.Id)) continue;

                var primaryFile = pkg.Files.FirstOrDefault(f => f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(primaryFile)) continue;

                var leafName = Path.GetFileName(primaryFile.Replace('\\', '/'));
                if (string.IsNullOrWhiteSpace(leafName)) continue;
                if (existingFiles.Contains(leafName)) continue;

                var displayName = !string.IsNullOrWhiteSpace(pkg.DisplayName)
                    ? pkg.DisplayName.Trim()
                    : $"{family.DisplayName} {pkg.Precision}".Trim();
                var description = FirstNonEmpty(
                    pkg.Description,
                    family.Description,
                    family.DisplayName,
                    familyName) ?? familyName;
                var descriptionZh = UpstreamModelCatalog.GetChineseDescription(familyName) ?? description;
                var sizeLabel = FormatSizeLabel(pkg.SizeBytes);
                var modelId = DeriveKnownId(familyName, leafName.ToLowerInvariant()) ?? familyName;
                var repo = string.IsNullOrWhiteSpace(pkg.Repo) ? "audio-cpp/audio.cpp-gguf" : pkg.Repo.Trim();
                var revision = string.IsNullOrWhiteSpace(pkg.Revision) ? "main" : pkg.Revision.Trim();
                var targetDir = NormalizePackageDirectory(pkg.TargetDirectory);
                var stripPrefix = NormalizePackageDirectory(pkg.StripPrefix);
                var primaryRelative = ComputePackageDestinationRelativePath(targetDir, stripPrefix, primaryFile);

                result.Add(new ModelEntry
                {
                    DisplayName = displayName,
                    ModelId = modelId,
                    FileName = leafName,
                    Family = familyName,
                    Task = primaryTask,
                    HfSubDir = targetDir,
                    SizeLabel = sizeLabel,
                    SizeBytes = pkg.SizeBytes,
                    PromptTextReqKey = promptReqKey,
                    DescriptionKey = string.Empty,
                    DescriptionText = description,
                    DescriptionTextZh = descriptionZh,
                    License = family.Status,
                    PackageId = pkg.Id,
                    TargetDirectory = targetDir,
                    StripPrefix = stripPrefix,
                    PrimaryRelativePath = primaryRelative,
                    PackageFiles = pkg.Files,
                    SourceRepo = repo,
                    SourceRevision = revision,
                    IsDefaultPackage = pkg.IsDefault,
                    MsAvailable = pkg.MsAvailable,
                    Languages = LanguageSupport.Normalize(family.Languages),
                    HasSpeakerReference = family.SupportsSpeakerReference,
                    HasBuiltInVoices = family.SupportsBuiltinVoices,
                    HasVoiceDesign = family.SupportsVoiceDesign
                });
            }
        }

        return result;
    }

    public static List<ModelDownloadFile> BuildDownloadFiles(ModelEntry entry, string source, string modelsDir)
    {
        // 生成待下载文件列表：内置单文件直接拼接 URL；多文件包按 TargetDirectory/StripPrefix
        // 计算落盘相对路径，并按下载源选择镜像地址（ModelScope 未同步时禁止下载）
        var result = new List<ModelDownloadFile>();

        if (!entry.IsPackageEntry)
        {
            var url = BuildDownloadUrl(entry, source);
            var destination = EnsurePathUnderModelsDir(modelsDir, entry.FileName);
            result.Add(new ModelDownloadFile(url, destination, ValidateGguf: true));
            return result;
        }

        if (!IsEntryAvailableForSource(entry, source))
        {
            throw new InvalidOperationException(L10n.Get("msg.source_package_requires_hf"));
        }

        var useModelScopeMirror = string.Equals(source, "modelscope", StringComparison.OrdinalIgnoreCase);
        var useHfMirror = string.Equals(source, "hfmirror", StringComparison.OrdinalIgnoreCase);
        foreach (var file in entry.PackageFiles)
        {
            if (string.IsNullOrWhiteSpace(file)) continue;
            var normalizedFile = file.Replace('\\', '/').TrimStart('/');
            var relativeDest = ComputePackageDestinationRelativePath(entry, normalizedFile);
            if (string.IsNullOrWhiteSpace(relativeDest)) continue;

            var destination = EnsurePathUnderModelsDir(modelsDir, relativeDest.Replace('/', Path.DirectorySeparatorChar));
            string url;
            if (useModelScopeMirror)
            {
                url = BuildRemoteFileUrl(ModelScopeMirrorBase, string.Empty, "master", normalizedFile, isFlatBase: true);
            }
            else if (useHfMirror)
            {
                url = BuildRemoteFileUrl(HfMirrorBase, entry.SourceRepo, entry.SourceRevision, normalizedFile, isFlatBase: false);
            }
            else
            {
                url = BuildRemoteFileUrl("https://huggingface.co", entry.SourceRepo, entry.SourceRevision, normalizedFile, isFlatBase: false);
            }
            result.Add(new ModelDownloadFile(url, destination, normalizedFile.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)));
        }

        return result;
    }

    public static string ComputePackageDestinationRelativePath(ModelEntry entry, string filePath)
    {
        // 去除仓库内 strip_prefix 目录前缀后拼接到模型包目标目录下
        return ComputePackageDestinationRelativePath(entry.TargetDirectory, entry.StripPrefix, filePath);
    }

    private static string ComputePackageDestinationRelativePath(string? targetDirectory, string? stripPrefix, string filePath)
    {
        // 例：q8_0/xtts-v2-gpt-q8_0.gguf -> XTTS-v2-Q8/xtts-v2-gpt-q8_0.gguf
        var rel = filePath.Replace('\\', '/').TrimStart('/');
        var prefix = (stripPrefix ?? string.Empty).Replace('\\', '/').Trim('/');
        if (prefix.Length > 0)
        {
            if (rel.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                rel = rel[(prefix.Length + 1)..];
            }
            else if (string.Equals(rel, prefix, StringComparison.OrdinalIgnoreCase))
            {
                rel = string.Empty;
            }
        }

        var target = (targetDirectory ?? string.Empty).Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(target)) return rel;
        if (string.IsNullOrEmpty(rel)) return target;
        return $"{target}/{rel}";
    }

    private static string NormalizePackageDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return value.Replace('\\', '/').Trim('/');
    }

    private static string EnsurePathUnderModelsDir(string modelsDir, string relativePath)
    {
        // 防止目录穿越：最终路径必须仍位于 modelsDir 之下
        var baseFull = Path.GetFullPath(modelsDir);
        var rootWithSep = baseFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(baseFull, relativePath));
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"非法的模型安装路径: {relativePath}");
        }
        return full;
    }

    private static string BuildRemoteFileUrl(
        string hostOrBase,
        string repo,
        string revision,
        string filePath,
        bool isFlatBase)
    {
        // 对 repo/路径逐段 URL 编码；isFlatBase 用于已包含 resolve/master 前缀的镜像地址
        var encodedPath = string.Join("/", filePath.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));
        if (isFlatBase)
        {
            return $"{hostOrBase.TrimEnd('/')}/{encodedPath}";
        }

        var repoClean = (string.IsNullOrWhiteSpace(repo) ? "audio-cpp/audio.cpp-gguf" : repo.Trim()).Trim('/');
        var encodedRepo = string.Join("/", repoClean.Split('/').Select(Uri.EscapeDataString));
        var encodedRev = Uri.EscapeDataString(string.IsNullOrWhiteSpace(revision) ? "main" : revision.Trim());
        return $"{hostOrBase.TrimEnd('/')}/{encodedRepo}/resolve/{encodedRev}/{encodedPath}";
    }

    private static string ChoosePromptReqKey(string family, IReadOnlyList<string> taskTokens)
    {
        // 按家族决定“参考文本要求”列的本地化键：ASR/已知克隆模型/未知模型
        if (taskTokens.Contains("asr")) return "models.req_asr";
        return family switch
        {
            "m5_tts" or "qwen3_tts" or "cosyvoice3" or "voxcpm2" => "models.req_exact",
            "index_tts2" => "models.req_none",
            _ => "models.req_depends"
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    // 上游 spec 任务名到后端任务标识的归一化映射表
    private static readonly Dictionary<string, string> SpecTaskTokenMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tts"] = "tts",
        ["clone"] = "clon",
        ["cloning"] = "clon",
        ["clon"] = "clon",
        ["design"] = "vdes",
        ["vdes"] = "vdes",
        ["music"] = "gen",
        ["sfx"] = "gen",
        ["edit"] = "gen",
        ["audio_generation"] = "gen",
        ["gen"] = "gen",
        ["asr"] = "asr",
        ["vad"] = "vad",
        ["diar"] = "diar",
        ["sep"] = "sep",
        ["vc"] = "vc",
        ["s2s"] = "s2s",
        ["align"] = "align",
        ["speaker"] = "spk",
        ["spk"] = "spk",
        ["svc"] = "svc",
        ["midi"] = "midi",
        ["turn"] = "turn",
        ["wake_word"] = "wake",
        ["wake"] = "wake",
        ["classify"] = "cls",
        ["cls"] = "cls"
    };

    public static List<InstalledModelInfo> ScanInstalledModels(string modelsDir)
    {
        var results = new List<InstalledModelInfo>();
        if (!Directory.Exists(modelsDir)) return results;

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in EnumerateModelFiles(modelsDir))
        {
            var info = BuildInstalledModel(file, usedIds);
            if (info is not null)
            {
                results.Add(info);
            }
        }

        return results;
    }

    // 模型包安装完成后写入目标目录的清单文件名，用于后续扫描时定位主 GGUF
    private const string ManifestFileName = ".audiocpp-desktop-package.json";

    // 已知上游包布局索引：目录相对路径 -> 该目录下各包的主 GGUF 相对路径列表
    private sealed class PackageLayoutIndex
    {
        public Dictionary<string, List<string>> PrimariesByDirectory { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Lazy<PackageLayoutIndex> LayoutIndex = new(BuildLayoutIndex);

    private static PackageLayoutIndex BuildLayoutIndex()
    {
        // 基于内嵌快照预计算每个包的主 GGUF 落盘路径，避免把 vocoder/mmproj 等侧车识别成独立模型
        var index = new PackageLayoutIndex();
        try
        {
            var doc = UpstreamModelCatalog.LoadEmbedded();
            if (doc is null) return index;

            foreach (var family in doc.Families)
            {
                foreach (var pkg in family.Packages)
                {
                    var primary = pkg.Files.FirstOrDefault(f => f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase));
                    if (string.IsNullOrWhiteSpace(primary)) continue;

                    var rel = ComputePackageDestinationRelativePath(pkg.TargetDirectory, pkg.StripPrefix, primary)
                        .Replace('\\', '/');
                    if (string.IsNullOrWhiteSpace(rel)) continue;

                    var dirRel = Path.GetDirectoryName(rel.Replace('/', '\\'))?.Replace('\\', '/') ?? string.Empty;
                    if (!index.PrimariesByDirectory.TryGetValue(dirRel, out var list))
                    {
                        list = new List<string>();
                        index.PrimariesByDirectory[dirRel] = list;
                    }
                    if (!list.Contains(rel, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(rel);
                    }
                }
            }
        }
        catch
        {
            // 布局提示为可选增强，读取失败时退回文件名启发式规则
        }
        return index;
    }

    /// <summary>
    /// 下载成功后在包目录写入安装清单，记录 package_id、family、主 GGUF 相对路径与文件列表。
    /// </summary>
    public static void WriteInstallManifest(string modelsDir, ModelEntry entry)
    {
        if (!entry.IsPackageEntry
            || string.IsNullOrWhiteSpace(entry.TargetDirectory)
            || string.IsNullOrWhiteSpace(entry.PrimaryRelativePath))
        {
            return;
        }

        try
        {
            var targetDir = Path.Combine(modelsDir, entry.TargetDirectory.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(targetDir);
            var manifest = new Dictionary<string, object>
            {
                ["package_id"] = entry.PackageId ?? string.Empty,
                ["family"] = entry.Family,
                ["primary"] = entry.PrimaryRelativePath.Replace('\\', '/'),
                ["files"] = entry.PackageFiles
            };
            var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(targetDir, ManifestFileName), json);
        }
        catch
        {
            // 清单仅用于主文件识别，写入失败不影响模型下载与使用
        }
    }

    private static string? TryReadManifestPrimary(string modelsDir, string dir)
    {
        // 读取并校验清单中的 primary 路径，确保仍位于 modelsDir 内且文件存在
        var manifestPath = Path.Combine(dir, ManifestFileName);
        if (!File.Exists(manifestPath)) return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (!doc.RootElement.TryGetProperty("primary", out var prop) || prop.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var rel = (prop.GetString() ?? string.Empty).Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(rel) || rel.Contains("..", StringComparison.Ordinal)) return null;

            var baseFull = Path.GetFullPath(modelsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(modelsDir, rel.Replace('/', Path.DirectorySeparatorChar)));
            return full.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 删除已下载模型对应的本地文件（单文件模型或模型包及其配套文件、安装清单），
    /// 并清理因此变空的模型包目录；返回实际删除的文件数量。
    /// </summary>
    public static int DeleteInstalledModel(string modelsDir, ModelEntry entry)
    {
        if (string.IsNullOrWhiteSpace(modelsDir)) return 0;

        var files = new List<string>();
        void AddRelative(string? relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return;
            files.Add(EnsurePathUnderModelsDir(modelsDir, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        }

        if (entry.IsPackageEntry)
        {
            foreach (var file in entry.PackageFiles)
            {
                if (string.IsNullOrWhiteSpace(file)) continue;
                var normalized = file.Replace('\\', '/').TrimStart('/');
                AddRelative(ComputePackageDestinationRelativePath(entry, normalized));
            }
            AddRelative(entry.PrimaryRelativePath);

            if (!string.IsNullOrWhiteSpace(entry.TargetDirectory))
            {
                var targetDir = entry.TargetDirectory.Replace('\\', '/').Trim('/');
                if (targetDir.Length > 0)
                {
                    var manifestPath = EnsurePathUnderModelsDir(
                        modelsDir,
                        Path.Combine(targetDir.Replace('/', Path.DirectorySeparatorChar), ManifestFileName));
                    files.Add(manifestPath);

                    // 安装清单记录的文件列表一并纳入删除范围，避免目录变更后遗留历史侧车文件
                    try
                    {
                        if (File.Exists(manifestPath))
                        {
                            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                            if (doc.RootElement.TryGetProperty("files", out var filesProp)
                                && filesProp.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in filesProp.EnumerateArray())
                                {
                                    var repoFile = item.GetString();
                                    if (string.IsNullOrWhiteSpace(repoFile)) continue;
                                    var rel = ComputePackageDestinationRelativePath(
                                        entry,
                                        repoFile.Replace('\\', '/').TrimStart('/'));
                                    AddRelative(rel);
                                }
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // 清单损坏时仍按目录条目记录的 PackageFiles 删除
                    }
                }
            }
        }
        else
        {
            var rootPath = EnsurePathUnderModelsDir(modelsDir, entry.FileName);
            files.Add(rootPath);
            if (!File.Exists(rootPath) && !File.Exists(rootPath + ".part"))
            {
                // 兼容用户手工放入模型子目录的同名单文件模型
                foreach (var match in EnumerateModelFiles(modelsDir)
                    .Where(f => string.Equals(Path.GetFileName(f), entry.FileName, StringComparison.OrdinalIgnoreCase)))
                {
                    files.Add(match);
                }
            }
        }

        var deleted = 0;
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var candidate in new[] { path, path + ".part" })
            {
                if (!File.Exists(candidate)) continue;
                File.Delete(candidate);
                deleted++;
                if (Path.GetDirectoryName(candidate) is { Length: > 0 } directory)
                {
                    touchedDirs.Add(directory);
                }
            }
        }

        // 仅删除位于模型目录内且已为空的子目录，保留模型根目录本身
        var rootFull = Path.GetFullPath(modelsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = rootFull + Path.DirectorySeparatorChar;
        foreach (var dir in touchedDirs.OrderByDescending(d => d.Length))
        {
            try
            {
                var current = dir;
                while (!string.IsNullOrWhiteSpace(current)
                    && current.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(current)
                    && !Directory.EnumerateFileSystemEntries(current).Any())
                {
                    Directory.Delete(current);
                    current = Path.GetDirectoryName(current);
                }
            }
            catch
            {
                // 目录清理失败不影响已完成的文件删除
            }
        }

        return deleted;
    }

    private static IEnumerable<string> EnumerateModelFiles(string modelsDir)
    {
        var files = new List<string>();
        CollectModelFiles(modelsDir, modelsDir, files, depth: 0);

        return files
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }

    private static void CollectModelFiles(string modelsRoot, string dir, List<string> files, int depth)
    {
        // 扫描模型目录：已知包目录按清单/布局只取主 GGUF；未知目录按 model.gguf、
        // 单 GGUF、多 GGUF 主文件启发式或 safetensors 包目录识别
        if (depth > 3) return;

        string[] ggufs;
        string[] subDirs;
        try
        {
            ggufs = Directory.GetFiles(dir, "*.gguf", SearchOption.TopDirectoryOnly);
            subDirs = Directory.GetDirectories(dir);
        }
        catch
        {
            return;
        }

        if (depth > 0)
        {
            // 优先读取安装清单中的主 GGUF（适配自定义仓库/新目录中的多文件包）
            var manifestPrimary = TryReadManifestPrimary(modelsRoot, dir);
            if (manifestPrimary is not null)
            {
                files.Add(manifestPrimary);
                return;
            }

            // 已知上游包布局：只注册主 GGUF，忽略 vocoder/mmproj 等侧车文件
            var relativeDir = Path.GetRelativePath(modelsRoot, dir).Replace('\\', '/').Trim('/');
            if (LayoutIndex.Value.PrimariesByDirectory.TryGetValue(relativeDir, out var knownPrimaries))
            {
                var existing = knownPrimaries
                    .Select(rel => Path.Combine(modelsRoot, rel.Replace('/', Path.DirectorySeparatorChar)))
                    .Where(File.Exists)
                    .ToList();
                files.AddRange(existing);
                // 已知包目录：忽略 vocoder、mmproj 等伴随 GGUF，避免重复注册模型
                return;
            }
        }

        if (ggufs.Length > 0)
        {
            var modelGguf = ggufs.FirstOrDefault(f =>
                string.Equals(Path.GetFileName(f), "model.gguf", StringComparison.OrdinalIgnoreCase));
            if (modelGguf is not null)
            {
                files.Add(modelGguf);
                // model.gguf 标记包根目录，同级其它 GGUF 视为组件/侧车
                if (depth > 0) return;
            }
            else if (depth > 0 && ggufs.Length > 1)
            {
                // 未知多 GGUF 包：优先选择带内嵌 audio.cpp spec 的 GGUF，否则选体积最大的文件作为主模型
                var embedded = ggufs.Where(f => GgufModelInspector.TryReadEmbeddedSpec(f) is not null).ToList();
                var pool = embedded.Count > 0 ? embedded : ggufs.ToList();
                var main = pool
                    .OrderByDescending(f =>
                    {
                        try { return new FileInfo(f).Length; } catch { return 0L; }
                    })
                    .First();
                files.Add(main);
                return;
            }
            else
            {
                files.AddRange(ggufs);
                // 子目录按“一目录一模型”处理不再递归；仅 models 根目录继续扫描子目录
                if (depth > 0) return;
            }
        }
        else if (depth > 0 && LooksLikeModelPackageDirectory(dir))
        {
            // 非 GGUF 包（如 safetensors 目录）通过 model_spec.json / config.json 交给 audio.cpp 加载
            files.Add(dir);
            return;
        }

        foreach (var subDir in subDirs)
        {
            CollectModelFiles(modelsRoot, subDir, files, depth + 1);
        }
    }

    private static bool LooksLikeModelPackageDirectory(string dir)
    {
        try
        {
            if (File.Exists(Path.Combine(dir, "model_spec.json"))) return true;
            if (Directory.GetFiles(dir, "*.safetensors", SearchOption.TopDirectoryOnly).Length > 0) return true;
            if (File.Exists(Path.Combine(dir, "config.json")))
            {
                var configText = File.ReadAllText(Path.Combine(dir, "config.json"));
                return configText.Contains("audiocpp_family", StringComparison.OrdinalIgnoreCase)
                    || configText.Contains("audiocpp_model_spec", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // 目录不可读时跳过
        }
        return false;
    }

    private static InstalledModelInfo? BuildInstalledModel(string file, HashSet<string> usedIds)
    {
        // 优先使用 GGUF 内嵌/侧车 spec 识别家族、任务与默认请求参数；
        // 仅保留 tts/clon/vdes/asr 且类别为 tts/asr/community 的模型
        var fileName = Path.GetFileName(file);
        var lower = fileName.ToLowerInvariant();
        var spec = GgufModelInspector.TryReadForModelFile(file);

        string? family = null;
        string? task = null;
        var mode = "offline";
        string? preferredId = null;
        var displayName = Path.GetFileNameWithoutExtension(fileName);
        var description = string.Empty;
        var options = new Dictionary<string, object>();

        if (spec is not null && !string.IsNullOrWhiteSpace(spec.Family))
        {
            family = spec.Family.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(spec.DisplayName)) displayName = spec.DisplayName.Trim();
            description = spec.Description.Trim();

            var tokens = MapSpecTasks(spec.Tasks);
            task = tokens.Count > 0
                ? ChooseTask(tokens, spec.Category)
                : InferTaskFromFamily(family);
            var allowedTask = task is "tts" or "clon" or "vdes" or "asr";
            var category = (spec.Category ?? string.Empty).Trim().ToLowerInvariant();
            var allowedCategory = category is "" or "tts" or "asr" or "community";
            if (!allowedTask || !allowedCategory)
            {
                return null;
            }
            mode = ChooseMode(spec.Modes);
            preferredId = DeriveKnownId(family, lower);
            options = BuildDefaultRequestOptions(family, spec);
        }
        else
        {
            var legacy = InferLegacyModel(lower);
            if (legacy is null) return null;

            preferredId = legacy.Value.Id;
            family = legacy.Value.Family;
            task = legacy.Value.Task;
            mode = legacy.Value.Mode;
            options = legacy.Value.Options;
        }

        if (string.IsNullOrWhiteSpace(family) || string.IsNullOrWhiteSpace(task)) return null;

        var id = MakeUniqueId(preferredId, family, fileName, usedIds);
        return new InstalledModelInfo
        {
            Id = id,
            Family = family,
            Task = task,
            Mode = mode,
            FileName = fileName,
            FullPath = file,
            DisplayName = displayName,
            Description = description,
            DefaultRequestOptions = options
        };
    }

    private static IReadOnlyList<string> MapSpecTasks(IReadOnlyList<string> specTasks)
    {
        var tokens = new List<string>();
        foreach (var raw in specTasks)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (SpecTaskTokenMap.TryGetValue(raw.Trim(), out var token) && !tokens.Contains(token))
            {
                tokens.Add(token);
            }
        }
        return tokens;
    }

    private static string ChooseTask(IReadOnlyList<string> tokens, string category)
    {
        if (tokens.Count == 0) return "tts";

        bool Has(string token) => tokens.Contains(token);
        if (string.Equals(category, "asr", StringComparison.OrdinalIgnoreCase) && Has("asr")) return "asr";
        if (Has("tts")) return "tts";
        if (Has("asr")) return "asr";
        if (Has("clon")) return "clon";
        if (Has("vdes")) return "vdes";
        return tokens[0];
    }

    private static string InferTaskFromFamily(string family)
    {
        return family.Contains("asr", StringComparison.OrdinalIgnoreCase)
               || family is "fun_asr_nano" or "parakeet_tdt" or "canary_asr"
                   or "cohere_asr" or "cohere_asr2" or "sense_asr" or "moonshine_asr"
            ? "asr"
            : "tts";
    }

    private static string ChooseMode(IReadOnlyList<string> modes)
    {
        if (modes.Count == 0) return "offline";
        foreach (var m in modes)
        {
            if (string.Equals(m, "offline", StringComparison.OrdinalIgnoreCase)) return "offline";
        }
        foreach (var m in modes)
        {
            if (string.Equals(m, "streaming", StringComparison.OrdinalIgnoreCase)) return "streaming";
        }
        return modes[0].Trim().ToLowerInvariant();
    }

    private static Dictionary<string, object> BuildDefaultRequestOptions(string family, GgufModelSpec spec)
    {
        var options = new Dictionary<string, object>();
        // v0.9.9 会拒绝模型 spec 未声明的请求参数，因此只补充内嵌 spec 明确支持的默认值
        if (spec.RequestOptions.Contains("seed"))
        {
            options["seed"] = 123;
        }
        if (string.Equals(family, "m5_tts", StringComparison.OrdinalIgnoreCase)
            && spec.RequestOptions.Contains("language"))
        {
            options["language"] = "zh";
        }
        return options;
    }

    private static string? DeriveKnownId(string family, string lowerFileName)
    {
        return family switch
        {
            "m5_tts" => "m5-clone",
            "cosyvoice3" => "cosyvoice-3",
            "voxcpm2" => "voxcpm-2",
            "fun_asr_nano" => "fun-asr-nano",
            "kokoro_tts" or "kokoro" => "kokoro",
            "pocket_tts" => "pocket-tts",
            "breeze_tts" => "breeze-tts",
            "qwen3_asr" => lowerFileName.Contains("1.7b") ? "qwen3-asr-1.7b" : "qwen3-asr",
            "qwen3_tts" => lowerFileName.Contains("customvoice") ? "qwen3-custom"
                : lowerFileName.Contains("voicedesign") ? "qwen3-design"
                : lowerFileName.Contains("1.7b") ? "qwen3-1.7b"
                : "qwen3-clone",
            "index_tts2" => lowerFileName.Contains("2_5") || lowerFileName.Contains("2.5")
                ? "indextts-2_5" : "indextts-2",
            _ => null
        };
    }

    private static string MakeUniqueId(string? preferredId, string family, string fileName, HashSet<string> usedIds)
    {
        var baseId = preferredId;
        if (string.IsNullOrWhiteSpace(baseId))
        {
            var familyId = SanitizeId(family);
            if (!usedIds.Contains(familyId))
            {
                baseId = familyId;
            }
        }
        if (string.IsNullOrWhiteSpace(baseId))
        {
            baseId = SanitizeId(Path.GetFileNameWithoutExtension(fileName));
        }
        if (string.IsNullOrWhiteSpace(baseId))
        {
            baseId = "model";
        }

        if (usedIds.Add(baseId))
        {
            return baseId;
        }

        // 常用友好 ID 已被占用时（例如不同精度的同一家族），回退到可读的文件名 ID 再加数字后缀
        var stemId = SanitizeId(Path.GetFileNameWithoutExtension(fileName));
        if (!string.IsNullOrWhiteSpace(stemId)
            && !string.Equals(stemId, baseId, StringComparison.OrdinalIgnoreCase)
            && usedIds.Add(stemId))
        {
            return stemId;
        }

        var suffix = 2;
        string candidate;
        do
        {
            candidate = $"{baseId}-{suffix++}";
        }
        while (!usedIds.Add(candidate));
        return candidate;
    }

    private static string SanitizeId(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length);
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }
        return sb.ToString().Trim('-');
    }

    private static (string Id, string Family, string Task, string Mode, Dictionary<string, object> Options)? InferLegacyModel(string lower)
    {
        string? id = null;
        string? family = null;
        var task = "tts";
        var mode = "offline";
        var opts = new Dictionary<string, object>();

        if (lower.Contains("m5-tts") || lower.Contains("m5_tts"))
        {
            id = "m5-clone"; family = "m5_tts"; task = "clon";
            opts = new Dictionary<string, object> { ["language"] = "zh" };
        }
        else if (lower.Contains("qwen3-asr") || lower.Contains("qwen3_asr") || (lower.Contains("qwen3") && lower.Contains("asr")))
        {
            id = lower.Contains("1.7b") ? "qwen3-asr-1.7b" : "qwen3-asr";
            family = "qwen3_asr"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("fun-asr-nano") || lower.Contains("fun_asr_nano"))
        {
            id = "fun-asr-nano"; family = "fun_asr_nano"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("qwen3") && lower.Contains("voicedesign"))
        {
            id = "qwen3-design"; family = "qwen3_tts"; task = "vdes";
        }
        else if (lower.Contains("qwen3") && lower.Contains("customvoice"))
        {
            id = "qwen3-custom"; family = "qwen3_tts"; task = "tts";
        }
        else if (lower.Contains("qwen3") && lower.Contains("1.7b"))
        {
            id = "qwen3-1.7b"; family = "qwen3_tts"; task = "tts";
        }
        else if (lower.Contains("qwen3"))
        {
            id = "qwen3-clone"; family = "qwen3_tts"; task = "tts";
        }
        else if (lower.Contains("index-tts2_5") || lower.Contains("indextts2_5") || lower.Contains("indextts2.5"))
        {
            id = "indextts-2_5"; family = "index_tts2"; task = "tts";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("index-tts2") || lower.Contains("indextts2"))
        {
            id = "indextts-2"; family = "index_tts2"; task = "tts";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("cosyvoice3"))
        {
            id = "cosyvoice-3"; family = "cosyvoice3"; task = "clon";
        }
        else if (lower.Contains("voxcpm2"))
        {
            id = "voxcpm-2"; family = "voxcpm2"; task = "tts";
        }
        else if (lower.Contains("voxcpm1"))
        {
            id = "voxcpm-1"; family = "voxcpm1"; task = "tts";
        }
        else if (lower.Contains("ming3") || lower.Contains("ming-3"))
        {
            id = "ming3-tts"; family = "ming3_tts"; task = "tts";
        }
        else if (lower.Contains("kokoro"))
        {
            id = "kokoro"; family = "kokoro_tts"; task = "tts";
        }
        else if (lower.Contains("pocket"))
        {
            id = "pocket-tts"; family = "pocket_tts"; task = "tts";
        }
        else if (lower.Contains("breeze"))
        {
            id = "breeze-tts"; family = "breeze_tts"; task = "tts";
        }
        else if (lower.Contains("chatterbox"))
        {
            id = "chatterbox"; family = "chatterbox"; task = "tts";
        }
        else if (lower.Contains("fish-audio") || lower.Contains("fish_audio"))
        {
            id = "fish-audio"; family = "fish_audio"; task = "tts";
        }
        else if (lower.Contains("higgs"))
        {
            id = "higgs-tts"; family = "higgs_audio_tts"; task = "tts";
        }
        else if (lower.Contains("irodori") && lower.Contains("v5"))
        {
            id = "irodori-tts-v5"; family = "irodori_tts_v5"; task = "tts";
        }
        else if (lower.Contains("irodori"))
        {
            id = "irodori-tts"; family = "irodori_tts"; task = "tts";
        }
        else if (lower.Contains("omnivoice"))
        {
            id = "omnivoice"; family = "omnivoice"; task = "tts";
        }
        else if (lower.Contains("f5-tts") || lower.Contains("f5_tts"))
        {
            id = "f5-tts"; family = "f5_tts"; task = "tts";
        }
        else if (lower.Contains("piper"))
        {
            id = "piper-tts"; family = "piper_tts"; task = "tts";
        }
        else if (lower.Contains("supertonic"))
        {
            id = "supertonic"; family = "supertonic"; task = "tts";
        }
        else if (lower.Contains("kitten"))
        {
            id = "kitten-tts";
            family = lower.Contains("kitten-tts2") || lower.Contains("kitten_tts2") || lower.Contains("kittentts2")
                ? "kitten_tts2" : "kitten_tts";
            task = "tts";
        }
        else if (lower.Contains("moss-tts-nano") || lower.Contains("moss_tts_nano"))
        {
            id = "moss-tts-nano"; family = "moss_tts_nano"; task = "tts";
        }
        else if (lower.Contains("moss-tts-local") || lower.Contains("moss_tts_local"))
        {
            id = "moss-tts-local"; family = "moss_tts_local"; task = "tts";
        }
        else if (lower.Contains("parakeet"))
        {
            id = "parakeet-tdt"; family = "parakeet_tdt"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("canary"))
        {
            id = "canary-asr"; family = "canary_asr"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("cohere") && lower.Contains("2"))
        {
            id = "cohere-asr2"; family = "cohere_asr2"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("cohere"))
        {
            id = "cohere-asr"; family = "cohere_asr"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("crisperwhisper"))
        {
            id = "crisperwhisper"; family = "crisperwhisper"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("sensevoice"))
        {
            id = "sense-asr"; family = "sense_asr"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("gigaam"))
        {
            id = "gigaam-asr"; family = "gigaam_asr"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("moonshine"))
        {
            id = "moonshine-asr"; family = "moonshine_asr"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("vibevoice-asr") || lower.Contains("vibevoice_asr"))
        {
            id = "vibevoice-asr"; family = "vibevoice_asr"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("vibevoice"))
        {
            id = "vibevoice"; family = "vibevoice"; task = "tts";
        }
        else if (lower.Contains("nemotron") && lower.Contains("asr"))
        {
            id = "nemotron-asr"; family = "nemotron_asr"; task = "asr";
            opts = new Dictionary<string, object>();
        }
        else if (lower.Contains("granite") && lower.Contains("asr"))
        {
            id = "granite5asr"; family = "granite5asr"; task = "asr";
            opts = new Dictionary<string, object>();
        }

        if (id is null || family is null) return null;
        return (id, family, task, mode, opts);
    }
}
