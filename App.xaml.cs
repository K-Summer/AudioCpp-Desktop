using System.Threading;
using System.Windows;

namespace AudioCppDesktop;

public partial class App : System.Windows.Application
{
    internal const string SingleInstanceMutexName = @"Local\AudioCppDesktop_SingleInstance_Mutex";
    internal const string RestoreWindowEventName = @"Local\AudioCppDesktop_RestoreWindow_Event";

    private Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            try
            {
                using var restoreEvent = EventWaitHandle.OpenExisting(RestoreWindowEventName);
                restoreEvent.Set();
            }
            catch
            {
                // Ignore if the existing instance is still initializing its wait handle
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
        base.OnExit(e);
    }
}
