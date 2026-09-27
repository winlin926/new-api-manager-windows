using System.IO;
using System.Text;
using System.Text.Json;
using NewApiManager.Wpf.Models;

namespace NewApiManager.Wpf.Infrastructure;

internal sealed class OfficialReleaseStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _path;

    public OfficialReleaseStore(string? path = null)
    {
        _path = path ?? AppPaths.OfficialReleaseCachePath;
    }

    public OfficialRelease? Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            var release = JsonSerializer.Deserialize<OfficialRelease>(File.ReadAllText(_path), SerializerOptions);
            return release is { IsValid: true } ? release : null;
        }
        catch
        {
            return null;
        }
    }

    public void Save(OfficialRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!release.IsValid)
        {
            throw new ArgumentException("The official release metadata is invalid.", nameof(release));
        }

        var directory = Path.GetDirectoryName(_path) ?? throw new InvalidOperationException("The release cache path has no directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(release, SerializerOptions), new UTF8Encoding(false));
            File.Move(temporaryPath, _path, overwrite: true);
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
