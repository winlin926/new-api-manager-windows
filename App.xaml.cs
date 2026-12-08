using System.Windows;
using System.Windows.Interop;
using NewApiManager.Infrastructure;

namespace NewApiManager;

public partial class App : Application
{
    private readonly SingleInstanceCoordinator _singleInstance = new();
    private MainWindow? _mainWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (!_singleInstance.TryAcquireOrSignalExisting(HandleExternalActivation))
        {
            Shutdown(0);
            return;
        }

        var settings = AppPaths.Settings;
        ThemeManager.Initialize(settings.Theme);
        WindowsStartupManager.Sync(settings.LaunchAtStartup, settings.StartMinimized);

        var startMinimized = e.Args.Any(arg =>
            string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));

        _mainWindow = new MainWindow();
        MainWindow = _mainWindow;

        // Ensure HWND exists before showing so DWM attributes and hidden tray startup both work reliably.
        _ = new WindowInteropHelper(_mainWindow).EnsureHandle();
        ThemeManager.ApplyToWindow(_mainWindow);

        if (!startMinimized)
        {
            _mainWindow.Show();
        }

        await _mainWindow.InitializeBackendAsync(startMinimized);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ThemeManager.Shutdown();
        _singleInstance.Dispose();
        base.OnExit(e);
    }

    private void HandleExternalActivation()
    {
        var dispatcher = Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray());
    }
}
