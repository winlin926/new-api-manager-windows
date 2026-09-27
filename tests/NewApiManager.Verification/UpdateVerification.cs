using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NewApiManager.Wpf.Infrastructure;
using NewApiManager.Wpf.Models;
using NewApiManager.Wpf.Services;

namespace NewApiManager.Verification;

internal static partial class Program
{
    private const string ReleaseRoot = "https://github.com/QuantumNous/new-api/releases";
    private const string TestTag = "v1.2.3-rc.4";
    private const string TestAsset = "new-api-v1.2.3-rc.4.exe";
    private static readonly string TestSha256 = new('A', 64);

    private static OfficialRelease TestRelease => new(TestTag, TestAsset, TestSha256, DateTimeOffset.UtcNow);

    private static void VerifyOfficialReleaseDiscovery()
    {
        var requests = new List<string>();
        var before = DateTimeOffset.UtcNow;
        using var service = new NewApiService();
        var updater = CreateTestUpdater(service, requests, ReleaseResponse);
        var release = updater.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult();

        AssertEqual(TestTag, release.TagName, "The redirected release tag was not preserved.");
        AssertEqual(TestAsset, release.AssetName, "The exact versioned Windows asset was not selected.");
        AssertEqual(TestSha256, release.Sha256.ToUpperInvariant(), "The official SHA-256 was not read.");
        AssertTrue(release.CheckedAtUtc >= before && release.CheckedAtUtc <= DateTimeOffset.UtcNow,
            "The release did not record the successful check time.");
        AssertEqual($"{ReleaseRoot}/download/{TestTag}/{TestAsset}", release.DownloadUrl.AbsoluteUri,
            "The download URL was not fixed to the checked release.");
        AssertTrue(requests.Count(url => url == $"{ReleaseRoot}/latest") == 1,
            "Discovery must query latest exactly once.");
        AssertTrue(requests.Count(url => url == $"{ReleaseRoot}/download/{TestTag}/checksums-windows.txt") == 1,
            "Discovery must fetch the fixed release checksum manifest exactly once.");
        AssertTrue(requests.All(url => !url.Contains("api.github.com", StringComparison.Ordinal)),
            "Discovery still uses the anonymous GitHub REST API.");
        AssertTrue(requests.All(url => !url.EndsWith(".exe", StringComparison.Ordinal)),
            "Checking for updates must not download the executable.");
    }

    private static void VerifyReleaseRedirectValidation()
    {
        foreach (var target in new[]
        {
            "https://example.test/QuantumNous/new-api/releases/tag/v1.2.3",
            "https://github.com/another/new-api/releases/tag/v1.2.3",
            "http://github.com/QuantumNous/new-api/releases/tag/v1.2.3",
            "https://github.com/QuantumNous/new-api/releases/tag/v1.2.3?source=untrusted",
            "https://github.com/QuantumNous/new-api/releases/tag/v1.2.3/extra",
            "https://github.com/QuantumNous/new-api/releases/tag/not-a-version",
            "https://github.com/QuantumNous/new-api/releases/tag/v1.02.3",
            "https://github.com/QuantumNous/new-api/releases/tag/v1.2.3-rc.01"
        })
        {
            var requests = new List<string>();
            using var service = new NewApiService();
            var updater = CreateTestUpdater(service, requests, request =>
                request.RequestUri!.AbsoluteUri == $"{ReleaseRoot}/latest"
                    ? RedirectResponse(target)
                    : new HttpResponseMessage(HttpStatusCode.OK));
            AssertThrows<InvalidDataException>(
                () => updater.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult(),
                $"An invalid official release redirect was accepted: {target}.");
            AssertTrue(requests.All(url => !url.Contains("/download/", StringComparison.Ordinal)),
                "An invalid redirect was used to construct an asset download.");
        }

        foreach (var invalid in new[] { "", "latest", "v1.2", "v1.2.3/../x", "v1.2.3\r\n", "v9999999999999999999999.0.0" })
        {
            AssertTrue(!OfficialRelease.IsValidTag(invalid), $"Invalid version tag was accepted: {invalid}.");
        }
    }

    private static void VerifyReleaseManifestValidation()
    {
        var invalidManifests = new[]
        {
            string.Empty,
            $"{TestSha256}  new-api-v1.2.3.exe\n",
            $"{TestSha256}  {TestAsset}.bak\n",
            $"{TestSha256}  ../{TestAsset}\n",
            $"{TestSha256[..63]}  {TestAsset}\n",
            $"{TestSha256}  {TestAsset}\n{TestSha256}  {TestAsset}\n",
            $"{TestSha256}  {TestAsset}\n{new string('B', 64)}  {TestAsset}\n"
        };
        foreach (var manifest in invalidManifests)
        {
            var requests = new List<string>();
            using var service = new NewApiService();
            var updater = CreateTestUpdater(service, requests, request =>
                request.RequestUri!.AbsoluteUri.EndsWith("checksums-windows.txt", StringComparison.Ordinal)
                    ? TextResponse(manifest)
                    : ReleaseResponse(request));
            AssertThrows<InvalidDataException>(
                () => updater.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult(),
                "Missing, ambiguous, or incorrectly named release checksums were accepted.");
        }

        using var missingService = new NewApiService();
        var missing = CreateTestUpdater(missingService, [], request =>
            request.RequestUri!.AbsoluteUri.EndsWith("checksums-windows.txt", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : ReleaseResponse(request));
        AssertThrows<HttpRequestException>(
            () => missing.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult(),
            "A release without a Windows checksum manifest was accepted.");
    }

    private static void VerifyReleaseNetworkFailures()
    {
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests })
        {
            var requests = new List<string>();
            using var service = new NewApiService();
            var updater = CreateTestUpdater(service, requests, _ => new HttpResponseMessage(status));
            AssertThrows<HttpRequestException>(
                () => updater.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult(),
                $"HTTP {(int)status} was incorrectly treated as release metadata.");
            AssertEqual(1, requests.Count, "A rejected request was retried in a loop.");
        }

        using var offlineService = new NewApiService();
        var offline = CreateTestUpdater(offlineService, [], _ => throw new HttpRequestException("offline"));
        AssertThrows<HttpRequestException>(
            () => offline.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult(),
            "An offline check was treated as successful.");

        using var timeoutService = new NewApiService();
        var timeout = new NewApiUpdateService(timeoutService, () => new HttpClient(new DelegateHttpHandler(
            async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("A timed-out request unexpectedly completed.");
            })) { Timeout = TimeSpan.FromMilliseconds(100) });
        AssertThrows<OperationCanceledException>(
            () => timeout.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult(),
            "An HTTP timeout was ignored.");

        using var cancellationService = new NewApiService();
        using var cancellation = new CancellationTokenSource();
        var pending = new NewApiUpdateService(cancellationService, () => new HttpClient(new DelegateHttpHandler(
            async (_, token) =>
            {
                cancellation.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("A cancelled request unexpectedly completed.");
            })));
        AssertThrows<OperationCanceledException>(
            () => pending.CheckLatestAsync(cancellation.Token).GetAwaiter().GetResult(),
            "Cancellation was converted to a successful update check.");
    }

    private static void VerifyReleaseCachePersistence()
    {
        WithTestDirectory(root =>
        {
            var path = Path.Combine(root, "cache", "official-release.json");
            var store = new OfficialReleaseStore(path);
            AssertTrue(store.Load() is null, "A missing cache must be treated as unavailable.");
            var release = TestRelease;
            store.Save(release);
            AssertEqual(release, store.Load(), "The release cache did not preserve all metadata.");

            var replacement = release with { TagName = "v1.2.4", AssetName = "new-api-v1.2.4.exe" };
            store.Save(replacement);
            AssertEqual(replacement, store.Load(), "The release cache was not replaced.");
            AssertEqual(1, Directory.GetFiles(Path.GetDirectoryName(path)!).Length,
                "Saving release metadata left temporary or backup cache files.");

            AssertThrows<ArgumentException>(() => store.Save(release with { Sha256 = "invalid" }),
                "Invalid release metadata was persisted.");
            AssertEqual(replacement, store.Load(), "A failed save destroyed the previous release metadata.");
            File.WriteAllText(path, "{broken JSON");
            AssertTrue(store.Load() is null, "A damaged cache should be ignored.");
            foreach (var invalidRelease in new[]
            {
                release with { TagName = "../../malicious" },
                release with { AssetName = "other.exe" },
                release with { Sha256 = "invalid" },
                release with { CheckedAtUtc = default }
            })
            {
                File.WriteAllText(path, JsonSerializer.Serialize(invalidRelease, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                AssertTrue(store.Load() is null, "Invalid cached metadata was accepted.");
            }
        });
    }

    private static void VerifyFixedReleaseAndChecksumRejection()
    {
        WithTestInstallation("v1.0.0", root =>
        {
            var originalExecutable = File.ReadAllBytes(AppPaths.ServiceExecutablePath);
            var originalMarker = File.ReadAllText(AppPaths.VersionMarkerPath);
            var originalDatabase = File.ReadAllBytes(AppPaths.DatabasePath);
            var requests = new List<string>();
            var progress = new ProgressRecorder();
            using var service = new NewApiService();
            var updater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler(async (request, _) =>
            {
                requests.Add(request.RequestUri!.AbsoluteUri);
                await Task.Delay(20);
                return TextResponse("tampered executable bytes");
            })));
            var release = TestRelease;
            var check = new UpdateCheck(UpdateCheckState.Available, "v1.0.0", release.TagName, "test", release);
            var result = updater.RunUpdaterAsync(check, progress, CancellationToken.None).GetAwaiter().GetResult();

            AssertTrue(!result.Succeeded && result.Phase == UpdatePhase.Failed,
                "An executable with the wrong SHA-256 was installed.");
            AssertTrue(result.StatusText.Contains("SHA-256", StringComparison.Ordinal),
                "The checksum failure was not identified.");
            AssertEqual(1, requests.Count, "Installation made an additional release lookup.");
            AssertEqual(release.DownloadUrl.AbsoluteUri, requests.Single(),
                "Installation did not download the frozen target version.");
            AssertTrue(progress.Values.All(value => value.Phase is not
                    (UpdatePhase.Stopping or UpdatePhase.BackingUp or UpdatePhase.Installing or UpdatePhase.Starting)),
                "Service or installation changes began before the executable was verified.");
            AssertTrue(originalExecutable.SequenceEqual(File.ReadAllBytes(AppPaths.ServiceExecutablePath)),
                "A checksum mismatch modified the installed executable.");
            AssertEqual(originalMarker, File.ReadAllText(AppPaths.VersionMarkerPath),
                "A checksum mismatch modified the installed version marker.");
            AssertTrue(originalDatabase.SequenceEqual(File.ReadAllBytes(AppPaths.DatabasePath)),
                "A checksum mismatch modified the service database.");
            AssertTrue(!Directory.Exists(AppPaths.BackupDirectory),
                "Checksum rejection created unnecessary installation backups.");
            AssertTrue(!Directory.Exists(AppPaths.UpdateTempDirectory) || Directory.GetFiles(AppPaths.UpdateTempDirectory).Length == 0,
                "Checksum rejection left a downloaded executable behind.");
        });
    }

    private static void VerifyEqualAndNewerLocalVersions()
    {
        foreach (var installedVersion in new[] { TestTag, "v1.2.3", "v2.0.0" })
        {
            WithTestInstallation(installedVersion, _ =>
            {
                var requests = new List<string>();
                var progress = new ProgressRecorder();
                using var service = new NewApiService();
                var updater = CreateTestUpdater(service, requests, _ => throw new InvalidOperationException("Unexpected download."));
                var release = TestRelease;
                var staleCheck = new UpdateCheck(UpdateCheckState.Available, "v1.0.0", release.TagName, "test", release);
                var result = updater.RunUpdaterAsync(staleCheck, progress, CancellationToken.None).GetAwaiter().GetResult();
                AssertEqual(UpdatePhase.UpToDate, result.Phase, "The current local version was not re-read before installation.");
                AssertEqual(0, requests.Count, "An equal or newer installed version still triggered a download.");
                AssertTrue(progress.Values.All(value => value.Phase is not
                        (UpdatePhase.Stopping or UpdatePhase.Installing or UpdatePhase.Starting)),
                    "An equal or newer local version triggered a service operation.");
            });
        }
    }

    private static void VerifyUnknownLocalVersionRequiresConfirmation()
    {
        WithTestInstallation("invalid-version", _ =>
        {
            var requests = new List<string>();
            using var service = new NewApiService();
            var updater = CreateTestUpdater(service, requests, _ => throw new InvalidOperationException("Unexpected download."));
            var release = TestRelease;
            var check = new UpdateCheck(UpdateCheckState.Available, string.Empty, release.TagName, "test", release);
            var result = updater.RunUpdaterAsync(check, new ProgressRecorder(), CancellationToken.None).GetAwaiter().GetResult();
            AssertEqual(UpdatePhase.Failed, result.Phase, "An unknown local version was silently overwritten.");
            AssertEqual(0, requests.Count, "An unknown version was downloaded without explicit confirmation.");
        });
    }

    private static void VerifyResumableDownload()
    {
        WithTestInstallation("v1.0.0", _ =>
        {
            const int split = 4096;
            var payload = new byte[split + 1536];
            for (var index = 0; index < payload.Length; index++)
            {
                payload[index] = (byte)(index * 17);
            }

            var sha256 = Convert.ToHexString(SHA256.HashData(payload));
            var release = new OfficialRelease(TestTag, TestAsset, sha256, DateTimeOffset.UtcNow);
            var originalExecutable = File.ReadAllBytes(AppPaths.ServiceExecutablePath);
            var originalMarker = File.ReadAllText(AppPaths.VersionMarkerPath);
            var originalDatabase = File.ReadAllBytes(AppPaths.DatabasePath);
            var requests = new List<(string Url, string? Range)>();
            long resumedPartialLength = -1;
            var attempt = 0;
            var progress = new ProgressRecorder();
            using var service = new NewApiService();
            var updater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((request, _) =>
            {
                requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Range?.ToString()));
                attempt++;
                if (attempt == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new TruncatedFailureStream(payload[..split]))
                    });
                }

                var partialPath = Path.Combine(AppPaths.UpdateTempDirectory, TestAsset + ".partial");
                resumedPartialLength = File.Exists(partialPath) ? new FileInfo(partialPath).Length : -1;
                var content = new StreamContent(new MemoryStream(payload, split, payload.Length - split, writable: false));
                content.Headers.ContentRange = new ContentRangeHeaderValue(split, payload.Length - 1, payload.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
            })));

            var check = new UpdateCheck(UpdateCheckState.Available, "v1.0.0", release.TagName, "test", release);
            var result = updater.RunUpdaterAsync(check, progress, CancellationToken.None).GetAwaiter().GetResult();
            var verifyingIndex = progress.Values.FindIndex(value => value.Phase == UpdatePhase.Verifying);
            var installIndex = progress.Values.FindIndex(value => value.Phase is UpdatePhase.BackingUp or UpdatePhase.Stopping or UpdatePhase.Installing);

            AssertEqual(UpdatePhase.RolledBack, result.Phase, "A resumed non-executable payload was not rolled back.");
            AssertEqual(2, requests.Count, "The interrupted download was not resumed exactly once.");
            AssertTrue(requests.All(item => item.Url == release.DownloadUrl.AbsoluteUri),
                "The resumed download did not stay on the frozen release URL.");
            AssertTrue(requests.All(item => !item.Url.Contains("api.github.com", StringComparison.Ordinal)),
                "The resumed download queried the GitHub API.");
            AssertTrue(requests[0].Range is null, "The first download request used a range.");
            AssertEqual($"bytes={split}-", requests[1].Range, "The second download request did not resume from the partial file.");
            AssertEqual(split, resumedPartialLength, "The partial file was not retained under the official asset name.");
            AssertTrue(verifyingIndex >= 0 && installIndex > verifyingIndex,
                "Installation continued before the resumed file was verified.");
            AssertTrue(originalExecutable.SequenceEqual(File.ReadAllBytes(AppPaths.ServiceExecutablePath)),
                "Rollback did not restore the executable after the resumed install.");
            AssertEqual(originalMarker, File.ReadAllText(AppPaths.VersionMarkerPath),
                "Rollback did not restore the version marker after the resumed install.");
            AssertTrue(originalDatabase.SequenceEqual(File.ReadAllBytes(AppPaths.DatabasePath)),
                "Rollback did not restore the database after the resumed install.");
            AssertTrue(!File.Exists(Path.Combine(AppPaths.UpdateTempDirectory, TestAsset + ".partial")),
                "The resumed partial file remained after installation.");
        });
    }

    private static void VerifyCompletePartialSatisfiesRange()
    {
        WithTestInstallation("v1.0.0", _ =>
        {
            var payload = DownloadPayload(48);
            var release = ReleaseFor(payload);
            var partialPath = WritePartial(payload);
            File.WriteAllBytes(partialPath + ".incoming", [1, 2, 3]);
            var originalExecutable = File.ReadAllBytes(AppPaths.ServiceExecutablePath);
            var requests = new List<string?>();
            var progress = new ProgressRecorder();
            using var service = new NewApiService();
            var updater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((request, _) =>
            {
                requests.Add(request.Headers.Range?.ToString());
                var content = new ByteArrayContent([]);
                content.Headers.ContentRange = new ContentRangeHeaderValue(payload.LongLength);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = content });
            })));

            var result = updater.RunUpdaterAsync(CheckFor(release), progress, CancellationToken.None).GetAwaiter().GetResult();
            AssertEqual(UpdatePhase.RolledBack, result.Phase, "A complete partial file was not accepted after range rejection.");
            AssertEqual(1, requests.Count, "A complete partial file continued downloading.");
            AssertEqual($"bytes={payload.Length}-", requests[0], "A complete partial file was not requested as a range.");
            AssertTrue(progress.Values.Any(value => value.Phase == UpdatePhase.Verifying),
                "A complete partial file skipped verification.");
            AssertTrue(!File.Exists(partialPath + ".incoming"), "A stale incoming download was kept.");
            AssertTrue(originalExecutable.SequenceEqual(File.ReadAllBytes(AppPaths.ServiceExecutablePath)),
                "Rollback did not restore the executable after accepting a complete partial file.");
        });
    }

    private static void VerifyRejectedPartialRestarts()
    {
        var payload = DownloadPayload(64);
        WithTestInstallation("v1.0.0", _ =>
            RunRejectedPartial(payload, rejected => rejected, "A partial file with the wrong length was kept."));
        WithTestInstallation("v1.0.0", _ =>
            RunRejectedPartial(payload, _ => new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable),
                "A partial file rejected without a total length was kept."));
        WithTestInstallation("v1.0.0", _ => RunRangeFailureWithoutPartial());
    }

    private static void VerifyMismatchedPartialRangeIsIgnored()
    {
        WithTestInstallation("v1.0.0", _ =>
        {
            const int split = 24;
            var payload = DownloadPayload(split + 20);
            var partialPath = WritePartial(payload[..split]);
            var originalPartial = File.ReadAllBytes(partialPath);
            var requests = new List<string?>();
            byte[]? observedPartial = null;
            var attempt = 0;
            var progress = new ProgressRecorder();
            using var service = new NewApiService();
            var updater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((request, _) =>
            {
                requests.Add(request.Headers.Range?.ToString());
                AssertTrue(progress.Values.All(value => value.Phase is not
                        (UpdatePhase.Stopping or UpdatePhase.BackingUp or UpdatePhase.Installing)),
                    "A partial response stopped the service before the download finished.");
                attempt++;
                if (attempt == 1)
                {
                    return Task.FromResult(PartialResponse(payload, 0));
                }

                observedPartial = File.ReadAllBytes(partialPath);
                return Task.FromResult(PartialResponse(payload, split));
            })));

            var result = updater.RunUpdaterAsync(CheckFor(ReleaseFor(payload)), progress, CancellationToken.None).GetAwaiter().GetResult();
            AssertEqual(UpdatePhase.RolledBack, result.Phase, "A corrected partial range did not finish the download.");
            AssertEqual(2, requests.Count, "A mismatched partial range was not retried.");
            AssertTrue(requests.All(range => range == $"bytes={split}-"), "A mismatched partial range changed the resume position.");
            AssertTrue(observedPartial is not null && originalPartial.SequenceEqual(observedPartial), "A mismatched partial range modified the downloaded bytes.");
        });
    }

    private static void VerifyFullResponsePreservesPartial()
    {
        WithTestInstallation("v1.0.0", _ =>
        {
            const int split = 24;
            var payload = DownloadPayload(split + 20);
            var partialPath = WritePartial(payload[..split]);
            var originalPartial = File.ReadAllBytes(partialPath);
            var progress = new ProgressRecorder();
            using var service = new NewApiService();
            var updater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((request, _) =>
            {
                AssertEqual($"bytes={split}-", request.Headers.Range?.ToString(), "An existing partial file was not preserved for the full response.");
                AssertTrue(originalPartial.SequenceEqual(File.ReadAllBytes(partialPath)), "The full response truncated the partial file.");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("error"u8.ToArray()) });
            })));

            var result = updater.RunUpdaterAsync(CheckFor(ReleaseFor(payload)), progress, CancellationToken.None).GetAwaiter().GetResult();
            AssertEqual(UpdatePhase.Failed, result.Phase, "A mismatched full response was installed.");
            AssertTrue(progress.Values.All(value => value.Phase is not
                    (UpdatePhase.Stopping or UpdatePhase.BackingUp or UpdatePhase.Installing or UpdatePhase.Verifying)),
                "A mismatched full response reached installation.");
            AssertTrue(originalPartial.SequenceEqual(File.ReadAllBytes(partialPath)), "A mismatched full response replaced the partial file.");
            AssertTrue(!File.Exists(partialPath + ".incoming"), "A mismatched full response left an incoming file.");

            var replacedLength = -1L;
            var goodProgress = new ProgressRecorder();
            var goodUpdater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((request, _) =>
            {
                replacedLength = new FileInfo(partialPath).Length;
                AssertEqual($"bytes={split}-", request.Headers.Range?.ToString(), "The correct full response did not resume.");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
            })));
            var goodResult = goodUpdater.RunUpdaterAsync(CheckFor(ReleaseFor(payload)), goodProgress, CancellationToken.None).GetAwaiter().GetResult();
            AssertEqual(UpdatePhase.RolledBack, goodResult.Phase, "A matching full response did not enter installation.");
            AssertEqual(split, replacedLength, "A matching full response truncated the partial file before verification.");
            AssertTrue(goodProgress.Values.Any(value => value.Phase == UpdatePhase.Verifying), "A matching full response skipped verification.");
            AssertTrue(!File.Exists(partialPath + ".incoming"), "A matching full response left an incoming file.");
        });
    }

    private static void RunRejectedPartial(byte[] payload, Func<HttpResponseMessage, HttpResponseMessage> reject, string keptMessage)
    {
        var partialPath = WritePartial(payload[..16]);
        var requests = new List<string?>();
        long? restartedLength = null;
        var attempt = 0;
        using var service = new NewApiService();
        var updater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((request, _) =>
        {
            requests.Add(request.Headers.Range?.ToString());
            attempt++;
            if (attempt == 1)
            {
                var rejected = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    Content = new ByteArrayContent([])
                };
                rejected.Content.Headers.ContentRange = new ContentRangeHeaderValue(payload.LongLength);
                return Task.FromResult(reject(rejected));
            }

            restartedLength = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        })));
        var result = updater.RunUpdaterAsync(CheckFor(ReleaseFor(payload)), new ProgressRecorder(), CancellationToken.None).GetAwaiter().GetResult();
        AssertEqual(UpdatePhase.RolledBack, result.Phase, "Restarting a rejected partial download did not finish.");
        AssertEqual(2, requests.Count, "A rejected partial download was not restarted once.");
        AssertEqual("bytes=16-", requests[0], "The rejected download did not request its existing range.");
        AssertTrue(requests[1] is null, "The restarted download still requested a range.");
        AssertTrue(restartedLength == 0, keptMessage);
    }

    private static void RunRangeFailureWithoutPartial()
    {
        var requests = new List<string?>();
        var progress = new ProgressRecorder();
        using var service = new NewApiService();
        var updater = new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((request, _) =>
        {
            requests.Add(request.Headers.Range?.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
        })));
        var result = updater.RunUpdaterAsync(CheckFor(ReleaseFor(DownloadPayload(8))), progress, CancellationToken.None).GetAwaiter().GetResult();
        AssertEqual(UpdatePhase.Failed, result.Phase, "Range rejection without a partial file was retried.");
        AssertEqual(1, requests.Count, "Range rejection without a partial file made another request.");
        AssertTrue(requests[0] is null, "Range rejection without a partial file sent a range.");
        AssertTrue(progress.Values.All(value => value.Phase is not
                (UpdatePhase.Stopping or UpdatePhase.BackingUp or UpdatePhase.Installing)),
            "Range rejection without a partial file stopped the service.");
    }

    private static byte[] DownloadPayload(int length)
    {
        var payload = new byte[length];
        for (var index = 0; index < payload.Length; index++)
        {
            payload[index] = (byte)(index * 17);
        }

        return payload;
    }

    private static OfficialRelease ReleaseFor(byte[] payload)
        => new(TestTag, TestAsset, Convert.ToHexString(SHA256.HashData(payload)), DateTimeOffset.UtcNow);

    private static UpdateCheck CheckFor(OfficialRelease release)
        => new(UpdateCheckState.Available, "v1.0.0", release.TagName, "test", release);

    private static string WritePartial(byte[] content)
    {
        Directory.CreateDirectory(AppPaths.UpdateTempDirectory);
        var path = Path.Combine(AppPaths.UpdateTempDirectory, TestAsset + ".partial");
        File.WriteAllBytes(path, content);
        return path;
    }

    private static HttpResponseMessage PartialResponse(byte[] payload, int start)
    {
        var content = new ByteArrayContent(payload[start..]);
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, payload.Length - 1, payload.Length);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    private static NewApiUpdateService CreateTestUpdater(
        NewApiService service,
        List<string> requests,
        Func<HttpRequestMessage, HttpResponseMessage> response)
    {
        return new NewApiUpdateService(service, () => new HttpClient(new DelegateHttpHandler((request, _) =>
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(response(request));
        })));
    }

    private static HttpResponseMessage ReleaseResponse(HttpRequestMessage request)
    {
        return request.RequestUri!.AbsoluteUri switch
        {
            ReleaseRoot + "/latest" => RedirectResponse($"{ReleaseRoot}/tag/{TestTag}"),
            ReleaseRoot + "/tag/" + TestTag => TextResponse(string.Empty),
            ReleaseRoot + "/download/" + TestTag + "/checksums-windows.txt" =>
                TextResponse($"{new string('B', 64)}  other.exe\n{TestSha256.ToLowerInvariant()} *{TestAsset}\n"),
            _ => throw new InvalidOperationException($"Unexpected external request: {request.RequestUri}")
        };
    }

    private static HttpResponseMessage RedirectResponse(string target)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(target, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage TextResponse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "text/plain")
    };

    private static void WithTestInstallation(string version, Action<string> action)
    {
        var previousSettings = AppPaths.Settings;
        try
        {
            WithTestDirectory(root =>
            {
                File.WriteAllText(Path.Combine(root, "new-api.exe"), "installed executable");
                File.WriteAllText(Path.Combine(root, "new-api.version"), version);
                File.WriteAllText(Path.Combine(root, "one-api.db"), "installed database");
                AppPaths.Configure(new ManagerSettings { NewApiRoot = root, ServicePort = 18443 });
                action(root);
            });
        }
        finally
        {
            AppPaths.Configure(previousSettings);
        }
    }

    private static void WithTestDirectory(Action<string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), $"NewApiManager-Verification-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            action(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AssertThrows<TException>(Action action, string message) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private sealed class DelegateHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => response(request, cancellationToken);
    }


    private sealed class TruncatedFailureStream : Stream
    {
        private readonly byte[] _payload;
        private int _offset;

        public TruncatedFailureStream(byte[] payload)
        {
            _payload = payload;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<int>(ReadCore(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int ReadCore(Span<byte> buffer)
        {
            if (_offset >= _payload.Length)
            {
                throw new IOException("simulated connection drop");
            }

            var count = Math.Min(buffer.Length, _payload.Length - _offset);
            _payload.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
    }

    private sealed class ProgressRecorder : IProgress<UpdateProgress>
    {
        public List<UpdateProgress> Values { get; } = [];
        public void Report(UpdateProgress value) => Values.Add(value);
    }
}
