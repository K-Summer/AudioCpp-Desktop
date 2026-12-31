using System.IO;
using AudioCppDesktop.Models;

namespace AudioCppDesktop.Services;

public static class ModelCatalog
{
    public const string ModelScopeBase = "https://www.modelscope.cn/models/ziansoft/audiocpp-tts-gguf/resolve/master";
    public const string HuggingFaceBase = "https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/main";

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
            License = "Apache-2.0"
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
            License = "Apache-2.0"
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
            License = "Apache-2.0"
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
            License = "Apache-2.0"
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
            License = "Apache-2.0"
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
            License = "Upstream Non-Commercial"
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
            License = "MIT / Apache-2.0"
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
            License = "Apache-2.0"
        }
    ];

    public static string BuildDownloadUrl(ModelEntry entry, string source)
    {
        return string.Equals(source, "huggingface", StringComparison.OrdinalIgnoreCase)
            ? $"{HuggingFaceBase}/{entry.HfSubDir}/{entry.FileName}"
            : $"{ModelScopeBase}/{entry.FileName}";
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

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in EnumerateModelFiles(modelsDir))
        {
            var info = BuildInstalledModel(file, seenIds);
            if (info is not null) results.Add(info);
        }
        return results;
    }

    private static IEnumerable<string> EnumerateModelFiles(string modelsDir)
    {
        var files = new List<string>();
        CollectModelFiles(modelsDir, files, depth: 0);
        return files.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }

    private static void CollectModelFiles(string dir, List<string> files, int depth)
    {
        // 顶层平铺的 GGUF 与每模型一个子目录的模型包都纳入扫描；
        // 多 GGUF 子目录优先选择带内嵌 spec 的主模型，否则选体积最大的文件作为主模型。
        if (depth > 2) return;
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

        if (ggufs.Length > 0)
        {
            if (depth == 0 || ggufs.Length == 1)
            {
                files.AddRange(ggufs);
            }
            else
            {
                var embedded = ggufs.Where(f => GgufModelInspector.TryReadEmbeddedSpec(f) is not null).ToList();
                var pool = embedded.Count > 0 ? embedded : [.. ggufs];
                files.Add(pool.OrderByDescending(f =>
                {
                    try { return new FileInfo(f).Length; } catch { return 0L; }
                }).First());
            }
        }

        foreach (var sub in subDirs)
        {
            CollectModelFiles(sub, files, depth + 1);
        }
    }

    private static InstalledModelInfo? BuildInstalledModel(string file, HashSet<string> usedIds)
    {
        // 优先使用 GGUF 内嵌/侧车 spec 识别家族、任务与默认请求参数；
        // 仅保留 tts/clon/vdes/asr 且类别为 tts/asr/community 的模型
        var fileName = Path.GetFileName(file);
        var lower = fileName.ToLowerInvariant();
        var spec = GgufModelInspector.TryReadForModelFile(file);

        string family;
        string task;
        string? preferredId;
        Dictionary<string, object> options;

        if (spec is not null && !string.IsNullOrWhiteSpace(spec.Family))
        {
            family = spec.Family.Trim().ToLowerInvariant();
            var tokens = MapSpecTasks(spec.Tasks);
            task = tokens.Count > 0 ? ChooseTask(tokens, spec.Category) : InferTaskFromFamily(family);
            var category = (spec.Category ?? string.Empty).Trim().ToLowerInvariant();
            var allowedTask = task is "tts" or "clon" or "vdes" or "asr";
            var allowedCategory = category is "" or "tts" or "asr" or "community";
            if (!allowedTask || !allowedCategory) return null;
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
            options = legacy.Value.Options;
        }

        if (string.IsNullOrWhiteSpace(family) || string.IsNullOrWhiteSpace(task)) return null;

        var id = MakeUniqueId(preferredId, family, fileName, usedIds);
        return new InstalledModelInfo
        {
            Id = id,
            Family = family,
            Task = task,
            FileName = fileName,
            FullPath = file,
            DefaultRequestOptions = options
        };
    }

    private static List<string> MapSpecTasks(IReadOnlyList<string> specTasks)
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

    private static string ChooseTask(List<string> tokens, string category)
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

    private static Dictionary<string, object> BuildDefaultRequestOptions(string family, GgufModelSpec spec)
    {
        var options = new Dictionary<string, object>();
        // 后端会拒绝模型 spec 未声明的请求参数，因此只补充内嵌 spec 明确支持的默认值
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
            if (!usedIds.Contains(familyId)) baseId = familyId;
        }
        if (string.IsNullOrWhiteSpace(baseId))
        {
            baseId = SanitizeId(Path.GetFileNameWithoutExtension(fileName));
        }
        if (string.IsNullOrWhiteSpace(baseId)) baseId = "model";

        if (usedIds.Add(baseId)) return baseId;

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

    private static (string Id, string Family, string Task, Dictionary<string, object> Options)? InferLegacyModel(string lower)
    {
        // 无内嵌说明的旧模型：继续按文件名启发式识别，保持既有行为
        string? id = null;
        string? family = null;
        var task = "tts";
        var opts = new Dictionary<string, object> { ["seed"] = 123 };

        if (lower.Contains("m5-tts") || lower.Contains("m5_tts"))
        {
            id = "m5-clone"; family = "m5_tts"; task = "clon";
            opts = new Dictionary<string, object> { ["language"] = "zh", ["seed"] = 2026 };
        }
        else if (lower.Contains("qwen3-asr") || lower.Contains("qwen3_asr") || (lower.Contains("qwen3") && lower.Contains("asr")))
        {
            id = "qwen3-asr"; family = "qwen3_asr"; task = "asr";
            opts = [];
        }
        else if (lower.Contains("fun-asr-nano") || lower.Contains("fun_asr_nano"))
        {
            id = "fun-asr-nano"; family = "fun_asr_nano"; task = "asr";
            opts = [];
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
        }
        else if (lower.Contains("index-tts2") || lower.Contains("indextts2"))
        {
            id = "indextts-2"; family = "index_tts2"; task = "tts";
        }
        else if (lower.Contains("cosyvoice3"))
        {
            id = "cosyvoice-3"; family = "cosyvoice3"; task = "clon";
        }
        else if (lower.Contains("voxcpm2"))
        {
            id = "voxcpm-2"; family = "voxcpm2"; task = "tts";
        }
        else if (lower.Contains("kokoro"))
        {
            id = "kokoro"; family = "kokoro"; task = "tts";
        }
        else if (lower.Contains("pocket"))
        {
            id = "pocket-tts"; family = "pocket_tts"; task = "tts";
        }
        else if (lower.Contains("breeze"))
        {
            id = "breeze-tts"; family = "breeze_tts"; task = "tts";
        }

        if (id is null || family is null) return null;
        return (id, family, task, opts);
    }
}
