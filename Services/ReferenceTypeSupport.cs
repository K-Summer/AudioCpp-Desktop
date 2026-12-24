namespace AudioCppDesktop.Services;

/// <summary>
/// TTS 参考类型分类辅助：依据上游 capabilities 中的 speaker_reference、
/// built_in_voices、voice_design 标记生成展示标签与筛选判断。
/// </summary>
public static class ReferenceTypeSupport
{
    public static bool IsCrossLingualClone(bool speakerReference, IReadOnlyList<string> languages)
    {
        // 支持参考音频克隆且覆盖 2 种及以上语言时视为跨语种克隆
        return speakerReference && LanguageSupport.GetDistinctLanguageCount(languages) >= 2;
    }

    public static bool IsNoReference(bool speakerReference, bool builtInVoices, bool voiceDesign)
    {
        // 三种参考方式均不支持时归为无参考音色
        return !speakerReference && !builtInVoices && !voiceDesign;
    }

    public static string GetLabel(bool speakerReference, bool builtInVoices, bool voiceDesign, IReadOnlyList<string> languages)
    {
        // 多能力模型按“跨语种/参考音频克隆 -> 内置音色 -> 声音设计”顺序组合显示
        var parts = new List<string>();
        if (speakerReference)
        {
            parts.Add(IsCrossLingualClone(speakerReference, languages)
                ? L10n.Get("models.ref_cross")
                : L10n.Get("models.ref_clone"));
        }
        if (builtInVoices) parts.Add(L10n.Get("models.ref_builtin"));
        if (voiceDesign) parts.Add(L10n.Get("models.ref_design"));
        if (parts.Count == 0) parts.Add(L10n.Get("models.ref_none"));
        return string.Join(" / ", parts);
    }

    public static bool MatchesFilter(
        bool speakerReference,
        bool builtInVoices,
        bool voiceDesign,
        IReadOnlyList<string> languages,
        string? filter)
    {
        // 筛选条件与界面下拉框 Tag 对应；clone 匹配所有参考音频克隆模型（含跨语种）
        var key = (filter ?? "all").Trim().ToLowerInvariant();
        return key switch
        {
            "cross" => IsCrossLingualClone(speakerReference, languages),
            "clone" => speakerReference,
            "builtin" => builtInVoices,
            "design" => voiceDesign,
            "none" => IsNoReference(speakerReference, builtInVoices, voiceDesign),
            _ => true
        };
    }
}
