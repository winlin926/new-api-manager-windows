using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NewApiManager.Infrastructure;
using NewApiManager.Models;
using NewApiManager.ViewModels;

namespace NewApiManager;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _refreshTimer = new()
    {
        Interval = TimeSpan.FromSeconds(5)
    };

    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private ContextMenu? _trayContextMenu;
    private MenuItem? _trayWebItem;
    private MenuItem? _trayStartItem;
    private MenuItem? _trayRestartItem;
    private MenuItem? _trayStopItem;

    private TaskCompletionSource<bool>? _confirmTcs;
    private bool _backendInitialized;
    private bool _realExit;
    private bool _trayBalloonShown;

    public MainWindow()
    {
        InitializeComponent();

        _viewModel = new MainViewModel(applyPlatformSettings: ApplyPlatformSettings);
        DataContext = _viewModel;

        _viewModel.ConfirmUpdate = ShowConfirmationSheetAsync;
        _viewModel.ConfirmStop = ShowConfirmationSheetAsync;
        _viewModel.PickFolder = PickInstallFolder;
        _viewModel.CopyToClipboard = text => Clipboard.SetText(text);
        _viewModel.OpenSettings = () => _viewModel.SelectedSection = NavigationSection.Settings;

        _refreshTimer.Tick += RefreshTimer_Tick;
        UpdateMaximizedChrome();
    }

    internal async Task InitializeBackendAsync(bool startHidden)
    {
        if (_backendInitialized)
        {
            return;
        }

        _backendInitialized = true;
        if (startHidden || AppPaths.Settings.MinimizeToTray)
        {
            EnsureTrayIcon();
        }

        await _viewModel.InitializeAsync();
        _refreshTimer.Start();
        await _viewModel.CheckUpdatesOnStartupAsync();
    }

    internal void RestoreFromTray()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        ThemeManager.ApplyToWindow(this);
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void ApplyPlatformSettings(ManagerSettings settings)
    {
        ThemeManager.SetPreference(settings.Theme);
        ApplyTraySetting(settings.MinimizeToTray);
        WindowsStartupManager.Sync(settings.LaunchAtStartup, settings.StartMinimized);
    }

    private async void RefreshTimer_Tick(object? sender, EventArgs eventArgs)
    {
        await _viewModel.RefreshQuietlyAsync();
    }

    private Task<bool> ShowConfirmationSheetAsync(string message, string title)
    {
        if (!IsVisible)
        {
            RestoreFromTray();
        }

        _confirmTcs?.TrySetResult(false);
        _confirmTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfirmTitleText.Text = title;
        ConfirmMessageText.Text = message;
        ConfirmOverlay.Visibility = Visibility.Visible;
        ConfirmCancelButton.Focus();
        return _confirmTcs.Task;
    }

    private void ResolveConfirmation(bool accepted)
    {
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        var pending = _confirmTcs;
        _confirmTcs = null;
        pending?.TrySetResult(accepted);
    }

    private void ConfirmAccept_Click(object sender, RoutedEventArgs e) => ResolveConfirmation(true);
    private void ConfirmCancel_Click(object sender, RoutedEventArgs e) => ResolveConfirmation(false);

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ConfirmOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ResolveConfirmation(false);
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ResolveConfirmation(true);
        }
    }

    private string? PickInstallFolder(string initialDirectory)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择包含 new-api.exe 的 New API 安装目录",
            InitialDirectory = Directory.Exists(initialDirectory)
                ? initialDirectory
                : AppContext.BaseDirectory
        };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e) => UpdateMaximizedChrome();

    private void UpdateMaximizedChrome()
    {
        if (WindowState == WindowState.Maximized)
        {
            RootChromeBorder.Padding = new Thickness(7);
            MaximizeGlyph.Data = (Geometry)FindResource("IconRestore");
        }
        else
        {
            RootChromeBorder.Padding = new Thickness(0);
            MaximizeGlyph.Data = (Geometry)FindResource("IconMaximize");
        }
    }

    private void ApplyTraySetting(bool minimizeToTray)
    {
        if (minimizeToTray || !IsVisible)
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

        _trayContextMenu = BuildTrayContextMenu();
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "New API 管理器",
            Visible = true
        };
        _trayIcon.MouseUp += (_, args) =>
        {
            if (args.Button == System.Windows.Forms.MouseButtons.Left)
            {
                Dispatcher.BeginInvoke(RestoreFromTray);
            }
            else if (args.Button == System.Windows.Forms.MouseButtons.Right)
            {
                Dispatcher.BeginInvoke(ShowTrayContextMenu);
            }
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreFromTray);
    }

    private ContextMenu BuildTrayContextMenu()
    {
        var itemStyle = (Style)FindResource("AppleMenuItemStyle");
        var separatorStyle = (Style)FindResource("AppleMenuSeparatorStyle");
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("AppleContextMenuStyle"),
            Placement = PlacementMode.MousePoint,
            StaysOpen = false
        };

        var openWindowItem = new MenuItem { Header = "打开主窗口", Style = itemStyle };
        openWindowItem.Click += (_, _) => RestoreFromTray();

        _trayWebItem = new MenuItem { Header = "打开管理网页", Style = itemStyle };
        _trayWebItem.Click += (_, _) => _viewModel.OpenWebCommand.Execute(null);

        _trayStartItem = new MenuItem { Header = "启动服务", Style = itemStyle };
        _trayStartItem.Click += (_, _) => _viewModel.StartCommand.Execute(null);

        _trayRestartItem = new MenuItem { Header = "重启服务", Style = itemStyle };
        _trayRestartItem.Click += (_, _) => _viewModel.RestartCommand.Execute(null);

        _trayStopItem = new MenuItem { Header = "停止服务", Style = itemStyle };
        _trayStopItem.Click += (_, _) => _viewModel.StopCommand.Execute(null);

        var exitItem = new MenuItem { Header = "退出管理器", Style = itemStyle };
        exitItem.Click += (_, _) => ExitApplication();

        menu.Items.Add(openWindowItem);
        menu.Items.Add(_trayWebItem);
        menu.Items.Add(new Separator { Style = separatorStyle });
        menu.Items.Add(_trayStartItem);
        menu.Items.Add(_trayRestartItem);
        menu.Items.Add(_trayStopItem);
        menu.Items.Add(new Separator { Style = separatorStyle });
        menu.Items.Add(exitItem);
        return menu;
    }

    private void ShowTrayContextMenu()
    {
        if (_trayContextMenu is null)
        {
            return;
        }

        if (_trayWebItem is not null)
        {
            _trayWebItem.IsEnabled = _viewModel.OpenWebCommand.CanExecute(null);
        }

        if (_trayStartItem is not null)
        {
            _trayStartItem.IsEnabled = _viewModel.StartCommand.CanExecute(null);
        }

        if (_trayRestartItem is not null)
        {
            _trayRestartItem.IsEnabled = _viewModel.RestartCommand.CanExecute(null);
        }

        if (_trayStopItem is not null)
        {
            _trayStopItem.IsEnabled = _viewModel.StopCommand.CanExecute(null);
        }

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        _ = WindowsShellInterop.SetForegroundWindow(hwnd);
        _trayContextMenu.IsOpen = true;
    }

    private void ExitApplication()
    {
        _realExit = true;
        Close();
    }

    private void DisposeTrayIcon()
    {
        if (_trayContextMenu is not null)
        {
            _trayContextMenu.IsOpen = false;
            _trayContextMenu = null;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _trayWebItem = null;
        _trayStartItem = null;
        _trayRestartItem = null;
        _trayStopItem = null;
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var resourceInfo = Application.GetResourceStream(
                new Uri("pack://application:,,,/NewApiManager;component/Assets/new-api-manager.ico", UriKind.Absolute));
            if (resourceInfo?.Stream is not null)
            {
                using var stream = resourceInfo.Stream;
                return new System.Drawing.Icon(stream, 32, 32);
            }
        }
        catch
        {
            // Fall back to executable icon if resource lookup fails.
        }

        try
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath))
            {
                return System.Drawing.Icon.ExtractAssociatedIcon(processPath)
                    ?? System.Drawing.SystemIcons.Application;
            }
        }
        catch
        {
            // Never block startup on tray icon loading.
        }

        return System.Drawing.SystemIcons.Application;
    }

    private void Window_Closing(object? sender, CancelEventArgs eventArgs)
    {
        if (AppPaths.Settings.MinimizeToTray && !_realExit)
        {
            eventArgs.Cancel = true;
            EnsureTrayIcon();
            Hide();
            if (!_trayBalloonShown && _trayIcon is not null)
            {
                _trayBalloonShown = true;
                _trayIcon.BalloonTipTitle = "New API 管理器";
                _trayIcon.BalloonTipText = "仍在系统托盘运行：左键恢复窗口，右键可控制服务或退出。";
                _trayIcon.ShowBalloonTip(3000);
            }

            return;
        }

        _confirmTcs?.TrySetResult(false);
        _refreshTimer.Stop();
        _viewModel.Shutdown();
        DisposeTrayIcon();
    }
}
