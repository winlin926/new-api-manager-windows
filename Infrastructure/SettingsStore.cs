using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NewApiManager.Infrastructure;

internal static class SettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true) }
    };

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NewApiManager",
        "settings.json");

    public static ManagerSettings Load(string? path = null)
    {
        var targetPath = path ?? SettingsPath;
        try
        {
            if (!File.Exists(targetPath))
            {
                return ManagerSettings.Normalize(null, AppContext.BaseDirectory);
            }

            var json = File.ReadAllText(targetPath);
            var settings = JsonSerializer.Deserialize<ManagerSettings>(json, SerializerOptions);
            return ManagerSettings.Normalize(settings, AppContext.BaseDirectory);
        }
        catch
        {
            return ManagerSettings.Normalize(null, AppContext.BaseDirectory);
        }
    }

    public static void Save(ManagerSettings settings) => Save(settings, SettingsPath);

    public static void Save(ManagerSettings settings, string targetPath)
    {
        var normalized = ManagerSettings.Normalize(settings, AppContext.BaseDirectory);
        var directory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(normalized, SerializerOptions);
            File.WriteAllText(temporaryPath, json, new UTF8Encoding(false));
            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
