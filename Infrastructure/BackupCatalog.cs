using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using NewApiManager.Models;

namespace NewApiManager.Infrastructure;

internal static partial class BackupCatalog
{
    [GeneratedRegex(@"\Anew-api-(?<version>.+)-(?<timestamp>\d{8}-\d{6})\z", RegexOptions.CultureInvariant)]
    private static partial Regex BackupBaseNamePattern();

    public static IReadOnlyList<BackupEntry> ListBackups(string backupDirectory)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
        {
            return Array.Empty<BackupEntry>();
        }

        try
        {
            var allFiles = Directory.GetFiles(backupDirectory);
            var exeFiles = allFiles
                .Where(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var entries = new List<BackupEntry>(exeFiles.Length);
            foreach (var exePath in exeFiles)
            {
                var baseName = Path.GetFileNameWithoutExtension(exePath);
                var prefix = baseName + ".";
                var groupFiles = allFiles
                    .Where(path =>
                    {
                        var fileName = Path.GetFileName(path);
                        return fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                    })
                    .ToList();

                long totalSize = 0;
                var hasDb = false;
                var hasMigratedDb = false;
                foreach (var file in groupFiles)
                {
                    try
                    {
                        totalSize += new FileInfo(file).Length;
                    }
                    catch
                    {
                        // Ignore files vanishing mid-scan.
                    }

                    var fileName = Path.GetFileName(file);
                    if (fileName.Contains(".migrated.db", StringComparison.OrdinalIgnoreCase))
                    {
                        hasMigratedDb = true;
                    }
                    else if (fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                             fileName.Contains(".db-", StringComparison.OrdinalIgnoreCase))
                    {
                        hasDb = true;
                    }
                }

                var (versionLabel, createdAtLocal) = ParseMetadata(baseName, exePath);
                entries.Add(new BackupEntry(
                    baseName,
                    versionLabel,
                    createdAtLocal,
                    totalSize,
                    hasDb,
                    hasMigratedDb,
                    groupFiles));
            }

            return entries
                .OrderByDescending(entry => entry.CreatedAtLocal)
                .ThenByDescending(entry => entry.BaseName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<BackupEntry>();
        }
    }

    public static int PruneOldBackups(string backupDirectory, int keepCount = 2)
    {
        if (keepCount < 0)
        {
            keepCount = 0;
        }

        var entries = ListBackups(backupDirectory);
        var keptNormal = 0;
        var deletedGroups = 0;

        foreach (var entry in entries)
        {
            // Never auto-delete a rollback backup that holds a preserved migrated schema DB.
            if (entry.HasPreservedMigratedDatabase)
            {
                continue;
            }

            if (keptNormal < keepCount)
            {
                keptNormal++;
                continue;
            }

            var removedAny = false;
            foreach (var filePath in entry.FilePaths)
            {
                try
                {
                    if (File.Exists(filePath))
                    {
                        File.Delete(filePath);
                        removedAny = true;
                    }
                }
                catch
                {
                    // Skip locked files without aborting remaining cleanup.
                }
            }

            if (removedAny)
            {
                deletedGroups++;
            }
        }

        return deletedGroups;
    }

    private static (string VersionLabel, DateTime CreatedAtLocal) ParseMetadata(string baseName, string exePath)
    {
        var match = BackupBaseNamePattern().Match(baseName);
        if (match.Success)
        {
            var version = match.Groups["version"].Value;
            if (DateTime.TryParseExact(
                    match.Groups["timestamp"].Value,
                    "yyyyMMdd-HHmmss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var utcTime))
            {
                return (version == "unknown" ? "未知版本" : version, utcTime.ToLocalTime());
            }

            return (version == "unknown" ? "未知版本" : version, File.GetLastWriteTime(exePath));
        }

        return (baseName, File.GetLastWriteTime(exePath));
    }
}
