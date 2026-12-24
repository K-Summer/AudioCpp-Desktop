using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using AudioCppDesktop.Models;
using AudioCppDesktop.Services;

namespace AudioCppDesktop;

public partial class App : System.Windows.Application
{
    // 单实例互斥量与通知事件名；使用 Local\ 前缀限制在当前登录会话内生效
    private const string MutexName = @"Local\AudioCppDesktop.SingleInstance";
    private const string ActivateEventName = @"Local\AudioCppDesktop.ActivateInstance";

    // 持有互斥量直到退出，确保进程生命周期内唯一实例标记有效
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    // 后台线程监听命名事件，收到第二次启动信号时激活已有主窗口
    private EventWaitHandle? _activateEvent;
    private Thread? _activationThread;
    private volatile bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstanceMutex = new Mutex(false, MutexName);
        bool isFirstInstance;
        try
        {
            isFirstInstance = _singleInstanceMutex.WaitOne(0, false);
        }
        catch (AbandonedMutexException)
        {
            // 上一实例异常退出未释放互斥量；此时由当前进程接管锁并继续启动
            isFirstInstance = true;
        }

        if (!isFirstInstance)
        {
            // 第二个实例：通知已有窗口激活并给出提示后直接退出，不再创建主窗口
            SignalExistingInstance();
            ShowAlreadyRunningMessage();
            Shutdown();
            return;
        }
        _ownsMutex = true;

        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        }
        catch
        {
            _activateEvent = null;
        }

        if (_activateEvent is not null)
        {
            _activationThread = new Thread(ListenForActivation)
            {
                IsBackground = true,
                Name = "SingleInstanceActivation"
            };
            _activationThread.Start();
        }

        base.OnStartup(e);
        // 因 App.xaml 已移除 StartupUri，这里在通过单实例检查后手动创建主窗口
        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var activateEvent = EventWaitHandle.OpenExisting(ActivateEventName);
            activateEvent.Set();
            return;
        }
        catch
        {
            // 已有实例可能尚未完成激活事件初始化，继续走兜底创建逻辑
        }

        try
        {
            using var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            activateEvent.Set();
        }
        catch
        {
            // 通知失败不影响下方提示框，用户仍能得知程序已在运行
        }
    }

    private static void ShowAlreadyRunningMessage()
    {
        // 读取用户保存的界面语言，使提示框与已有窗口语言一致
        try
        {
            var settingsPath = Path.Combine(AppContext.BaseDirectory, "gui_settings.json");
            if (File.Exists(settingsPath))
            {
                var settings = JsonSerializer.Deserialize<GuiSettings>(File.ReadAllText(settingsPath));
                if (!string.IsNullOrWhiteSpace(settings?.Language))
                {
                    L10n.SetLanguage(settings.Language);
                }
            }
        }
        catch
        {
            // 设置读取失败时使用系统或内嵌默认语言
        }

        System.Windows.MessageBox.Show(
            L10n.Get("msg.already_running"),
            L10n.Get("app.name"),
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void ListenForActivation()
    {
        while (!_isExiting)
        {
            bool signaled;
            try
            {
                // 短超时轮询等待事件，确保退出标志置位后线程能及时结束
                signaled = _activateEvent?.WaitOne(250) == true;
            }
            catch
            {
                break;
            }
            if (_isExiting) break;
            if (!signaled) continue;

            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isExiting) return;
                    if (MainWindow is AudioCppDesktop.MainWindow window)
                    {
                        window.ActivateFromOtherInstance();
                    }
                }));
            }
            catch
            {
                // 应用关闭过程中 Dispatcher 可能已停止
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 先置退出标志并唤醒监听线程，再释放事件与互斥量
        _isExiting = true;
        try { _activateEvent?.Set(); } catch { }
        try { _activationThread?.Join(1000); } catch { }
        try { _activateEvent?.Dispose(); } catch { }
        if (_singleInstanceMutex is not null)
        {
            if (_ownsMutex)
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            }
            try { _singleInstanceMutex.Dispose(); } catch { }
        }
        base.OnExit(e);
    }
}
