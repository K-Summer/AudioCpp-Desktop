using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using AudioCppDesktop.Services;

namespace AudioCppDesktop.Models;

public sealed class GuiSettings
{
    public string PortableRootDir { get; set; } = string.Empty;
    public string ModelsDir { get; set; } = string.Empty;
    public string VoiceDir { get; set; } = string.Empty;
    public string Backend { get; set; } = "cuda";
    public int Port { get; set; } = 18080;
    // 旧版全局常驻上限，仅在新版 TTS/ASR 独立上限未设置时作为兼容回退值
    public int MaxLoadedModels { get; set; } = 1;
    // 新增的 TTS / ASR 独立常驻数量（0=不限制）与空闲卸载分钟数（0=不卸载）；为空时回退到默认值
    public int? MaxLoadedTtsModels { get; set; }
    public int? MaxLoadedAsrModels { get; set; }
    public int? IdleUnloadMinutes { get; set; }
    public int Threads { get; set; } = 4;
    public string DownloadSource { get; set; } = "modelscope";
    public bool CrossLingualMode { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public string Language { get; set; } = string.Empty;
    // 日志显示的最低级别阈值（Debug/Info/Warn/Error）
    public string LogLevel { get; set; } = "Info";
    // 窗口状态持久化：关闭时记录正常窗口的尺寸/位置与最大化/最小化状态，下次启动恢复
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public string WindowState { get; set; } = string.Empty;
    // 服务运行参数 / OpenAI 兼容 API 接入面板折叠状态（默认展开，false=展开）
    public bool ServerSettingsPanelCollapsed { get; set; }
    public bool ApiPanelCollapsed { get; set; }
}

public sealed class ModelEntry : INotifyPropertyChanged
{
    private bool _isInstalled;
    private bool _isDownloading;
    private double _downloadProgress;
    private string _statusText = string.Empty;

    public required string DisplayName { get; init; }
    public required string ModelId { get; init; }
    public required string FileName { get; init; }
    public required string Family { get; init; }
    public required string Task { get; init; }
    public required string HfSubDir { get; init; }
    public required string SizeLabel { get; init; }
    public required string PromptTextReqKey { get; init; }
    public required string DescriptionKey { get; init; }
    public required string License { get; init; }

    // 上游目录动态模型的附加元数据（内置模型这些字段为空，使用本地资源键）
    public string? DescriptionText { get; init; }
    public string? DescriptionTextZh { get; init; }
    public long? SizeBytes { get; init; }
    // 多文件模型包信息：PackageId 用于去重/下载令牌，PackageFiles 为相对仓库的文件列表
    public string? PackageId { get; init; }
    public string? TargetDirectory { get; init; }
    public string? StripPrefix { get; init; }
    public IReadOnlyList<string> PackageFiles { get; init; } = [];
    // 安装后主 GGUF 相对模型根目录的路径，写入 .audiocpp-desktop-package.json 清单
    public string? PrimaryRelativePath { get; init; }
    public string SourceRepo { get; init; } = "audio-cpp/audio.cpp-gguf";
    public string SourceRevision { get; init; } = "main";
    public bool IsDefaultPackage { get; init; } = true;
    // 是否已同步到 ModelScope 国内镜像（用于按下载源过滤列表）
    public bool MsAvailable { get; init; }
    // TTS 参考类型能力标记，用于参考类型列与筛选
    public bool HasSpeakerReference { get; init; }
    public bool HasBuiltInVoices { get; init; }
    public bool HasVoiceDesign { get; init; }
    // 模型支持的语言代码列表，用于语言分类列与筛选
    public IReadOnlyList<string> Languages { get; init; } = [];

    public bool IsPackageEntry => PackageFiles.Count > 0;
    public bool SupportsModelScope => !IsPackageEntry || MsAvailable;
    public string DownloadKey => !string.IsNullOrWhiteSpace(PackageId) ? $"pkg:{PackageId}" : FileName;
    // DataGrid 大小列排序键：优先使用真实字节数，内置模型从展示文本反推，避免按字符串排序出错
    public long SortSizeBytes => SizeBytes ?? ParseSizeBytes(SizeLabel);

    private static long ParseSizeBytes(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return 0;
        var parts = label.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return 0;
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return 0;
        return parts[1].ToUpperInvariant() switch
        {
            "GB" => (long)Math.Round(value * 1024d * 1024d * 1024d),
            "MB" => (long)Math.Round(value * 1024d * 1024d),
            _ => 0
        };
    }

    // 语言支持展示文本与悬停详情，随界面语言切换刷新
    public string LanguageSupportLabel => LanguageSupport.GetShortLabel(Languages, L10n.CurrentLang);
    public string LanguageSupportTooltip => LanguageSupport.GetTooltip(Languages, L10n.CurrentLang);
    // TTS 参考类型展示文本；ASR 模型不适用，返回占位符
    public string ReferenceTypeLabel => string.Equals(Task, "asr", StringComparison.OrdinalIgnoreCase)
        ? "—"
        : ReferenceTypeSupport.GetLabel(HasSpeakerReference, HasBuiltInVoices, HasVoiceDesign, Languages);
    public string ReferenceTypeTooltip => string.Equals(Task, "asr", StringComparison.OrdinalIgnoreCase)
        ? string.Empty
        : ReferenceTypeSupport.GetLabel(HasSpeakerReference, HasBuiltInVoices, HasVoiceDesign, Languages);

    public string PromptTextRequirement => L10n.Get(PromptTextReqKey);
    public string Description
    {
        get
        {
            // 中文界面优先显示动态模型的中文说明；缺失时依次回退英文说明、内置本地化键
            if (string.Equals(L10n.CurrentLang, "zh", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(DescriptionTextZh))
            {
                return DescriptionTextZh!;
            }
            if (!string.IsNullOrWhiteSpace(DescriptionText))
            {
                return DescriptionText!;
            }
            if (!string.IsNullOrWhiteSpace(DescriptionTextZh))
            {
                return DescriptionTextZh!;
            }
            return string.IsNullOrWhiteSpace(DescriptionKey) ? string.Empty : L10n.Get(DescriptionKey);
        }
    }

    public bool IsInstalled
    {
        get => _isInstalled;
        set { if (_isInstalled != value) { _isInstalled = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActionLabel)); } }
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        set { if (_isDownloading != value) { _isDownloading = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActionLabel)); } }
    }

    public double DownloadProgress
    {
        get => _downloadProgress;
        set { if (Math.Abs(_downloadProgress - value) > 0.05) { _downloadProgress = value; OnPropertyChanged(); } }
    }

    public string StatusText
    {
        get => _statusText;
        set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
    }

    public string ActionLabel => IsDownloading
        ? L10n.Get("models.action_cancel")
        : (IsInstalled ? L10n.Get("models.action_installed") : L10n.Get("models.action_download"));

    public void NotifyLanguageChanged()
    {
        // 语言切换后刷新所有本地化计算属性（含语言支持与参考类型列）
        OnPropertyChanged(nameof(PromptTextRequirement));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(ActionLabel));
        OnPropertyChanged(nameof(LanguageSupportLabel));
        OnPropertyChanged(nameof(LanguageSupportTooltip));
        OnPropertyChanged(nameof(ReferenceTypeLabel));
        OnPropertyChanged(nameof(ReferenceTypeTooltip));
        if (!IsDownloading)
        {
            StatusText = IsInstalled ? L10n.Get("models.status_installed") : L10n.Get("models.status_not_downloaded");
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class InstalledModelInfo
{
    public required string Id { get; init; }
    public required string Family { get; init; }
    public required string Task { get; init; }
    public string Mode { get; init; } = "offline";
    public required string FileName { get; init; }
    public required string FullPath { get; init; }
    // 从 GGUF 内嵌 spec 或文件名推断的展示信息与默认请求参数（写入 server.json）
    public string DisplayName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public Dictionary<string, object> DefaultRequestOptions { get; init; } = [];

    public string ChipToolTip
    {
        get
        {
            // 列表标签悬停提示：显示名称、文件名及后端识别出的家族/任务/模式
            var title = string.IsNullOrWhiteSpace(DisplayName) ? FileName : DisplayName;
            return $"{title}\n{FileName}\nfamily={Family}, task={Task}, mode={Mode}";
        }
    }
}

public sealed class VoiceItem : INotifyPropertyChanged
{
    private string _promptText = string.Empty;

    public required string Name { get; init; }
    public required string FilePath { get; init; }
    public required string SizeText { get; init; }
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML 数据绑定需要实例属性")]
    public string RenameLabel => L10n.Get("voices.rename");

    public string PromptText
    {
        get => _promptText;
        set { if (_promptText != value) { _promptText = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
