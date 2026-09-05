using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using NewApiManager.Wpf.ViewModels;

namespace NewApiManager.Wpf;

public partial class MainWindow : Window
{
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);

    private readonly MainViewModel _viewModel = new();
    private readonly DispatcherTimer _refreshTimer = new()
    {
        Interval = TimeSpan.FromSeconds(5)
    };
    private readonly DispatcherTimer _updateCheckTimer = new()
    {
        Interval = UpdateCheckInterval
    };

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        _viewModel.ConfirmUpdate = ConfirmUpdate;
        _viewModel.ConfirmStop = ConfirmStop;
        _viewModel.OpenSettings = OpenSettings;
        _refreshTimer.Tick += RefreshTimer_Tick;
        _updateCheckTimer.Tick += UpdateCheckTimer_Tick;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs eventArgs)
    {
        await _viewModel.InitializeAsync();
        if (_viewModel.NeedsConfiguration)
        {
            OpenSettings();
        }

        _refreshTimer.Start();
        _updateCheckTimer.Start();
    }

    private async void RefreshTimer_Tick(object? sender, EventArgs eventArgs)
    {
        await _viewModel.RefreshQuietlyAsync();
    }

    private async void UpdateCheckTimer_Tick(object? sender, EventArgs eventArgs)
    {
        await _viewModel.CheckUpdatesAsync();
    }

    private void Window_Closing(object? sender, CancelEventArgs eventArgs)
    {
        _refreshTimer.Stop();
        _updateCheckTimer.Stop();
        _viewModel.Shutdown();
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
        }
    }
}
