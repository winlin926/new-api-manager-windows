using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using NewApiManager.Wpf.Infrastructure;
using NewApiManager.Wpf.ViewModels;

namespace NewApiManager.Wpf;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private readonly DispatcherTimer _refreshTimer = new()
    {
        Interval = TimeSpan.FromSeconds(5)
    };
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private System.Windows.Forms.ToolStripMenuItem? _trayWebItem;
    private System.Windows.Forms.ToolStripMenuItem? _trayStartItem;
    private System.Windows.Forms.ToolStripMenuItem? _trayStopItem;
    private bool _realExit;
    private bool _trayBalloonShown;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        _viewModel.ConfirmUpdate = ConfirmUpdate;
        _viewModel.ConfirmStop = ConfirmStop;
        _viewModel.OpenSettings = OpenSettings;
        _refreshTimer.Tick += RefreshTimer_Tick;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs eventArgs)
    {
        await _viewModel.InitializeAsync();
        if (_viewModel.NeedsConfiguration)
        {
            OpenSettings();
        }

        _refreshTimer.Start();
        ApplyTraySetting();
        await _viewModel.CheckUpdatesOnStartupAsync();
    }

    private async void RefreshTimer_Tick(object? sender, EventArgs eventArgs)
    {
        await _viewModel.RefreshQuietlyAsync();
    }

    internal void ApplyTraySetting()
    {
        if (AppPaths.Settings.MinimizeToTray)
        {
            EnsureTrayIcon();
        }
        else
        {
            DisposeTrayIcon();
        }
    }

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null)
        {
            return;
        }

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("打开主窗口", null, (_, _) => RestoreFromTray());
        _trayWebItem = (System.Windows.Forms.ToolStripMenuItem)menu.Items.Add(
            "打开网页", null, (_, _) => _viewModel.OpenWebCommand.Execute(null));
        _trayStartItem = (System.Windows.Forms.ToolStripMenuItem)menu.Items.Add(
            "启动服务", null, (_, _) => _viewModel.StartCommand.Execute(null));
        _trayStopItem = (System.Windows.Forms.ToolStripMenuItem)menu.Items.Add(
            "停止服务", null, (_, _) => _viewModel.StopCommand.Execute(null));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitApplication());
        menu.Opening += (_, _) => RefreshTrayMenuState();

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = ExtractApplicationIcon(),
            Text = "New API 管理器",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.MouseClick += (_, eventArgs) =>
        {
            if (eventArgs.Button == System.Windows.Forms.MouseButtons.Left)
            {
                RestoreFromTray();
            }
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private void RefreshTrayMenuState()
    {
        if (_trayWebItem is null || _trayStartItem is null || _trayStopItem is null)
        {
            return;
        }

        _trayWebItem.Enabled = _viewModel.OpenWebCommand.CanExecute(null);
        _trayStartItem.Enabled = _viewModel.StartCommand.CanExecute(null);
        _trayStopItem.Enabled = _viewModel.StopCommand.CanExecute(null);
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void ExitApplication()
    {
        _realExit = true;
        Close();
    }

    private void DisposeTrayIcon()
    {
        if (_trayIcon is null)
        {
            return;
        }

        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayIcon = null;
        _trayWebItem = null;
        _trayStartItem = null;
        _trayStopItem = null;
    }

    private static System.Drawing.Icon ExtractApplicationIcon()
    {
        try
        {
            var executablePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(executablePath))
            {
                return System.Drawing.Icon.ExtractAssociatedIcon(executablePath)
                    ?? System.Drawing.SystemIcons.Application;
            }
        }
        catch
        {
            // Falling back to a generic icon must never block startup.
        }

        return System.Drawing.SystemIcons.Application;
    }

    private void Window_Closing(object? sender, CancelEventArgs eventArgs)
    {
        if (AppPaths.Settings.MinimizeToTray && !_realExit)
        {
            eventArgs.Cancel = true;
            Hide();
            if (!_trayBalloonShown && _trayIcon is not null)
            {
                _trayBalloonShown = true;
                _trayIcon.BalloonTipTitle = "New API 管理器";
                _trayIcon.BalloonTipText = "仍在运行：双击托盘图标恢复窗口，右键可启动/停止服务或退出。";
                _trayIcon.ShowBalloonTip(3000);
            }

            return;
        }

        _refreshTimer.Stop();
        _viewModel.Shutdown();
        DisposeTrayIcon();
    }

    private bool ConfirmUpdate(string message, string title)
    {
        return ConfirmDestructiveAction(message, title);
    }

    private bool ConfirmStop(string message, string title)
    {
        return ConfirmDestructiveAction(message, title);
    }

    private bool ConfirmDestructiveAction(string message, string title)
    {
        return MessageBox.Show(
                   this,
                   message,
                   title,
                   MessageBoxButton.OKCancel,
                   MessageBoxImage.Warning,
                   MessageBoxResult.Cancel) == MessageBoxResult.OK;
    }

    private async void OpenSettings()
    {
        var dialog = new SettingsWindow(_viewModel.CurrentSettings)
        {
            Owner = this
        };
        if (dialog.ShowDialog() == true && dialog.SavedSettings is not null)
        {
            await _viewModel.ApplySettingsAsync(dialog.SavedSettings);
            ApplyTraySetting();
            if (_refreshTimer.IsEnabled)
            {
                await _viewModel.CheckUpdatesOnStartupAsync();
            }
        }
    }
}
