using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using NewApiManager.Infrastructure;
using NewApiManager.Models;

namespace NewApiManager.Services;

internal sealed class NewApiService : IDisposable
{
    private readonly HttpClient _healthClient = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(3)
    };

    public async Task<ServiceProbe> ProbeAsync(CancellationToken cancellationToken)
    {
        if (!AppPaths.IsConfigured)
        {
            return new ServiceProbe(
                ServiceState.CheckFailed,
                ProcessCheckSucceeded: false,
                ManagedProcessFound: false,
                ManagedProcessCount: 0,
                ManagedProcessId: null,
                ForeignSameNameCount: 0,
                PortListening: false,
                HttpRequestCompleted: false,
                HttpHealthy: false,
                HttpStatusCode: null,
                ErrorMessage: $"未在“{AppPaths.Root}”找到 new-api.exe。请先在设置中选择 New API 安装目录。");
        }

        var processInspection = InspectManagedProcesses();
        var portInspection = InspectPort();
        var httpInspection = await InspectHttpHealthAsync(portInspection.IsListening, cancellationToken)
            .ConfigureAwait(false);

        var state = Classify(processInspection, portInspection, httpInspection);
        var error = DescribeFailure(state, processInspection, portInspection, httpInspection);

        return new ServiceProbe(
            state,
            processInspection.Succeeded,
            processInspection.ManagedCount > 0,
            processInspection.ManagedCount,
            processInspection.ManagedProcessId,
            processInspection.ForeignCount,
            portInspection.IsListening,
            httpInspection.Completed,
            httpInspection.Healthy,
            httpInspection.StatusCode,
            error,
            processInspection.ProcessStartedAt,
            processInspection.WorkingSetBytes);
    }

    public Task<OperationResult> StartAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => StartCore(cancellationToken), cancellationToken);
    }

    public Task<OperationResult> StopAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => StopCore(cancellationToken), cancellationToken);
    }

    public Task<OperationResult> RestartAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => RestartCore(cancellationToken), cancellationToken);
    }

    public async Task<OperationResult> WaitForStateAsync(
        ServiceState targetState,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var probe = await ProbeAsync(cancellationToken).ConfigureAwait(false);
            if (probe.State == targetState)
            {
                return new OperationResult(
                    true,
                    targetState == ServiceState.Running ? "服务已通过健康检查。" : "服务已停止。",
                    probe);
            }

            if (Stopwatch.GetElapsedTime(startedAt) >= timeout)
            {
                return new OperationResult(
                    false,
                    targetState == ServiceState.Running ? "等待服务健康检查超时。" : "等待服务停止超时。",
                    probe);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose() => _healthClient.Dispose();

    private OperationResult StartCore(CancellationToken cancellationToken)
    {
        if (!AppPaths.IsConfigured)
        {
            return new OperationResult(false, "找不到 new-api.exe。请先在设置中选择 New API 安装目录。");
        }

        using var mutex = new Mutex(false, AppPaths.ServiceMutexName);
        var lockTaken = false;
        try
        {
            lockTaken = TryTakeMutex(mutex);
            if (!lockTaken)
            {
                return new OperationResult(false, "另一项服务操作正在进行，请稍后重试。");
            }

            return StartWithoutLock(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new OperationResult(false, $"无法启动服务：{exception.Message}");
        }
        finally
        {
            if (lockTaken)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private OperationResult StopCore(CancellationToken cancellationToken)
    {
        using var mutex = new Mutex(false, AppPaths.ServiceMutexName);
        var lockTaken = false;
        try
        {
            lockTaken = TryTakeMutex(mutex);
            if (!lockTaken)
            {
                return new OperationResult(false, "另一项服务操作正在进行，请稍后重试。");
            }

            return StopWithoutLock(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException)
        {
            return new OperationResult(false, "受管 New API 进程已退出，请刷新状态。");
        }
        catch (Exception exception)
        {
            return new OperationResult(false, $"无法停止服务：{exception.Message}");
        }
        finally
        {
            if (lockTaken)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private OperationResult RestartCore(CancellationToken cancellationToken)
    {
        if (!AppPaths.IsConfigured)
        {
            return new OperationResult(false, "找不到 new-api.exe。请先在设置中选择 New API 安装目录。");
        }

        using var mutex = new Mutex(false, AppPaths.ServiceMutexName);
        var lockTaken = false;
        try
        {
            lockTaken = TryTakeMutex(mutex);
            if (!lockTaken)
            {
                return new OperationResult(false, "另一项服务操作正在进行，请稍后重试。");
            }

            var probe = ProbeAsync(cancellationToken).GetAwaiter().GetResult();
            if (!probe.ProcessCheckSucceeded)
            {
                return new OperationResult(false, probe.ErrorMessage ?? "无法安全验证现有服务进程。", probe);
            }

            if (probe.ManagedProcessCount > 1)
            {
                return new OperationResult(false, "发现多个受管 New API 进程，已拒绝重启操作。", probe);
            }

            if (probe.ManagedProcessId.HasValue)
            {
                var stopResult = StopWithoutLock(cancellationToken);
                if (!stopResult.Succeeded)
                {
                    return new OperationResult(false, $"重启前无法停止服务：{stopResult.Message}", stopResult.Probe);
                }
            }

            return StartWithoutLock(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new OperationResult(false, $"无法重启服务：{exception.Message}");
        }
        finally
        {
            if (lockTaken)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private OperationResult StartWithoutLock(CancellationToken cancellationToken)
    {
        var probe = ProbeAsync(cancellationToken).GetAwaiter().GetResult();
        if (!probe.ProcessCheckSucceeded)
        {
            return new OperationResult(false, probe.ErrorMessage ?? "无法安全验证现有服务进程。", probe);
        }

        if (probe.ManagedProcessCount > 1)
        {
            return new OperationResult(false, "发现多个受管 New API 进程，已拒绝启动操作。", probe);
        }

        if (probe.ManagedProcessCount == 1)
        {
            return new OperationResult(false, "受管 New API 服务已经在运行。", probe);
        }

        if (probe.PortListening)
        {
            return new OperationResult(false, $"端口 {AppPaths.ServicePort} 已被其他程序占用。", probe);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = AppPaths.ServiceExecutablePath,
            WorkingDirectory = AppPaths.Root,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (AppPaths.Settings.EnableServiceFileLog)
        {
            Directory.CreateDirectory(AppPaths.ServiceLogDirectory);
            startInfo.Arguments = "--log-dir logs";
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return new OperationResult(false, "无法启动 new-api.exe。", probe);
        }

        return WaitForStateAsync(ServiceState.Running, TimeSpan.FromSeconds(30), cancellationToken)
            .GetAwaiter()
            .GetResult();
    }

    private OperationResult StopWithoutLock(CancellationToken cancellationToken)
    {
        var probe = ProbeAsync(cancellationToken).GetAwaiter().GetResult();
        if (!probe.ProcessCheckSucceeded)
        {
            return new OperationResult(false, probe.ErrorMessage ?? "无法安全验证现有服务进程。", probe);
        }

        if (probe.ManagedProcessCount > 1)
        {
            return new OperationResult(false, "发现多个受管 New API 进程，已拒绝停止操作。", probe);
        }

        if (!probe.ManagedProcessId.HasValue)
        {
            return new OperationResult(false, "受管 New API 服务当前未运行。", probe);
        }

        using var process = Process.GetProcessById(probe.ManagedProcessId.Value);
        var imagePath = process.MainModule?.FileName;
        if (!AppPaths.PathsEqual(imagePath, AppPaths.ServiceExecutablePath))
        {
            return new OperationResult(false, "进程路径在停止前发生变化，已拒绝操作。", probe);
        }

        process.Kill(entireProcessTree: true);
        if (!process.WaitForExit(15_000))
        {
            return new OperationResult(false, "受管 New API 进程未在 15 秒内退出。", probe);
        }

        return WaitForStateAsync(ServiceState.Stopped, TimeSpan.FromSeconds(15), cancellationToken)
            .GetAwaiter()
            .GetResult();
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

    private static ProcessInspection InspectManagedProcesses()
    {
        var managedCount = 0;
        var foreignCount = 0;
        var succeeded = true;
        int? managedProcessId = null;
        DateTimeOffset? startedAt = null;
        long? workingSetBytes = null;

        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(AppPaths.ServiceExecutablePath)))
        {
            try
            {
                var imagePath = process.MainModule?.FileName;
                if (AppPaths.PathsEqual(imagePath, AppPaths.ServiceExecutablePath))
                {
                    managedCount++;
                    if (!managedProcessId.HasValue)
                    {
                        managedProcessId = process.Id;
                        try
                        {
                            startedAt = process.StartTime;
                            workingSetBytes = process.WorkingSet64;
                        }
                        catch
                        {
                            // Metrics are best-effort and must not fail state probing.
                        }
                    }
                }
                else
                {
                    foreignCount++;
                }
            }
            catch
            {
                // A same-named process whose image cannot be verified is unsafe.
                succeeded = false;
                foreignCount++;
            }
            finally
            {
                process.Dispose();
            }
        }

        return new ProcessInspection(succeeded, managedCount, managedProcessId, foreignCount, startedAt, workingSetBytes);
    }

    private static PortInspection InspectPort()
    {
        try
        {
            var listening = IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(endpoint => endpoint.Port == AppPaths.ServicePort);
            return new PortInspection(true, listening, null);
        }
        catch (Exception exception)
        {
            return new PortInspection(false, false, exception.Message);
        }
    }

    private async Task<HttpInspection> InspectHttpHealthAsync(bool portListening, CancellationToken cancellationToken)
    {
        if (!portListening)
        {
            return new HttpInspection(false, false, false, null, null);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, AppPaths.HealthCheckUrl);
            using var response = await _healthClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;
            return new HttpInspection(true, statusCode is >= 200 and < 400, true, statusCode, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new HttpInspection(false, false, false, null, exception.Message);
        }
    }

    private static ServiceState Classify(
        ProcessInspection process,
        PortInspection port,
        HttpInspection http)
    {
        if (!process.Succeeded || !port.Succeeded || process.ManagedCount > 1)
        {
            return ServiceState.CheckFailed;
        }

        if (process.ManagedCount == 0)
        {
            return port.IsListening ? ServiceState.CheckFailed : ServiceState.Stopped;
        }

        if (!port.IsListening || !http.Completed)
        {
            return ServiceState.Starting;
        }

        return http.Healthy ? ServiceState.Running : ServiceState.CheckFailed;
    }

    private static string? DescribeFailure(
        ServiceState state,
        ProcessInspection process,
        PortInspection port,
        HttpInspection http)
    {
        if (state != ServiceState.CheckFailed)
        {
            return null;
        }

        if (!process.Succeeded)
        {
            return "无法安全验证同名进程路径，已拒绝服务操作。";
        }

        if (process.ManagedCount > 1)
        {
            return "发现多个受管 New API 进程，已拒绝服务操作。";
        }

        if (!port.Succeeded)
        {
            return $"无法检查端口 {AppPaths.ServicePort}：{port.ErrorMessage}";
        }

        if (process.ManagedCount == 0 && port.IsListening)
        {
            return $"端口 {AppPaths.ServicePort} 已被其他程序占用。";
        }

        if (process.ManagedCount == 1 && !http.Healthy)
        {
            return http.ErrorMessage is null
                ? "服务进程存在，但 HTTP 健康检查失败。"
                : $"服务进程存在，但 HTTP 健康检查失败：{http.ErrorMessage}";
        }

        return "服务状态检查失败。";
    }

    private sealed record ProcessInspection(
        bool Succeeded,
        int ManagedCount,
        int? ManagedProcessId,
        int ForeignCount,
        DateTimeOffset? ProcessStartedAt,
        long? WorkingSetBytes);

    private sealed record PortInspection(bool Succeeded, bool IsListening, string? ErrorMessage);

    private sealed record HttpInspection(
        bool Completed,
        bool Healthy,
        bool RequestAttempted,
        int? StatusCode,
        string? ErrorMessage);
}
