using System.IO;
using NewApiManager.Models;

namespace NewApiManager.Infrastructure;

internal sealed class ManagerSettings
{
    public string NewApiRoot { get; set; } = string.Empty;
    public int ServicePort { get; set; } = 3000;
    public string? ProxyUrl { get; set; }
    public bool MinimizeToTray { get; set; }
    public bool GuardianEnabled { get; set; } = true;
    public bool AutoStartService { get; set; }
    public bool LaunchAtStartup { get; set; }
    public bool StartMinimized { get; set; }
    public bool EnableServiceFileLog { get; set; }
    public ThemePreference Theme { get; set; } = ThemePreference.System;

    public ManagerSettings Clone() => new()
    {
        NewApiRoot = NewApiRoot,
        ServicePort = ServicePort,
        ProxyUrl = ProxyUrl,
        MinimizeToTray = MinimizeToTray,
        GuardianEnabled = GuardianEnabled,
        AutoStartService = AutoStartService,
        LaunchAtStartup = LaunchAtStartup,
        StartMinimized = StartMinimized,
        EnableServiceFileLog = EnableServiceFileLog,
        Theme = Theme
    };

    public static ManagerSettings Normalize(ManagerSettings? candidate, string defaultRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultRoot);

        var root = candidate?.NewApiRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            root = defaultRoot;
        }

        try
        {
            root = AppPaths.NormalizePath(root);
        }
        catch
        {
            root = AppPaths.NormalizePath(defaultRoot);
        }

        var port = candidate?.ServicePort ?? 3000;
        if (port is < 1 or > 65535)
        {
            port = 3000;
        }

        var proxyUrl = candidate?.ProxyUrl?.Trim();
        if (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out var proxyUri) ||
            proxyUri.Scheme is not ("http" or "https"))
        {
            proxyUrl = null;
        }

        var theme = candidate?.Theme ?? ThemePreference.System;
        if (!Enum.IsDefined(theme))
        {
            theme = ThemePreference.System;
        }

        return new ManagerSettings
        {
            NewApiRoot = root,
            ServicePort = port,
            ProxyUrl = proxyUrl,
            MinimizeToTray = candidate?.MinimizeToTray ?? false,
            GuardianEnabled = candidate?.GuardianEnabled ?? true,
            AutoStartService = candidate?.AutoStartService ?? false,
            LaunchAtStartup = candidate?.LaunchAtStartup ?? false,
            StartMinimized = candidate?.StartMinimized ?? false,
            EnableServiceFileLog = candidate?.EnableServiceFileLog ?? false,
            Theme = theme
        };
    }
}
