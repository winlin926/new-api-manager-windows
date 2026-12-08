using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using NewApiManager.Infrastructure;
using NewApiManager.Models;
using NewApiManager.Services;

namespace NewApiManager.Verification;

internal static partial class Program
{
    private static void VerifyExtendedSettingsNormalization()
    {
        WithTestDirectory(root =>
        {
            var settingsPath = Path.Combine(root, "settings.json");
            var normalizedInvalid = ManagerSettings.Normalize(
                new ManagerSettings
                {
                    NewApiRoot = root,
                    ServicePort = 3001,
                    AutoStartService = true,
                    LaunchAtStartup = true,
                    StartMinimized = true,
                    EnableServiceFileLog = true,
                    Theme = (ThemePreference)999
                },
                root);

            AssertEqual(ThemePreference.System, normalizedInvalid.Theme, "An out-of-range theme was not reset to System.");
            AssertTrue(normalizedInvalid.AutoStartService, "AutoStartService was not preserved.");
            AssertTrue(normalizedInvalid.LaunchAtStartup, "LaunchAtStartup was not preserved.");
            AssertTrue(normalizedInvalid.StartMinimized, "StartMinimized was not preserved.");
            AssertTrue(normalizedInvalid.EnableServiceFileLog, "EnableServiceFileLog was not preserved.");

            normalizedInvalid.Theme = ThemePreference.Dark;
            SettingsStore.Save(normalizedInvalid, settingsPath);
            var loaded = SettingsStore.Load(settingsPath);
            AssertEqual(ThemePreference.Dark, loaded.Theme, "Theme preference did not round-trip through SettingsStore.");
            AssertEqual(3001, loaded.ServicePort, "ServicePort did not round-trip through SettingsStore.");
            AssertTrue(loaded.AutoStartService && loaded.LaunchAtStartup && loaded.StartMinimized && loaded.EnableServiceFileLog,
                "Extended boolean preferences did not round-trip through SettingsStore.");
            AssertEqual(1, Directory.GetFiles(root).Length, "Atomic settings save left temporary files behind.");
        });
    }

    private static void VerifyDownloadByteProgress()
    {
        WithTestInstallation("v1.0.0", _ =>
        {
            var payload = DownloadPayload(64 * 1024);
            var release = ReleaseFor(payload);
            var progress = new ProgressRecorder();
            using var service = new NewApiService();
            var updater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                }))));

            var result = updater.RunUpdaterAsync(CheckFor(release), progress, CancellationToken.None).GetAwaiter().GetResult();
            AssertEqual(UpdatePhase.RolledBack, result.Phase, "Non-executable test payload should roll back after verification.");

            var downloadUpdates = progress.Values
                .Where(value => value.Phase == UpdatePhase.Downloading && value.TotalBytes.HasValue)
                .ToList();
            AssertTrue(downloadUpdates.Count >= 2, "Downloading phase did not report byte progress.");
            AssertEqual(payload.LongLength, downloadUpdates[^1].TotalBytes, "Total download size was not reported accurately.");
            AssertEqual(payload.LongLength, downloadUpdates[^1].DownloadedBytes, "Final downloaded byte count did not match payload size.");
            for (var index = 1; index < downloadUpdates.Count; index++)
            {
                AssertTrue(downloadUpdates[index].DownloadedBytes >= downloadUpdates[index - 1].DownloadedBytes,
                    "Reported downloaded bytes moved backwards.");
            }
        });

        WithTestInstallation("v1.0.0", _ =>
        {
            const int split = 16 * 1024;
            var payload = DownloadPayload(48 * 1024);
            var release = ReleaseFor(payload);
            WritePartial(payload[..split]);
            var progress = new ProgressRecorder();
            using var service = new NewApiService();
            var updater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((_, _) =>
                Task.FromResult(PartialResponse(payload, split)))));

            var result = updater.RunUpdaterAsync(CheckFor(release), progress, CancellationToken.None).GetAwaiter().GetResult();
            AssertEqual(UpdatePhase.RolledBack, result.Phase, "Resumed test payload should roll back after verification.");

            var downloadUpdates = progress.Values
                .Where(value => value.Phase == UpdatePhase.Downloading && value.TotalBytes.HasValue)
                .ToList();
            AssertTrue(downloadUpdates.Any(value => value.DownloadedBytes == split && value.TotalBytes == payload.LongLength),
                "Resumed download did not report the starting partial offset.");
            AssertEqual(payload.LongLength, downloadUpdates[^1].DownloadedBytes,
                "Resumed download did not reach full payload size.");
        });
    }

    private static void VerifyBackupCatalogAndPruning()
    {
        WithTestDirectory(root =>
        {
            var backupDir = Path.Combine(root, "backups");
            Directory.CreateDirectory(backupDir);

            void CreateGroup(string baseName, bool withDb, bool withMigratedDb)
            {
                File.WriteAllBytes(Path.Combine(backupDir, baseName + ".exe"), new byte[1200]);
                File.WriteAllText(Path.Combine(backupDir, baseName + ".version"), "v1.0.0\n");
                if (withDb)
                {
                    File.WriteAllBytes(Path.Combine(backupDir, baseName + ".one-api.db"), new byte[2400]);
                }

                if (withMigratedDb)
                {
                    File.WriteAllBytes(Path.Combine(backupDir, baseName + ".migrated.db"), new byte[3000]);
                }
            }

            CreateGroup("new-api-v1.0.1-20260101-100000", withDb: true, withMigratedDb: false);
            CreateGroup("new-api-v1.0.2-20260102-100000", withDb: true, withMigratedDb: true);
            CreateGroup("new-api-v1.0.3-20260103-100000", withDb: false, withMigratedDb: false);
            CreateGroup("new-api-v1.0.4-20260104-100000", withDb: true, withMigratedDb: false);

            var listed = BackupCatalog.ListBackups(backupDir);
            AssertEqual(4, listed.Count, "BackupCatalog did not discover all backup groups.");
            AssertEqual("v1.0.4", listed[0].VersionLabel, "Backups were not ordered newest-first.");
            AssertTrue(listed[0].HasDatabaseSnapshot, "Database snapshot was not detected.");
            AssertTrue(listed[2].HasPreservedMigratedDatabase, "Preserved migrated database was not detected.");
            AssertEqual("65.2 MB", BackupEntry.FormatBytes(68_400_000), "MB formatting was inaccurate.");
            AssertEqual("1.40 GB", BackupEntry.FormatBytes(1_500_000_000), "GB formatting was inaccurate.");

            var deletedCount = BackupCatalog.PruneOldBackups(backupDir, keepCount: 2);
            AssertEqual(1, deletedCount, "PruneOldBackups deleted an unexpected number of backup groups.");

            var remaining = BackupCatalog.ListBackups(backupDir);
            AssertEqual(3, remaining.Count, "PruneOldBackups did not preserve the newest 2 backups plus migrated DB backup.");
            AssertTrue(remaining.Any(entry => entry.VersionLabel == "v1.0.4"), "Newest backup was deleted.");
            AssertTrue(remaining.Any(entry => entry.VersionLabel == "v1.0.3"), "Second newest backup was deleted.");
            AssertTrue(remaining.Any(entry => entry.VersionLabel == "v1.0.2"), "Protected migrated DB backup was deleted.");
            AssertTrue(!remaining.Any(entry => entry.VersionLabel == "v1.0.1"), "Oldest unprotected backup was not deleted.");
        });
    }

    private static void VerifyStartupCommandFormatting()
    {
        const string exePath = @"D:\My Tools\NewApiManager.exe";
        AssertEqual($"\"{exePath}\"", WindowsStartupManager.BuildCommand(exePath, startMinimized: false),
            "Normal startup command was not quoted cleanly.");
        AssertEqual($"\"{exePath}\" --minimized", WindowsStartupManager.BuildCommand(exePath, startMinimized: true),
            "Minimized startup command did not append --minimized.");
    }

    private static void VerifyLogTailReader()
    {
        WithTestDirectory(root =>
        {
            var logPath = Path.Combine(root, "oneapi-20261208.log");
            using (var writerStream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            using (var writer = new StreamWriter(writerStream, new UTF8Encoding(false)))
            {
                for (var i = 1; i <= 50; i++)
                {
                    writer.WriteLine($"line-{i:D2} request ok");
                }

                writer.Flush();

                // Read while the log file is still actively held open for writing.
                var tail = LogReaderService.ReadTail(logPath, maxLines: 5);
                AssertEqual(5, tail.Count, "LogReaderService did not return the requested tail line count.");
                AssertEqual("line-46 request ok", tail[0], "LogReaderService tail start line was wrong.");
                AssertEqual("line-50 request ok", tail[^1], "LogReaderService tail end line was wrong.");
            }

            var files = LogReaderService.ListServiceLogFiles(root);
            AssertEqual(1, files.Count, "ListServiceLogFiles did not find the active .log file.");
        });
    }
}
