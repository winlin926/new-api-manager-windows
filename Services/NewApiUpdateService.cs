using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NewApiManager.Wpf.Infrastructure;
using NewApiManager.Wpf.Models;

namespace NewApiManager.Wpf.Services;

internal sealed class NewApiUpdateService
{
    private readonly NewApiService _service;

    public NewApiUpdateService(NewApiService service)
    {
        _service = service;
    }

    public string ReadCurrentVersion()
    {
        try
        {
            if (File.Exists(AppPaths.VersionMarkerPath))
            {
                var marker = File.ReadAllText(AppPaths.VersionMarkerPath).Trim();
                if (!string.IsNullOrWhiteSpace(marker))
                {
                    return marker;
                }
            }

            if (File.Exists(AppPaths.ServiceExecutablePath))
            {
                var productVersion = FileVersionInfo.GetVersionInfo(AppPaths.ServiceExecutablePath).ProductVersion?.Trim();
                if (!string.IsNullOrWhiteSpace(productVersion) && productVersion != "0.0.0.0")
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

    public async Task<UpdateCheck> CheckLatestAsync(CancellationToken cancellationToken)
    {
        var currentVersion = ReadCurrentVersion();
        try
        {
            using var client = CreateOfficialClient();
            var release = await DownloadLatestReleaseAsync(client, cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(currentVersion))
            {
                return new UpdateCheck(
                    UpdateCheckState.Available,
                    string.Empty,
                    release.TagName,
                    "无法确认本地版本，可安装官方最新版本。安装前请确认这不会降级。");
            }

            var comparison = SemanticVersionComparer.Compare(release.TagName, currentVersion);
            if (comparison <= 0)
            {
                var detail = string.Equals(release.TagName, currentVersion, StringComparison.OrdinalIgnoreCase)
                    ? "已是最新版"
                    : "本地版本不低于官方最新版本";
                return new UpdateCheck(UpdateCheckState.Current, currentVersion, release.TagName, detail);
            }

            return new UpdateCheck(UpdateCheckState.Available, currentVersion, release.TagName, "发现官方新版本");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new UpdateCheck(UpdateCheckState.Failed, currentVersion, string.Empty,
                $"无法检查官方版本：{exception.Message}");
        }
    }

    public async Task<UpdateProgress> RunUpdaterAsync(
        UpdateCheck knownCheck,
        IProgress<UpdateProgress> progressReporter,
        CancellationToken cancellationToken)
    {
        if (!AppPaths.IsConfigured)
        {
            return ReportFailure("找不到 new-api.exe。请先在设置中选择 New API 安装目录。", knownCheck, progressReporter);
        }

        using var mutex = new Mutex(false, AppPaths.UpdateMutexName);
        var lockTaken = false;
        string? downloadPath = null;
        UpdateBackup? backup = null;
        var installed = false;

        try
        {
            lockTaken = TryTakeMutex(mutex);
            if (!lockTaken)
            {
                return ReportFailure("已有更新正在进行。", knownCheck, progressReporter);
            }

            var progress = UpdateProgress.Initial(knownCheck);
            progressReporter.Report(progress);

            using var client = CreateOfficialClient();
            var release = await DownloadLatestReleaseAsync(client, cancellationToken).ConfigureAwait(false);
            var executableAsset = SelectWindowsExecutable(release);
            var checksumAsset = release.Assets.SingleOrDefault(asset =>
                string.Equals(asset.Name, "checksums-windows.txt", StringComparison.OrdinalIgnoreCase));
            if (executableAsset is null || checksumAsset is null)
            {
                return ReportFailure("官方发布中未找到 Windows x64 可执行文件或校验清单。", knownCheck, progressReporter);
            }

            progress = Report(
                progressReporter,
                progress with
                {
                    Phase = UpdatePhase.Downloading,
                    StatusText = $"正在下载官方版本 {release.TagName}",
                    LatestVersion = release.TagName
                });

            Directory.CreateDirectory(AppPaths.UpdateTempDirectory);
            downloadPath = Path.Combine(AppPaths.UpdateTempDirectory, $"{Guid.NewGuid():N}-{Path.GetFileName(executableAsset.Name)}");
            await DownloadFileAsync(client, executableAsset.DownloadUrl, downloadPath, cancellationToken).ConfigureAwait(false);
            var checksumManifest = await DownloadTextAsync(client, checksumAsset.DownloadUrl, cancellationToken).ConfigureAwait(false);
            if (!ChecksumManifest.TryGetSha256(checksumManifest, executableAsset.Name, out var expectedChecksum))
            {
                return ReportFailure("官方校验清单中没有目标 Windows 文件的 SHA-256。", knownCheck, progressReporter);
            }

            progress = Report(
                progressReporter,
                progress with { Phase = UpdatePhase.Verifying, StatusText = "正在校验下载文件的 SHA-256" });
            var actualChecksum = await ComputeSha256Async(downloadPath, cancellationToken).ConfigureAwait(false);
            if (!ChecksumManifest.IsExpectedChecksum(expectedChecksum, actualChecksum))
            {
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
            UpdateFileTransaction.Replace(downloadPath, AppPaths.ServiceExecutablePath, AppPaths.UpdateTempDirectory);
            installed = true;
            downloadPath = null;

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

            File.WriteAllText(AppPaths.VersionMarkerPath, $"{release.TagName}{Environment.NewLine}", new UTF8Encoding(false));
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
            if (!string.IsNullOrWhiteSpace(downloadPath) && File.Exists(downloadPath))
            {
                try
                {
                    File.Delete(downloadPath);
                }
                catch
                {
                    // Temporary-file cleanup must not hide the primary update result.
                }
            }

            if (lockTaken)
            {
                mutex.ReleaseMutex();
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

    private static bool TryTakeMutex(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    private static OfficialAsset? SelectWindowsExecutable(OfficialRelease release)
    {
        return release.Assets.SingleOrDefault(asset =>
            asset.Name.StartsWith("new-api-", StringComparison.OrdinalIgnoreCase) &&
            asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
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
            Timeout = TimeSpan.FromMinutes(5)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NewApiManagerWindows/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static async Task<OfficialRelease> DownloadLatestReleaseAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(AppPaths.LatestReleaseApiUrl, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        var tagName = root.GetProperty("tag_name").GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(tagName))
        {
            throw new InvalidDataException("官方发布信息未包含版本标签。");
        }

        var assets = new List<OfficialAsset>();
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            var url = asset.GetProperty("browser_download_url").GetString();
            if (!string.IsNullOrWhiteSpace(name) && Uri.TryCreate(url, UriKind.Absolute, out var downloadUri))
            {
                assets.Add(new OfficialAsset(name, downloadUri));
            }
        }

        return new OfficialRelease(tagName, assets);
    }

    private static async Task<string> DownloadTextAsync(HttpClient client, Uri url, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DownloadFileAsync(
        HttpClient client,
        Uri url,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1024 * 128,
            useAsync: true);
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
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

    private sealed record OfficialRelease(string TagName, IReadOnlyList<OfficialAsset> Assets);

    private sealed record OfficialAsset(string Name, Uri DownloadUrl);
}
