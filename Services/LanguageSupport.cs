using System.Buffers;

namespace AudioCppDesktop.Services;

/// <summary>
/// 语言支持分类辅助：将上游 languages 字段中的语言代码/名称统一归一化，
/// 归类为中文、英文、多语言、仅其他语言、自动识别，并生成本地化展示文本。
/// </summary>
public static class LanguageSupport
{
    // 缓存地区变体分隔符用于高性能查找
    private static readonly SearchValues<char> CodeSeparators = SearchValues.Create("-_");

    // 常见语言代码/英文名到中文、英文显示名的映射；未收录的代码回退显示原始大写值
    private static readonly Dictionary<string, string> NamesZh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "中文", ["chinese"] = "中文", ["yue"] = "粤语", ["cantonese"] = "粤语",
        ["cmn"] = "普通话", ["zh dialects"] = "中文方言", ["zh-cn"] = "中文",
        ["en"] = "英语", ["eng"] = "英语", ["english"] = "英语",
        ["ja"] = "日语", ["jpn"] = "日语", ["japanese"] = "日语",
        ["ko"] = "韩语", ["kor"] = "韩语", ["korean"] = "韩语",
        ["fr"] = "法语", ["fra"] = "法语", ["french"] = "法语",
        ["de"] = "德语", ["deu"] = "德语", ["german"] = "德语",
        ["es"] = "西班牙语", ["spa"] = "西班牙语", ["spanish"] = "西班牙语",
        ["it"] = "意大利语", ["ita"] = "意大利语", ["italian"] = "意大利语",
        ["pt"] = "葡萄牙语", ["por"] = "葡萄牙语", ["portuguese"] = "葡萄牙语",
        ["ru"] = "俄语", ["rus"] = "俄语", ["russian"] = "俄语",
        ["ar"] = "阿拉伯语", ["ara"] = "阿拉伯语", ["arabic"] = "阿拉伯语",
        ["hi"] = "印地语", ["hin"] = "印地语", ["hindi"] = "印地语",
        ["nl"] = "荷兰语", ["nld"] = "荷兰语", ["dutch"] = "荷兰语",
        ["pl"] = "波兰语", ["pol"] = "波兰语", ["polish"] = "波兰语",
        ["tr"] = "土耳其语", ["tur"] = "土耳其语", ["turkish"] = "土耳其语",
        ["vi"] = "越南语", ["vie"] = "越南语", ["vietnamese"] = "越南语",
        ["th"] = "泰语", ["tha"] = "泰语", ["thai"] = "泰语",
        ["id"] = "印尼语", ["ind"] = "印尼语", ["indonesian"] = "印尼语",
        ["ms"] = "马来语", ["zsm"] = "马来语", ["malay"] = "马来语",
        ["fil"] = "菲律宾语", ["tl"] = "他加禄语", ["tgl"] = "他加禄语",
        ["fa"] = "波斯语", ["fas"] = "波斯语", ["persian"] = "波斯语",
        ["el"] = "希腊语", ["ell"] = "希腊语", ["greek"] = "希腊语",
        ["hu"] = "匈牙利语", ["hun"] = "匈牙利语", ["hungarian"] = "匈牙利语",
        ["cs"] = "捷克语", ["ces"] = "捷克语", ["czech"] = "捷克语",
        ["ro"] = "罗马尼亚语", ["ron"] = "罗马尼亚语", ["romanian"] = "罗马尼亚语",
        ["mk"] = "马其顿语", ["mkd"] = "马其顿语", ["sv"] = "瑞典语", ["swe"] = "瑞典语",
        ["da"] = "丹麦语", ["dan"] = "丹麦语", ["fi"] = "芬兰语", ["fin"] = "芬兰语",
        ["no"] = "挪威语", ["nb"] = "挪威语", ["nob"] = "挪威语", ["nn"] = "新挪威语",
        ["uk"] = "乌克兰语", ["ukr"] = "乌克兰语", ["he"] = "希伯来语", ["heb"] = "希伯来语",
        ["my"] = "缅甸语", ["mya"] = "缅甸语", ["km"] = "高棉语", ["khm"] = "高棉语",
        ["lo"] = "老挝语", ["lao"] = "老挝语", ["sw"] = "斯瓦希里语", ["swa"] = "斯瓦希里语",
        ["et"] = "爱沙尼亚语", ["est"] = "爱沙尼亚语", ["lv"] = "拉脱维亚语", ["lav"] = "拉脱维亚语",
        ["lt"] = "立陶宛语", ["lit"] = "立陶宛语", ["sk"] = "斯洛伐克语", ["slk"] = "斯洛伐克语",
        ["sl"] = "斯洛文尼亚语", ["slv"] = "斯洛文尼亚语", ["hr"] = "克罗地亚语", ["hrv"] = "克罗地亚语",
        ["sr"] = "塞尔维亚语", ["srp"] = "塞尔维亚语", ["bg"] = "保加利亚语", ["bul"] = "保加利亚语",
        ["ca"] = "加泰罗尼亚语", ["cat"] = "加泰罗尼亚语", ["gl"] = "加利西亚语", ["glg"] = "加利西亚语",
        ["eu"] = "巴斯克语", ["eus"] = "巴斯克语", ["cy"] = "威尔士语", ["cym"] = "威尔士语",
        ["ga"] = "爱尔兰语", ["gle"] = "爱尔兰语", ["af"] = "南非荷兰语", ["afr"] = "南非荷兰语",
        ["am"] = "阿姆哈拉语", ["amh"] = "阿姆哈拉语", ["az"] = "阿塞拜疆语", ["aze"] = "阿塞拜疆语",
        ["be"] = "白俄罗斯语", ["bel"] = "白俄罗斯语", ["bn"] = "孟加拉语", ["ben"] = "孟加拉语",
        ["bs"] = "波斯尼亚语", ["bos"] = "波斯尼亚语", ["gu"] = "古吉拉特语", ["guj"] = "古吉拉特语",
        ["ka"] = "格鲁吉亚语", ["kat"] = "格鲁吉亚语", ["kk"] = "哈萨克语", ["kaz"] = "哈萨克语",
        ["kn"] = "卡纳达语", ["kan"] = "卡纳达语", ["ky"] = "吉尔吉斯语", ["kir"] = "吉尔吉斯语",
        ["ml"] = "马拉雅拉姆语", ["mal"] = "马拉雅拉姆语", ["mr"] = "马拉地语", ["mar"] = "马拉地语",
        ["ne"] = "尼泊尔语", ["nep"] = "尼泊尔语", ["pa"] = "旁遮普语", ["pan"] = "旁遮普语",
        ["si"] = "僧伽罗语", ["sin"] = "僧伽罗语", ["ta"] = "泰米尔语", ["tam"] = "泰米尔语",
        ["te"] = "泰卢固语", ["tel"] = "泰卢固语", ["ur"] = "乌尔都语", ["urd"] = "乌尔都语",
        ["uz"] = "乌兹别克语", ["uzb"] = "乌兹别克语", ["ha"] = "豪萨语", ["hau"] = "豪萨语",
        ["mn"] = "蒙古语", ["mon"] = "蒙古语", ["hy"] = "亚美尼亚语", ["hye"] = "亚美尼亚语",
        ["sq"] = "阿尔巴尼亚语", ["sqi"] = "阿尔巴尼亚语", ["is"] = "冰岛语", ["isl"] = "冰岛语",
        ["mt"] = "马耳他语", ["mlt"] = "马耳他语", ["mg"] = "马尔加什语", ["mlg"] = "马尔加什语",
        ["mi"] = "毛利语", ["mri"] = "毛利语", ["haw"] = "夏威夷语", ["bo"] = "藏语",
        ["as"] = "阿萨姆语", ["asm"] = "阿萨姆语", ["or"] = "奥里亚语", ["ori"] = "奥里亚语",
        ["sd"] = "信德语", ["snd"] = "信德语", ["so"] = "索马里语", ["som"] = "索马里语",
        ["tk"] = "土库曼语", ["tuk"] = "土库曼语", ["tg"] = "塔吉克语", ["tgk"] = "塔吉克语",
        ["yo"] = "约鲁巴语", ["yor"] = "约鲁巴语", ["zu"] = "祖鲁语", ["zul"] = "祖鲁语",
        ["xh"] = "科萨语", ["xho"] = "科萨语", ["sn"] = "绍纳语", ["sna"] = "绍纳语",
        ["auto"] = "自动识别", ["multilingual"] = "多语言", ["nospeech"] = "无语音/噪声"
    };

    private static readonly Dictionary<string, string> NamesEn = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "Chinese", ["chinese"] = "Chinese", ["yue"] = "Cantonese", ["cantonese"] = "Cantonese",
        ["cmn"] = "Mandarin", ["zh dialects"] = "Chinese dialects",
        ["en"] = "English", ["eng"] = "English", ["english"] = "English",
        ["ja"] = "Japanese", ["jpn"] = "Japanese", ["japanese"] = "Japanese",
        ["ko"] = "Korean", ["kor"] = "Korean", ["korean"] = "Korean",
        ["fr"] = "French", ["fra"] = "French", ["french"] = "French",
        ["de"] = "German", ["deu"] = "German", ["german"] = "German",
        ["es"] = "Spanish", ["spa"] = "Spanish", ["spanish"] = "Spanish",
        ["it"] = "Italian", ["ita"] = "Italian", ["italian"] = "Italian",
        ["pt"] = "Portuguese", ["por"] = "Portuguese", ["portuguese"] = "Portuguese",
        ["ru"] = "Russian", ["rus"] = "Russian", ["russian"] = "Russian",
        ["ar"] = "Arabic", ["ara"] = "Arabic", ["arabic"] = "Arabic",
        ["hi"] = "Hindi", ["hin"] = "Hindi", ["hindi"] = "Hindi",
        ["nl"] = "Dutch", ["nld"] = "Dutch", ["dutch"] = "Dutch",
        ["pl"] = "Polish", ["pol"] = "Polish", ["polish"] = "Polish",
        ["tr"] = "Turkish", ["tur"] = "Turkish", ["turkish"] = "Turkish",
        ["vi"] = "Vietnamese", ["vie"] = "Vietnamese", ["vietnamese"] = "Vietnamese",
        ["th"] = "Thai", ["tha"] = "Thai", ["thai"] = "Thai",
        ["id"] = "Indonesian", ["ind"] = "Indonesian", ["indonesian"] = "Indonesian",
        ["ms"] = "Malay", ["zsm"] = "Malay", ["malay"] = "Malay",
        ["fil"] = "Filipino", ["tl"] = "Tagalog", ["tgl"] = "Tagalog",
        ["fa"] = "Persian", ["fas"] = "Persian", ["persian"] = "Persian",
        ["el"] = "Greek", ["ell"] = "Greek", ["greek"] = "Greek",
        ["hu"] = "Hungarian", ["hun"] = "Hungarian", ["hungarian"] = "Hungarian",
        ["cs"] = "Czech", ["ces"] = "Czech", ["czech"] = "Czech",
        ["ro"] = "Romanian", ["ron"] = "Romanian", ["romanian"] = "Romanian",
        ["sv"] = "Swedish", ["swe"] = "Swedish", ["da"] = "Danish", ["dan"] = "Danish",
        ["fi"] = "Finnish", ["fin"] = "Finnish", ["no"] = "Norwegian", ["nb"] = "Norwegian",
        ["nn"] = "Nynorsk", ["uk"] = "Ukrainian", ["ukr"] = "Ukrainian",
        ["he"] = "Hebrew", ["heb"] = "Hebrew", ["my"] = "Burmese", ["mya"] = "Burmese",
        ["km"] = "Khmer", ["khm"] = "Khmer", ["lo"] = "Lao", ["lao"] = "Lao",
        ["sw"] = "Swahili", ["swa"] = "Swahili", ["et"] = "Estonian", ["est"] = "Estonian",
        ["lv"] = "Latvian", ["lav"] = "Latvian", ["lt"] = "Lithuanian", ["lit"] = "Lithuanian",
        ["sk"] = "Slovak", ["slk"] = "Slovak", ["sl"] = "Slovenian", ["slv"] = "Slovenian",
        ["hr"] = "Croatian", ["hrv"] = "Croatian", ["sr"] = "Serbian", ["srp"] = "Serbian",
        ["bg"] = "Bulgarian", ["bul"] = "Bulgarian", ["ca"] = "Catalan", ["cat"] = "Catalan",
        ["gl"] = "Galician", ["glg"] = "Galician", ["eu"] = "Basque", ["eus"] = "Basque",
        ["cy"] = "Welsh", ["cym"] = "Welsh", ["ga"] = "Irish", ["gle"] = "Irish",
        ["af"] = "Afrikaans", ["afr"] = "Afrikaans", ["am"] = "Amharic", ["amh"] = "Amharic",
        ["az"] = "Azerbaijani", ["aze"] = "Azerbaijani", ["be"] = "Belarusian", ["bel"] = "Belarusian",
        ["bn"] = "Bengali", ["ben"] = "Bengali", ["bs"] = "Bosnian", ["bos"] = "Bosnian",
        ["auto"] = "Auto", ["multilingual"] = "Multilingual", ["nospeech"] = "No speech"
    };

    public static IReadOnlyList<string> Normalize(IEnumerable<string>? languages)
    {
        // 去空白、转小写并去重，兼容上游中混用的代码、全称与地区变体（如 zh-cn、en-us）
        if (languages is null) return [];
        return
        [
            .. languages
                .Select(l => (l ?? string.Empty).Trim().ToLowerInvariant())
                .Where(l => l.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
        ];
    }

    private static bool IsChineseToken(string token)
    {
        // 覆盖 zh、zh-*、zh_*、zh dialects、cmn/yue/cantonese/chinese 等中文与方言写法
        return token == "zh"
            || token.StartsWith("zh-", StringComparison.Ordinal)
            || token.StartsWith("zh_", StringComparison.Ordinal)
            || token.StartsWith("zh ", StringComparison.Ordinal)
            || token is "cmn" or "yue" or "cantonese" or "chinese"
            || token.Contains("chinese", StringComparison.Ordinal);
    }

    private static bool IsEnglishToken(string token)
    {
        return token == "en"
            || token.StartsWith("en-", StringComparison.Ordinal)
            || token.StartsWith("en_", StringComparison.Ordinal)
            || token is "eng" or "english"
            || token.Contains("english", StringComparison.Ordinal);
    }

    private static bool IsPhraseToken(string token)
    {
        // 上游部分模型使用 "50+ languages"/"multilingual" 等描述性标记表示多语言，不参与单语计数
        return token.Contains("language", StringComparison.Ordinal) || token == "multilingual";
    }

    private static bool IsNoiseToken(string token)
    {
        // auto/nospeech 与描述性多语言短语不计入实际语言种类
        return token is "auto" or "nospeech" || IsPhraseToken(token);
    }

    private static List<string> CanonicalNames(IReadOnlyList<string> langs)
    {
        // 使用英文规范名去重，避免 en/eng/english、zh/zh-cn 等别名被重复统计为多种语言
        return
        [
            .. langs
                .Where(l => !IsNoiseToken(l))
                .Select(l => LocalizeCode(l, isZh: false))
                .Distinct(StringComparer.OrdinalIgnoreCase)
        ];
    }

    public static bool SupportsChinese(IReadOnlyList<string> langs) =>
        langs.Any(IsChineseToken);

    public static int GetDistinctLanguageCount(IReadOnlyList<string> langs) =>
        CanonicalNames(langs).Count;

    public static bool SupportsEnglish(IReadOnlyList<string> langs) =>
        langs.Any(IsEnglishToken);

    public static bool IsAutoOnly(IReadOnlyList<string> langs)
    {
        // 仅声明 auto 且没有其它语言或多语言短语时归为“自动识别”
        return langs.Contains("auto", StringComparer.OrdinalIgnoreCase)
            && !langs.Any(IsPhraseToken)
            && CanonicalNames(langs).Count == 0;
    }

    public static bool IsMultilingual(IReadOnlyList<string> langs)
    {
        // 规范语言种类达到 3 种，或上游直接标注多语言短语时归为多语言
        return langs.Any(IsPhraseToken) || CanonicalNames(langs).Count >= 3;
    }

    public static bool MatchesFilter(IReadOnlyList<string> langs, string? filter)
    {
        // 语言分类筛选条件与界面下拉框 Tag 一一对应
        var key = (filter ?? "all").Trim().ToLowerInvariant();
        return key switch
        {
            "zh" => SupportsChinese(langs),
            "en" => SupportsEnglish(langs),
            "multi" => IsMultilingual(langs),
            "other" => !IsAutoOnly(langs)
                       && !SupportsChinese(langs)
                       && !SupportsEnglish(langs)
                       && CanonicalNames(langs).Count > 0,
            "auto" => langs.Contains("auto", StringComparer.OrdinalIgnoreCase),
            _ => true
        };
    }

    public static string GetShortLabel(IReadOnlyList<string> langs, string langCode)
    {
        // 表格短标签：自动识别 / 多语言 / 单语言名 / 双语名组合
        if (langs.Count == 0) return "—";
        var isZh = string.Equals(langCode, "zh", StringComparison.OrdinalIgnoreCase);
        if (IsAutoOnly(langs))
        {
            return L10n.Get("models.lang_auto_label");
        }

        if (IsMultilingual(langs))
        {
            return L10n.Get("models.lang_multilingual");
        }

        var names = langs
            .Where(l => !IsNoiseToken(l))
            .Select(l => LocalizeCode(l, isZh))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count == 0)
        {
            return langs.Contains("auto", StringComparer.OrdinalIgnoreCase)
                ? L10n.Get("models.lang_auto_label")
                : "—";
        }
        if (names.Count == 1) return names[0];
        if (names.Count == 2) return $"{names[0]} / {names[1]}";
        return L10n.Get("models.lang_multilingual");
    }

    public static string GetTooltip(IReadOnlyList<string> langs, string langCode)
    {
        // 悬停提示展示去重后的完整语言列表，过长时截断并标注剩余数量
        if (langs.Count == 0) return string.Empty;
        var isZh = string.Equals(langCode, "zh", StringComparison.OrdinalIgnoreCase);
        var parts = langs
            .Select(l => LocalizeToken(l, isZh))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (parts.Count <= 18) return string.Join(" / ", parts);
        return string.Join(" / ", parts.Take(18)) + $" … (+{parts.Count - 18})";
    }

    private static string LocalizeToken(string token, bool isZh)
    {
        if (token.Contains("language", StringComparison.Ordinal))
        {
            return isZh
                ? token.Replace("languages", "种语言", StringComparison.OrdinalIgnoreCase)
                : token;
        }
        return LocalizeCode(token, isZh);
    }

    private static string LocalizeCode(string code, bool isZh)
    {
        // 优先精确匹配，其次按 '-'/'_' 前缀匹配地区变体（如 en-us、zh-sichuan）
        var map = isZh ? NamesZh : NamesEn;
        if (map.TryGetValue(code, out var name)) return name;

        var baseCode = code;
        var sep = code.AsSpan().IndexOfAny(CodeSeparators);
        if (sep > 0) baseCode = code[..sep];
        if (map.TryGetValue(baseCode, out var baseName)) return baseName;

        return code.ToUpperInvariant();
    }
}
