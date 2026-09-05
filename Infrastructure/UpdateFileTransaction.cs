using System.IO;
using System.Text.RegularExpressions;

namespace NewApiManager.Wpf.Infrastructure;

internal sealed record DatabaseBackupFile(string BackupPath, string OriginalFileName);

internal sealed record UpdateBackup(
    string ExecutableBackupPath,
    string? VersionMarkerBackupPath,
    bool VersionMarkerExisted,
    string BaseName)
{
    public IReadOnlyList<DatabaseBackupFile> DatabaseFiles { get; init; } = Array.Empty<DatabaseBackupFile>();
}

internal static partial class UpdateFileTransaction
{
    private static readonly string[] DatabaseSidecarSuffixes = ["-journal", "-wal", "-shm"];

    [GeneratedRegex("[^A-Za-z0-9._-]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeFileNameCharacters();

    public static UpdateBackup CreateBackup(
        string executablePath,
        string versionMarkerPath,
        string backupDirectory,
        string versionLabel)
    {
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException("The installed New API executable was not found.", executablePath);
        }

        Directory.CreateDirectory(backupDirectory);
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var safeVersion = UnsafeFileNameCharacters().Replace(
            string.IsNullOrWhiteSpace(versionLabel) ? "unknown" : versionLabel,
            "_");
        var baseName = $"new-api-{safeVersion}-{timestamp}";
        var executableBackupPath = Path.Combine(backupDirectory, $"{baseName}.exe");
        File.Copy(executablePath, executableBackupPath, overwrite: false);

        if (!File.Exists(versionMarkerPath))
        {
            return new UpdateBackup(executableBackupPath, null, VersionMarkerExisted: false, baseName);
        }

        var versionBackupPath = Path.Combine(backupDirectory, $"{baseName}.version");
        File.Copy(versionMarkerPath, versionBackupPath, overwrite: false);
        return new UpdateBackup(executableBackupPath, versionBackupPath, VersionMarkerExisted: true, baseName);
    }

    public static UpdateBackup CaptureDatabaseBackup(UpdateBackup backup, string databasePath, string backupDirectory)
    {
        if (!File.Exists(databasePath))
        {
            return backup;
        }

        Directory.CreateDirectory(backupDirectory);
        var databaseFiles = new List<DatabaseBackupFile>();
        var mainName = Path.GetFileName(databasePath);
        databaseFiles.Add(CopyDatabaseFile(
            databasePath,
            Path.Combine(backupDirectory, $"{backup.BaseName}.{mainName}"),
            mainName));

        foreach (var sidecarSuffix in DatabaseSidecarSuffixes)
        {
            var sidecarPath = databasePath + sidecarSuffix;
            if (!File.Exists(sidecarPath))
            {
                continue;
            }

            var sidecarName = mainName + sidecarSuffix;
            databaseFiles.Add(CopyDatabaseFile(
                sidecarPath,
                Path.Combine(backupDirectory, $"{backup.BaseName}.{sidecarName}"),
                sidecarName));
        }

        return backup with { DatabaseFiles = databaseFiles };
    }

    private static DatabaseBackupFile CopyDatabaseFile(string sourcePath, string backupPath, string originalFileName)
    {
        File.Copy(sourcePath, backupPath, overwrite: false);
        return new DatabaseBackupFile(backupPath, originalFileName);
    }

    public static void Replace(string downloadedExecutablePath, string installedExecutablePath, string workingDirectory)
    {
        if (!File.Exists(downloadedExecutablePath))
        {
            throw new FileNotFoundException("The downloaded update file was not found.", downloadedExecutablePath);
        }

        if (!File.Exists(installedExecutablePath))
        {
            throw new FileNotFoundException("The installed New API executable was not found.", installedExecutablePath);
        }

        Directory.CreateDirectory(workingDirectory);
        var replacementBackup = Path.Combine(workingDirectory, $"replace-{Guid.NewGuid():N}.bak");
        try
        {
            File.Replace(downloadedExecutablePath, installedExecutablePath, replacementBackup, ignoreMetadataErrors: true);
        }
        finally
        {
            if (File.Exists(replacementBackup))
            {
                File.Delete(replacementBackup);
            }
        }
    }

    public static void Restore(
        UpdateBackup backup,
        string installedExecutablePath,
        string versionMarkerPath,
        string databasePath)
    {
        if (!File.Exists(backup.ExecutableBackupPath))
        {
            throw new FileNotFoundException("The executable backup was not found.", backup.ExecutableBackupPath);
        }

        File.Copy(backup.ExecutableBackupPath, installedExecutablePath, overwrite: true);

        if (backup.VersionMarkerExisted)
        {
            if (string.IsNullOrWhiteSpace(backup.VersionMarkerBackupPath) || !File.Exists(backup.VersionMarkerBackupPath))
            {
                throw new FileNotFoundException("The version marker backup was not found.", backup.VersionMarkerBackupPath);
            }

            File.Copy(backup.VersionMarkerBackupPath, versionMarkerPath, overwrite: true);
        }
        else if (File.Exists(versionMarkerPath))
        {
            File.Delete(versionMarkerPath);
        }

        RestoreDatabase(backup, databasePath);
    }

    private static void RestoreDatabase(UpdateBackup backup, string databasePath)
    {
        var mainBackup = backup.DatabaseFiles.FirstOrDefault(file =>
            string.Equals(file.OriginalFileName, Path.GetFileName(databasePath), StringComparison.OrdinalIgnoreCase));
        if (mainBackup is null || !File.Exists(mainBackup.BackupPath))
        {
            return;
        }

        PreserveMigratedDatabase(backup, databasePath);

        var databaseDirectory = Path.GetDirectoryName(databasePath)!;
        foreach (var file in backup.DatabaseFiles)
        {
            File.Copy(file.BackupPath, Path.Combine(databaseDirectory, file.OriginalFileName), overwrite: true);
        }
    }

    private static void PreserveMigratedDatabase(UpdateBackup backup, string databasePath)
    {
        if (!File.Exists(databasePath))
        {
            return;
        }

        // The failed new version may have migrated the schema. Keep that database for manual
        // recovery instead of letting the rollback delete it.
        var backupDirectory = Path.GetDirectoryName(backup.ExecutableBackupPath)!;
        var preservedMainPath = Path.Combine(backupDirectory, $"{backup.BaseName}.migrated.db");
        File.Move(databasePath, preservedMainPath, overwrite: true);

        foreach (var sidecarSuffix in DatabaseSidecarSuffixes)
        {
            var sidecarPath = databasePath + sidecarSuffix;
            if (!File.Exists(sidecarPath))
            {
                continue;
            }

            var preservedSidecarPath = preservedMainPath + sidecarSuffix;
            if (File.Exists(preservedSidecarPath))
            {
                File.Delete(preservedSidecarPath);
            }

            File.Move(sidecarPath, preservedSidecarPath);
        }
    }
}
