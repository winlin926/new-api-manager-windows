using System.IO;
using System.Security.Cryptography;

namespace NewApiManager.Wpf.Infrastructure;

internal static class AppPaths
{
    private const int DefaultServicePort = 3000;
    private static readonly object SettingsGate = new();
    private static ManagerSettings _settings = SettingsStore.Load();

    public const string LatestReleaseUrl = "https://github.com/QuantumNous/new-api/releases/latest";

    public static ManagerSettings Settings
    {
        get
        {
            lock (SettingsGate)
            {
                return _settings.Clone();
            }
        }
    }

    public static void Configure(ManagerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (SettingsGate)
        {
            _settings = ManagerSettings.Normalize(settings, AppContext.BaseDirectory);
        }
    }

    public static string Root => Settings.NewApiRoot;
    public static int ServicePort => Settings.ServicePort;
    public static string? ProxyUrl => Settings.ProxyUrl;
    public static string BrowserUrl => $"http://localhost:{ServicePort}/";
    public static string HealthCheckUrl => $"http://127.0.0.1:{ServicePort}/";
    public static string ServiceMutexName => BuildMutexName("service");
    public static string UpdateMutexName => BuildMutexName("update");
    public static string ServiceExecutablePath => Path.Combine(Root, "new-api.exe");
    public static string VersionMarkerPath => Path.Combine(Root, "new-api.version");
    public static string DatabasePath => Path.Combine(Root, "one-api.db");
    public static string BackupDirectory => Path.Combine(Root, "versions", "new-api-manager-backups");
    public static string UpdateTempDirectory => Path.Combine(Root, ".new-api-manager-update");
    public static string ManagerDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NewApiManager");
    public static string ManagerLogPath => Path.Combine(ManagerDataDirectory, "new-api-manager.log");
    public static string OfficialReleaseCachePath => Path.Combine(ManagerDataDirectory, "official-release.json");
    public static string ServiceLogDirectory => Path.Combine(Root, "logs");
    public static bool IsConfigured => File.Exists(ServiceExecutablePath);

    public static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string NormalizePath(string path)
    {
        var normalized = path.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? path[4..]
            : path;

        normalized = Path.GetFullPath(normalized).Replace('/', '\\');
        return Path.TrimEndingDirectorySeparator(normalized);
    }

    private static string BuildMutexName(string purpose)
    {
        var rootBytes = System.Text.Encoding.UTF8.GetBytes(NormalizePath(Root).ToUpperInvariant());
        var hash = Convert.ToHexString(SHA256.HashData(rootBytes))[..16];
        return $@"Local\NewApiManager.{purpose}.v2.{hash}";
    }
}
