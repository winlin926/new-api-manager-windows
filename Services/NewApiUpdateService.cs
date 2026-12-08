using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using NewApiManager.Infrastructure;
using NewApiManager.Models;

namespace NewApiManager.Services;

internal sealed class NewApiUpdateService
{
    private const int DownloadAttemptLimit = 3;
    private static readonly TimeSpan DownloadDeadline = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DownloadReadStall = TimeSpan.FromSeconds(60);

    private readonly NewApiService _service;
    private readonly Func<HttpClient> _clientFactory;

    public NewApiUpdateService(NewApiService service, Func<HttpClient>? clientFactory = null)
    {
        _service = service;
        _clientFactory = clientFactory ?? CreateOfficialClient;
    }

    public string ReadCurrentVersion()
    {
        try
        {
            if (File.Exists(AppPaths.VersionMarkerPath))
            {
                var marker = File.ReadAllText(AppPaths.VersionMarkerPath).Trim();
                if (OfficialRelease.IsValidTag(marker))
                {
                    return marker;
                }
            }

            if (File.Exists(AppPaths.ServiceExecutablePath))
            {
                var productVersion = FileVersionInfo.GetVersionInfo(AppPaths.ServiceExecutablePath).ProductVersion?.Trim();
                if (productVersion is not null && OfficialRelease.IsValidTag(productVersion))
                {
                    return productVersion;
                }
            }
        }
        catch
        {
            // Version lookup is informational and must not block service management.
        }

        return string.Empty;
    }

    public async Task<OfficialRelease> CheckLatestAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = _clientFactory();
        var tagName = await DiscoverLatestTagAsync(client, timeout.Token).ConfigureAwait(false);
        var assetName = $"new-api-{tagName}.exe";
        var manifestUrl = new Uri($"https://github.com/QuantumNous/new-api/releases/download/{Uri.EscapeDataString(tagName)}/checksums-windows.txt");
        var manifest = await DownloadTextAsync(client, manifestUrl, timeout.Token).ConfigureAwait(false);
        if (!ChecksumManifest.TryGetSha256(manifest, assetName, out var sha256))
        {
            throw new InvalidDataException("官方校验清单中没有唯一匹配的 Windows 可执行文件 SHA-256。");
        }

        var release = new OfficialRelease(tagName, assetName, sha256, DateTimeOffset.UtcNow);
        release.Validate();
        return release;
    }

    public Task<UpdateProgress> RunUpdaterAsync(
        UpdateCheck knownCheck,
        IProgress<UpdateProgress> progressReporter,
        CancellationToken cancellationToken)
    {
        return InstallAsync(knownCheck, progressReporter, cancellationToken);
    }

    private async Task<UpdateProgress> InstallAsync(
        UpdateCheck knownCheck,
        IProgress<UpdateProgress> progressReporter,
        CancellationToken cancellationToken)
    {
        if (!AppPaths.IsConfigured)
        {
            return ReportFailure("找不到 new-api.exe。请先在设置中选择 New API 安装目录。", knownCheck, progressReporter);
        }

        if (knownCheck.Release is not { IsValid: true } release)
        {
            return ReportFailure("缺少完整的官方发布信息，请先检查更新。", knownCheck, progressReporter);
        }

        using var updateLock = new UpdateLock(AppPaths.UpdateMutexName);
        var lockTaken = false;
        string? partialPath = null;
        var removePartial = false;
        UpdateBackup? backup = null;
        var installed = false;

        try
        {
            lockTaken = updateLock.TryAcquire();
            if (!lockTaken)
            {
                return ReportFailure("已有更新正在进行。", knownCheck, progressReporter);
            }

            var currentVersion = ReadCurrentVersion();
            knownCheck = knownCheck with { CurrentVersion = currentVersion, LatestVersion = release.TagName };
            if (string.IsNullOrWhiteSpace(currentVersion) && !knownCheck.AllowUnknownVersion)
            {
                return ReportFailure("无法确认本地版本，请确认安装指定版本后再继续。", knownCheck, progressReporter);
            }

            if (!string.IsNullOrWhiteSpace(currentVersion) && SemanticVersionComparer.Compare(currentVersion, release.TagName) >= 0)
            {
                return Report(progressReporter, new UpdateProgress(
                    UpdatePhase.UpToDate,
                    "本地版本不低于所选版本，服务未重启",
                    currentVersion,
                    release.TagName,
                    true,
                    true,
                    false));
            }

            var progress = UpdateProgress.Initial(knownCheck);
            progressReporter.Report(progress);
            Directory.CreateDirectory(AppPaths.UpdateTempDirectory);
            partialPath = Path.Combine(AppPaths.UpdateTempDirectory, release.AssetName + ".partial");

            progress = Report(
                progressReporter,
                progress with
                {
                    Phase = UpdatePhase.Downloading,
                    StatusText = $"正在下载官方版本 {release.TagName}",
                    LatestVersion = release.TagName,
                    DownloadedBytes = 0,
                    TotalBytes = null,
                    BytesPerSecond = 0
                });
            using var client = _clientFactory();
            var downloadClock = Stopwatch.StartNew();
            var lastReportedMs = -1000L;
            var sessionStartBytes = -1L;
            await DownloadToPartialAsync(
                client,
                release.DownloadUrl,
                partialPath,
                release.Sha256,
                (downloaded, total, forceReport) =>
                {
                    if (sessionStartBytes < 0 || downloaded < sessionStartBytes)
                    {
                        sessionStartBytes = downloaded;
                        downloadClock.Restart();
                    }

                    var elapsedMs = downloadClock.ElapsedMilliseconds;
                    if (!forceReport && elapsedMs - lastReportedMs < 100)
                    {
                        return;
                    }

                    lastReportedMs = elapsedMs;
                    var elapsedSeconds = Math.Max(0.05, downloadClock.Elapsed.TotalSeconds);
                    var bytesPerSecond = Math.Max(0, (downloaded - sessionStartBytes) / elapsedSeconds);
                    progress = Report(
                        progressReporter,
                        progress with
                        {
                            Phase = UpdatePhase.Downloading,
                            StatusText = $"正在下载官方版本 {release.TagName}",
                            LatestVersion = release.TagName,
                            DownloadedBytes = downloaded,
                            TotalBytes = total,
                            BytesPerSecond = bytesPerSecond
                        });
                },
                cancellationToken).ConfigureAwait(false);

            progress = Report(
                progressReporter,
                progress with { Phase = UpdatePhase.Verifying, StatusText = "正在校验下载文件的 SHA-256" });
            var actualChecksum = await ComputeSha256Async(partialPath, cancellationToken).ConfigureAwait(false);
            if (!ChecksumManifest.IsExpectedChecksum(release.Sha256, actualChecksum))
            {
                removePartial = true;
                return ReportFailure("下载文件的 SHA-256 与官方校验清单不一致，已拒绝安装。", knownCheck, progressReporter);
            }

            progress = Report(
                progressReporter,
                progress with { Phase = UpdatePhase.BackingUp, StatusText = "正在备份当前 New API 可执行文件" });
            backup = UpdateFileTransaction.CreateBackup(
                AppPaths.ServiceExecutablePath,
                AppPaths.VersionMarkerPath,
                AppPaths.BackupDirectory,
                knownCheck.CurrentVersion);

            progress = Report(
                progressReporter,
                progress with { Phase = UpdatePhase.Stopping, StatusText = "正在停止受管 New API 服务" });
            var preStopProbe = await _service.ProbeAsync(cancellationToken).ConfigureAwait(false);
            if (preStopProbe.CanStop)
            {
                var stopResult = await _service.StopAsync(cancellationToken).ConfigureAwait(false);
                if (!stopResult.Succeeded)
                {
                    return ReportFailure($"更新前无法安全停止服务：{stopResult.Message}", knownCheck, progressReporter);
                }
            }

            progress = Report(
                progressReporter,
                progress with { Phase = UpdatePhase.BackingUp, StatusText = "正在备份数据库" });
            backup = UpdateFileTransaction.CaptureDatabaseBackup(
                backup,
                AppPaths.DatabasePath,
                AppPaths.BackupDirectory);

            progress = Report(
                progressReporter,
                progress with { Phase = UpdatePhase.Installing, StatusText = "正在替换 New API 可执行文件" });
            UpdateFileTransaction.Replace(partialPath, AppPaths.ServiceExecutablePath, AppPaths.UpdateTempDirectory);
            installed = true;
            partialPath = null;

            progress = Report(
                progressReporter,
                progress with { Phase = UpdatePhase.Starting, StatusText = "正在启动更新后的 New API 服务" });
            var startResult = await _service.StartAsync(cancellationToken).ConfigureAwait(false);
            if (!startResult.Succeeded)
            {
                return await RollBackAsync(backup, knownCheck, progressReporter, startResult.Message, cancellationToken)
                    .ConfigureAwait(false);
            }

            progress = Report(
                progressReporter,
                progress with { Phase = UpdatePhase.HealthChecking, StatusText = "正在确认更新后的服务健康状态" });
            var healthResult = await _service.WaitForStateAsync(
                ServiceState.Running,
                TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);
            if (!healthResult.Succeeded)
            {
                return await RollBackAsync(backup, knownCheck, progressReporter, healthResult.Message, cancellationToken)
                    .ConfigureAwait(false);
            }

            WriteVersionMarker(release.TagName);
            removePartial = true;
            return Report(
                progressReporter,
                progress with
                {
                    Phase = UpdatePhase.Succeeded,
                    StatusText = $"已更新到官方版本 {release.TagName}",
                    CurrentVersion = release.TagName,
                    LatestVersion = release.TagName,
                    IsTerminal = true,
                    Succeeded = true,
                    RolledBack = false
                });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !installed)
        {
            removePartial = true;
            throw;
        }
        catch (Exception exception)
        {
            if (installed && backup is not null)
            {
                return await RollBackAsync(backup, knownCheck, progressReporter, exception.Message, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return ReportFailure($"更新过程出现异常：{exception.Message}", knownCheck, progressReporter);
        }
        finally
        {
            if (removePartial)
            {
                ClearTemporaryFiles();
            }
        }
    }

    private async Task<UpdateProgress> RollBackAsync(
        UpdateBackup backup,
        UpdateCheck knownCheck,
        IProgress<UpdateProgress> progressReporter,
        string failureReason,
        CancellationToken cancellationToken)
    {
        try
        {
            var currentProbe = await _service.ProbeAsync(cancellationToken).ConfigureAwait(false);
            if (currentProbe.CanStop)
            {
                var stopResult = await _service.StopAsync(cancellationToken).ConfigureAwait(false);
                if (!stopResult.Succeeded)
                {
                    return ReportFailure($"更新失败且无法停止新版本进行回滚：{stopResult.Message}", knownCheck, progressReporter);
                }
            }

            Report(
                progressReporter,
                new UpdateProgress(
                    UpdatePhase.RolledBack,
                    "更新失败，正在还原备份文件",
                    knownCheck.CurrentVersion,
                    knownCheck.LatestVersion,
                    false,
                    false,
                    true));
            UpdateFileTransaction.Restore(
                backup,
                AppPaths.ServiceExecutablePath,
                AppPaths.VersionMarkerPath,
                AppPaths.DatabasePath);
            var restartResult = await _service.StartAsync(cancellationToken).ConfigureAwait(false);
            var status = restartResult.Succeeded
                ? $"更新失败，已还原并恢复原版本服务：{failureReason}"
                : $"更新失败，已还原原版本文件，但服务未恢复：{restartResult.Message}";
            return Report(
                progressReporter,
                new UpdateProgress(
                    UpdatePhase.RolledBack,
                    status,
                    knownCheck.CurrentVersion,
                    knownCheck.LatestVersion,
                    true,
                    false,
                    true));
        }
        catch (Exception exception)
        {
            return ReportFailure($"更新失败且回滚失败：{failureReason}；{exception.Message}", knownCheck, progressReporter);
        }
    }

    private static void WriteVersionMarker(string version)
    {
        File.WriteAllText(AppPaths.VersionMarkerPath, $"{version}{Environment.NewLine}", new UTF8Encoding(false));
    }

    private static UpdateProgress Report(IProgress<UpdateProgress> reporter, UpdateProgress progress)
    {
        reporter.Report(progress);
        return progress;
    }

    private static UpdateProgress ReportFailure(
        string message,
        UpdateCheck check,
        IProgress<UpdateProgress> reporter)
    {
        return Report(
            reporter,
            new UpdateProgress(
                UpdatePhase.Failed,
                message,
                check.CurrentVersion,
                check.LatestVersion,
                true,
                false,
                false));
    }

    private static HttpClient CreateOfficialClient()
    {
        var handler = new HttpClientHandler();
        if (Uri.TryCreate(AppPaths.ProxyUrl, UriKind.Absolute, out var proxyUri))
        {
            handler.Proxy = new WebProxy(proxyUri);
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NewApiManagerWindows/1.0");
        return client;
    }

    private static async Task<string> DiscoverLatestTagAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            AppPaths.LatestReleaseUrl,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect ||
            response.IsSuccessStatusCode)
        {
            if (!TryReadOfficialTag(response, out var tagName))
            {
                throw new InvalidDataException("官方发布页没有返回受信任的版本地址。");
            }

            return tagName;
        }

        response.EnsureSuccessStatusCode();
        throw new InvalidDataException("官方发布页没有返回受信任的版本地址。");
    }

    private static bool TryReadOfficialTag(HttpResponseMessage response, out string tagName)
    {
        tagName = string.Empty;
        Uri? target;
        if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect)
        {
            target = response.Headers.Location;
            if (target is null)
            {
                return false;
            }

            if (!target.IsAbsoluteUri)
            {
                var requestUri = response.RequestMessage?.RequestUri;
                if (requestUri is null)
                {
                    return false;
                }

                target = new Uri(requestUri, target);
            }
        }
        else if (response.IsSuccessStatusCode)
        {
            target = response.RequestMessage?.RequestUri;
        }
        else
        {
            return false;
        }

        return TryParseOfficialTag(target, out tagName);
    }

    private static bool TryParseOfficialTag(Uri? target, out string tagName)
    {
        tagName = string.Empty;
        if (target is null || !target.IsAbsoluteUri)
        {
            return false;
        }

        if (!string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(target.IdnHost, "github.com", StringComparison.OrdinalIgnoreCase) ||
            target.Port != 443 ||
            !string.IsNullOrEmpty(target.Query) ||
            !string.IsNullOrEmpty(target.Fragment) ||
            !string.IsNullOrEmpty(target.UserInfo))
        {
            return false;
        }

        const string prefix = "/QuantumNous/new-api/releases/tag/";
        var path = Uri.UnescapeDataString(target.AbsolutePath);
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var tag = path[prefix.Length..];
        if (tag.Length == 0 || tag.Contains('/') || !OfficialRelease.IsValidTag(tag))
        {
            return false;
        }

        tagName = tag;
        return true;
    }

    private static async Task<string> DownloadTextAsync(HttpClient client, Uri url, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DownloadToPartialAsync(
        HttpClient client,
        Uri url,
        string partialPath,
        string expectedSha256,
        Action<long, long?, bool>? onProgress,
        CancellationToken cancellationToken)
    {
        var incomingPath = partialPath + ".incoming";
        if (File.Exists(incomingPath))
        {
            File.Delete(incomingPath);
        }

        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overall.CancelAfter(DownloadDeadline);
        Exception? lastError = null;
        for (var attempt = 1; attempt <= DownloadAttemptLimit; attempt++)
        {
            try
            {
                await DownloadAttemptAsync(client, url, partialPath, expectedSha256, onProgress, overall.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || overall.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsRetriableDownloadFailure(exception))
            {
                lastError = exception;
            }
        }

        throw lastError ?? new IOException("下载失败。");
    }

    private static async Task DownloadAttemptAsync(
        HttpClient client,
        Uri url,
        string partialPath,
        string expectedSha256,
        Action<long, long?, bool>? onProgress,
        CancellationToken cancellationToken)
    {
        var existingLength = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existingLength > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingLength, null);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            var unsatisfied = response.Content?.Headers.ContentRange;
            if (existingLength > 0 &&
                unsatisfied is { HasRange: false, HasLength: true, Length: long total } &&
                total == existingLength)
            {
                onProgress?.Invoke(total, total, true);
                return;
            }

            if (existingLength == 0)
            {
                throw new DownloadRejectedException($"下载被拒绝：{(int)response.StatusCode} {response.ReasonPhrase}");
            }

            File.Delete(partialPath);
            throw new IOException("续传位置无效，将从头下载。");
        }

        if (response.StatusCode == HttpStatusCode.OK)
        {
            var contentLength = response.Content.Headers.ContentLength;
            if (existingLength == 0)
            {
                await WriteResponseAsync(
                    response,
                    partialPath,
                    FileMode.Create,
                    contentLength,
                    baseOffset: 0,
                    totalLength: contentLength,
                    onProgress,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var incomingPath = partialPath + ".incoming";
            try
            {
                await WriteResponseAsync(
                    response,
                    incomingPath,
                    FileMode.Create,
                    contentLength,
                    baseOffset: 0,
                    totalLength: contentLength,
                    onProgress,
                    cancellationToken).ConfigureAwait(false);
                var actualChecksum = await ComputeSha256Async(incomingPath, cancellationToken).ConfigureAwait(false);
                if (!ChecksumManifest.IsExpectedChecksum(expectedSha256, actualChecksum))
                {
                    throw new DownloadRejectedException("完整响应与官方 SHA-256 不一致，已保留未完成的下载。");
                }

                File.Move(incomingPath, partialPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(incomingPath))
                {
                    File.Delete(incomingPath);
                }
            }

            return;
        }

        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content?.Headers.ContentRange;
            if (range is not { HasRange: true, From: var start, To: var end } ||
                start != existingLength ||
                end < start ||
                (range.HasLength && end >= range.Length))
            {
                throw new IOException("续传范围与已下载内容不一致。");
            }

            var totalLength = range.HasLength ? range.Length : end + 1;
            await WriteResponseAsync(
                response,
                partialPath,
                existingLength > 0 ? FileMode.Append : FileMode.Create,
                end - start + 1,
                baseOffset: existingLength,
                totalLength: totalLength,
                onProgress,
                cancellationToken).ConfigureAwait(false);
            if (range.HasLength && new FileInfo(partialPath).Length != range.Length)
            {
                throw new IOException("续传范围尚未覆盖完整文件。");
            }

            return;
        }

        throw new DownloadRejectedException($"下载被拒绝：{(int)response.StatusCode} {response.ReasonPhrase}");
    }

    private static async Task WriteResponseAsync(
        HttpResponseMessage response,
        string destinationPath,
        FileMode mode,
        long? expectedLength,
        long baseOffset,
        long? totalLength,
        Action<long, long?, bool>? onProgress,
        CancellationToken cancellationToken)
    {
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = new FileStream(
            destinationPath,
            mode,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1024 * 128,
            useAsync: true);
        var buffer = new byte[1024 * 128];
        long written = 0;
        onProgress?.Invoke(baseOffset, totalLength, true);
        while (expectedLength is null || written < expectedLength.Value)
        {
            var read = await ReadWithStallAsync(source, buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            var count = expectedLength is long expected
                ? (int)Math.Min(read, expected - written)
                : read;
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            written += count;
            onProgress?.Invoke(baseOffset + written, totalLength, false);
        }

        if (expectedLength is long required && written != required)
        {
            throw new IOException("下载在文件完成前结束。");
        }

        onProgress?.Invoke(baseOffset + written, totalLength ?? (baseOffset + written), true);
    }

    private static async Task<int> ReadWithStallAsync(Stream source, byte[] buffer, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(DownloadReadStall);
        try
        {
            return await source.ReadAsync(buffer.AsMemory(), stall.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("下载在 60 秒内没有收到数据。");
        }
    }

    private static bool IsRetriableDownloadFailure(Exception exception)
    {
        return exception is HttpRequestException or IOException or TaskCanceledException;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 128,
            useAsync: true);
        using var sha256 = SHA256.Create();
        var hash = await sha256.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static void ClearTemporaryFiles()
    {
        try
        {
            if (!Directory.Exists(AppPaths.UpdateTempDirectory))
            {
                return;
            }

            foreach (var file in Directory.GetFiles(AppPaths.UpdateTempDirectory))
            {
                File.Delete(file);
            }
        }
        catch
        {
            // Temporary-file cleanup must not hide the primary update result.
        }
    }

    private sealed class DownloadRejectedException(string message) : Exception(message);

    private sealed class UpdateLock : IDisposable
    {
        private readonly Mutex _mutex;
        private readonly Thread _thread;
        private readonly TaskCompletionSource<bool> _acquired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public UpdateLock(string name)
        {
            _mutex = new Mutex(false, name);
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "NewApiManager.UpdateLock"
            };
            _thread.Start();
        }

        public bool TryAcquire() => _acquired.Task.GetAwaiter().GetResult();

        public void Dispose()
        {
            _released.TrySetResult();
            _thread.Join();
            _mutex.Dispose();
        }

        private void Run()
        {
            var held = false;
            try
            {
                held = _mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                held = true;
            }
            catch (Exception exception)
            {
                _acquired.TrySetException(exception);
                return;
            }

            _acquired.TrySetResult(held);
            if (!held)
            {
                return;
            }

            _released.Task.GetAwaiter().GetResult();
            _mutex.ReleaseMutex();
        }
    }
}
