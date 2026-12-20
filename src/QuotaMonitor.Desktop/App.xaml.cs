using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace QuotaMonitor.Desktop;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Prevent duplicate widget instances on accidental double-click.
        _singleInstanceMutex = new Mutex(initiallyOwned: true, name: @"Local\QuotaMonitor_SingleInstance_v1", out var createdNew);
        if (!createdNew)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown(0);
            return;
        }

        // Software rendering avoids loading the DirectX/GPU driver stack for a static desktop card,
        // cutting idle RAM usage dramatically while keeping text & progress bars crisp.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }
}
