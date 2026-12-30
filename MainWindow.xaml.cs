using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using AudioCppDesktop.Models;
using AudioCppDesktop.Services;
using Forms = System.Windows.Forms;

namespace AudioCppDesktop;

public partial class MainWindow : Window
{
    // 复用带缩进的序列化选项，避免每次保存设置时重复创建 JsonSerializerOptions（CA1869）
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private readonly string _settingsPath = Path.Combine(AppContext.BaseDirectory, "gui_settings.json");
    private readonly ServerManager _server = new();
    private readonly Dictionary<string, CancellationTokenSource> _downloadTokens = [];
    // 记录每个下载的开始时间，用于忽略启动初期的误触/双击取消
    private readonly Dictionary<string, DateTime> _downloadStartedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<ModelEntry> _catalog = [];
    private readonly ObservableCollection<InstalledModelInfo> _installedModels = [];
    private readonly ObservableCollection<VoiceItem> _voices = [];
    private readonly ObservableCollection<DeviceUsageRow> _deviceUsageRows = [];
    private readonly ObservableCollection<DailyUsageRow> _dailyUsageRows = [];
    // 设备用量面板：事件推送节流刷新（约 250 ms）+ 每秒定时校准在线状态与调用频率
    private readonly System.Windows.Threading.DispatcherTimer _deviceUsagePushTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };
    private readonly System.Windows.Threading.DispatcherTimer _deviceUsageClockTimer = new()
    {
        Interval = TimeSpan.FromSeconds(1)
    };
    private string? _selectedDeviceId;

    // 选中设备的调用历史：按分页从服务查询并支持最新/最早排序与加载更多
    private const int DeviceCallPageSize = DeviceUsageService.DefaultCallPageSize;
    private readonly ObservableCollection<DeviceCallRow> _selectedDeviceCallRows = [];
    private string? _deviceCallHistoryDeviceId;
    private int _deviceCallLoadedCount;
    private int _deviceCallTotal;
    private bool _deviceCallHasMore;
    private bool _deviceCallSortDescending = true;

    // 模型调用统计面板：事件推送约 250 ms 节流刷新 + 每 5 秒重算时间范围（让超出范围的历史调用自动移出）
    private readonly ObservableCollection<ModelSummaryRow> _modelSummaryRows = [];
    private readonly ObservableCollection<ModelCallRow> _modelCallRows = [];
    private readonly System.Windows.Threading.DispatcherTimer _modelStatsPushTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };
    private readonly System.Windows.Threading.DispatcherTimer _modelStatsClockTimer = new()
    {
        Interval = TimeSpan.FromSeconds(5)
    };
    private string _modelStatsRangeTag = "24h";

    // _baseCatalog 为 8 个内置精选模型；_embeddedCatalog 为内嵌上游快照；_activeCatalogDoc 为当前生效目录
    private List<ModelEntry> _baseCatalog = ModelCatalog.CreateDefaultCatalog();
    private UpstreamCatalogDocument? _embeddedCatalog;
    private UpstreamCatalogDocument? _activeCatalogDoc;
    private bool _catalogRefreshing;
    private GuiSettings _settings = new();
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayShowItem;
    private Forms.ToolStripMenuItem? _trayWebItem;
    private Forms.ToolStripMenuItem? _trayExitItem;
    private bool _forceExit;
    private bool _isShuttingDown;
    private bool _isTranscribing;
    private bool _isRestartingServer;
    private bool _initializing = true;
    private string _lastDefaultTestText = string.Empty;
    // 最近一次快捷试听合成结果（用于保存 WAV/MP3，字节与 API 返回完全一致）
    private byte[]? _lastTestAudioBytes;
    private string _lastTestAudioFormat = MediaConverter.WavFormat;
    // 快捷试听按钮阶段：空闲（合成试听）→ 自动启动服务中 → 合成中 → 试听中（音频就绪并播放）
    private TestSpeakState _testSpeakState = TestSpeakState.Idle;
    // 正在进行的服务启动任务，供快捷试听等服务未启动时等待并复用
    private Task<bool>? _serverStartTask;
    private string? _detectedBackendVersion;
    private string _loggedModelSignature = string.Empty;
    // 记录当前运行中服务配置对应的已安装模型签名，模型增删后据此自动重载服务配置
    private string _serverModelSignature = string.Empty;
    // 三个标签栏各自持有独立视图，保证排序和筛选互不影响
    private readonly ListCollectionView? _recommendedCatalogView;
    private readonly ListCollectionView? _ttsCatalogView;
    private readonly ListCollectionView? _asrCatalogView;
    // 当前生效的模型/参考音频目录与路径输入框显示值（用于区分自动解析结果与用户手工编辑）
    private string _activeModelsDir = string.Empty;
    private string _activeVoiceDir = string.Empty;
    private string _displayedModelsDir = string.Empty;
    private string _displayedVoiceDir = string.Empty;
    private bool _updatingPathInputs;
    private string _loggedScanSignature = string.Empty;
    private bool _compactLayout;
    // 触控交互状态：触控期间隐藏指针，全部手指抬起后短暂延时再恢复鼠标指针
    private readonly HashSet<int> _activeTouchIds = [];
    private readonly System.Windows.Threading.DispatcherTimer _touchCursorRestoreTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(180)
    };
    private bool _touchCursorHidden;
    private bool _logScrollPending;
    private readonly List<LogEntry> _logEntries = [];
    private LogLevel _minLogLevel = LogLevel.Info;
    private const int MaxLogEntries = 2000;

    // 轻量模式：窗口最小化或隐藏至托盘时释放日志文档、表格数据源等界面资源，恢复显示时重建
    private bool _lightweight;
    private int _lightweightVersion;
    private readonly Dictionary<DataGrid, (double Horizontal, double Vertical)> _lightweightScrollOffsets = [];
    private readonly Dictionary<DataGrid, (DataGridColumn Column, ListSortDirection Direction)> _lightweightSortColumns = [];
    private int _lightweightVoicesSelection = -1;

    // 日志级别配色：深色日志面板上的级别徽标、左侧色条与正文颜色
    private static readonly SolidColorBrush LogTimestampBrush = CreateLogBrush(0x64, 0x74, 0x8B);
    private static readonly SolidColorBrush LogDebugAccentBrush = CreateLogBrush(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush LogDebugBadgeForeground = CreateLogBrush(0xE2, 0xE8, 0xF0);
    private static readonly SolidColorBrush LogDebugBadgeBackground = CreateLogBrush(0x1E, 0x29, 0x3B);
    private static readonly SolidColorBrush LogDebugMessageBrush = CreateLogBrush(0xCB, 0xD5, 0xE1);
    private static readonly SolidColorBrush LogInfoAccentBrush = CreateLogBrush(0x38, 0xBD, 0xF8);
    private static readonly SolidColorBrush LogInfoBadgeForeground = CreateLogBrush(0xE0, 0xF2, 0xFE);
    private static readonly SolidColorBrush LogInfoBadgeBackground = CreateLogBrush(0x07, 0x59, 0x85);
    private static readonly SolidColorBrush LogInfoMessageBrush = CreateLogBrush(0xE2, 0xE8, 0xF0);
    private static readonly SolidColorBrush LogWarnAccentBrush = CreateLogBrush(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush LogWarnBadgeForeground = CreateLogBrush(0xFE, 0xF3, 0xC7);
    private static readonly SolidColorBrush LogWarnBadgeBackground = CreateLogBrush(0x92, 0x40, 0x0E);
    private static readonly SolidColorBrush LogWarnMessageBrush = CreateLogBrush(0xFD, 0xE6, 0x8A);
    private static readonly SolidColorBrush LogErrorAccentBrush = CreateLogBrush(0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush LogErrorBadgeForeground = CreateLogBrush(0xFE, 0xE2, 0xE2);
    private static readonly SolidColorBrush LogErrorBadgeBackground = CreateLogBrush(0x99, 0x1B, 0x1B);
    private static readonly SolidColorBrush LogErrorMessageBrush = CreateLogBrush(0xFE, 0xCA, 0xCA);

    public MainWindow()
    {
        InitializeComponent();
        InitTouchInteraction();
        StateChanged += Window_StateChanged;
        IsVisibleChanged += Window_IsVisibleChanged;
        // 为内置推荐 / TTS / ASR 三个列表分别创建视图，并绑定到各自 DataGrid
        _recommendedCatalogView = new ListCollectionView(_catalog);
        _ttsCatalogView = new ListCollectionView(_catalog);
        _asrCatalogView = new ListCollectionView(_catalog);
        ModelGridRec.ItemsSource = _recommendedCatalogView;
        ModelGridTts.ItemsSource = _ttsCatalogView;
        ModelGridAsr.ItemsSource = _asrCatalogView;
        UpdateReferenceFilterAvailability();
        InstalledModelChips.ItemsSource = _installedModels;
        VoicesGrid.ItemsSource = _voices;
        DevicesGrid.ItemsSource = _deviceUsageRows;
        DailyUsageGrid.ItemsSource = _dailyUsageRows;
        DevHistoryGrid.ItemsSource = _selectedDeviceCallRows;
        ModelSummaryGrid.ItemsSource = _modelSummaryRows;
        ModelCallsGrid.ItemsSource = _modelCallRows;
        ModelBarsList.ItemsSource = _modelSummaryRows;
        _deviceUsagePushTimer.Tick += (_, _) =>
        {
            _deviceUsagePushTimer.Stop();
            RefreshDeviceUsage();
        };
        _deviceUsageClockTimer.Tick += (_, _) => RefreshDeviceUsage();
        _modelStatsPushTimer.Tick += (_, _) =>
        {
            _modelStatsPushTimer.Stop();
            RefreshModelStats();
        };
        _modelStatsClockTimer.Tick += (_, _) => RefreshModelStats();
        // 只读日志无需撤销栈，避免 RichTextBox 保留已移除段落的引用
        TxtLogs.IsUndoEnabled = false;
        // 切换回服务页时自动滚动到最新日志
        TxtLogs.IsVisibleChanged += (_, _) =>
        {
            if (TxtLogs.IsVisible) ScrollLogsToEnd();
        };

        _server.LogReceived += line =>
        {
            if (_isShuttingDown) return;
            Dispatcher.BeginInvoke(() => { if (!_isShuttingDown) AppendLog(line); });
        };
        _server.RunningStateChanged += running =>
        {
            if (_isShuttingDown) return;
            Dispatcher.BeginInvoke(() => { if (!_isShuttingDown) UpdateRunningUi(running); });
        };
        _server.DeviceUsage.Updated += () =>
        {
            if (_isShuttingDown) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isShuttingDown || _lightweight) return;
                ScheduleDeviceUsageRefresh();
            });
        };
        _server.ModelCallStats.Updated += () =>
        {
            if (_isShuttingDown) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isShuttingDown || _lightweight) return;
                ScheduleModelStatsRefresh();
            });
        };

        LoadSettings();
        L10n.SetLanguage(_settings.Language);
        LoadInitialCatalog();
        InitTrayIcon();
        ApplySettingsToUi();
        ApplyLanguage();
        _deviceUsageClockTimer.Start();
        _modelStatsClockTimer.Start();
        RestoreWindowState();
        ApplyResponsiveLayout(Width, Height);
        _initializing = false;

        RefreshWorkspaceState();
        AppendLog(L10n.Get("msg.ready"));
        var envServerRoot = ServerManager.DetectEnvironmentPortableRoot();
        if (!string.IsNullOrWhiteSpace(envServerRoot))
        {
            AppendLog(L10n.Format("msg.runtime_from_env", envServerRoot));
        }
        var envModelsDir = ServerManager.DetectEnvironmentModelsDir();
        if (!string.IsNullOrWhiteSpace(envModelsDir))
        {
            AppendLog(L10n.Format("msg.models_dir_from_env", envModelsDir));
        }
        var envVoiceDir = ServerManager.DetectEnvironmentVoiceDir();
        if (!string.IsNullOrWhiteSpace(envVoiceDir))
        {
            AppendLog(L10n.Format("msg.voice_dir_from_env", envVoiceDir));
        }
        Loaded += async (_, _) =>
        {
            // 启动时若恢复了最小化状态，直接进入轻量模式
            if (WindowState == WindowState.Minimized) EnterLightweightMode();
            await RefreshCatalogAsync(force: false);
        };
    }

    private void InitTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        _trayShowItem = new Forms.ToolStripMenuItem("", null, (_, _) => Dispatcher.BeginInvoke(RestoreFromTray));
        _trayWebItem = new Forms.ToolStripMenuItem("", null, (_, _) => Dispatcher.BeginInvoke(() => OpenWebUi_Click(this, new RoutedEventArgs())));
        _trayExitItem = new Forms.ToolStripMenuItem("", null, (_, _) => Dispatcher.BeginInvoke(ExitCompletely));
        menu.Items.Add(_trayShowItem);
        menu.Items.Add(_trayWebItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_trayExitItem);

        Icon trayIcon = SystemIcons.Application;
        try
        {
            if (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            {
                trayIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath) ?? SystemIcons.Application;
            }
        }
        catch
        {
            trayIcon = SystemIcons.Application;
        }

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "AudioCpp Desktop",
            Icon = trayIcon,
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreFromTray);
    }

    private static string AppVersionString
    {
        get
        {
            // 优先使用程序集信息版本：实验分支 CI 构建会注入“日期.提交短哈希”形式的版本号
            var informational = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var text = informational.Split('+')[0].Trim();
                if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase)) text = text[1..];
                if (text.Length > 0) return $"v{text}";
            }
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "v0.1.0" : $"v{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    private void ApplyLanguage()
    {
        var baseName = L10n.Get("app.name");
        Title = $"{baseName} {AppVersionString}";
        TxtAppTitle.Text = baseName;
        TxtVersionBadge.Text = AppVersionString;
        LblRootDir.Text = L10n.Get("header.runtime_dir");
        BtnBrowseRoot.Content = L10n.Get("header.browse");
        BtnRefreshHeader.Content = L10n.Get("header.refresh");
        BtnStart.Content = L10n.Get("header.start");
        BtnStop.Content = L10n.Get("header.stop");
        BtnOpenWebUi.Content = L10n.Get("header.open_webui");

        TabServer.Header = L10n.Get("tab.server");
        TabModels.Header = L10n.Get("tab.models");
        TabVoices.Header = L10n.Get("tab.voices");
        TabDevices.Header = L10n.Get("tab.devices");
        TabModelStats.Header = L10n.Get("tab.model_stats");
        TabAbout.Header = L10n.Get("tab.about");

        AboutTitle.Text = baseName;
        AboutVersionBadge.Text = AppVersionString;
        AboutEngineBadge.Text = $"audio.cpp v{_detectedBackendVersion ?? ModelCatalog.AuditedEngineVersion}";
        AboutDesc.Text = L10n.Get("about.desc");
        AboutLinksHeader.Text = L10n.Get("about.links_header");
        LblCardSelf.Text = L10n.Get("about.link_self");
        LblCardEngine.Text = L10n.Get("about.link_engine");
        LblCardHf.Text = L10n.Get("about.link_hf");
        LblCardMs.Text = L10n.Get("about.link_ms");
        AboutLicenseHeader.Text = L10n.Get("about.license_header");
        AboutLicenseBody.Text = L10n.Get("about.license_body");
        AboutClientsLabel.Text = L10n.Get("about.clients_label");

        LblServerSettings.Text = L10n.Get("server.settings_title");
        LblBackend.Text = L10n.Get("server.backend");
        CbiCuda.Content = L10n.Get("server.backend_cuda");
        CbiCpu.Content = L10n.Get("server.backend_cpu");
        LblPort.Text = L10n.Get("server.port");
        LblMaxTtsModels.Text = L10n.Get("server.max_tts_models");
        LblMaxAsrModels.Text = L10n.Get("server.max_asr_models");
        LblMaxTtsHint.Text = L10n.Get("server.max_slot_hint");
        LblMaxAsrHint.Text = L10n.Get("server.max_slot_hint");
        LblIdleUnload.Text = L10n.Get("server.idle_unload");
        LblIdleUnloadHint.Text = L10n.Get("server.idle_unload_hint");
        ChkCrossLingual.Content = L10n.Get("server.cross_lingual");
        ChkCrossLingual.ToolTip = L10n.Get("server.cross_lingual_tip");
        ChkMinimizeToTray.Content = L10n.Get("server.minimize_tray");

        LblPhoneConnect.Text = L10n.Get("api.title");
        LblLanUrl.Text = L10n.Get("api.lan_url");
        BtnCopyLanUrl.Content = L10n.Get("api.copy_url");
        LblLanUrlIpv6.Text = L10n.Get("api.lan_url_ipv6");
        BtnCopyLanUrlIpv6.Content = L10n.Get("api.copy_url");
        LblModelChipsHint.Text = L10n.Get("api.chips_hint");
        NoModelsHint.Text = L10n.Get("api.no_models_hint");

        LblTestModel.Text = L10n.Get("test.model");
        LblTestVoice.Text = L10n.Get("test.voice");
        var newDefaultTest = L10n.Get("test.default_text");
        if (string.IsNullOrWhiteSpace(TxtTestInput.Text) || TxtTestInput.Text == _lastDefaultTestText || TxtTestInput.Text == "你好，欢迎使用 CloneTTS 电脑端音频合成服务。")
        {
            TxtTestInput.Text = newDefaultTest;
        }
        _lastDefaultTestText = newDefaultTest;
        CmbTestFormat.ToolTip = L10n.Get("test.format_tooltip");
        BtnSaveTestAudio.Content = L10n.Get("test.save");
        BtnSaveTestAudio.ToolTip = L10n.Get("test.save_tooltip");
        UpdateTestSpeakButton();

        LblLiveLogs.Text = L10n.Get("logs.title");
        BtnClearLogs.Content = L10n.Get("logs.clear");
        if (FindName("LblLogLevel") is TextBlock lblLogLevel)
        {
            lblLogLevel.Text = L10n.Get("logs.level");
        }

        LblDlSource.Text = L10n.Get("models.source");
        CbiMs.Content = L10n.Get("models.source_ms");
        CbiMirror.Content = L10n.Get("models.source_hfmirror");
        CbiHf.Content = L10n.Get("models.source_hf");
        // 同步语言/参考类型筛选、模型表头与三个标签栏的多语言文案
        LblModelSearch.Text = L10n.Get("models.search");
        ChkDefaultOnly.Content = L10n.Get("models.default_only");
        LblLanguageFilter.Text = L10n.Get("models.language_filter");
        CbiLangAll.Content = L10n.Get("models.lang_all");
        CbiLangZh.Content = L10n.Get("models.lang_zh");
        CbiLangEn.Content = L10n.Get("models.lang_en");
        CbiLangMulti.Content = L10n.Get("models.lang_multi");
        CbiLangOther.Content = L10n.Get("models.lang_other");
        CbiLangAuto.Content = L10n.Get("models.lang_auto");
        LblReferenceFilter.Text = L10n.Get("models.reference_filter");
        CbiRefAll.Content = L10n.Get("models.ref_all");
        CbiRefCross.Content = L10n.Get("models.ref_cross");
        CbiRefClone.Content = L10n.Get("models.ref_clone");
        CbiRefBuiltin.Content = L10n.Get("models.ref_builtin");
        CbiRefDesign.Content = L10n.Get("models.ref_design");
        CbiRefNone.Content = L10n.Get("models.ref_none");
        UpdateCatalogStatusText();
        LblModelsDir.Text = L10n.Get("models.dir_path_label");
        BtnScanModelsDir.Content = L10n.Get("models.scan_dir");
        BtnBrowseModelsDir.Content = L10n.Get("models.change_dir");
        BtnOpenModelsDir.Content = L10n.Get("models.open_dir");
        BtnRefreshModels.Content = L10n.Get("header.refresh");

        ColModelName.Header = L10n.Get("models.col_name");
        ColModelId.Header = L10n.Get("models.col_id");
        ColModelLanguages.Header = L10n.Get("models.col_languages");
        ColModelSize.Header = L10n.Get("models.col_size");
        ColModelPromptReq.Header = L10n.Get("models.col_req");
        ColModelRefType.Header = L10n.Get("models.col_ref_type");
        ColModelDesc.Header = L10n.Get("models.col_desc");
        ColModelStatus.Header = L10n.Get("models.col_status");
        ColModelAction.Header = L10n.Get("models.col_action");
        TabModelsRecommended.Header = L10n.Get("models.tab_recommended");
        TabModelsTts.Header = L10n.Get("models.tab_tts");
        TabModelsAsr.Header = L10n.Get("models.tab_asr");
        ColRecModelName.Header = L10n.Get("models.col_name");
        ColRecModelId.Header = L10n.Get("models.col_id");
        ColRecModelLanguages.Header = L10n.Get("models.col_languages");
        ColRecModelSize.Header = L10n.Get("models.col_size");
        ColRecModelPromptReq.Header = L10n.Get("models.col_req");
        ColRecModelRefType.Header = L10n.Get("models.col_ref_type");
        ColRecModelDesc.Header = L10n.Get("models.col_desc");
        ColRecModelStatus.Header = L10n.Get("models.col_status");
        ColRecModelAction.Header = L10n.Get("models.col_action");
        ColAsrModelName.Header = L10n.Get("models.col_name");
        ColAsrModelId.Header = L10n.Get("models.col_id");
        ColAsrModelLanguages.Header = L10n.Get("models.col_languages");
        ColAsrModelSize.Header = L10n.Get("models.col_size");
        ColAsrModelPromptReq.Header = L10n.Get("models.col_req");
        ColAsrModelDesc.Header = L10n.Get("models.col_desc");
        ColAsrModelStatus.Header = L10n.Get("models.col_status");
        ColAsrModelAction.Header = L10n.Get("models.col_action");

        BtnImportVoice.Content = L10n.Get("voices.import");
        BtnSavePrompts.Content = L10n.Get("voices.save");
        LblAsrModel.Text = L10n.Get("voices.asr_label");
        BtnTranscribeEmpty.Content = L10n.Get("voices.transcribe_empty");
        LblVoiceDir.Text = L10n.Get("voices.dir_path_label");
        BtnScanVoiceDir.Content = L10n.Get("voices.scan_dir");
        BtnBrowseVoiceDir.Content = L10n.Get("voices.change_dir");
        BtnOpenVoiceDir.Content = L10n.Get("voices.open_dir");
        BtnRefreshVoices.Content = L10n.Get("header.refresh");

        ColVoiceName.Header = L10n.Get("voices.col_name");
        ColVoiceSize.Header = L10n.Get("voices.col_size");
        ColVoicePrompt.Header = L10n.Get("voices.col_prompt");
        ColVoiceRename.Header = L10n.Get("voices.col_rename");
        ColVoiceAsr.Header = L10n.Get("voices.col_asr");
        ColVoicePlay.Header = L10n.Get("voices.col_play");

        // 设备用量面板本地化
        LblDevicesTitle.Text = L10n.Get("devices.title");
        TxtDevicesLiveBadge.Text = L10n.Get("devices.live_badge");
        BtnRefreshDevices.Content = L10n.Get("devices.refresh");
        BtnResetDevices.Content = L10n.Get("devices.reset");
        TxtDevicesHint.Text = L10n.Get("devices.hint");
        LblDevOnline.Text = L10n.Get("devices.overview.online");
        LblDevFreq.Text = L10n.Get("devices.overview.frequency");
        LblDevCalls.Text = L10n.Get("devices.overview.calls");
        LblDevAudio.Text = L10n.Get("devices.overview.audio");
        LblDevGen.Text = L10n.Get("devices.overview.generation");
        LblDevShare.Text = L10n.Get("devices.overview.share");
        LblDevRecv.Text = L10n.Get("devices.overview.received");
        LblDevSent.Text = L10n.Get("devices.overview.sent");
        LblDevicesList.Text = L10n.Get("devices.list_title");
        TxtDevicesListHint.Text = L10n.Get("devices.list_hint");
        ColDevIp.Header = L10n.Get("devices.col.ip");
        ColDevStatus.Header = L10n.Get("devices.col.status");
        ColDevFreq.Header = L10n.Get("devices.col.freq");
        ColDevCalls.Header = L10n.Get("devices.col.calls");
        ColDevFailures.Header = L10n.Get("devices.col.failures");
        ColDevWav.Header = L10n.Get("devices.col.wav");
        ColDevMp3.Header = L10n.Get("devices.col.mp3");
        ColDevAudio.Header = L10n.Get("devices.col.audio");
        ColDevGen.Header = L10n.Get("devices.col.gen");
        ColDevRecv.Header = L10n.Get("devices.col.recv");
        ColDevSent.Header = L10n.Get("devices.col.sent");
        LblDevDetailTitle.Text = L10n.Get("devices.detail_title");
        TxtDevDetailEmpty.Text = L10n.Get("devices.detail_empty");
        LblDevDetailRatio.Text = L10n.Get("devices.detail.ratio");
        LblDevDetailCalls.Text = L10n.Get("devices.detail.calls");
        LblDevDetailFailures.Text = L10n.Get("devices.detail.failures");
        LblDevDetailFrequency.Text = L10n.Get("devices.detail.frequency");
        LblDevDetailAvgGen.Text = L10n.Get("devices.detail.avg_gen");
        LblDevDetailAudio.Text = L10n.Get("devices.detail.audio");
        LblDevDetailGen.Text = L10n.Get("devices.detail.gen");
        LblDevDetailRecv.Text = L10n.Get("devices.detail.recv");
        LblDevDetailSent.Text = L10n.Get("devices.detail.sent");
        LblDevHistoryTitle.Text = L10n.Get("devices.history.title");
        LblDevHistorySort.Text = L10n.Get("devices.history.sort_label");
        CbiDevHistoryDesc.Content = L10n.Get("devices.history.sort_desc");
        CbiDevHistoryAsc.Content = L10n.Get("devices.history.sort_asc");
        TxtDevHistoryEmpty.Text = L10n.Get("devices.history.empty");
        BtnDevHistoryMore.Content = L10n.Get("devices.history.load_more");
        ColDevHistoryTime.Header = L10n.Get("devices.history.col_time");
        ColDevHistoryType.Header = L10n.Get("devices.history.col_type");
        ColDevHistoryEndpoint.Header = L10n.Get("devices.history.col_endpoint");
        ColDevHistoryResult.Header = L10n.Get("devices.history.col_result");
        ColDevHistoryLatency.Header = L10n.Get("devices.history.col_latency");
        ColDevHistoryAudio.Header = L10n.Get("devices.history.col_audio");
        ColDevHistoryFileSize.Header = L10n.Get("devices.history.col_file_size");
        ColDevHistoryDetail.Header = L10n.Get("devices.history.col_detail");
        LblDailyTitle.Text = L10n.Get("devices.daily.title");
        TxtDailyHint.Text = L10n.Get("devices.daily.hint");
        ColDailyDate.Header = L10n.Get("devices.daily.col_date");
        ColDailyCalls.Header = L10n.Get("devices.daily.col_calls");
        ColDailyMix.Header = L10n.Get("devices.daily.col_mix");
        ColDailyAudio.Header = L10n.Get("devices.daily.col_audio");
        ColDailyGen.Header = L10n.Get("devices.daily.col_gen");
        ColDailyRecv.Header = L10n.Get("devices.daily.col_recv");
        ColDailySent.Header = L10n.Get("devices.daily.col_sent");
        RefreshDeviceUsage();

        // 模型调用统计面板本地化
        LblModelStatsTitle.Text = L10n.Get("modelstats.title");
        TxtModelStatsLiveBadge.Text = L10n.Get("modelstats.live_badge");
        LblModelStatsRange.Text = L10n.Get("modelstats.range_label");
        CbiModelRange15m.Content = L10n.Get("modelstats.range.15m");
        CbiModelRange1h.Content = L10n.Get("modelstats.range.1h");
        CbiModelRange6h.Content = L10n.Get("modelstats.range.6h");
        CbiModelRange24h.Content = L10n.Get("modelstats.range.24h");
        CbiModelRange7d.Content = L10n.Get("modelstats.range.7d");
        CbiModelRange30d.Content = L10n.Get("modelstats.range.30d");
        CbiModelRangeAll.Content = L10n.Get("modelstats.range.all");
        BtnRefreshModelStats.Content = L10n.Get("modelstats.refresh");
        BtnResetModelStats.Content = L10n.Get("modelstats.reset");
        TxtModelStatsHint.Text = L10n.Get("modelstats.hint");
        LblModelCalls.Text = L10n.Get("modelstats.overview.calls");
        LblModelRate.Text = L10n.Get("modelstats.overview.success_rate");
        LblModelTokens.Text = L10n.Get("modelstats.overview.tokens");
        LblModelIo.Text = L10n.Get("modelstats.overview.io_tokens");
        LblModelLatency.Text = L10n.Get("modelstats.overview.avg_latency");
        LblModelCount.Text = L10n.Get("modelstats.overview.models");
        LblModelSummaryTitle.Text = L10n.Get("modelstats.summary_title");
        TxtModelSummaryHint.Text = L10n.Get("modelstats.summary_hint");
        ColModelSummaryModel.Header = L10n.Get("modelstats.col.model");
        ColModelSummaryCalls.Header = L10n.Get("modelstats.col.calls");
        ColModelSummaryResult.Header = L10n.Get("modelstats.col.result");
        ColModelSummaryInput.Header = L10n.Get("modelstats.col.input");
        ColModelSummaryOutput.Header = L10n.Get("modelstats.col.output");
        ColModelSummaryTotal.Header = L10n.Get("modelstats.col.total");
        ColModelSummaryLatency.Header = L10n.Get("modelstats.col.latency");
        ColModelSummaryRate.Header = L10n.Get("modelstats.col.rate");
        LblModelChartTitle.Text = L10n.Get("modelstats.chart_title");
        TxtModelChartHint.Text = L10n.Get("modelstats.chart_hint");
        TxtModelBarsEmpty.Text = L10n.Get("modelstats.chart_empty");
        LblModelCallsTitle.Text = L10n.Get("modelstats.calls_title");
        TxtModelCallsHint.Text = L10n.Get("modelstats.calls_hint");
        ColModelCallTime.Header = L10n.Get("modelstats.calls.col_time");
        ColModelCallModel.Header = L10n.Get("modelstats.calls.col_model");
        ColModelCallEndpoint.Header = L10n.Get("modelstats.calls.col_endpoint");
        ColModelCallInput.Header = L10n.Get("modelstats.calls.col_input");
        ColModelCallOutput.Header = L10n.Get("modelstats.calls.col_output");
        ColModelCallTotal.Header = L10n.Get("modelstats.calls.col_total");
        ColModelCallLatency.Header = L10n.Get("modelstats.calls.col_latency");
        ColModelCallStatus.Header = L10n.Get("modelstats.calls.col_status");
        RefreshModelStats();

        if (_trayShowItem is not null) _trayShowItem.Text = L10n.Get("tray.show");
        if (_trayWebItem is not null) _trayWebItem.Text = L10n.Get("tray.webui");
        if (_trayExitItem is not null) _trayExitItem.Text = L10n.Get("tray.exit");
        if (_trayIcon is not null) _trayIcon.Text = baseName;

        foreach (var entry in _catalog) entry.NotifyLanguageChanged();
        UpdateRunningUi(_server.IsRunning);
        RefreshWorkspaceState();
        RefreshPanelSummaries();
        ApplyPanelState();
        ApplyCatalogFilter();
    }

    private void Language_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (CmbLanguage.SelectedValue is string lang)
        {
            _settings.Language = lang;
            L10n.SetLanguage(lang);
            SaveSettings();
            ApplyLanguage();
        }
    }

    private void RestoreFromTray()
    {
        ActivateFromOtherInstance();
    }

    /// <summary>
    /// 由单实例保护逻辑或托盘菜单调用：恢复被隐藏/最小化的主窗口并置前。
    /// Topmost 瞬时置位后复位，用于绕过 Windows 前台窗口激活限制。
    /// </summary>
    public void ActivateFromOtherInstance()
    {
        // 先重建被轻量模式释放的界面内容，再显示窗口，避免出现空白闪烁
        ExitLightweightMode();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        ShowInTaskbar = true;
        Topmost = true;
        Topmost = false;
        Activate();
        Focus();
        AppendLog(L10n.Get("msg.activated_existing"));
    }

    private void ExitCompletely()
    {
        if (_isShuttingDown) return;
        SaveWindowState();
        _isShuttingDown = true;
        _forceExit = true;
        _deviceUsageClockTimer.Stop();
        _deviceUsagePushTimer.Stop();
        _modelStatsClockTimer.Stop();
        _modelStatsPushTimer.Stop();

        foreach (var cts in _downloadTokens.Values)
        {
            try { cts.Cancel(); } catch { }
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        try { _server.Dispose(); } catch { }
        System.Windows.Application.Current.Shutdown();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_forceExit && _settings.MinimizeToTrayOnClose)
        {
            // 关闭到托盘前同样保存当前窗口状态，确保真正退出或下次启动能恢复
            SaveWindowState();
            e.Cancel = true;
            Hide();
            EnterLightweightMode();
            _trayIcon?.ShowBalloonTip(2000, L10n.Get("app.name"), L10n.Get("tray.minimized_tip"), Forms.ToolTipIcon.Info);
            return;
        }
        ExitCompletely();
    }

    private void RestoreWindowState()
    {
        var savedWidth = _settings.WindowWidth;
        var savedHeight = _settings.WindowHeight;
        var hasValidSize = savedWidth is double w && savedHeight is double h
            && double.IsFinite(w) && double.IsFinite(h) && w >= MinWidth && h >= MinHeight;
        if (!hasValidSize)
        {
            // 首次启动或历史尺寸无效：保持 XAML 默认尺寸与 CenterScreen 位置
            return;
        }

        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualWidth = SystemParameters.VirtualScreenWidth;
        var virtualHeight = SystemParameters.VirtualScreenHeight;
        var width = savedWidth!.Value;
        var height = savedHeight!.Value;
        if (double.IsFinite(virtualWidth) && virtualWidth > 0 && double.IsFinite(virtualHeight) && virtualHeight > 0)
        {
            // 分辨率降低或显示器变化时，限制窗口不超出当前虚拟屏幕尺寸
            width = Math.Min(width, Math.Max(MinWidth, virtualWidth));
            height = Math.Min(height, Math.Max(MinHeight, virtualHeight));
        }
        Width = width;
        Height = height;

        var left = _settings.WindowLeft;
        var top = _settings.WindowTop;
        if (left is double l && top is double t && double.IsFinite(l) && double.IsFinite(t)
            && double.IsFinite(virtualWidth) && virtualWidth > 0 && double.IsFinite(virtualHeight) && virtualHeight > 0)
        {
            // 历史位置需与当前桌面有足够可见交集，避免多显示器拔除后窗口出现在屏幕外
            var savedRect = new Rect(l, t, width, height);
            var virtualRect = new Rect(virtualLeft, virtualTop, virtualWidth, virtualHeight);
            var visible = Rect.Intersect(savedRect, virtualRect);
            if (!visible.IsEmpty && visible.Width >= 80 && visible.Height >= 40)
            {
                l = Math.Clamp(l, virtualLeft, Math.Max(virtualLeft, virtualLeft + virtualWidth - width));
                t = Math.Clamp(t, virtualTop, Math.Max(virtualTop, virtualTop + virtualHeight - height));
                Left = l;
                Top = t;
                WindowStartupLocation = WindowStartupLocation.Manual;
            }
        }

        if (Enum.TryParse<WindowState>(_settings.WindowState, ignoreCase: true, out var savedState))
        {
            WindowState = savedState switch
            {
                WindowState.Maximized => WindowState.Maximized,
                WindowState.Minimized => WindowState.Minimized,
                _ => WindowState.Normal
            };
        }
    }

    private void SaveWindowState()
    {
        if (!IsLoaded) return;
        try
        {
            // 最大化/最小化时保存正常还原区域，确保从这两种状态关闭后仍保留原窗口大小和位置
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth, ActualHeight)
                : RestoreBounds;
            if (bounds.IsEmpty || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)
                || bounds.Width < 1 || bounds.Height < 1)
            {
                return;
            }
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
            _settings.WindowState = WindowState switch
            {
                WindowState.Maximized => "Maximized",
                WindowState.Minimized => "Minimized",
                _ => "Normal"
            };
            SaveSettings();
        }
        catch
        {
            // 窗口状态保存失败不应影响正常退出
        }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(e.NewSize.Width, e.NewSize.Height);
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded) return;
        if (WindowState == WindowState.Minimized)
        {
            if (IsVisible) EnterLightweightMode();
        }
        else if (IsVisible)
        {
            ExitLightweightMode();
        }
    }

    private void Window_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // 仅响应主窗口自身可见性变化，忽略子元素可见性事件冒泡
        if (!ReferenceEquals(sender, this)) return;
        if (!IsLoaded) return;
        if (IsVisible) ExitLightweightMode();
        else EnterLightweightMode();
    }

    // 轻量模式：释放日志文档、表格数据源等界面资源，后台服务/下载/托盘保持不变
    private void EnterLightweightMode()
    {
        if (_lightweight || _isShuttingDown) return;
        _lightweight = true;
        _lightweightVersion++;

        _touchCursorRestoreTimer.Stop();
        _deviceUsageClockTimer.Stop();
        _deviceUsagePushTimer.Stop();
        _modelStatsClockTimer.Stop();
        _modelStatsPushTimer.Stop();
        _activeTouchIds.Clear();
        ReleaseTouchCursor();
        _logScrollPending = false;

        // 提交进行中的音色文本编辑，避免卸载表格数据源时丢失未提交内容
        try
        {
            VoicesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            VoicesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        }
        catch
        {
            // 没有进行中的编辑时忽略
        }

        CaptureGridContext(ModelGridRec);
        CaptureGridContext(ModelGridTts);
        CaptureGridContext(ModelGridAsr);
        CaptureGridContext(VoicesGrid);
        CaptureGridContext(DevicesGrid);
        CaptureGridContext(DevHistoryGrid);
        CaptureGridContext(ModelSummaryGrid);
        CaptureGridContext(ModelCallsGrid);
        _lightweightVoicesSelection = VoicesGrid.SelectedIndex;
        _selectedDeviceId = (DevicesGrid.SelectedItem as DeviceUsageRow)?.DeviceId;

        // 释放界面数据源与日志文档，让行容器、文本布局对象等可被回收
        ModelGridRec.ItemsSource = null;
        ModelGridTts.ItemsSource = null;
        ModelGridAsr.ItemsSource = null;
        VoicesGrid.ItemsSource = null;
        DevicesGrid.ItemsSource = null;
        DailyUsageGrid.ItemsSource = null;
        DevHistoryGrid.ItemsSource = null;
        _selectedDeviceCallRows.Clear();
        _deviceCallHistoryDeviceId = null;
        _deviceCallLoadedCount = 0;
        _deviceCallTotal = 0;
        _deviceCallHasMore = false;
        ModelSummaryGrid.ItemsSource = null;
        ModelCallsGrid.ItemsSource = null;
        ModelBarsList.ItemsSource = null;
        InstalledModelChips.ItemsSource = null;
        TxtLogs.Document = CreateLogDocument();

        ScheduleLightweightTrim();
    }

    // 退出轻量模式：重建被释放的界面数据源与日志文档，并恢复滚动位置、排序标记等上下文
    private void ExitLightweightMode()
    {
        if (!_lightweight) return;
        _lightweight = false;
        _lightweightVersion++;
        var restoreDeviceId = _selectedDeviceId;

        InstalledModelChips.ItemsSource = _installedModels;
        ModelGridRec.ItemsSource = _recommendedCatalogView;
        ModelGridTts.ItemsSource = _ttsCatalogView;
        ModelGridAsr.ItemsSource = _asrCatalogView;
        VoicesGrid.ItemsSource = _voices;
        DevicesGrid.ItemsSource = _deviceUsageRows;
        DailyUsageGrid.ItemsSource = _dailyUsageRows;
        DevHistoryGrid.ItemsSource = _selectedDeviceCallRows;
        ModelSummaryGrid.ItemsSource = _modelSummaryRows;
        ModelCallsGrid.ItemsSource = _modelCallRows;
        ModelBarsList.ItemsSource = _modelSummaryRows;
        _selectedDeviceId = restoreDeviceId;
        if (_lightweightVoicesSelection >= 0 && _lightweightVoicesSelection < _voices.Count)
        {
            VoicesGrid.SelectedIndex = _lightweightVoicesSelection;
        }
        _lightweightVoicesSelection = -1;

        RestoreGridContext();
        RebuildLogDocument();
        _deviceUsageClockTimer.Start();
        _modelStatsClockTimer.Start();
        RefreshDeviceUsage();
        RefreshModelStats();
        if (_selectedDeviceId is not null)
        {
            var selected = _deviceUsageRows.FirstOrDefault(row =>
                string.Equals(row.DeviceId, _selectedDeviceId, StringComparison.OrdinalIgnoreCase));
            if (selected is not null)
            {
                DevicesGrid.SelectedItem = selected;
            }
            _selectedDeviceId = selected?.DeviceId;
        }
    }

    private void RefreshDevices_Click(object sender, RoutedEventArgs e)
    {
        RefreshDeviceUsage();
    }

    private void ResetDevices_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            this,
            L10n.Get("devices.reset_confirm_body"),
            L10n.Get("devices.reset_confirm_title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        _selectedDeviceId = null;
        DevicesGrid.SelectedItem = null;
        _server.DeviceUsage.Reset();
        RefreshDeviceUsage();
    }

    private void DevicesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 进入轻量模式释放数据源时会触发一次空选择，此时保留已记录的选择用于恢复
        if (_lightweight) return;
        var row = DevicesGrid.SelectedItem as DeviceUsageRow;
        _selectedDeviceId = row?.DeviceId;
        UpdateSelectedDeviceDetail(row);
    }

    private void ScheduleDeviceUsageRefresh()
    {
        if (_lightweight || _isShuttingDown) return;
        // 事件驱动节流：250 ms 窗口内只触发一次刷新，随后由每秒定时器继续校准
        if (_deviceUsagePushTimer.IsEnabled) return;
        _deviceUsagePushTimer.Start();
    }

    private void RefreshDeviceUsage()
    {
        if (_lightweight || _isShuttingDown) return;
        var snapshot = _server.DeviceUsage.GetSnapshot();
        UpdateDeviceOverview(snapshot);
        SyncDeviceRows(snapshot);
        SyncDailyRows(snapshot);

        DeviceUsageRow? selected = null;
        if (_selectedDeviceId is not null)
        {
            selected = _deviceUsageRows.FirstOrDefault(row =>
                string.Equals(row.DeviceId, _selectedDeviceId, StringComparison.OrdinalIgnoreCase));
        }
        if (selected is not null && !ReferenceEquals(DevicesGrid.SelectedItem, selected))
        {
            DevicesGrid.SelectedItem = selected;
        }
        UpdateSelectedDeviceDetail(selected ?? DevicesGrid.SelectedItem as DeviceUsageRow);
    }

    private void UpdateDeviceOverview(DeviceUsageSnapshot snapshot)
    {
        TxtDevOnlineValue.Text = $"{snapshot.OnlineDevices} / {snapshot.TotalDevices}";
        TxtDevOnlineSub.Text = L10n.Format("devices.online_sub", snapshot.TotalDevices);
        TxtDevFreqValue.Text = DeviceUsageFormat.Frequency(snapshot.TotalCallsPerMinute);
        TxtDevFreqSub.Text = L10n.Get("devices.freq_sub");
        TxtDevCallsValue.Text = DeviceUsageFormat.Count(snapshot.TotalSuccessCalls);
        TxtDevCallsSub.Text = L10n.Format("devices.calls_sub", DeviceUsageFormat.Count(snapshot.TotalFailureCalls));
        TxtDevAudioValue.Text = DeviceUsageFormat.AudioDuration(snapshot.TotalAudioSeconds);
        TxtDevAudioSub.Text = L10n.Get("devices.audio_sub");
        TxtDevGenValue.Text = DeviceUsageFormat.GenerationTime(snapshot.TotalGenerationMs);
        TxtDevGenSub.Text = snapshot.TotalSuccessCalls > 0
            ? L10n.Format("devices.gen_sub",
                DeviceUsageFormat.AverageGeneration(snapshot.TotalGenerationMs, snapshot.TotalSuccessCalls))
            : L10n.Get("devices.gen_sub_empty");
        TxtDevShareValue.Text =
            $"{DeviceUsageFormat.Percent(snapshot.TotalWavCalls, snapshot.TotalSuccessCalls)} / " +
            DeviceUsageFormat.Percent(snapshot.TotalMp3Calls, snapshot.TotalSuccessCalls);
        TxtDevShareSub.Text = L10n.Format("devices.share_sub",
            DeviceUsageFormat.Count(snapshot.TotalWavCalls), DeviceUsageFormat.Count(snapshot.TotalMp3Calls));
        TxtDevRecvValue.Text = DeviceUsageFormat.Bytes(snapshot.TotalReceivedBytes);
        TxtDevRecvSub.Text = L10n.Get("devices.recv_sub");
        TxtDevSentValue.Text = DeviceUsageFormat.Bytes(snapshot.TotalSentBytes);
        TxtDevSentSub.Text = L10n.Get("devices.sent_sub");
    }

    private void SyncDeviceRows(DeviceUsageSnapshot snapshot)
    {
        var existing = new Dictionary<string, DeviceUsageRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _deviceUsageRows)
        {
            existing[row.DeviceId] = row;
        }

        var incoming = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot.Devices)
        {
            incoming.Add(item.DeviceId);
            if (existing.TryGetValue(item.DeviceId, out var row))
            {
                row.Update(item);
                continue;
            }
            // 新设备按最近发现时间插入列表顶部；已有设备保持原位，避免每秒刷新导致行跳动
            var newRow = new DeviceUsageRow(item);
            _deviceUsageRows.Insert(0, newRow);
            existing[item.DeviceId] = newRow;
        }

        for (var i = _deviceUsageRows.Count - 1; i >= 0; i--)
        {
            if (!incoming.Contains(_deviceUsageRows[i].DeviceId))
            {
                _deviceUsageRows.RemoveAt(i);
            }
        }
    }

    private void SyncDailyRows(DeviceUsageSnapshot snapshot)
    {
        var existing = new Dictionary<string, DailyUsageRow>(StringComparer.Ordinal);
        foreach (var row in _dailyUsageRows)
        {
            existing[row.DateKey] = row;
        }

        var incoming = new HashSet<string>(StringComparer.Ordinal);
        foreach (var day in snapshot.Days)
        {
            incoming.Add(day.DateKey);
            if (existing.TryGetValue(day.DateKey, out var row))
            {
                row.Update(day);
            }
            else
            {
                row = new DailyUsageRow(day);
                _dailyUsageRows.Add(row);
                existing[day.DateKey] = row;
            }
        }
        for (var i = _dailyUsageRows.Count - 1; i >= 0; i--)
        {
            if (!incoming.Contains(_dailyUsageRows[i].DateKey))
            {
                _dailyUsageRows.RemoveAt(i);
            }
        }
        // 按快照顺序（最新日期在前）排列，跨天时自动补入新日期并移除过期行
        for (var i = 0; i < snapshot.Days.Count && i < _dailyUsageRows.Count; i++)
        {
            var wanted = snapshot.Days[i].DateKey;
            if (string.Equals(_dailyUsageRows[i].DateKey, wanted, StringComparison.Ordinal)) continue;
            var targetIndex = -1;
            for (var j = i + 1; j < _dailyUsageRows.Count; j++)
            {
                if (string.Equals(_dailyUsageRows[j].DateKey, wanted, StringComparison.Ordinal))
                {
                    targetIndex = j;
                    break;
                }
            }
            if (targetIndex >= 0) _dailyUsageRows.Move(targetIndex, i);
        }
    }

    private void UpdateSelectedDeviceDetail(DeviceUsageRow? row)
    {
        if (row is null)
        {
            PnlDevDetail.DataContext = null;
            PnlDevDetail.Visibility = Visibility.Collapsed;
            TxtDevDetailEmpty.Visibility = Visibility.Visible;
            UpdateShareBar(0, 0, 0);
            ReloadDeviceCallHistory(null, resetLoadedCount: true);
            return;
        }
        PnlDevDetail.DataContext = row;
        PnlDevDetail.Visibility = Visibility.Visible;
        TxtDevDetailEmpty.Visibility = Visibility.Collapsed;
        UpdateShareBar(row.WavShare, row.Mp3Share, 1 - row.WavShare - row.Mp3Share);
        ReloadDeviceCallHistory(row.DeviceId, resetLoadedCount: false);
    }

    // 加载选中设备的调用历史：切换设备或切换排序时先清空旧记录，避免残留上一设备的数据
    private void ReloadDeviceCallHistory(string? deviceId, bool resetLoadedCount)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            _deviceCallHistoryDeviceId = null;
            _selectedDeviceCallRows.Clear();
            _deviceCallLoadedCount = 0;
            _deviceCallTotal = 0;
            _deviceCallHasMore = false;
            UpdateDeviceCallHistoryUi();
            return;
        }
        if (resetLoadedCount
            || !string.Equals(_deviceCallHistoryDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            _deviceCallHistoryDeviceId = deviceId;
            _selectedDeviceCallRows.Clear();
            _deviceCallLoadedCount = 0;
            _deviceCallTotal = 0;
            _deviceCallHasMore = false;
        }
        if (_lightweight || _isShuttingDown)
        {
            UpdateDeviceCallHistoryUi();
            return;
        }

        // 以已加载条数为窗口重新查询首页范围内的记录，既保留“加载更多”的进度又能实时看到新调用
        var limit = Math.Max(DeviceCallPageSize, _deviceCallLoadedCount);
        var page = _server.DeviceUsage.QueryDeviceCalls(deviceId, 0, limit, _deviceCallSortDescending);
        _deviceCallLoadedCount = page.Items.Count;
        _deviceCallTotal = page.Total;
        _deviceCallHasMore = page.HasMore;
        SyncDeviceCallRows(page.Items);
        UpdateDeviceCallHistoryUi();
    }

    private void SyncDeviceCallRows(IReadOnlyList<DeviceCallRecord> records)
    {
        var existing = new Dictionary<long, DeviceCallRow>();
        foreach (var row in _selectedDeviceCallRows)
        {
            existing[row.Id] = row;
        }

        var incoming = new HashSet<long>();
        var desired = new List<DeviceCallRow>(records.Count);
        foreach (var record in records)
        {
            incoming.Add(record.Id);
            if (existing.TryGetValue(record.Id, out var row))
            {
                row.Update(record);
                desired.Add(row);
            }
            else
            {
                desired.Add(new DeviceCallRow(record));
            }
        }

        for (var i = _selectedDeviceCallRows.Count - 1; i >= 0; i--)
        {
            if (!incoming.Contains(_selectedDeviceCallRows[i].Id))
            {
                _selectedDeviceCallRows.RemoveAt(i);
            }
        }
        for (var i = 0; i < desired.Count; i++)
        {
            var target = desired[i];
            if (i < _selectedDeviceCallRows.Count && ReferenceEquals(_selectedDeviceCallRows[i], target)) continue;
            var currentIndex = _selectedDeviceCallRows.IndexOf(target);
            if (currentIndex >= 0) _selectedDeviceCallRows.Move(currentIndex, i);
            else _selectedDeviceCallRows.Insert(i, target);
        }
    }

    private void UpdateDeviceCallHistoryUi()
    {
        var hasDevice = !string.IsNullOrWhiteSpace(_deviceCallHistoryDeviceId);
        var isEmpty = !hasDevice || _deviceCallTotal == 0;
        TxtDevHistoryEmpty.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        DevHistoryGrid.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
        TxtDevHistoryPager.Visibility = hasDevice ? Visibility.Visible : Visibility.Collapsed;
        BtnDevHistoryMore.Visibility = hasDevice ? Visibility.Visible : Visibility.Collapsed;
        TxtDevHistoryEmpty.Text = L10n.Get("devices.history.empty");
        TxtDevHistoryPager.Text = L10n.Format("devices.history.pager",
            DeviceUsageFormat.Count(_deviceCallLoadedCount), DeviceUsageFormat.Count(_deviceCallTotal));
        BtnDevHistoryMore.Content = L10n.Get("devices.history.load_more");
        BtnDevHistoryMore.IsEnabled = _deviceCallHasMore;
    }

    private void DevHistorySort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (CmbDevHistorySort.SelectedItem is ComboBoxItem { Tag: string tag } && !string.IsNullOrWhiteSpace(tag))
        {
            _deviceCallSortDescending = !string.Equals(tag, "asc", StringComparison.OrdinalIgnoreCase);
        }
        ReloadDeviceCallHistory(_selectedDeviceId, resetLoadedCount: true);
    }

    private void DevHistoryLoadMore_Click(object sender, RoutedEventArgs e)
    {
        if (_lightweight || _isShuttingDown) return;
        if (string.IsNullOrWhiteSpace(_deviceCallHistoryDeviceId) || !_deviceCallHasMore) return;
        _deviceCallLoadedCount += DeviceCallPageSize;
        ReloadDeviceCallHistory(_deviceCallHistoryDeviceId, resetLoadedCount: false);
    }

    private void UpdateShareBar(double wavShare, double mp3Share, double otherShare)
    {
        var wav = double.IsFinite(wavShare) && wavShare > 0 ? wavShare : 0;
        var mp3 = double.IsFinite(mp3Share) && mp3Share > 0 ? mp3Share : 0;
        var other = double.IsFinite(otherShare) && otherShare > 0 ? otherShare : 0;
        if (wav + mp3 <= 0) other = 1;
        ColDevWavShare.Width = new GridLength(wav, GridUnitType.Star);
        ColDevMp3Share.Width = new GridLength(mp3, GridUnitType.Star);
        ColDevOtherShare.Width = new GridLength(other, GridUnitType.Star);
    }

    private void ModelStatsRange_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (CmbModelStatsRange.SelectedItem is ComboBoxItem { Tag: string tag } && !string.IsNullOrWhiteSpace(tag))
        {
            _modelStatsRangeTag = tag;
        }
        RefreshModelStats();
    }

    private void RefreshModelStats_Click(object sender, RoutedEventArgs e)
    {
        RefreshModelStats();
    }

    private void ResetModelStats_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            this,
            L10n.Get("modelstats.reset_confirm_body"),
            L10n.Get("modelstats.reset_confirm_title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        _server.ModelCallStats.Reset();
        RefreshModelStats();
    }

    private void ScheduleModelStatsRefresh()
    {
        if (_lightweight || _isShuttingDown) return;
        if (_modelStatsPushTimer.IsEnabled) return;
        _modelStatsPushTimer.Start();
    }

    private (DateTime? FromUtc, DateTime? ToUtc) ResolveModelStatsRange()
    {
        var now = DateTime.UtcNow;
        return _modelStatsRangeTag switch
        {
            "15m" => (now.AddMinutes(-15), null),
            "1h" => (now.AddHours(-1), null),
            "6h" => (now.AddHours(-6), null),
            "7d" => (now.AddDays(-7), null),
            "30d" => (now.AddDays(-30), null),
            "all" => (null, null),
            _ => (now.AddHours(-24), null)
        };
    }

    private void RefreshModelStats()
    {
        if (_lightweight || _isShuttingDown) return;
        var (fromUtc, toUtc) = ResolveModelStatsRange();
        var snapshot = _server.ModelCallStats.Query(fromUtc, toUtc);
        UpdateModelStatsOverview(snapshot);
        SyncModelSummaryRows(snapshot);
        SyncModelCallRows(snapshot);
        UpdateModelStatsScopeText(fromUtc, toUtc, snapshot);
    }

    private void UpdateModelStatsOverview(ModelCallStatsSnapshot snapshot)
    {
        TxtModelCallsValue.Text = ModelStatsFormat.Count(snapshot.MatchedCalls);
        TxtModelCallsSub.Text = L10n.Format("modelstats.calls_sub",
            ModelStatsFormat.Count(snapshot.SuccessCalls), ModelStatsFormat.Count(snapshot.FailureCalls));
        TxtModelRateValue.Text = snapshot.MatchedCalls > 0 ? ModelStatsFormat.Rate(snapshot.SuccessRate) : "—";
        TxtModelRateSub.Text = L10n.Get("modelstats.success_rate_sub");
        TxtModelTokensValue.Text = ModelStatsFormat.Count(snapshot.TotalTokens);
        TxtModelTokensSub.Text = L10n.Get("modelstats.tokens_sub");
        TxtModelIoValue.Text = $"{ModelStatsFormat.Count(snapshot.InputTokens)} / {ModelStatsFormat.Count(snapshot.OutputTokens)}";
        TxtModelIoSub.Text = L10n.Get("modelstats.io_sub");
        TxtModelLatencyValue.Text = snapshot.SuccessCalls > 0 ? ModelStatsFormat.Latency(snapshot.AverageLatencyMs, true) : "—";
        TxtModelLatencySub.Text = L10n.Get("modelstats.latency_sub");
        TxtModelCountValue.Text = snapshot.Models.Count.ToString(CultureInfo.InvariantCulture);
        TxtModelCountSub.Text = L10n.Get("modelstats.models_sub");
    }

    private void SyncModelSummaryRows(ModelCallStatsSnapshot snapshot)
    {
        var existing = new Dictionary<string, ModelSummaryRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _modelSummaryRows)
        {
            existing[row.Model] = row;
        }

        var incoming = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var summary in snapshot.Models)
        {
            incoming.Add(summary.Model);
            if (existing.TryGetValue(summary.Model, out var row))
            {
                row.Update(summary, snapshot.MatchedCalls, snapshot.TotalTokens);
            }
            else
            {
                row = new ModelSummaryRow(summary, snapshot.MatchedCalls, snapshot.TotalTokens);
                _modelSummaryRows.Add(row);
                existing[summary.Model] = row;
            }
        }
        for (var i = _modelSummaryRows.Count - 1; i >= 0; i--)
        {
            if (!incoming.Contains(_modelSummaryRows[i].Model))
            {
                _modelSummaryRows.RemoveAt(i);
            }
        }
        // 按快照顺序（调用次数降序）排列，已有行尽量原位更新
        for (var i = 0; i < snapshot.Models.Count && i < _modelSummaryRows.Count; i++)
        {
            var wanted = snapshot.Models[i].Model;
            if (string.Equals(_modelSummaryRows[i].Model, wanted, StringComparison.OrdinalIgnoreCase)) continue;
            var targetIndex = -1;
            for (var j = i + 1; j < _modelSummaryRows.Count; j++)
            {
                if (string.Equals(_modelSummaryRows[j].Model, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    targetIndex = j;
                    break;
                }
            }
            if (targetIndex >= 0) _modelSummaryRows.Move(targetIndex, i);
        }

        double maxCalls = 0;
        long maxTokens = 0;
        foreach (var row in _modelSummaryRows)
        {
            maxCalls = Math.Max(maxCalls, row.Calls);
            maxTokens = Math.Max(maxTokens, row.TotalTokens);
        }
        foreach (var row in _modelSummaryRows)
        {
            row.UpdateBars(maxCalls, maxTokens);
        }
        TxtModelBarsEmpty.Visibility = _modelSummaryRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelBarsList.Visibility = _modelSummaryRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SyncModelCallRows(ModelCallStatsSnapshot snapshot)
    {
        var existing = new Dictionary<long, ModelCallRow>();
        foreach (var row in _modelCallRows)
        {
            existing[row.Id] = row;
        }

        var incoming = new HashSet<long>();
        var desired = new List<ModelCallRow>(snapshot.Calls.Count);
        foreach (var record in snapshot.Calls)
        {
            incoming.Add(record.Id);
            if (existing.TryGetValue(record.Id, out var row))
            {
                row.Update(record);
                desired.Add(row);
            }
            else
            {
                desired.Add(new ModelCallRow(record));
            }
        }

        for (var i = _modelCallRows.Count - 1; i >= 0; i--)
        {
            if (!incoming.Contains(_modelCallRows[i].Id))
            {
                _modelCallRows.RemoveAt(i);
            }
        }
        for (var i = 0; i < desired.Count; i++)
        {
            var target = desired[i];
            if (i < _modelCallRows.Count && ReferenceEquals(_modelCallRows[i], target)) continue;
            var currentIndex = _modelCallRows.IndexOf(target);
            if (currentIndex >= 0) _modelCallRows.Move(currentIndex, i);
            else _modelCallRows.Insert(i, target);
        }
    }

    private void UpdateModelStatsScopeText(DateTime? fromUtc, DateTime? toUtc, ModelCallStatsSnapshot snapshot)
    {
        var updated = snapshot.GeneratedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (!fromUtc.HasValue)
        {
            TxtModelStatsUpdated.Text = L10n.Format("modelstats.scope_all", updated);
            return;
        }
        var fromLocal = fromUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var toLocal = (toUtc ?? snapshot.GeneratedAtUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        TxtModelStatsUpdated.Text = L10n.Format("modelstats.scope_range", fromLocal, toLocal, updated);
    }

    private void CaptureGridContext(DataGrid grid)
    {
        if (grid.ItemsSource is null) return;
        // 记录当前排序列，重新绑定数据源后恢复排序箭头
        foreach (var column in grid.Columns)
        {
            if (column.SortDirection is { } direction)
            {
                _lightweightSortColumns[grid] = (column, direction);
                break;
            }
        }
        if (FindGridScrollViewer(grid) is { } viewer
            && (viewer.HorizontalOffset > 0 || viewer.VerticalOffset > 0))
        {
            _lightweightScrollOffsets[grid] = (viewer.HorizontalOffset, viewer.VerticalOffset);
        }
    }

    private void RestoreGridContext()
    {
        foreach (var (grid, sort) in _lightweightSortColumns)
        {
            sort.Column.SortDirection = sort.Direction;
        }
        _lightweightSortColumns.Clear();

        if (_lightweightScrollOffsets.Count == 0) return;
        var saved = new Dictionary<DataGrid, (double Horizontal, double Vertical)>(_lightweightScrollOffsets);
        _lightweightScrollOffsets.Clear();
        // 等待数据源重新生成行容器后再恢复滚动位置
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_lightweight) return;
            foreach (var (grid, offset) in saved)
            {
                grid.UpdateLayout();
                if (FindGridScrollViewer(grid) is not { } viewer) continue;
                if (offset.Horizontal > 0) viewer.ScrollToHorizontalOffset(offset.Horizontal);
                if (offset.Vertical > 0) viewer.ScrollToVerticalOffset(offset.Vertical);
            }
        }));
    }

    private static ScrollViewer? FindGridScrollViewer(DataGrid grid)
    {
        grid.ApplyTemplate();
        return grid.Template?.FindName("DG_ScrollViewer", grid) as ScrollViewer;
    }

    private static FlowDocument CreateLogDocument() => new()
    {
        PagePadding = new Thickness(0),
        FontFamily = new System.Windows.Media.FontFamily("Consolas"),
        FontSize = 12
    };

    private void RebuildLogDocument()
    {
        // 在脱离 RichTextBox 的新文档上批量构建，再一次性替换，减少恢复显示时的布局开销
        var document = CreateLogDocument();
        foreach (var entry in _logEntries)
        {
            if (entry.Level < _minLogLevel) continue;
            document.Blocks.Add(BuildLogParagraph(entry));
        }
        TxtLogs.Document = document;
        ScrollLogsToEnd();
    }

    private void ScheduleLightweightTrim()
    {
        var version = _lightweightVersion;
        _ = TrimLightweightMemoryAsync(version);
    }

    private async Task TrimLightweightMemoryAsync(int version)
    {
        try
        {
            // 等待最小化/隐藏过渡结束后再回收，避免过渡期间触发 GC 造成卡顿
            await Task.Delay(500);
            if (_isShuttingDown || !_lightweight || version != _lightweightVersion) return;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (_isShuttingDown || !_lightweight || version != _lightweightVersion) return;
            using var process = Process.GetCurrentProcess();
            EmptyWorkingSet(process.Handle);
        }
        catch
        {
            // 内存回收失败不影响轻量模式与后台功能
        }
    }

    private void InitTouchInteraction()
    {
        PreviewTouchDown += Window_PreviewTouchDown;
        PreviewTouchMove += Window_PreviewTouchMove;
        PreviewTouchUp += Window_PreviewTouchUp;
        PreviewStylusMove += Window_PreviewStylusMove;
        PreviewStylusUp += Window_PreviewStylusUp;
        PreviewMouseMove += Window_PreviewMouseMove;
        // 同时监听全局 Touch.FrameReported，覆盖 ComboBox 弹出层等独立视觉树中的触控
        System.Windows.Input.Touch.FrameReported += OnTouchFrameReported;
        _touchCursorRestoreTimer.Tick += (_, _) =>
        {
            if (_activeTouchIds.Count > 0) return;
            _touchCursorRestoreTimer.Stop();
            ReleaseTouchCursor();
        };
        Deactivated += (_, _) =>
        {
            // 窗口失去焦点时清理触控状态，避免指针一直保持隐藏
            _activeTouchIds.Clear();
            _touchCursorRestoreTimer.Stop();
            ReleaseTouchCursor();
        };
    }

    private void OnTouchFrameReported(object? sender, System.Windows.Input.TouchFrameEventArgs e)
    {
        try
        {
            var points = e.GetTouchPoints(null);
            if (points is null || points.Count == 0) return;
            foreach (System.Windows.Input.TouchPoint point in points)
            {
                var id = point.TouchDevice.Id;
                if (point.Action == System.Windows.Input.TouchAction.Down || point.Action == System.Windows.Input.TouchAction.Move)
                {
                    _activeTouchIds.Add(id);
                    HideTouchCursor();
                }
                else if (point.Action == System.Windows.Input.TouchAction.Up)
                {
                    _activeTouchIds.Remove(id);
                }
            }
            if (_activeTouchIds.Count == 0 && points.Count > 0)
            {
                ScheduleTouchCursorRestore();
            }
        }
        catch
        {
            // 个别触摸设备报告异常时不影响正常界面操作
        }
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr SetCursor(IntPtr hCursor);

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static partial IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);

    private const int IdcArrow = 32512;

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyWorkingSet(IntPtr hProcess);

    private void Window_PreviewTouchDown(object? sender, System.Windows.Input.TouchEventArgs e)
    {
        _activeTouchIds.Add(e.TouchDevice.Id);
        HideTouchCursor();
    }

    private void Window_PreviewTouchMove(object? sender, System.Windows.Input.TouchEventArgs e)
    {
        // 触摸移动（含滚动/拖动）期间持续隐藏指针
        _activeTouchIds.Add(e.TouchDevice.Id);
        HideTouchCursor();
    }

    private void Window_PreviewTouchUp(object? sender, System.Windows.Input.TouchEventArgs e)
    {
        _activeTouchIds.Remove(e.TouchDevice.Id);
        if (_activeTouchIds.Count == 0)
        {
            ScheduleTouchCursorRestore();
        }
    }

    private void Window_PreviewStylusMove(object sender, System.Windows.Input.StylusEventArgs e)
    {
        if (IsTouchStylus(e.StylusDevice))
        {
            HideTouchCursor();
        }
    }

    private void Window_PreviewStylusUp(object sender, System.Windows.Input.StylusEventArgs e)
    {
        if (IsTouchStylus(e.StylusDevice) && _activeTouchIds.Count == 0)
        {
            ScheduleTouchCursorRestore();
        }
    }

    private void Window_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (IsTouchStylus(e.StylusDevice))
        {
            HideTouchCursor();
            return;
        }
        if (e.StylusDevice is null && _activeTouchIds.Count == 0 && _touchCursorHidden)
        {
            // 物理鼠标重新移动时立即恢复常规指针与悬停反馈
            _touchCursorRestoreTimer.Stop();
            ReleaseTouchCursor();
        }
    }

    private static bool IsTouchStylus(System.Windows.Input.StylusDevice? stylus)
    {
        try
        {
            return stylus?.TabletDevice?.Type == System.Windows.Input.TabletDeviceType.Touch;
        }
        catch
        {
            return false;
        }
    }

    private void HideTouchCursor()
    {
        _touchCursorRestoreTimer.Stop();
        if (_touchCursorHidden) return;
        System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.None;
        // 同步隐藏原生窗口光标，避免触控提升为鼠标事件时闪现指针
        try { SetCursor(IntPtr.Zero); } catch { }
        _touchCursorHidden = true;
    }

    private void ScheduleTouchCursorRestore()
    {
        _touchCursorRestoreTimer.Stop();
        _touchCursorRestoreTimer.Start();
    }

    private void ReleaseTouchCursor()
    {
        if (!_touchCursorHidden) return;
        if (System.Windows.Input.Mouse.OverrideCursor == System.Windows.Input.Cursors.None)
        {
            System.Windows.Input.Mouse.OverrideCursor = null;
        }
        try { SetCursor(LoadCursor(IntPtr.Zero, IdcArrow)); } catch { }
        _touchCursorHidden = false;
    }

    private void ApplyResponsiveLayout(double width, double height)
    {
        // 仅当窗口较窄且高度充足时垂直堆叠顶部卡片，避免内容在矮窗口中溢出；
        // 窄且矮的窗口保持左右并排以确保日志区域仍然可见。
        var compact = width < 960 && height >= 840;
        if (_compactLayout == compact) return;
        _compactLayout = compact;

        // 通过 FindName 获取 XAML 中的命名元素，避免依赖设计器/旧增量生成的字段
        var settingsCard = FindName("ServerSettingsCard") as Border;
        var phoneCard = FindName("PhoneConnectCard") as Border;
        if (settingsCard is not null && phoneCard is not null)
        {
            if (compact)
            {
                // 窄窗口：顶部两张卡片垂直堆叠
                Grid.SetColumn(settingsCard, 0);
                Grid.SetColumnSpan(settingsCard, 3);
                Grid.SetRow(settingsCard, 0);
                Grid.SetColumn(phoneCard, 0);
                Grid.SetColumnSpan(phoneCard, 3);
                Grid.SetRow(phoneCard, 1);
                phoneCard.Margin = new Thickness(0, 12, 0, 0);
            }
            else
            {
                Grid.SetColumn(settingsCard, 0);
                Grid.SetColumnSpan(settingsCard, 1);
                Grid.SetRow(settingsCard, 0);
                Grid.SetColumn(phoneCard, 2);
                Grid.SetColumnSpan(phoneCard, 1);
                Grid.SetRow(phoneCard, 0);
                phoneCard.Margin = new Thickness(0);
            }
        }

        if (FindName("AboutLinksGrid") is System.Windows.Controls.Primitives.UniformGrid linksGrid)
        {
            linksGrid.Columns = compact ? 1 : 2;
        }
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var loaded = JsonSerializer.Deserialize<GuiSettings>(File.ReadAllText(_settingsPath));
                if (loaded is not null) _settings = loaded;
            }
        }
        catch
        {
            _settings = new GuiSettings();
        }

        if (string.IsNullOrWhiteSpace(_settings.Language))
        {
            _settings.Language = L10n.CurrentLang;
        }

        // 工作目录为普通目录，任意位置均可；不要求包含 audio.cpp / server，也不被后端环境变量覆盖
        var workspace = ServerManager.ResolveWorkspaceDir(_settings.PortableRootDir);
        if (string.IsNullOrWhiteSpace(_settings.PortableRootDir) || !Directory.Exists(_settings.PortableRootDir))
        {
            _settings.PortableRootDir = workspace;
        }
    }

    private void SaveSettings()
    {
        try
        {
            var json = JsonSerializer.Serialize(_settings, IndentedJsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Ignore write errors in read-only locations
        }
    }

    private void ApplySettingsToUi()
    {
        CmbLanguage.ItemsSource = L10n.AvailableLanguages;
        CmbLanguage.SelectedValue = L10n.CurrentLang;
        CmbBackend.SelectedIndex = string.Equals(_settings.Backend, "cpu", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        // 下载源选项索引：0=ModelScope，1=hf-mirror，2=HuggingFace 官方
        CmbDownloadSource.SelectedIndex = _settings.DownloadSource.ToLowerInvariant() switch
        {
            "huggingface" => 2,
            "hfmirror" => 1,
            _ => 0
        };
        TxtPort.Text = _settings.Port.ToString();
        // 新版分类型常驻与空闲卸载设置；为空时由 ServerManager 按默认值/旧配置回退
        TxtMaxTtsModels.Text = ServerManager.ResolveMaxLoadedTts(_settings).ToString();
        TxtMaxAsrModels.Text = ServerManager.ResolveMaxLoadedAsr(_settings).ToString();
        TxtIdleUnloadMinutes.Text = ServerManager.ResolveIdleUnloadMinutes(_settings).ToString();
        ChkCrossLingual.IsChecked = _settings.CrossLingualMode;
        ChkMinimizeToTray.IsChecked = _settings.MinimizeToTrayOnClose;
        var savedLogLevel = LogLevels.ParseSetting(_settings.LogLevel);
        if (FindName("CmbLogLevel") is System.Windows.Controls.ComboBox cmbLogLevel)
        {
            cmbLogLevel.SelectedIndex = savedLogLevel switch
            {
                LogLevel.Debug => 0,
                LogLevel.Warn => 2,
                LogLevel.Error => 3,
                _ => 1
            };
        }
        UpdateLanUrlBox();
    }

    private void ReadSettingsFromUi()
    {
        if (_initializing) return;
        if (CmbBackend.SelectedItem is ComboBoxItem bi && bi.Tag is string backend) _settings.Backend = backend;
        if (CmbDownloadSource.SelectedItem is ComboBoxItem di && di.Tag is string dl) _settings.DownloadSource = dl;
        if (int.TryParse(TxtPort.Text.Trim(), out var port) && port is >= 1024 and <= 65535) _settings.Port = port;
        else TxtPort.Text = _settings.Port.ToString();
        if (int.TryParse(TxtMaxTtsModels.Text.Trim(), out var maxTts) && maxTts is >= 0 and <= 16)
            _settings.MaxLoadedTtsModels = maxTts;
        else TxtMaxTtsModels.Text = ServerManager.ResolveMaxLoadedTts(_settings).ToString();
        if (int.TryParse(TxtMaxAsrModels.Text.Trim(), out var maxAsr) && maxAsr is >= 0 and <= 16)
            _settings.MaxLoadedAsrModels = maxAsr;
        else TxtMaxAsrModels.Text = ServerManager.ResolveMaxLoadedAsr(_settings).ToString();
        if (int.TryParse(TxtIdleUnloadMinutes.Text.Trim(), out var idleMinutes) && idleMinutes is >= 0 and <= 1440)
            _settings.IdleUnloadMinutes = idleMinutes;
        else TxtIdleUnloadMinutes.Text = ServerManager.ResolveIdleUnloadMinutes(_settings).ToString();
        _settings.CrossLingualMode = ChkCrossLingual.IsChecked == true;
        _settings.MinimizeToTrayOnClose = ChkMinimizeToTray.IsChecked == true;
        _settings.LogLevel = LogLevels.ToSettingValue(_minLogLevel);
        UpdateLanUrlBox();
        SaveSettings();
    }

    private void UpdateLanUrlBox()
    {
        // 局域网 IPv4 URL 始终显示；检测到可用局域网 IPv6 地址时额外显示带方括号的 IPv6 URL
        TxtLanUrl.Text = ServerManager.FormatHttpUrl(ServerManager.GetLanIpAddress(), _settings.Port);
        TxtLanUrl.ToolTip = TxtLanUrl.Text;
        var ipv6 = ServerManager.GetLanIpv6Address();
        if (!string.IsNullOrWhiteSpace(ipv6))
        {
            TxtLanUrlIpv6.Text = ServerManager.FormatHttpUrl(ipv6, _settings.Port);
            TxtLanUrlIpv6.ToolTip = TxtLanUrlIpv6.Text;
            LanIpv6Row.Visibility = Visibility.Visible;
        }
        else
        {
            TxtLanUrlIpv6.Text = string.Empty;
            TxtLanUrlIpv6.ToolTip = null;
            LanIpv6Row.Visibility = Visibility.Collapsed;
        }
        RefreshPanelSummaries();
    }

    // 点击面板标题栏/箭头切换对应面板的展开与收起状态，并持久化到设置文件
    private void PanelHeaderToggle_Click(object sender, RoutedEventArgs e)
    {
        if (FindName("TglServerSettings") is System.Windows.Controls.Primitives.ToggleButton tglServer
            && ReferenceEquals(sender, tglServer))
        {
            _settings.ServerSettingsPanelCollapsed = tglServer.IsChecked != true;
        }
        else if (FindName("TglPhoneConnect") is System.Windows.Controls.Primitives.ToggleButton tglApi
            && ReferenceEquals(sender, tglApi))
        {
            _settings.ApiPanelCollapsed = tglApi.IsChecked != true;
        }
        else
        {
            return;
        }
        RefreshPanelSummaries();
        ApplyPanelState();
        SaveSettings();
    }

    // 应用两个可折叠面板的状态：内容显隐、摘要显示、箭头方向与提示文案
    private void ApplyPanelState()
    {
        // 通过 FindName 获取 XAML 中的命名元素，避免依赖设计器/旧增量生成的字段
        var serverCollapsed = _settings.ServerSettingsPanelCollapsed;
        if (FindName("TglServerSettings") is System.Windows.Controls.Primitives.ToggleButton tglServer)
        {
            tglServer.IsChecked = !serverCollapsed;
            tglServer.ToolTip = L10n.Get(serverCollapsed ? "panel.expand" : "panel.collapse");
        }
        if (FindName("PnlServerSettingsContent") is UIElement pnlServerContent)
        {
            pnlServerContent.Visibility = serverCollapsed ? Visibility.Collapsed : Visibility.Visible;
        }
        if (FindName("TxtServerSettingsSummary") is TextBlock txtServerSummary)
        {
            txtServerSummary.Visibility = serverCollapsed ? Visibility.Visible : Visibility.Collapsed;
        }
        if (FindName("PthServerSettingsChevron") is System.Windows.Shapes.Path pthServerChevron)
        {
            SetChevronExpanded(pthServerChevron, !serverCollapsed);
        }

        var apiCollapsed = _settings.ApiPanelCollapsed;
        if (FindName("TglPhoneConnect") is System.Windows.Controls.Primitives.ToggleButton tglApi)
        {
            tglApi.IsChecked = !apiCollapsed;
            tglApi.ToolTip = L10n.Get(apiCollapsed ? "panel.expand" : "panel.collapse");
        }
        if (FindName("PnlPhoneConnectContent") is UIElement pnlApiContent)
        {
            pnlApiContent.Visibility = apiCollapsed ? Visibility.Collapsed : Visibility.Visible;
        }
        if (FindName("TxtPhoneConnectSummary") is TextBlock txtApiSummary)
        {
            txtApiSummary.Visibility = apiCollapsed ? Visibility.Visible : Visibility.Collapsed;
        }
        if (FindName("PthPhoneConnectChevron") is System.Windows.Shapes.Path pthApiChevron)
        {
            SetChevronExpanded(pthApiChevron, !apiCollapsed);
        }
    }

    // 折叠箭头：展开时朝下（90°），折叠时朝右（0°）
    private static void SetChevronExpanded(System.Windows.Shapes.Path chevron, bool expanded)
    {
        if (chevron.RenderTransform is RotateTransform rotate)
        {
            rotate.Angle = expanded ? 90d : 0d;
        }
    }

    // 刷新折叠后显示的摘要：服务参数摘要与 OpenAI 兼容接入摘要
    private void RefreshPanelSummaries()
    {
        var backend = string.Equals(_settings.Backend, "cpu", StringComparison.OrdinalIgnoreCase) ? "CPU" : "CUDA";
        var maxTts = ServerManager.ResolveMaxLoadedTts(_settings);
        var maxAsr = ServerManager.ResolveMaxLoadedAsr(_settings);
        var idleMinutes = ServerManager.ResolveIdleUnloadMinutes(_settings);
        var ttsText = maxTts > 0 ? maxTts.ToString() : L10n.Get("panel.unlimited");
        var asrText = maxAsr > 0 ? maxAsr.ToString() : L10n.Get("panel.unlimited");
        var idleText = idleMinutes > 0
            ? L10n.Format("server.summary_minutes", idleMinutes)
            : L10n.Get("server.summary_never");
        if (FindName("TxtServerSettingsSummary") is TextBlock txtServerSummary)
        {
            txtServerSummary.Text = L10n.Format("server.summary", backend, _settings.Port, ttsText, asrText, idleText);
        }

        var endpoint = string.IsNullOrWhiteSpace(TxtLanUrl.Text)
            ? ServerManager.FormatHttpUrl(ServerManager.GetLanIpAddress(), _settings.Port)
            : TxtLanUrl.Text;
        if (FindName("TxtPhoneConnectSummary") is TextBlock txtApiSummary)
        {
            txtApiSummary.Text = L10n.Format("api.summary", endpoint, _installedModels.Count);
        }
    }

    // 工作目录为可自由选择的普通目录；服务程序目录、模型目录与参考音频目录均独立解析
    private string ActiveWorkspaceDir => ServerManager.ResolveWorkspaceDir(_settings.PortableRootDir);
    private string? ActiveServerRoot => ServerManager.ResolveServerRoot(ActiveWorkspaceDir);
    private string ActiveModelsDir => string.IsNullOrWhiteSpace(_activeModelsDir)
        ? ServerManager.ResolveModelsDir(ActiveWorkspaceDir, _settings.ModelsDir, null, ActiveServerRoot)
        : _activeModelsDir;
    private string ActiveVoiceDir => string.IsNullOrWhiteSpace(_activeVoiceDir)
        ? ServerManager.ResolveVoiceDir(ActiveWorkspaceDir, _settings.VoiceDir, null, ActiveServerRoot)
        : _activeVoiceDir;

    private void UpdatePathInputs(string modelsDir, string voiceDir)
    {
        _displayedModelsDir = modelsDir;
        _displayedVoiceDir = voiceDir;
        _updatingPathInputs = true;
        try
        {
            TxtModelsDir.Text = modelsDir;
            TxtModelsDir.ToolTip = L10n.Format("msg.path_input_tooltip", ServerManager.EnvModelsDir, modelsDir);
            TxtVoiceDir.Text = voiceDir;
            TxtVoiceDir.ToolTip = L10n.Format("msg.path_input_tooltip", ServerManager.EnvVoiceDir, voiceDir);
        }
        finally
        {
            _updatingPathInputs = false;
        }
    }

    private void RefreshWorkspaceState()
    {
        var workspaceDir = ActiveWorkspaceDir;
        var serverRoot = ActiveServerRoot;
        var serverExe = ServerManager.ResolveServerExePath(serverRoot);

        // 运行/工作目录不再校验是否包含 audio.cpp / server，始终显示当前工作目录
        RootPathText.Text = workspaceDir;
        RootPathText.ToolTip = serverExe is null
            ? workspaceDir + "\n" + L10n.Get("msg.server_not_found_tooltip")
            : workspaceDir + "\n" + L10n.Format("header.server_tooltip", serverExe);
        RootPathText.Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary");

        _installedModels.Clear();
        _voices.Clear();

        if (serverRoot is not null)
        {
            UpdateBackendVersionInfo(serverRoot);
        }
        else
        {
            // 未检测到后端服务程序不影响模型与参考音色目录管理
            _detectedBackendVersion = null;
            AboutEngineBadge.Text = $"audio.cpp v{ModelCatalog.AuditedEngineVersion}";
        }

        _activeModelsDir = ServerManager.ResolveModelsDir(workspaceDir, _settings.ModelsDir, null, serverRoot);
        _activeVoiceDir = ServerManager.ResolveVoiceDir(workspaceDir, _settings.VoiceDir, null, serverRoot);
        var modelsDir = _activeModelsDir;
        var voiceDir = _activeVoiceDir;
        UpdatePathInputs(modelsDir, voiceDir);
        VoiceDirHintText.Text = L10n.Format("voices.dir_hint", voiceDir);

        var installed = ModelCatalog.ScanInstalledModels(modelsDir);
        foreach (var m in installed) _installedModels.Add(m);

        // 已安装模型签名变化时输出一次日志，便于排查模型识别/加载问题
        var modelSignature = BuildModelSignature();
        if (!string.Equals(modelSignature, _loggedModelSignature, StringComparison.Ordinal))
        {
            _loggedModelSignature = modelSignature;
            foreach (var m in installed)
            {
                AppendLog($"[MODEL] {m.Id}  family={m.Family}, task={m.Task}, mode={m.Mode}  ({m.FileName})");
            }
        }
        // 服务运行期间模型增删/目录切换后自动重载配置，避免新模型返回 unknown model id
        if (_server.IsRunning && !_isRestartingServer
            && !string.Equals(modelSignature, _serverModelSignature, StringComparison.Ordinal))
        {
            _ = RestartServerForModelChangesAsync();
        }

        // 多文件包按安装清单中的主 GGUF 是否存在判断已安装；单文件按文件名匹配
        var installedFiles = new HashSet<string>(installed.Select(m => m.FileName), StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _catalog)
        {
            if (entry.IsDownloading) continue;
            bool isInstalled;
            if (entry.IsPackageEntry && !string.IsNullOrWhiteSpace(entry.PrimaryRelativePath))
            {
                var primaryPath = Path.Combine(modelsDir, entry.PrimaryRelativePath.Replace('/', Path.DirectorySeparatorChar));
                isInstalled = File.Exists(primaryPath);
            }
            else
            {
                isInstalled = installedFiles.Contains(entry.FileName);
            }
            entry.IsInstalled = isInstalled;
            entry.DownloadProgress = entry.IsInstalled ? 100 : 0;
            entry.StatusText = entry.IsInstalled ? L10n.Get("models.status_installed") : L10n.Get("models.status_not_downloaded");
        }

        NoModelsHint.Visibility = _installedModels.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // 试听模型下拉仅列出 TTS / 声音克隆 / 声音设计任务，排除 ASR 模型
        var ttsIds = _installedModels
            .Where(m => IsSpeechOutputTask(m.Task))
            .Select(m => m.Id)
            .ToList();
        var prevModel = CmbTestModel.SelectedItem as string;
        CmbTestModel.ItemsSource = ttsIds;
        if (prevModel is not null && ttsIds.Contains(prevModel))
            CmbTestModel.SelectedItem = prevModel;
        else if (ttsIds.Count > 0)
            CmbTestModel.SelectedIndex = 0;

        var asrIds = _installedModels.Where(m => string.Equals(m.Task, "asr", StringComparison.OrdinalIgnoreCase)).Select(m => m.Id).ToList();
        var prevAsr = CmbAsrModel.SelectedItem as string;
        CmbAsrModel.ItemsSource = asrIds;
        if (prevAsr is not null && asrIds.Contains(prevAsr))
            CmbAsrModel.SelectedItem = prevAsr;
        else if (asrIds.Count > 0)
            CmbAsrModel.SelectedIndex = 0;

        foreach (var v in VoiceLibraryManager.LoadVoices(voiceDir)) _voices.Add(v);
        var prevVoice = CmbTestVoice.SelectedItem as string;
        CmbTestVoice.ItemsSource = _voices.Select(v => v.Name).ToList();
        if (prevVoice is not null && _voices.Any(v => v.Name == prevVoice))
            CmbTestVoice.SelectedItem = prevVoice;
        else if (_voices.Count > 0)
            CmbTestVoice.SelectedIndex = 0;

        var scanSignature = $"{modelsDir}|{installed.Count}|{voiceDir}|{_voices.Count}";
        if (!string.Equals(scanSignature, _loggedScanSignature, StringComparison.Ordinal))
        {
            _loggedScanSignature = scanSignature;
            AppendLog(L10n.Format("msg.scan_summary", modelsDir, installed.Count, voiceDir, _voices.Count));
            // audio.cpp 只从 voice_dir 直接读取 .wav；明确指出目录配置问题，避免仅递归列出音色却无法合成
            try
            {
                var directWavCount = Directory.Exists(voiceDir)
                    ? Directory.GetFiles(voiceDir, "*.wav", SearchOption.TopDirectoryOnly).Length
                    : 0;
                if (directWavCount == 0 && _voices.Count > 0)
                {
                    AppendLog(L10n.Format("msg.voice_dir_no_direct_wav", voiceDir, _voices.Count));
                }
            }
            catch
            {
                // 目录不可读时忽略提示
            }
        }

        UpdateLanUrlBox();
    }

    private void LoadInitialCatalog()
    {
        // 启动时优先使用未过期的本地缓存，其次内嵌快照，最后回退内置 8 个精选模型
        _baseCatalog = ModelCatalog.CreateDefaultCatalog();
        _embeddedCatalog = UpstreamModelCatalog.LoadEmbedded();
        var initial = UpstreamModelCatalog.LoadCache() ?? _embeddedCatalog;
        if (initial is not null)
        {
            ApplyCatalogDocument(initial);
        }
        else
        {
            PopulateCatalog(_baseCatalog);
        }

        AppendLog($"[CATALOG] {_activeCatalogDoc?.Families.Count ?? _baseCatalog.Count} models loaded from {(_activeCatalogDoc is null ? "built-in list" : "upstream catalog snapshot/cache")}.");
    }

    private void PopulateCatalog(IReadOnlyList<ModelEntry> entries)
    {
        // 整体替换目录集合，三个标签栏视图会自动跟随数据源变化
        _catalog.Clear();
        foreach (var entry in entries)
        {
            _catalog.Add(entry);
        }
        ApplyCatalogFilter();
    }

    private bool ApplyCatalogDocument(UpstreamCatalogDocument doc)
    {
        // 有下载任务进行中时不切换目录，避免界面条目丢失导致无法取消/续传
        if (_catalog.Any(e => e.IsDownloading))
        {
            return false;
        }

        // 记录当前生效目录并合并内置模型，刷新列表与已安装状态
        _activeCatalogDoc = doc;
        var merged = ModelCatalog.MergeCatalogs(_baseCatalog, doc);
        PopulateCatalog(merged);
        UpdateCatalogStatusText();
        if (!_initializing)
        {
            RefreshWorkspaceState();
        }
        return true;
    }

    private void UpdateCatalogStatusText()
    {
        // 状态文本按下载源区分：ModelScope 显示可用模型数，hf-mirror/HuggingFace 显示目录版本与数量
        if (TxtCatalogStatus is null) return;
        if (_activeCatalogDoc is null)
        {
            TxtCatalogStatus.Text = string.Empty;
            return;
        }

        if (!string.Equals(_settings.DownloadSource, "huggingface", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(_settings.DownloadSource, "hfmirror", StringComparison.OrdinalIgnoreCase))
        {
            var available = _catalog.Count(e => e.SupportsModelScope);
            TxtCatalogStatus.Text = L10n.Format("models.catalog_status_ms", available);
            return;
        }

        var version = string.IsNullOrWhiteSpace(_activeCatalogDoc.EngineVersion)
            ? ModelCatalog.AuditedEngineVersion
            : _activeCatalogDoc.EngineVersion;
        // hf-mirror 使用独立的多语言状态文案，HuggingFace 官方沿用原状态文案
        var statusKey = string.Equals(_settings.DownloadSource, "hfmirror", StringComparison.OrdinalIgnoreCase)
            ? "models.catalog_status_hfmirror"
            : "models.catalog_status";
        TxtCatalogStatus.Text = L10n.Format(
            statusKey,
            version,
            _activeCatalogDoc.Families.Count,
            _activeCatalogDoc.PackageCount);
    }

    private async Task RefreshCatalogAsync(bool force)
    {
        // 后台刷新在线模型目录：非强制时优先使用 24 小时内的本地缓存，
        // 在线失败时静默保留现有目录，手动刷新才输出失败日志
        if (_catalogRefreshing) return;

        if (!force)
        {
            var cached = UpstreamModelCatalog.LoadCache();
            if (cached is not null && UpstreamModelCatalog.IsFresh(cached))
            {
                if (_activeCatalogDoc is null || cached.GeneratedUtc != _activeCatalogDoc.GeneratedUtc)
                {
                    ApplyCatalogDocument(cached);
                }
                return;
            }
        }

        _catalogRefreshing = true;
        if (force)
        {
            AppendLog(L10n.Get("models.catalog_refreshing"));
        }

        try
        {
            // 传入当前已知家族与目录，用于在线结果缺项时兜底及继承大小/镜像标记
            IEnumerable<string> fallbackFamilies = (_activeCatalogDoc ?? _embeddedCatalog)?.Families.Select(f => f.Family) ?? [];
            var remote = await UpstreamModelCatalog.FetchLatestAsync(
                fallbackFamilies,
                _activeCatalogDoc ?? _embeddedCatalog);
            if (remote is null)
            {
                if (force)
                {
                    AppendLog(L10n.Format("models.catalog_failed", "no data"));
                }
                return;
            }

            // 在线目录与内嵌快照合并后才写入缓存并应用，保证离线字段完整
            var mergedDoc = UpstreamModelCatalog.MergeWithFallback(remote, _embeddedCatalog);
            UpstreamModelCatalog.SaveCache(mergedDoc);
            var applied = ApplyCatalogDocument(mergedDoc);
            if (applied)
            {
                AppendLog(L10n.Format(
                    "models.catalog_refreshed",
                    mergedDoc.EngineVersion,
                    mergedDoc.Families.Count,
                    mergedDoc.PackageCount));
            }
        }
        catch (Exception ex)
        {
            if (force)
            {
                AppendLog(L10n.Format("models.catalog_failed", ex.Message));
            }
        }
        finally
        {
            _catalogRefreshing = false;
        }
    }

    private void ModelSearch_Changed(object sender, TextChangedEventArgs e) => ApplyCatalogFilter();

    private void CatalogFilter_Changed(object sender, RoutedEventArgs e) => ApplyCatalogFilter();

    private void ApplyCatalogFilter()
    {
        // 三个标签栏共用同一套搜索/语言/源筛选条件：
        // 内置推荐仅显示内置模型，TTS/ASR 栏仅显示上游包，且参考类型筛选只作用于 TTS 栏
        if (ModelGridTts is null
            || _recommendedCatalogView is null
            || _ttsCatalogView is null
            || _asrCatalogView is null)
        {
            return;
        }

        var query = TxtModelSearch?.Text?.Trim() ?? string.Empty;
        var defaultOnly = ChkDefaultOnly?.IsChecked == true;
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var source = _settings.DownloadSource;
        var languageFilter = (CmbLanguageFilter?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var referenceFilter = (CmbReferenceFilter?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

        bool MatchesCommonFilters(ModelEntry entry)
        {
            // 通用筛选：下载源可用性、默认版本、语言分类与关键词匹配（含中文说明/语言/参考类型）
            if (!ModelCatalog.IsEntryAvailableForSource(entry, source)) return false;
            if (defaultOnly && !entry.IsDefaultPackage) return false;
            if (!LanguageSupport.MatchesFilter(entry.Languages, languageFilter)) return false;
            if (tokens.Length == 0) return true;

            var blob = string.Join(' ',
                entry.DisplayName,
                entry.ModelId,
                entry.Family,
                entry.PackageId,
                entry.FileName,
                entry.SizeLabel,
                entry.Task,
                entry.Description,
                entry.LanguageSupportLabel,
                string.Join(' ', entry.Languages),
                entry.ReferenceTypeLabel);
            foreach (var token in tokens)
            {
                if (!blob.Contains(token, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        _recommendedCatalogView.Filter = item =>
            item is ModelEntry entry
            && !entry.IsPackageEntry
            && MatchesCommonFilters(entry);
        _ttsCatalogView.Filter = item =>
            item is ModelEntry entry
            && entry.IsPackageEntry
            && !string.Equals(entry.Task, "asr", StringComparison.OrdinalIgnoreCase)
            && MatchesCommonFilters(entry)
            && ReferenceTypeSupport.MatchesFilter(
                entry.HasSpeakerReference,
                entry.HasBuiltInVoices,
                entry.HasVoiceDesign,
                entry.Languages,
                referenceFilter);
        _asrCatalogView.Filter = item =>
            item is ModelEntry entry
            && entry.IsPackageEntry
            && string.Equals(entry.Task, "asr", StringComparison.OrdinalIgnoreCase)
            && MatchesCommonFilters(entry);

        _recommendedCatalogView.Refresh();
        _ttsCatalogView.Refresh();
        _asrCatalogView.Refresh();
        UpdateCatalogStatusText();
    }

    private void ModelTypeTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateReferenceFilterAvailability();
    }

    private void UpdateReferenceFilterAvailability()
    {
        // 参考类型只对 TTS 模型有意义，切到内置推荐或 ASR 栏时禁用筛选控件
        if (CmbReferenceFilter is null || LblReferenceFilter is null) return;
        var isTts = TabModelsTts?.IsSelected == true;
        CmbReferenceFilter.IsEnabled = isTts;
        LblReferenceFilter.Opacity = isTts ? 1.0 : 0.5;
    }

    private static bool IsSpeechOutputTask(string? task)
    {
        // 语音输出任务：TTS、声音克隆、声音设计（对应后端 tts/clon/vdes）
        return task is "tts" or "clon" or "vdes";
    }

    private void UpdateBackendVersionInfo(string serverRoot)
    {
        // 探测后端实际版本并刷新关于页徽标；版本低于已验证版本时输出一次性警告日志
        var detected = ServerManager.DetectBackendVersion(serverRoot);
        var changed = !string.Equals(detected, _detectedBackendVersion, StringComparison.OrdinalIgnoreCase);
        _detectedBackendVersion = detected;
        AboutEngineBadge.Text = $"audio.cpp v{detected ?? ModelCatalog.AuditedEngineVersion}";

        if (detected is null || !changed) return;

        AppendLog(L10n.Format("msg.engine_version", detected));
        if (ServerManager.IsBackendOlderThan(detected, ModelCatalog.AuditedEngineVersion))
        {
            AppendLog(L10n.Format("msg.engine_old", detected, ModelCatalog.AuditedEngineVersion));
        }
    }

    private void UpdateRunningUi(bool running)
    {
        BtnStart.IsEnabled = !running;
        BtnStop.IsEnabled = running;
        StatusText.Text = running ? L10n.Get("status.running") : L10n.Get("status.stopped");
        var foreground = (System.Windows.Media.Brush)FindResource(running ? "AccentGreen" : "AccentRed");
        var background = (System.Windows.Media.Brush)FindResource(running ? "AccentGreenSoft" : "AccentRedSoft");
        var border = (System.Windows.Media.Brush)FindResource(running ? "AccentGreenBorder" : "AccentRedBorder");
        StatusText.Foreground = foreground;
        SetStatusDotBrush(foreground);
        StatusBadge.Background = background;
        StatusBadge.BorderBrush = border;
    }

    private void SetStatusDotBrush(System.Windows.Media.Brush brush)
    {
        // 通过 FindName 获取状态指示圆点，避免依赖 IDE/增量构建中的 XAML 生成字段
        if (FindName("StatusDot") is System.Windows.Shapes.Ellipse dot)
        {
            dot.Fill = brush;
        }
    }

    private void AppendLog(string line)
    {
        var level = LogLevels.Detect(line);
        var entry = new LogEntry(DateTime.Now, level, line);
        _logEntries.Add(entry);
        if (_logEntries.Count > MaxLogEntries)
        {
            // 超出历史上限时截断前一半并整体重建，保证筛选与文档内容一致
            _logEntries.RemoveRange(0, MaxLogEntries / 2);
            if (!_lightweight) RenderLogs();
            return;
        }
        // 轻量模式下仅累积日志数据，恢复显示时统一重建文档
        if (_lightweight) return;
        if (level >= _minLogLevel)
        {
            TxtLogs.Document.Blocks.Add(BuildLogParagraph(entry));
        }
        ScrollLogsToEnd();
    }

    private void LogLevel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } })
        {
            _minLogLevel = LogLevels.ParseSetting(tag);
            _settings.LogLevel = LogLevels.ToSettingValue(_minLogLevel);
            RenderLogs();
            if (!_initializing)
            {
                SaveSettings();
            }
        }
    }

    private void RenderLogs()
    {
        if (_lightweight || TxtLogs.Document is null) return;
        TxtLogs.Document.Blocks.Clear();
        foreach (var entry in _logEntries)
        {
            if (entry.Level < _minLogLevel) continue;
            TxtLogs.Document.Blocks.Add(BuildLogParagraph(entry));
        }
        ScrollLogsToEnd();
    }

    private static Paragraph BuildLogParagraph(LogEntry entry)
    {
        var (accent, badgeForeground, badgeBackground, messageBrush) = GetLogPalette(entry.Level);
        var (badge, remainder) = LogLevels.SplitBadge(entry.Level, entry.Message);
        var paragraph = new Paragraph
        {
            Margin = new Thickness(0),
            Padding = new Thickness(6, 1, 0, 1),
            BorderBrush = accent,
            BorderThickness = new Thickness(2, 0, 0, 0),
            LineHeight = 17,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        };
        paragraph.Inlines.Add(new Run($"[{entry.Timestamp:HH:mm:ss}] ") { Foreground = LogTimestampBrush });
        paragraph.Inlines.Add(new Run(badge)
        {
            Foreground = badgeForeground,
            Background = badgeBackground,
            FontWeight = FontWeights.SemiBold
        });
        paragraph.Inlines.Add(new Run(remainder) { Foreground = messageBrush });
        return paragraph;
    }

    private static (System.Windows.Media.Brush Accent, System.Windows.Media.Brush BadgeForeground,
        System.Windows.Media.Brush BadgeBackground, System.Windows.Media.Brush Message) GetLogPalette(LogLevel level)
    {
        return level switch
        {
            LogLevel.Debug => (LogDebugAccentBrush, LogDebugBadgeForeground, LogDebugBadgeBackground, LogDebugMessageBrush),
            LogLevel.Warn => (LogWarnAccentBrush, LogWarnBadgeForeground, LogWarnBadgeBackground, LogWarnMessageBrush),
            LogLevel.Error => (LogErrorAccentBrush, LogErrorBadgeForeground, LogErrorBadgeBackground, LogErrorMessageBrush),
            _ => (LogInfoAccentBrush, LogInfoBadgeForeground, LogInfoBadgeBackground, LogInfoMessageBrush)
        };
    }

    private static SolidColorBrush CreateLogBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void ScrollLogsToEnd()
    {
        if (_lightweight) return;
        TxtLogs.ScrollToEnd();
        // 追加文本后布局尚未完成时直接滚动可能停留在旧末尾，延后一帧再滚一次保证始终显示最新日志
        if (_logScrollPending) return;
        _logScrollPending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            _logScrollPending = false;
            if (_lightweight) return;
            TxtLogs.ScrollToEnd();
        }));
    }

    private void SettingsInput_Changed(object sender, RoutedEventArgs e)
    {
        // 设置变化（含下载源切换）后同步保存并立即重新筛选模型列表
        ReadSettingsFromUi();
        ApplyCatalogFilter();
    }

    private void SettingsInput_LostFocus(object sender, RoutedEventArgs e) => ReadSettingsFromUi();

    private async void CrossLingual_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var prev = _settings.CrossLingualMode;
        ReadSettingsFromUi();
        if (prev == _settings.CrossLingualMode || !_server.IsRunning || _isRestartingServer)
        {
            return;
        }

        await RestartServerAsync("msg.restarting_for_cross_lingual");
    }

    private void BrowseRoot_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = L10n.Get("msg.browse_root"),
            UseDescriptionForTitle = true
        };
        if (Directory.Exists(ActiveWorkspaceDir)) dlg.SelectedPath = ActiveWorkspaceDir;
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            // 工作目录可以是任意目录，不再要求其中包含 audio.cpp / audiocpp_server.exe
            var normalized = ServerManager.NormalizeDirectoryPath(dlg.SelectedPath);
            if (normalized is null)
            {
                System.Windows.MessageBox.Show(L10n.Get("msg.invalid_workspace"), L10n.Get("msg.invalid_dir_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _settings.PortableRootDir = normalized;
            SaveSettings();
            RefreshWorkspaceState();
            AppendLog($"[INFO] Workspace dir: {ActiveWorkspaceDir}");
            var serverExe = ServerManager.ResolveServerExePath(ActiveServerRoot);
            if (serverExe is not null)
            {
                AppendLog($"[INFO] Server exe: {serverExe}");
            }
        }
    }

    private async void RefreshAll_Click(object sender, RoutedEventArgs e)
    {
        L10n.ReloadLocales();
        _initializing = true;
        CmbLanguage.ItemsSource = L10n.AvailableLanguages;
        CmbLanguage.SelectedValue = L10n.CurrentLang;
        _initializing = false;
        RefreshWorkspaceState();
        AppendLog("[INFO] Refreshed.");
        // 手动刷新时强制拉取在线上游模型目录
        await RefreshCatalogAsync(force: true);
    }

    private async void StartServer_Click(object sender, RoutedEventArgs e)
    {
        await StartServerWithUiAsync(showFailureDialog: true);
    }

    // 统一的启动流程：更新启动中状态并调用后端启动，返回是否已成功启动
    private async Task<bool> StartServerWithUiAsync(bool showFailureDialog)
    {
        if (_server.IsRunning)
        {
            UpdateRunningUi(true);
            return true;
        }
        // 启动进行中（如启动服务与快捷试听同时触发）时复用同一个启动任务，避免重复拉起进程
        if (_serverStartTask is { IsCompleted: false } existing)
        {
            return await existing;
        }

        var task = StartServerCoreAsync(showFailureDialog);
        _serverStartTask = task;
        try
        {
            return await task;
        }
        finally
        {
            if (ReferenceEquals(_serverStartTask, task))
            {
                _serverStartTask = null;
            }
        }
    }

    private async Task<bool> StartServerCoreAsync(bool showFailureDialog)
    {
        ReadSettingsFromUi();
        var serverRoot = ActiveServerRoot;
        if (serverRoot is null)
        {
            if (showFailureDialog)
            {
                System.Windows.MessageBox.Show(L10n.Get("msg.server_not_found_body"), L10n.Get("msg.notice"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return false;
        }

        BtnStart.IsEnabled = false;
        StatusText.Text = L10n.Get("status.starting");
        var startingBrush = (System.Windows.Media.Brush)FindResource("AccentAmber");
        StatusText.Foreground = startingBrush;
        SetStatusDotBrush(startingBrush);
        StatusBadge.Background = (System.Windows.Media.Brush)FindResource("AccentAmberSoft");
        StatusBadge.BorderBrush = (System.Windows.Media.Brush)FindResource("AccentAmberBorder");

        bool ok;
        try
        {
            ok = await _server.StartAsync(serverRoot, ActiveModelsDir, ActiveVoiceDir, _settings);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 服务启动异常: {ex.Message}");
            ok = false;
        }
        var running = _server.IsRunning;
        UpdateRunningUi(running);
        if (!ok || !running)
        {
            if (showFailureDialog)
            {
                System.Windows.MessageBox.Show(L10n.Get("msg.start_failed_body"), L10n.Get("msg.start_failed_title"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return false;
        }
        _serverModelSignature = BuildModelSignature();
        return true;
    }

    private string BuildModelSignature()
    {
        return string.Join("|", _installedModels.Select(m => $"{m.Id}:{m.Family}:{m.Task}:{m.Mode}:{m.FileName}"));
    }

    private async Task RestartServerForModelChangesAsync()
    {
        if (!_server.IsRunning || _isRestartingServer) return;
        await RestartServerAsync("msg.restarting_for_model_changes");
    }

    private async Task RestartServerAsync(string logKey)
    {
        if (_isRestartingServer) return;
        _isRestartingServer = true;
        ChkCrossLingual.IsEnabled = false;
        BtnStart.IsEnabled = false;
        BtnStop.IsEnabled = false;
        BtnTestSpeak.IsEnabled = false;
        try
        {
            AppendLog(L10n.Get(logKey));
            StatusText.Text = L10n.Get("status.starting");
            StatusText.Foreground = (System.Windows.Media.Brush)FindResource("AccentAmber");
            StatusBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(254, 243, 199));

            _server.Stop(silent: true);
            await Task.Delay(250);

            var ok = await _server.StartAsync(_settings.PortableRootDir, ActiveModelsDir, ActiveVoiceDir, _settings);
            _serverModelSignature = BuildModelSignature();
            UpdateRunningUi(_server.IsRunning);
            if (!ok && !_server.IsRunning)
            {
                System.Windows.MessageBox.Show(L10n.Get("msg.start_failed_body"), L10n.Get("msg.start_failed_title"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 服务重载异常: {ex.Message}");
        }
        finally
        {
            _isRestartingServer = false;
            ChkCrossLingual.IsEnabled = true;
            BtnTestSpeak.IsEnabled = true;
            UpdateRunningUi(_server.IsRunning);
        }
    }

    private void StopServer_Click(object sender, RoutedEventArgs e) => _server.Stop();

    private void OpenWebUi_Click(object sender, RoutedEventArgs e)
    {
        var url = ServerManager.FormatHttpUrl("127.0.0.1", _settings.Port);
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private async void CopyLanUrl_Click(object sender, RoutedEventArgs e)
    {
        if (!TrySetClipboardText(TxtLanUrl.Text))
        {
            AppendLog(L10n.Format("msg.copy_failed", TxtLanUrl.Text));
            return;
        }
        AppendLog($"[INFO] Copied URL: {TxtLanUrl.Text}");
        await ShowCopiedFeedbackAsync(BtnCopyLanUrl);
    }

    private async void CopyLanUrlIpv6_Click(object sender, RoutedEventArgs e)
    {
        if (!TrySetClipboardText(TxtLanUrlIpv6.Text))
        {
            AppendLog(L10n.Format("msg.copy_failed", TxtLanUrlIpv6.Text));
            return;
        }
        AppendLog($"[INFO] Copied IPv6 URL: {TxtLanUrlIpv6.Text}");
        await ShowCopiedFeedbackAsync(BtnCopyLanUrlIpv6);
    }

    private static async Task ShowCopiedFeedbackAsync(System.Windows.Controls.Button button)
    {
        var copiedText = L10n.Get("api.copied");
        button.Content = copiedText;
        await Task.Delay(1200);
        if (Equals(button.Content, copiedText))
        {
            button.Content = L10n.Get("api.copy_url");
        }
    }

    private void CopyModelId_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string id }) return;
        // 剪贴板可能被输入法/剪贴板管理工具短暂占用，使用有限重试并捕获异常，
        // 避免 WPF 默认长重试后抛出 COMException 导致界面卡顿甚至未处理异常退出。
        if (!TrySetClipboardText(id))
        {
            AppendLog(L10n.Format("msg.copy_failed", id));
            return;
        }
        AppendLog($"[INFO] Copied Model ID: {id}");
    }

    private static bool TrySetClipboardText(string text)
    {
        try
        {
            var data = new Forms.DataObject();
            data.SetText(text);
            // 使用 WinForms 剪贴板重载限制重试次数（3 次 × 20ms），
            // 剪贴板被输入法/剪贴板工具占用时快速失败并提示，避免长时间卡住 UI 或抛出未处理异常退出
            Forms.Clipboard.SetDataObject(data, true, 3, 20);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _logEntries.Clear();
        TxtLogs.Document.Blocks.Clear();
    }

    private string GetSelectedTestFormat()
    {
        if (CmbTestFormat.SelectedItem is ComboBoxItem { Tag: string tag }
            && string.Equals(tag, MediaConverter.Mp3Format, StringComparison.OrdinalIgnoreCase))
        {
            return MediaConverter.Mp3Format;
        }
        return MediaConverter.WavFormat;
    }

    private async void TestSpeak_Click(object sender, RoutedEventArgs e)
    {
        var modelId = CmbTestModel.SelectedItem as string;
        var voice = CmbTestVoice.SelectedItem as string ?? "default";
        var format = GetSelectedTestFormat();
        var text = TxtTestInput.Text.Trim();
        if (string.IsNullOrEmpty(modelId) || string.IsNullOrEmpty(text))
        {
            System.Windows.MessageBox.Show(L10n.Get("msg.select_model_text"), L10n.Get("msg.notice"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        BtnTestSpeak.IsEnabled = false;
        LblTestRtf.Visibility = Visibility.Collapsed;
        try
        {
            if (!_server.IsRunning)
            {
                // 服务尚未启动时自动走启动流程，启动成功后再继续合成试听
                _testSpeakState = TestSpeakState.StartingServer;
                UpdateTestSpeakButton();
                AppendLog(L10n.Get("msg.test_auto_start"));
                if (!await StartServerWithUiAsync(showFailureDialog: true))
                {
                    AppendLog(L10n.Get("msg.test_auto_start_failed"));
                    return;
                }
                AppendLog(L10n.Get("msg.test_auto_start_ok"));
            }

            _testSpeakState = TestSpeakState.Synthesizing;
            UpdateTestSpeakButton();
            AppendLog($"[TEST] model={modelId}, voice={voice}, format={format}");
            // 统一走公共 API 入口：WAV/MP3 均由网关按 response_format 处理，与外部客户端行为完全一致
            var serverPort = _settings.Port;
            var sw = Stopwatch.StartNew();
            var audioBytes = await _server.SynthesizeTestAudioAsync(serverPort, modelId, voice, text, format);
            _testSpeakState = TestSpeakState.Playing;
            UpdateTestSpeakButton();
            sw.Stop();
            var elapsedSeconds = sw.Elapsed.TotalSeconds;

            double audioSeconds = 0;
            string formatSummary;
            bool hasDuration;
            if (format == MediaConverter.Mp3Format)
            {
                if (!Mp3Inspector.TryParse(audioBytes, out var mp3Info) || mp3Info is null)
                {
                    throw new InvalidOperationException(L10n.Get("msg.mp3_invalid"));
                }
                audioSeconds = mp3Info.DurationSeconds;
                formatSummary = mp3Info.Summary;
                hasDuration = audioSeconds > 0;
            }
            else
            {
                formatSummary = "WAV";
                hasDuration = TryGetWavDurationSeconds(audioBytes, out audioSeconds) && audioSeconds > 0;
                if (!hasDuration) audioSeconds = 0;
            }

            _lastTestAudioBytes = audioBytes;
            _lastTestAudioFormat = format;
            BtnSaveTestAudio.IsEnabled = true;

            if (hasDuration && audioSeconds > 0)
            {
                var rtf = elapsedSeconds / audioSeconds;
                AppendLog($"[TEST] OK ({audioBytes.Length / 1024.0:F1} KB, {formatSummary}) 耗时={elapsedSeconds:F2}s RTF={rtf:F2}");
                LblTestRtf.Text = L10n.Format("test.rtf", rtf);
                LblTestRtf.ToolTip = L10n.Format("test.rtf_tooltip", audioSeconds, elapsedSeconds);
                LblTestRtf.Visibility = Visibility.Visible;
            }
            else
            {
                AppendLog($"[TEST] OK ({audioBytes.Length / 1024.0:F1} KB, {formatSummary}) 耗时={elapsedSeconds:F2}s");
            }

            try
            {
                if (format == MediaConverter.Mp3Format)
                {
                    await PlayMp3BytesAsync(audioBytes);
                }
                else
                {
                    // WAV 播放在后台线程进行，UI 线程保持响应并立即显示“试听中”和 RTF
                    await Task.Run(() =>
                    {
                        using var ms = new MemoryStream(audioBytes);
                        using var player = new SoundPlayer(ms);
                        player.PlaySync();
                    });
                }
            }
            catch (Exception playEx)
            {
                AppendLog($"[ERROR] {playEx.Message}");
                System.Windows.MessageBox.Show(playEx.Message, L10n.Get("msg.play_failed"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] {ex.Message}");
            System.Windows.MessageBox.Show(ex.Message, L10n.Get("msg.synth_failed"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _testSpeakState = TestSpeakState.Idle;
            UpdateTestSpeakButton();
            BtnTestSpeak.IsEnabled = true;
        }
    }

    private static async Task PlayMp3BytesAsync(byte[] mp3Bytes)
    {
        // 不依赖 WPF MediaPlayer（其依赖旧版 WMP/Media Foundation 组件，精简系统会报需要 WMP10）：
        // 先用统一转换器经 ffmpeg 将 MP3 解码为内存中的 24 kHz 单声道 PCM16 WAV，
        // 再用 SoundPlayer（WinMM PlaySound）播放，与 WAV 试听共用同一套系统音频通道。
        byte[] wavBytes;
        try
        {
            wavBytes = await MediaConverter.Mp3ToWavAsync(mp3Bytes);
        }
        catch (MediaConversionException ex)
        {
            throw new MediaConversionException(ex.Kind, $"{L10n.Get("msg.mp3_play_failed")} {ex.Message}", ex);
        }

        await Task.Run(() =>
        {
            using var ms = new MemoryStream(wavBytes);
            using var player = new SoundPlayer(ms);
            player.PlaySync();
        });
    }

    private async void SaveTestAudio_Click(object sender, RoutedEventArgs e)
    {
        var bytes = _lastTestAudioBytes;
        if (bytes is null || bytes.Length == 0) return;
        var format = string.Equals(_lastTestAudioFormat, MediaConverter.Mp3Format, StringComparison.OrdinalIgnoreCase)
            ? MediaConverter.Mp3Format
            : MediaConverter.WavFormat;
        var isMp3 = format == MediaConverter.Mp3Format;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = L10n.Get("test.save_title"),
            FileName = $"audiocpp-{DateTime.Now:yyyyMMdd-HHmmss}.{format}",
            DefaultExt = "." + format,
            Filter = isMp3
                ? "MP3 Audio (*.mp3)|*.mp3|All Files (*.*)|*.*"
                : "WAV Audio (*.wav)|*.wav|All Files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            await File.WriteAllBytesAsync(dialog.FileName, bytes);
            var summary = isMp3 && Mp3Inspector.TryParse(bytes, out var info) && info is not null
                ? info.Summary
                : $"{bytes.Length / 1024.0:F1} KB";
            AppendLog(L10n.Format("test.saved_audio", dialog.FileName, summary));
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] {ex.Message}");
            System.Windows.MessageBox.Show(
                L10n.Format("test.save_failed", ex.Message),
                L10n.Get("msg.save_failed_title"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private enum TestSpeakState
    {
        Idle,
        StartingServer,
        Synthesizing,
        Playing
    }

    private void UpdateTestSpeakButton()
    {
        BtnTestSpeak.Content = _testSpeakState switch
        {
            TestSpeakState.StartingServer => L10n.Get("test.starting_server"),
            TestSpeakState.Synthesizing => L10n.Get("test.synthesizing"),
            TestSpeakState.Playing => L10n.Get("test.playing"),
            _ => L10n.Get("test.speak")
        };
    }

    private static bool TryGetWavDurationSeconds(byte[] wavData, out double seconds)
    {
        seconds = 0;
        if (wavData.Length < 12
            || wavData[0] != 'R' || wavData[1] != 'I' || wavData[2] != 'F' || wavData[3] != 'F'
            || wavData[8] != 'W' || wavData[9] != 'A' || wavData[10] != 'V' || wavData[11] != 'E')
        {
            return false;
        }

        var pos = 12;
        var byteRate = 0;
        while (pos + 8 <= wavData.Length)
        {
            var chunkId = Encoding.ASCII.GetString(wavData, pos, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavData.AsSpan(pos + 4, 4));
            var dataStart = pos + 8;
            if (chunkId == "fmt " && chunkSize >= 16 && dataStart + 16 <= wavData.Length)
            {
                var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(wavData.AsSpan(dataStart + 4, 4));
                byteRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(wavData.AsSpan(dataStart + 8, 4));
                if (byteRate <= 0)
                {
                    var blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(wavData.AsSpan(dataStart + 12, 2));
                    byteRate = (int)(sampleRate * blockAlign);
                }
            }
            else if (chunkId == "data")
            {
                if (byteRate <= 0) return false;
                long dataSize = chunkSize;
                if (dataSize == 0 || dataSize == uint.MaxValue || dataStart + dataSize > wavData.Length)
                {
                    dataSize = wavData.Length - dataStart;
                }
                if (dataSize <= 0) return false;
                seconds = dataSize / (double)byteRate;
                return true;
            }

            var advance = (long)chunkSize + (chunkSize & 1);
            if (advance <= 0 || dataStart + advance > wavData.Length) break;
            pos = (int)(dataStart + advance);
        }
        return false;
    }

    private async void ModelAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ModelEntry entry }) return;

        if (entry.IsDownloading)
        {
            // 下载启动后 1.2 秒内忽略重复点击，只有稍后的刻意点击才会暂停/取消下载
            if (_downloadStartedAt.TryGetValue(entry.DownloadKey, out var startedAt)
                && (DateTime.UtcNow - startedAt).TotalMilliseconds < 1200)
            {
                return;
            }
            if (_downloadTokens.TryGetValue(entry.DownloadKey, out var existing)) existing.Cancel();
            return;
        }

        if (entry.IsInstalled)
        {
            DeleteInstalledModel(entry);
            return;
        }

        ReadSettingsFromUi();
        // 按当前下载源解析待下载文件列表（单文件或多文件包）；源不支持该模型时提示错误
        List<ModelDownloadFile> files;
        try
        {
            files = ModelCatalog.BuildDownloadFiles(entry, _settings.DownloadSource, ActiveModelsDir);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] {entry.FileName}: {ex.Message}");
            System.Windows.MessageBox.Show(ex.Message, L10n.Get("models.col_action"), MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (files.Count == 0) return;

        var cts = new CancellationTokenSource();
        // 使用 DownloadKey 区分多文件包与单文件模型的下载令牌，并记录启动时间用于防误触取消
        _downloadTokens[entry.DownloadKey] = cts;
        _downloadStartedAt[entry.DownloadKey] = DateTime.UtcNow;
        entry.IsDownloading = true;
        entry.StatusText = L10n.Get("models.status_connecting");
        var label = entry.PackageId ?? entry.FileName;
        AppendLog($"[DL] {label} ({files.Count} file(s)) <- {files[0].Url}");

        try
        {
            await ModelDownloader.DownloadFilesAsync(files, (pct, msg) =>
            {
                Dispatcher.Invoke(() =>
                {
                    entry.DownloadProgress = pct;
                    entry.StatusText = msg;
                });
            }, cts.Token);

            entry.IsInstalled = true;
            entry.StatusText = L10n.Get("models.status_installed");
            // 多文件包下载完成后写入安装清单，便于后续扫描跳过侧车 GGUF 定位主模型
            if (entry.IsPackageEntry)
            {
                ModelCatalog.WriteInstallManifest(ActiveModelsDir, entry);
            }
            AppendLog(entry.IsPackageEntry
                ? $"[DL] OK ({files.Count} files): {entry.FileName}"
                : $"[DL] OK (GGUF verified): {entry.FileName}");
            RefreshWorkspaceState();
        }
        catch (OperationCanceledException)
        {
            entry.StatusText = L10n.Get("models.status_paused");
            AppendLog($"[DL] Paused: {entry.FileName}");
        }
        catch (Exception ex)
        {
            entry.StatusText = L10n.Format("models.status_failed", ex.Message);
            AppendLog($"[ERROR] {entry.FileName}: {ex.Message}");
        }
        finally
        {
            entry.IsDownloading = false;
            _downloadTokens.Remove(entry.DownloadKey);
            _downloadStartedAt.Remove(entry.DownloadKey);
            cts.Dispose();
        }
    }

    private void DeleteInstalledModel(ModelEntry entry)
    {
        if (!entry.IsInstalled || entry.IsDownloading) return;

        var displayName = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.FileName : entry.DisplayName;
        var message = L10n.Format("models.delete_confirm", displayName);
        if (_server.IsRunning)
        {
            message += "\n\n" + L10n.Get("models.delete_running_warning");
        }
        if (System.Windows.MessageBox.Show(
                message,
                L10n.Get("models.delete_confirm_title"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            var deleted = ModelCatalog.DeleteInstalledModel(ActiveModelsDir, entry);
            AppendLog(L10n.Format("models.deleted_log", entry.FileName, deleted));
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] {entry.FileName}: {ex.Message}");
            System.Windows.MessageBox.Show(
                L10n.Format("models.delete_failed", ex.Message),
                L10n.Get("models.delete_confirm_title"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            RefreshWorkspaceState();
        }
    }

    private void BrowseModelsDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = L10n.Get("msg.browse_models"),
            UseDescriptionForTitle = true
        };
        if (Directory.Exists(ActiveModelsDir)) dlg.SelectedPath = ActiveModelsDir;
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            _settings.ModelsDir = ServerManager.NormalizeDirectoryPath(dlg.SelectedPath) ?? dlg.SelectedPath;
            SaveSettings();
            RefreshWorkspaceState();
            AppendLog($"[INFO] Models dir: {ActiveModelsDir}");
            LogEnvOverride(ServerManager.EnvModelsDir, ServerManager.DetectEnvironmentModelsDir());
        }
    }

    private void BrowseVoiceDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = L10n.Get("msg.browse_voices"),
            UseDescriptionForTitle = true
        };
        if (Directory.Exists(ActiveVoiceDir)) dlg.SelectedPath = ActiveVoiceDir;
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            _settings.VoiceDir = ServerManager.NormalizeDirectoryPath(dlg.SelectedPath) ?? dlg.SelectedPath;
            SaveSettings();
            RefreshWorkspaceState();
            AppendLog($"[INFO] Voice dir: {ActiveVoiceDir}");
            LogEnvOverride(ServerManager.EnvVoiceDir, ServerManager.DetectEnvironmentVoiceDir());
        }
    }

    private void LogEnvOverride(string envName, string? envValue)
    {
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            AppendLog(L10n.Format("msg.dir_env_override", envName, envValue));
        }
    }

    private void ModelsDirInput_LostFocus(object sender, RoutedEventArgs e) => CommitModelsDirInput();

    private void VoiceDirInput_LostFocus(object sender, RoutedEventArgs e) => CommitVoiceDirInput();

    private void PathInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        if (ReferenceEquals(sender, TxtModelsDir)) CommitModelsDirInput();
        else if (ReferenceEquals(sender, TxtVoiceDir)) CommitVoiceDirInput();
        e.Handled = true;
    }

    private void CommitModelsDirInput()
    {
        if (_updatingPathInputs || _initializing) return;
        var raw = TxtModelsDir.Text.Trim();
        var normalized = string.IsNullOrWhiteSpace(raw) ? string.Empty : ServerManager.NormalizeDirectoryPath(raw);
        if (!string.IsNullOrWhiteSpace(raw) && normalized is null)
        {
            AppendLog($"[ERROR] Invalid models dir: {raw}");
            RefreshWorkspaceState();
            return;
        }
        var value = normalized ?? string.Empty;
        if (string.Equals(value, _displayedModelsDir, StringComparison.OrdinalIgnoreCase)) return;

        _settings.ModelsDir = value;
        SaveSettings();
        RefreshWorkspaceState();
        AppendLog($"[INFO] Models dir configured: {(string.IsNullOrEmpty(value) ? "<auto>" : value)} -> {ActiveModelsDir}");
        LogEnvOverride(ServerManager.EnvModelsDir, ServerManager.DetectEnvironmentModelsDir());
    }

    private void CommitVoiceDirInput()
    {
        if (_updatingPathInputs || _initializing) return;
        var raw = TxtVoiceDir.Text.Trim();
        var normalized = string.IsNullOrWhiteSpace(raw) ? string.Empty : ServerManager.NormalizeDirectoryPath(raw);
        if (!string.IsNullOrWhiteSpace(raw) && normalized is null)
        {
            AppendLog($"[ERROR] Invalid voice dir: {raw}");
            RefreshWorkspaceState();
            return;
        }
        var value = normalized ?? string.Empty;
        if (string.Equals(value, _displayedVoiceDir, StringComparison.OrdinalIgnoreCase)) return;

        _settings.VoiceDir = value;
        SaveSettings();
        RefreshWorkspaceState();
        AppendLog($"[INFO] Voice dir configured: {(string.IsNullOrEmpty(value) ? "<auto>" : value)} -> {ActiveVoiceDir}");
        LogEnvOverride(ServerManager.EnvVoiceDir, ServerManager.DetectEnvironmentVoiceDir());
    }

    private void ScanModelsDir_Click(object sender, RoutedEventArgs e)
    {
        var roots = ServerManager.GetDataScanRoots(ActiveWorkspaceDir, ActiveServerRoot);
        var discovered = ServerManager.DiscoverModelsDir(roots);
        var envDir = ServerManager.DetectEnvironmentModelsDir();
        if (discovered is null)
        {
            AppendLog(L10n.Format("msg.scan_models_none", string.Join("; ", roots)));
        }
        else
        {
            AppendLog(L10n.Format("msg.scan_models_found", discovered.Path, discovered.ResourceCount));
            if (envDir is null)
            {
                _settings.ModelsDir = ServerManager.NormalizeDirectoryPath(discovered.Path) ?? discovered.Path;
                SaveSettings();
            }
            else
            {
                AppendLog(L10n.Format("msg.models_dir_from_env", envDir));
            }
        }
        RefreshWorkspaceState();
    }

    private async void ScanVoiceDir_Click(object sender, RoutedEventArgs e)
    {
        var targetDir = VoiceLibraryManager.EnsureDefaultVoiceLibrary();
        var roots = new List<string>(ServerManager.GetDataScanRoots(ActiveWorkspaceDir, ActiveServerRoot));
        var activeVoice = ActiveVoiceDir;
        if (!string.IsNullOrWhiteSpace(activeVoice)
            && Directory.Exists(activeVoice)
            && !string.Equals(Path.GetFullPath(activeVoice), Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase)
            && VoiceLibraryManager.HasDirectAudioFiles(activeVoice))
        {
            roots.Add(activeVoice);
        }

        var scanned = VoiceLibraryManager.ScanAudioFiles(roots, targetDir);
        if (scanned.Count == 0)
        {
            AppendLog(L10n.Format("msg.scan_voices_none", string.Join("; ", roots)));
            System.Windows.MessageBox.Show(L10n.Get("msg.scan_voice_none"), L10n.Get("msg.notice"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new AudioCppDesktop.Controls.VoiceScanDialog(scanned, targetDir) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedFiles.Count == 0)
        {
            return;
        }

        var added = 0;
        var failed = 0;
        foreach (var file in dialog.SelectedFiles)
        {
            try
            {
                var outPath = await VoiceLibraryManager.ImportAudioAsync(
                    ActiveServerRoot,
                    targetDir,
                    file.FullPath,
                    avoidOverwrite: true);
                AppendLog($"[VOICE] Added: {Path.GetFileName(outPath)} <- {file.FullPath}");
                added++;
            }
            catch (Exception ex)
            {
                failed++;
                AppendLog($"[ERROR] Add failed ({file.DisplayPath}): {ex.Message}");
            }
        }

        var envDir = ServerManager.DetectEnvironmentVoiceDir();
        if (envDir is null)
        {
            if (added > 0)
            {
                _settings.VoiceDir = targetDir;
                SaveSettings();
                LogEnvOverride(ServerManager.EnvVoiceDir, envDir);
            }
        }
        else
        {
            AppendLog(L10n.Format("msg.voice_dir_from_env", envDir));
        }

        RefreshWorkspaceState();
        AppendLog(L10n.Format("msg.scan_voices_added", added, targetDir, failed));
        if (failed > 0)
        {
            System.Windows.MessageBox.Show(
                L10n.Format("msg.scan_voice_add_partial", added, failed),
                L10n.Get("msg.import_failed"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        else
        {
            System.Windows.MessageBox.Show(
                L10n.Format("msg.scan_voice_add_done", added, targetDir),
                L10n.Get("msg.saved_title"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private void RenameVoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: VoiceItem item }) return;
        VoicesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        VoicesGrid.CommitEdit(DataGridEditingUnit.Row, true);

        while (true)
        {
            var dialog = new AudioCppDesktop.Controls.TextInputDialog(
                this,
                L10n.Get("msg.rename_title"),
                L10n.Get("msg.rename_prompt"),
                item.Name);
            if (dialog.ShowDialog() != true) return;

            var rawName = dialog.InputText;
            var newName = rawName.Trim();
            if (newName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            {
                newName = newName[..^4].Trim();
            }
            if (string.IsNullOrWhiteSpace(newName)
                || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || newName.Contains('\\')
                || newName.Contains('/'))
            {
                System.Windows.MessageBox.Show(
                    L10n.Format("msg.rename_invalid", rawName),
                    L10n.Get("msg.rename_title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                continue;
            }
            if (string.Equals(newName, item.Name, StringComparison.Ordinal))
            {
                return;
            }
            if (_voices.Any(v => !ReferenceEquals(v, item) && string.Equals(v.Name, newName, StringComparison.OrdinalIgnoreCase)))
            {
                System.Windows.MessageBox.Show(
                    L10n.Format("msg.rename_exists", newName),
                    L10n.Get("msg.rename_title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                continue;
            }

            try
            {
                VoiceLibraryManager.SavePromptText(ActiveVoiceDir, _voices);
                var newPath = VoiceLibraryManager.RenameVoiceFile(item.FilePath, newName);
                VoiceLibraryManager.RenamePromptEntry(ActiveVoiceDir, item.Name, newName);
                AppendLog(L10n.Format("msg.rename_done", item.Name, Path.GetFileNameWithoutExtension(newPath)));
                RefreshWorkspaceState();
                return;
            }
            catch (Exception ex)
            {
                AppendLog($"[ERROR] Rename failed ({item.Name} -> {newName}): {ex.Message}");
                System.Windows.MessageBox.Show(
                    L10n.Format("msg.rename_failed", ex.Message),
                    L10n.Get("msg.rename_title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }
    }

    private void OpenModelsDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = ActiveModelsDir;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void OpenVoiceDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = ActiveVoiceDir;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private async void ImportVoice_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L10n.Get("msg.import_title"),
            Filter = "Audio Files|*.wav;*.mp3;*.m4a;*.flac;*.ogg|All Files|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true) return;

        foreach (var file in dlg.FileNames)
        {
            try
            {
                var outWav = await VoiceLibraryManager.ImportAudioAsync(
                    ActiveServerRoot,
                    ActiveVoiceDir,
                    file);
                AppendLog($"[VOICE] Imported: {Path.GetFileName(outWav)}");
            }
            catch (Exception ex)
            {
                AppendLog($"[ERROR] Import failed ({Path.GetFileName(file)}): {ex.Message}");
                System.Windows.MessageBox.Show(ex.Message, L10n.Get("msg.import_failed"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        RefreshWorkspaceState();
    }

    private void SavePrompts_Click(object sender, RoutedEventArgs e)
    {
        VoicesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        VoicesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        VoiceLibraryManager.SavePromptText(ActiveVoiceDir, _voices);
        AppendLog($"[VOICE] Saved {Path.Combine(ActiveVoiceDir, "prompt_text")} (UTF-8).");
        System.Windows.MessageBox.Show(L10n.Get("msg.saved_prompts"), L10n.Get("msg.saved_title"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void TranscribeSingleVoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: VoiceItem item }) return;
        await TranscribeVoicesAsync([item]);
    }

    private async void TranscribeEmpty_Click(object sender, RoutedEventArgs e)
    {
        var targets = _voices.Where(v => string.IsNullOrWhiteSpace(v.PromptText)).ToList();
        if (targets.Count == 0)
        {
            System.Windows.MessageBox.Show(L10n.Get("msg.all_have_prompts"), L10n.Get("msg.notice"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await TranscribeVoicesAsync(targets);
    }

    private async Task TranscribeVoicesAsync(List<VoiceItem> targets)
    {
        if (_isTranscribing) return;

        var asrModel = CmbAsrModel.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(asrModel))
        {
            System.Windows.MessageBox.Show(L10n.Get("msg.no_asr_body"), L10n.Get("msg.no_asr_title"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var serverRoot = ActiveServerRoot;
        if (serverRoot is null)
        {
            System.Windows.MessageBox.Show(L10n.Get("msg.server_not_found_body"), L10n.Get("msg.notice"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var asrInfo = _installedModels.FirstOrDefault(m => string.Equals(m.Id, asrModel, StringComparison.OrdinalIgnoreCase));
        if (asrInfo is null)
        {
            System.Windows.MessageBox.Show(L10n.Get("msg.no_asr_body"), L10n.Get("msg.no_asr_title"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ReadSettingsFromUi();
        _isTranscribing = true;
        BtnTranscribeEmpty.IsEnabled = false;
        BtnTranscribeEmpty.Content = L10n.Get("voices.transcribing");
        var okCount = 0;
        ServerManager.TemporaryAsrSession? tempSession = null;
        try
        {
            int targetPort;
            if (_server.IsRunning)
            {
                targetPort = _server.ActiveInternalPort > 0 ? _server.ActiveInternalPort : _settings.Port;
            }
            else
            {
                tempSession = await _server.StartTemporaryAsrSessionAsync(serverRoot, ActiveVoiceDir, _settings, asrInfo);
                targetPort = tempSession.Port;
            }

            foreach (var v in targets)
            {
                AppendLog($"[ASR] Transcribing {v.Name} with {asrModel}...");
                var text = await _server.TranscribeWavAsync(targetPort, asrModel, v.FilePath);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    v.PromptText = text;
                    okCount++;
                    AppendLog($"[ASR] {v.Name} => {text}");
                }
            }
            if (okCount > 0)
            {
                VoiceLibraryManager.SavePromptText(ActiveVoiceDir, _voices);
                AppendLog($"[ASR] Auto-saved {okCount} transcript(s) to prompt_text.");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ASR failed: {ex.Message}");
            System.Windows.MessageBox.Show(L10n.Format("msg.asr_failed_body", ex.Message), L10n.Get("msg.asr_failed_title"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            tempSession?.Dispose();
            _isTranscribing = false;
            BtnTranscribeEmpty.IsEnabled = true;
            BtnTranscribeEmpty.Content = L10n.Get("voices.transcribe_empty");
        }
    }

    private void PlayVoiceRef_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: VoiceItem item }) return;
        try
        {
            using var player = new SoundPlayer(item.FilePath);
            player.Play();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, L10n.Get("msg.play_failed"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenExternalLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string url })
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
    }

    private void Hyperlink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
