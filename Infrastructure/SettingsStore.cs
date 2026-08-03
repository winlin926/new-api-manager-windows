using System.IO;
using System.Text.Json;

namespace NewApiManager.Wpf.Infrastructure;

internal static class SettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NewApiManager",
        "settings.json");

    public static ManagerSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return ManagerSettings.Normalize(null, AppContext.BaseDirectory);
            }

            var json = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<ManagerSettings>(json, SerializerOptions);
            return ManagerSettings.Normalize(settings, AppContext.BaseDirectory);
        }
        catch
        {
            return ManagerSettings.Normalize(null, AppContext.BaseDirectory);
        }
    }

    public static void Save(ManagerSettings settings)
    {
        var normalized = ManagerSettings.Normalize(settings, AppContext.BaseDirectory);
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        var json = JsonSerializer.Serialize(normalized, SerializerOptions);
        File.WriteAllText(SettingsPath, json);
    }
}
