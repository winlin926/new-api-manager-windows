using Microsoft.Win32;
using System.IO;
using System.Windows;
using NewApiManager.Wpf.Infrastructure;

namespace NewApiManager.Wpf;

public partial class SettingsWindow : Window
{
    internal SettingsWindow(ManagerSettings settings)
    {
        InitializeComponent();
        NewApiRootTextBox.Text = settings.NewApiRoot;
        ServicePortTextBox.Text = settings.ServicePort.ToString();
        ProxyUrlTextBox.Text = settings.ProxyUrl ?? string.Empty;
        MinimizeToTrayCheckBox.IsChecked = settings.MinimizeToTray;
        GuardianEnabledCheckBox.IsChecked = settings.GuardianEnabled;
    }

    internal ManagerSettings? SavedSettings { get; private set; }

    private void BrowseButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择包含 new-api.exe 的 New API 安装目录",
            InitialDirectory = Directory.Exists(NewApiRootTextBox.Text)
                ? NewApiRootTextBox.Text
                : AppContext.BaseDirectory
        };

        if (dialog.ShowDialog() == true)
        {
            NewApiRootTextBox.Text = dialog.FolderName;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        var root = NewApiRootTextBox.Text.Trim();
        if (!Directory.Exists(root) || !File.Exists(Path.Combine(root, "new-api.exe")))
        {
            MessageBox.Show(
                this,
                "请选择一个实际包含 new-api.exe 的 New API 安装目录。",
                "无法保存设置",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(ServicePortTextBox.Text, out var port) || port is < 1 or > 65535)
        {
            MessageBox.Show(
                this,
                "服务端口必须在 1 到 65535 之间。",
                "无法保存设置",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var proxyUrl = ProxyUrlTextBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(proxyUrl) &&
            (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out var proxyUri) ||
             proxyUri.Scheme is not ("http" or "https")))
        {
            MessageBox.Show(
                this,
                "代理地址必须是 http:// 或 https:// 开头的完整地址。",
                "无法保存设置",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        SavedSettings = ManagerSettings.Normalize(
            new ManagerSettings
            {
                NewApiRoot = root,
                ServicePort = port,
                ProxyUrl = string.IsNullOrWhiteSpace(proxyUrl) ? null : proxyUrl,
                MinimizeToTray = MinimizeToTrayCheckBox.IsChecked == true,
                GuardianEnabled = GuardianEnabledCheckBox.IsChecked == true
            },
            AppContext.BaseDirectory);
        DialogResult = true;
    }
}
