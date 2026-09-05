using System.IO;

namespace NewApiManager.Wpf.Infrastructure;

internal sealed class ManagerSettings
{
    public string NewApiRoot { get; set; } = string.Empty;
    public int ServicePort { get; set; } = 3000;
    public string? ProxyUrl { get; set; }
    public bool MinimizeToTray { get; set; }
    public bool GuardianEnabled { get; set; } = true;

    public ManagerSettings Clone() => new()
    {
        NewApiRoot = NewApiRoot,
        ServicePort = ServicePort,
        ProxyUrl = ProxyUrl,
        MinimizeToTray = MinimizeToTray,
        GuardianEnabled = GuardianEnabled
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

        return new ManagerSettings
        {
            NewApiRoot = root,
            ServicePort = port,
            ProxyUrl = proxyUrl,
            MinimizeToTray = candidate?.MinimizeToTray ?? false,
            GuardianEnabled = candidate?.GuardianEnabled ?? true
        };
    }
}
