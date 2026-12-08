using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using NewApiManager.Infrastructure;
using NewApiManager.Models;
using NewApiManager.Services;

namespace NewApiManager.Verification;

internal static partial class Program
{
    private static int Main()
    {
        var checks = new (string Name, Action Run)[]
        {
            ("settings normalization", VerifySettingsNormalization),
            ("managed process path policy", VerifyManagedProcessPathPolicy),
            ("external port rejection", VerifyExternalPortRejection),
            ("checksum rejection", VerifyChecksumRejection),
            ("official release discovery", VerifyOfficialReleaseDiscovery),
            ("release redirect validation", VerifyReleaseRedirectValidation),
            ("release manifest validation", VerifyReleaseManifestValidation),
            ("release network failures", VerifyReleaseNetworkFailures),
            ("release cache persistence", VerifyReleaseCachePersistence),
            ("fixed release and checksum rejection", VerifyFixedReleaseAndChecksumRejection),
            ("equal and newer local versions", VerifyEqualAndNewerLocalVersions),
            ("unknown local version requires confirmation", VerifyUnknownLocalVersionRequiresConfirmation),
            ("resumable download", VerifyResumableDownload),
            ("complete partial satisfies range", VerifyCompletePartialSatisfiesRange),
            ("rejected partial restarts", VerifyRejectedPartialRestarts),
            ("mismatched partial range is ignored", VerifyMismatchedPartialRangeIsIgnored),
            ("full response preserves partial", VerifyFullResponsePreservesPartial),
            ("update presentation", VerifyUpdatePresentation),
            ("rollback and database preservation", VerifyRollbackAndDatabasePreservation),
            ("database backup without existing database", VerifyDatabaseBackupWithoutDatabase),
            ("guardian policy", VerifyGuardianPolicy),
            ("extended settings normalization and store round-trip", VerifyExtendedSettingsNormalization),
            ("download byte progress reporting", VerifyDownloadByteProgress),
            ("backup catalog listing and safe pruning", VerifyBackupCatalogAndPruning),
            ("windows startup command formatting", VerifyStartupCommandFormatting),
            ("non-locking log tail reader", VerifyLogTailReader)
        };

        var failures = new List<string>();
        foreach (var (name, run) in checks)
        {
            try
            {
                run();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception exception)
            {
                failures.Add($"{name}: {exception.Message}");
                Console.Error.WriteLine($"FAIL {name}: {exception}");
            }
        }

        if (failures.Count == 0)
        {
            Console.WriteLine("All verification checks passed.");
            return 0;
        }

        Console.Error.WriteLine(string.Join(Environment.NewLine, failures));
        return 1;
    }

    private static void VerifySettingsNormalization()
    {
        var defaultRoot = Path.Combine(Path.GetTempPath(), "NewApiManager-Verification-Default");
        var normalized = ManagerSettings.Normalize(
            new ManagerSettings
            {
                NewApiRoot = "  ",
                ServicePort = 0,
                ProxyUrl = "file:///not-a-proxy"
            },
            defaultRoot);

        AssertEqual(AppPaths.NormalizePath(defaultRoot), normalized.NewApiRoot, "The default root was not used.");
        AssertEqual(3000, normalized.ServicePort, "An invalid port was not reset to 3000.");
        AssertTrue(normalized.ProxyUrl is null, "A non-HTTP proxy URL was accepted.");

        var valid = ManagerSettings.Normalize(
            new ManagerSettings
            {
                NewApiRoot = defaultRoot,
                ServicePort = 18443,
                ProxyUrl = "https://proxy.example.test:8443"
            },
            defaultRoot);
        AssertEqual(18443, valid.ServicePort, "A valid port was changed.");
        AssertEqual("https://proxy.example.test:8443", valid.ProxyUrl, "A valid proxy URL was changed.");
    }

    private static void VerifyManagedProcessPathPolicy()
    {
        var root = Path.Combine(Path.GetTempPath(), "NewApiManager-Verification-Process");
        var configuredExecutable = Path.Combine(root, "new-api.exe");
        var samePathWithTrailingSeparator = Path.Combine(root, ".", "new-api.exe");
        var externalExecutable = Path.Combine(root, "other", "new-api.exe");

        AssertTrue(AppPaths.PathsEqual(configuredExecutable, samePathWithTrailingSeparator),
            "The configured executable path was not recognized.");
        AssertTrue(!AppPaths.PathsEqual(configuredExecutable, externalExecutable),
            "A same-named executable outside the configured directory was accepted.");
    }

    private static void VerifyExternalPortRejection()
    {
        var root = Path.Combine(Path.GetTempPath(), $"NewApiManager-Verification-Port-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllBytes(Path.Combine(root, "new-api.exe"), Encoding.UTF8.GetBytes("placeholder"));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();

            AppPaths.Configure(new ManagerSettings
            {
                NewApiRoot = root,
                ServicePort = ((IPEndPoint)listener.LocalEndpoint).Port
            });

            var closeConnection = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
            });

            using var service = new NewApiService();
            var result = service.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

            AssertTrue(!result.Succeeded, "The manager started while an external process owned the configured port.");
            AssertTrue(result.Message.Contains("端口", StringComparison.Ordinal),
                "The external port conflict was not reported.");
            closeConnection.GetAwaiter().GetResult();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static void VerifyChecksumRejection()
    {
        const string assetName = "new-api-v1.2.3.exe";
        const string expectedChecksum = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var manifest = $"{expectedChecksum} *{assetName}{Environment.NewLine}";

        AssertTrue(ChecksumManifest.TryGetSha256(manifest, assetName, out var parsedChecksum),
            "The expected checksum could not be read from the manifest.");
        AssertTrue(ChecksumManifest.IsExpectedChecksum(expectedChecksum, parsedChecksum),
            "Checksum comparison should ignore casing.");

        var actualChecksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("tampered download")));
        AssertTrue(!ChecksumManifest.IsExpectedChecksum(parsedChecksum, actualChecksum),
            "A checksum mismatch was not rejected.");
        AssertTrue(!ChecksumManifest.TryGetSha256(manifest, "different.exe", out _),
            "A checksum was accepted for a different asset.");
    }

    private static void VerifyRollbackAndDatabasePreservation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"NewApiManager-Verification-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var executable = Path.Combine(root, "new-api.exe");
            var versionMarker = Path.Combine(root, "new-api.version");
            var database = Path.Combine(root, "one-api.db");
            var backupDirectory = Path.Combine(root, "versions", "new-api-manager-backups");
            var updateDirectory = Path.Combine(root, ".new-api-manager-update");
            var downloaded = Path.Combine(root, "downloaded-new-api.exe");

            File.WriteAllBytes(executable, Encoding.UTF8.GetBytes("old executable"));
            File.WriteAllText(versionMarker, "v1.0.0\n", new UTF8Encoding(false));
            File.WriteAllText(database, "old database contents");

            var backup = UpdateFileTransaction.CreateBackup(executable, versionMarker, backupDirectory, "v1.0.0");
            backup = UpdateFileTransaction.CaptureDatabaseBackup(backup, database, backupDirectory);
            File.WriteAllBytes(downloaded, Encoding.UTF8.GetBytes("new executable"));
            UpdateFileTransaction.Replace(downloaded, executable, updateDirectory);
            AssertEqual("new executable", Encoding.UTF8.GetString(File.ReadAllBytes(executable)),
                "The downloaded executable was not installed.");

            // Simulate the new version migrating the schema before its health check fails.
            File.WriteAllText(database, "migrated database contents");

            UpdateFileTransaction.Restore(backup, executable, versionMarker, database);
            AssertEqual("old executable", Encoding.UTF8.GetString(File.ReadAllBytes(executable)),
                "Rollback did not restore the previous executable.");
            AssertEqual("v1.0.0", File.ReadAllText(versionMarker).Trim(),
                "Rollback did not restore the previous version marker.");
            AssertEqual("old database contents", File.ReadAllText(database),
                "Rollback did not restore the pre-update database.");
            var migratedPath = Path.Combine(backupDirectory, $"{backup.BaseName}.migrated.db");
            AssertTrue(File.Exists(migratedPath), "The migrated database was not preserved for recovery.");
            AssertEqual("migrated database contents", File.ReadAllText(migratedPath),
                "The preserved migrated database does not match the new-version contents.");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static void VerifyDatabaseBackupWithoutDatabase()
    {
        var root = Path.Combine(Path.GetTempPath(), $"NewApiManager-Verification-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var executable = Path.Combine(root, "new-api.exe");
            var versionMarker = Path.Combine(root, "new-api.version");
            var database = Path.Combine(root, "one-api.db");
            var backupDirectory = Path.Combine(root, "versions", "new-api-manager-backups");

            File.WriteAllBytes(executable, Encoding.UTF8.GetBytes("old executable"));
            File.WriteAllText(versionMarker, "v1.0.0\n", new UTF8Encoding(false));

            var backup = UpdateFileTransaction.CreateBackup(executable, versionMarker, backupDirectory, "v1.0.0");
            backup = UpdateFileTransaction.CaptureDatabaseBackup(backup, database, backupDirectory);
            AssertEqual(0, backup.DatabaseFiles.Count,
                "No database backup should be captured when the database does not exist.");

            UpdateFileTransaction.Restore(backup, executable, versionMarker, database);
            AssertTrue(!File.Exists(database), "Rollback must not fabricate a database that never existed.");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static void VerifyGuardianPolicy()
    {
        var now = DateTime.UtcNow;

        AssertTrue(GuardianPolicy.ShouldRestart(ServiceState.Running, ServiceState.Stopped, true, null, now),
            "An unexpected exit right after a healthy probe should trigger the guardian.");
        AssertTrue(!GuardianPolicy.ShouldRestart(ServiceState.Running, ServiceState.Stopped, false, null, now),
            "The guardian must not trigger when it is disabled.");
        AssertTrue(!GuardianPolicy.ShouldRestart(ServiceState.Running, ServiceState.Stopped, true, now.AddSeconds(-5), now),
            "The guardian must stay quiet right after a deliberate stop or update.");
        AssertTrue(GuardianPolicy.ShouldRestart(ServiceState.Running, ServiceState.Stopped, true, now.AddSeconds(-16), now),
            "The guardian should trigger again once the deliberate-stop cooldown has passed.");
        AssertTrue(!GuardianPolicy.ShouldRestart(ServiceState.Running, ServiceState.CheckFailed, true, null, now),
            "Only a clean Stopped result may trigger the guardian.");
        AssertTrue(!GuardianPolicy.ShouldRestart(ServiceState.Stopped, ServiceState.Stopped, true, null, now),
            "A service that was already stopped must not trigger the guardian.");
        AssertTrue(!GuardianPolicy.ShouldRestart(ServiceState.Starting, ServiceState.Stopped, true, null, now),
            "A service that never reached Running must not trigger the guardian.");
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{message} Expected: {expected}; actual: {actual}.");
        }
    }
}
