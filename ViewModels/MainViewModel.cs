using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Media;
using NewApiManager.Wpf.Commands;
using NewApiManager.Wpf.Infrastructure;
using NewApiManager.Wpf.Models;
using NewApiManager.Wpf.Services;

namespace NewApiManager.Wpf.ViewModels;

internal sealed class MainViewModel : ObservableObject
{
    private readonly NewApiService _service = new();
    private readonly NewApiUpdateService _updates;
    private readonly OfficialReleaseStore _releaseStore;
    private readonly Action<ManagerSettings> _saveSettings;
    private readonly Action<string> _writeLog;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _updateCheckGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    private ServiceProbe? _lastProbe;
    private ServiceState? _lastObservedServiceState;
    private OfficialRelease? _lastRelease;
    private bool _releaseFresh;
    private bool _startupCheckStarted;
    private bool _confirmingUpdate;
    private CancellationTokenSource? _updateCheckCancellation;
    private int _updateCheckGeneration;
    private UpdatePhase _lastUpdatePhase;
    private DateTime? _lastIntentionalStopAt;
    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private ServiceState _serviceState = ServiceState.Stopped;
    private UpdateCheckState _updateState = UpdateCheckState.Idle;
    private string _serviceStatus = "等待检查";
    private string _serviceDetail = "端口 3000 · 等待启动";
    private string _currentVersion = "未读取";
    private string _latestVersion = "尚未检查";
    private string _updateStatus = "尚未检查更新";
    private string _lastCheckText = "上次检查：尚未检查";
    private string _errorText = string.Empty;
    private string _errorLogPath = string.Empty;
    private string _serviceErrorText = string.Empty;
    private string _serviceErrorLogPath = string.Empty;
    private string _updateErrorText = string.Empty;
    private string _updateErrorLogPath = string.Empty;

    public MainViewModel(
        NewApiUpdateService? updates = null,
        OfficialReleaseStore? releaseStore = null,
        Action<ManagerSettings>? saveSettings = null,
        Action<string>? writeLog = null)
    {
        _updates = updates ?? new NewApiUpdateService(_service);
        _releaseStore = releaseStore ?? new OfficialReleaseStore();
        _saveSettings = saveSettings ?? SettingsStore.Save;
        _writeLog = writeLog ?? WriteManagerLog;
        _lastRelease = _releaseStore.Load();
        Activities.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasActivities));
        var currentVersion = _updates.ReadCurrentVersion();
        if (!string.IsNullOrWhiteSpace(currentVersion))
        {
            CurrentVersion = currentVersion;
        }

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, CanRefresh, HandleUnexpectedException);
        StartCommand = new AsyncRelayCommand(StartAsync, CanStart, HandleUnexpectedException);
        StopCommand = new AsyncRelayCommand(StopAsync, CanStop, HandleUnexpectedException);
        CheckUpdatesCommand = new AsyncRelayCommand(CheckUpdatesAsync, CanCheckUpdates, HandleUnexpectedException);
        ApplyUpdateCommand = new AsyncRelayCommand(ApplyUpdateAsync, CanApplyUpdate, HandleUnexpectedException);
        OpenWebCommand = new RelayCommand(OpenWeb, CanOpenWeb);
        OpenLogCommand = new RelayCommand(OpenLog, CanOpenLog);
        OpenSettingsCommand = new RelayCommand(() => OpenSettings?.Invoke(), CanOpenSettings);
        PresentRelease();
    }

    public ObservableCollection<ActivityEntry> Activities { get; } = [];

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand StartCommand { get; }
    public AsyncRelayCommand StopCommand { get; }
    public AsyncRelayCommand CheckUpdatesCommand { get; }
    public AsyncRelayCommand ApplyUpdateCommand { get; }
    public RelayCommand OpenWebCommand { get; }
    public RelayCommand OpenLogCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }

    public Func<string, string, bool>? ConfirmUpdate { get; set; }
    public Func<string, string, bool>? ConfirmStop { get; set; }
    public Action? OpenSettings { get; set; }
    public ManagerSettings CurrentSettings => AppPaths.Settings;
    public bool NeedsConfiguration => !AppPaths.IsConfigured;
    public string BrowserUrlDisplay => AppPaths.BrowserUrl.TrimEnd('/');
    public string NewApiRootDisplay => $"安装目录：{AppPaths.Root}";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                NotifyCommandState();
            }
        }
    }

    public string BusyMessage
    {
        get => _busyMessage;
        private set => SetProperty(ref _busyMessage, value);
    }

    public ServiceState CurrentServiceState
    {
        get => _serviceState;
        private set
        {
            if (SetProperty(ref _serviceState, value))
            {
                OnPropertyChanged(nameof(ServiceAccentBrush));
                NotifyCommandState();
            }
        }
    }

    public UpdateCheckState UpdateState
    {
        get => _updateState;
        private set
        {
            if (SetProperty(ref _updateState, value))
            {
                OnPropertyChanged(nameof(UpdateAccentBrush));
                OnPropertyChanged(nameof(UpdatePanelBrush));
                OnPropertyChanged(nameof(UpdatePanelBorderBrush));
                OnPropertyChanged(nameof(UpdateStatusBrush));
                OnPropertyChanged(nameof(IsUpdateAvailable));
                NotifyCommandState();
            }
        }
    }

    public string ServiceStatus
    {
        get => _serviceStatus;
        private set => SetProperty(ref _serviceStatus, value);
    }

    public string ServiceDetail
    {
        get => _serviceDetail;
        private set => SetProperty(ref _serviceDetail, value);
    }

    public string CurrentVersion
    {
        get => _currentVersion;
        private set
        {
            if (SetProperty(ref _currentVersion, value))
            {
                OnPropertyChanged(nameof(IsUpdateAvailable));
            }
        }
    }

    public string LatestVersion
    {
        get => _latestVersion;
        private set => SetProperty(ref _latestVersion, value);
    }

    public string UpdateStatus
    {
        get => _updateStatus;
        private set => SetProperty(ref _updateStatus, value);
    }

    public string LastCheckText
    {
        get => _lastCheckText;
        private set => SetProperty(ref _lastCheckText, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
            {
                OnPropertyChanged(nameof(HasError));
                NotifyCommandState();
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasActivities => Activities.Count > 0;
    public bool IsUpdateAvailable => _lastRelease is not null &&
        (!OfficialRelease.IsValidTag(CurrentVersion) ||
         SemanticVersionComparer.Compare(_lastRelease.TagName, CurrentVersion) > 0);
    public string ReleaseVersionLabel => _releaseFresh ? "最新版本：" : "上次获取版本：";
    public string InstallButtonText => _lastRelease is null ? "执行更新" :
        $"安装 {_lastRelease.TagName}{(_releaseFresh ? string.Empty : "（上次获取）")}";
    public Brush UpdateStatusBrush => UpdateState == UpdateCheckState.Unavailable
        ? new SolidColorBrush(Color.FromRgb(103, 112, 122))
        : new SolidColorBrush(Color.FromRgb(40, 49, 58));

    public Brush ServiceAccentBrush => CurrentServiceState switch
    {
        ServiceState.Running => new SolidColorBrush(Color.FromRgb(28, 135, 87)),
        ServiceState.Starting => new SolidColorBrush(Color.FromRgb(36, 112, 163)),
        ServiceState.CheckFailed => new SolidColorBrush(Color.FromRgb(190, 58, 48)),
        _ => new SolidColorBrush(Color.FromRgb(103, 112, 122))
    };

    public Brush UpdateAccentBrush => UpdateState switch
    {
        UpdateCheckState.Current => new SolidColorBrush(Color.FromRgb(28, 135, 87)),
        UpdateCheckState.Available => new SolidColorBrush(Color.FromRgb(184, 113, 12)),
        UpdateCheckState.Updating or UpdateCheckState.Checking => new SolidColorBrush(Color.FromRgb(36, 112, 163)),
        UpdateCheckState.Failed => new SolidColorBrush(Color.FromRgb(190, 58, 48)),
        _ => new SolidColorBrush(Color.FromRgb(103, 112, 122))
    };

    public Brush UpdatePanelBrush => UpdateState switch
    {
        UpdateCheckState.Available => new SolidColorBrush(Color.FromRgb(255, 247, 231)),
        UpdateCheckState.Failed => new SolidColorBrush(Color.FromRgb(255, 242, 240)),
        _ => Brushes.White
    };

    public Brush UpdatePanelBorderBrush => UpdateState switch
    {
        UpdateCheckState.Available => new SolidColorBrush(Color.FromRgb(199, 157, 80)),
        UpdateCheckState.Failed => new SolidColorBrush(Color.FromRgb(214, 142, 133)),
        _ => new SolidColorBrush(Color.FromRgb(207, 216, 224))
    };

    public async Task InitializeAsync()
    {
        AddActivity(ActivityTone.Info, "管理器已启动");
        if (NeedsConfiguration)
        {
            SetServiceError("未找到 new-api.exe，请先在设置中选择 New API 安装目录。", AppPaths.ManagerLogPath, writeLog: false);
            AddActivity(ActivityTone.Warning, "需要选择 New API 安装目录");
            return;
        }

        await RefreshAsync();
    }

    public Task CheckUpdatesOnStartupAsync()
    {
        if (_startupCheckStarted || NeedsConfiguration || _lifetime.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        _startupCheckStarted = true;
        return CheckUpdatesAsync();
    }

    public async Task ApplySettingsAsync(ManagerSettings settings)
    {
        var normalized = ManagerSettings.Normalize(settings, AppContext.BaseDirectory);
        var previous = AppPaths.Settings;
        var rootChanged = !AppPaths.PathsEqual(previous.NewApiRoot, normalized.NewApiRoot);
        var connectionChanged = rootChanged || previous.ProxyUrl != normalized.ProxyUrl;
        if (connectionChanged)
        {
            _updateCheckGeneration++;
            _updateCheckCancellation?.Cancel();
            _releaseFresh = false;
        }

        AppPaths.Configure(normalized);
        _saveSettings(normalized);
        _lastProbe = null;
        _lastObservedServiceState = null;
        _lastUpdatePhase = UpdatePhase.None;
        CurrentVersion = _updates.ReadCurrentVersion();
        if (string.IsNullOrWhiteSpace(CurrentVersion))
        {
            CurrentVersion = "未读取";
        }
        if (connectionChanged)
        {
            PresentRelease();
        }
        OnPropertyChanged(nameof(CurrentSettings));
        OnPropertyChanged(nameof(NeedsConfiguration));
        OnPropertyChanged(nameof(BrowserUrlDisplay));
        OnPropertyChanged(nameof(NewApiRootDisplay));
        ClearServiceError();
        ClearUpdateError();
        AddActivity(ActivityTone.Info, rootChanged ? $"已切换 New API 安装目录：{AppPaths.Root}" : "已保存设置");
        NotifyCommandState();
        await RefreshAsync();
    }

    public void Shutdown()
    {
        _lifetime.Cancel();
        _updateCheckCancellation?.Cancel();
        _service.Dispose();
    }

    public async Task RefreshAsync()
    {
        await RunOperationAsync("正在刷新服务状态", async cancellationToken =>
        {
            var probe = await _service.ProbeAsync(cancellationToken);
            ApplyProbe(probe, recordTransition: true);
        });
    }

    public async Task RefreshQuietlyAsync()
    {
        // The periodic timer calls this every few seconds; going through the busy path would
        // flash the busy badge and disable every command on each tick.
        var needsGuardianRestart = false;
        if (!await _operationGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            var previousState = _lastObservedServiceState;
            var probe = await _service.ProbeAsync(_lifetime.Token);
            ApplyProbe(probe, recordTransition: true);
            needsGuardianRestart = GuardianPolicy.ShouldRestart(
                previousState,
                probe.State,
                AppPaths.Settings.GuardianEnabled,
                _lastIntentionalStopAt,
                DateTime.UtcNow);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            HandleUnexpectedException(exception);
        }
        finally
        {
            _operationGate.Release();
        }

        if (needsGuardianRestart)
        {
            await RestartAfterUnexpectedExitAsync();
        }
    }

    private async Task RestartAfterUnexpectedExitAsync()
    {
        AddActivity(ActivityTone.Warning, "检测到服务进程意外退出，正在自动拉起");
        await RunOperationAsync("正在自动拉起服务", async cancellationToken =>
        {
            var result = await _service.StartAsync(cancellationToken);
            if (result.Probe is not null)
            {
                ApplyProbe(result.Probe, recordTransition: false);
            }

            if (result.Succeeded)
            {
                ClearServiceError();
                AddActivity(ActivityTone.Success, "服务已自动拉起并通过健康检查");
            }
            else
            {
                SetServiceError(result.Message, AppPaths.ManagerLogPath);
                AddActivity(ActivityTone.Error, result.Message);
            }
        });
    }

    private async Task StartAsync()
    {
        await RunOperationAsync("正在启动服务", async cancellationToken =>
        {
            var result = await _service.StartAsync(cancellationToken);
            if (result.Probe is not null)
            {
                ApplyProbe(result.Probe, recordTransition: false);
            }

            if (result.Succeeded)
            {
                ClearServiceError();
                AddActivity(ActivityTone.Success, "服务已启动并通过健康检查");
            }
            else
            {
                SetServiceError(result.Message, AppPaths.ManagerLogPath);
                AddActivity(ActivityTone.Error, result.Message);
            }
        });
    }

    private async Task StopAsync()
    {
        var accepted = ConfirmStop?.Invoke(
            "停止会立即终止唯一匹配当前设置目录的 New API 进程及其子进程，正在进行的请求可能中断。是否继续？",
            "确认停止服务") ?? false;
        if (!accepted)
        {
            return;
        }

        await RunOperationAsync("正在停止服务", async cancellationToken =>
        {
            _lastIntentionalStopAt = DateTime.UtcNow;
            var result = await _service.StopAsync(cancellationToken);
            if (result.Probe is not null)
            {
                ApplyProbe(result.Probe, recordTransition: false);
            }

            if (result.Succeeded)
            {
                ClearServiceError();
                AddActivity(ActivityTone.Success, "服务已安全停止");
            }
            else
            {
                SetServiceError(result.Message, AppPaths.ManagerLogPath);
                AddActivity(ActivityTone.Error, result.Message);
            }
        });
    }

    public async Task CheckUpdatesAsync()
    {
        if (NeedsConfiguration || IsBusy || _confirmingUpdate || _lifetime.IsCancellationRequested)
        {
            return;
        }

        if (!await _updateCheckGate.WaitAsync(0))
        {
            return;
        }

        var generation = ++_updateCheckGeneration;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _updateCheckCancellation = cancellation;
        try
        {
            UpdateState = UpdateCheckState.Checking;
            UpdateStatus = "正在检查官方版本";
            var release = await _updates.CheckLatestAsync(cancellation.Token);
            if (generation != _updateCheckGeneration || cancellation.IsCancellationRequested)
            {
                return;
            }
            release.Validate();
            _lastRelease = release;
            _releaseFresh = true;
            try
            {
                _releaseStore.Save(release);
            }
            catch (Exception exception)
            {
                _writeLog($"无法保存发布信息缓存：{exception}");
            }
            PresentRelease();
            AddActivity(IsUpdateAvailable ? ActivityTone.Warning : ActivityTone.Success, UpdateStatus);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (generation != _updateCheckGeneration)
            {
                return;
            }
            _releaseFresh = false;
            PresentRelease(unavailable: true);
            _writeLog($"暂未获取最新信息：{exception}");
        }
        finally
        {
            if (ReferenceEquals(_updateCheckCancellation, cancellation))
            {
                _updateCheckCancellation = null;
            }
            _updateCheckGate.Release();
            NotifyCommandState();
        }
    }

    private void PresentRelease(bool unavailable = false)
    {
        var current = _updates.ReadCurrentVersion();
        CurrentVersion = string.IsNullOrWhiteSpace(current) ? "未读取" : current;
        LatestVersion = _lastRelease?.TagName ?? "尚无更新信息";
        LastCheckText = _lastRelease is null ? "上次成功检查：尚无记录"
            : $"上次成功检查：{_lastRelease.CheckedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        UpdateState = unavailable ? UpdateCheckState.Unavailable
            : !_releaseFresh ? UpdateCheckState.Idle
            : IsUpdateAvailable ? UpdateCheckState.Available : UpdateCheckState.Current;
        UpdateStatus = unavailable ? "暂未获取最新信息"
            : !_releaseFresh ? (_lastRelease is null ? "尚无更新信息" : "显示上次获取的版本信息")
            : !OfficialRelease.IsValidTag(CurrentVersion) ? "发现官方版本，本地版本尚未确认"
            : IsUpdateAvailable ? $"发现官方新版本 {_lastRelease!.TagName}"
            : SemanticVersionComparer.Compare(_lastRelease!.TagName, CurrentVersion) == 0
                ? "已是最新版" : "本地版本不低于官方最新版本";
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(ReleaseVersionLabel));
        OnPropertyChanged(nameof(InstallButtonText));
        NotifyCommandState();
    }

    private async Task ApplyUpdateAsync()
    {
        if (!CanApplyUpdate() || _lastRelease is not { } release)
        {
            return;
        }

        var currentVersion = _updates.ReadCurrentVersion();
        var unknownVersion = !OfficialRelease.IsValidTag(currentVersion);
        var source = _releaseFresh ? string.Empty : "（上次获取）";
        var message = $"安装官方版本 {release.TagName}{source}。\n" +
            (unknownVersion ? "无法确认本地版本，安装可能造成降级。请确认仍要安装此版本。\n" : string.Empty) +
            (CurrentServiceState == ServiceState.Running
                ? "更新期间 New API 会短暂停止，并自动执行备份、校验和健康检查。是否继续？"
                : "服务当前未运行。更新将自动执行备份、校验，完成后启动服务并进行健康检查。是否继续？");
        var accepted = false;
        _confirmingUpdate = true;
        NotifyCommandState();
        try
        {
            accepted = ConfirmUpdate?.Invoke(message, "确认更新") ?? false;
        }
        finally
        {
            _confirmingUpdate = false;
            NotifyCommandState();
        }
        if (!accepted)
        {
            return;
        }

        await RunOperationAsync("正在执行更新", async cancellationToken =>
        {
            _lastIntentionalStopAt = DateTime.UtcNow;
            UpdateState = UpdateCheckState.Updating;
            UpdateStatus = "正在执行官方更新";
            _lastUpdatePhase = UpdatePhase.None;
            var reporter = new Progress<UpdateProgress>(ApplyUpdateProgress);
            var check = new UpdateCheck(UpdateCheckState.Available, currentVersion, release.TagName,
                message, release, AllowUnknownVersion: unknownVersion);
            var finalProgress = await _updates.RunUpdaterAsync(check, reporter, cancellationToken);
            var probe = await _service.ProbeAsync(cancellationToken);
            ApplyProbe(probe, recordTransition: false);

            if (finalProgress.Succeeded && finalProgress.Phase != UpdatePhase.UpToDate && probe.State != ServiceState.Running)
            {
                SetServiceError("更新完成后，服务未通过健康检查。", AppPaths.ManagerLogPath);
                AddActivity(ActivityTone.Error, "更新后服务健康检查失败");
            }
        });
    }

    private void ApplyUpdateProgress(UpdateProgress progress)
    {
        if (!string.IsNullOrWhiteSpace(progress.CurrentVersion))
        {
            CurrentVersion = progress.CurrentVersion;
        }

        if (!string.IsNullOrWhiteSpace(progress.LatestVersion))
        {
            LatestVersion = progress.LatestVersion;
        }

        UpdateStatus = progress.StatusText;
        if (progress.Succeeded)
        {
            UpdateState = UpdateCheckState.Current;
            ClearUpdateError();
        }
        else if (progress.IsTerminal)
        {
            UpdateState = UpdateCheckState.Failed;
            SetUpdateError(progress.StatusText, AppPaths.ManagerLogPath);
        }
        else
        {
            UpdateState = UpdateCheckState.Updating;
        }

        if (_lastUpdatePhase == progress.Phase)
        {
            return;
        }

        _lastUpdatePhase = progress.Phase;
        var tone = progress.Succeeded ? ActivityTone.Success
            : progress.IsTerminal ? ActivityTone.Error
            : ActivityTone.Info;
        AddActivity(tone, progress.StatusText);
    }

    private void ApplyProbe(ServiceProbe probe, bool recordTransition)
    {
        _lastProbe = probe;
        CurrentServiceState = probe.State;
        var version = _updates.ReadCurrentVersion();
        if (!string.IsNullOrWhiteSpace(version))
        {
            CurrentVersion = version;
        }

        (ServiceStatus, ServiceDetail) = probe.State switch
        {
            ServiceState.Running => ("服务运行中", $"端口 {AppPaths.ServicePort} · 健康检查通过"),
            ServiceState.Starting => ("服务正在启动", $"端口 {AppPaths.ServicePort} · 正在等待服务就绪"),
            ServiceState.CheckFailed => ("服务状态异常", DescribeProbeFailure(probe)),
            _ => ("服务已停止", $"端口 {AppPaths.ServicePort} · 等待启动")
        };

        if (probe.State == ServiceState.CheckFailed)
        {
            SetServiceError(probe.ErrorMessage ?? "服务状态检查失败。", AppPaths.ManagerLogPath, writeLog: false);
        }
        else
        {
            ClearServiceError();
        }

        if (!recordTransition || _lastObservedServiceState == probe.State)
        {
            return;
        }

        _lastObservedServiceState = probe.State;
        switch (probe.State)
        {
            case ServiceState.Running:
                AddActivity(ActivityTone.Success, "服务健康检查通过");
                break;
            case ServiceState.Starting:
                AddActivity(ActivityTone.Info, "服务正在启动");
                break;
            case ServiceState.CheckFailed:
                AddActivity(ActivityTone.Error, "服务状态检查失败");
                break;
            default:
                AddActivity(ActivityTone.Info, "服务已停止");
                break;
        }
    }

    private static string DescribeProbeFailure(ServiceProbe probe)
    {
        if (probe.PortListening && !probe.ManagedProcessFound)
        {
            return $"端口 {AppPaths.ServicePort} · 被其他程序占用";
        }

        if (probe.ManagedProcessFound)
        {
            return $"端口 {AppPaths.ServicePort} · 服务未通过健康检查";
        }

        return probe.ErrorMessage ?? "状态探测失败";
    }

    private async Task RunOperationAsync(string busyMessage, Func<CancellationToken, Task> operation)
    {
        if (!await _operationGate.WaitAsync(0))
        {
            return;
        }

        IsBusy = true;
        BusyMessage = busyMessage;
        try
        {
            await operation(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Closing the manager does not terminate an already started helper or updater.
        }
        catch (Exception exception)
        {
            HandleUnexpectedException(exception);
        }
        finally
        {
            BusyMessage = string.Empty;
            IsBusy = false;
            _operationGate.Release();
        }
    }

    private void OpenWeb()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = AppPaths.BrowserUrl,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            SetServiceError($"无法打开本地网页：{exception.Message}", AppPaths.ManagerLogPath);
        }
    }

    private void OpenLog()
    {
        var target = _errorLogPath;
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        try
        {
            if (!File.Exists(target) && !Directory.Exists(target))
            {
                target = Path.GetDirectoryName(target) ?? AppPaths.ManagerDataDirectory;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            SetServiceError($"无法打开日志位置：{exception.Message}", target);
        }
    }

    private void SetServiceError(string message, string logPath, bool writeLog = true)
    {
        _serviceErrorText = message;
        _serviceErrorLogPath = logPath;
        RefreshErrorPresentation();
        if (writeLog)
        {
            _writeLog(message);
        }
    }

    private void ClearServiceError()
    {
        _serviceErrorText = string.Empty;
        _serviceErrorLogPath = string.Empty;
        RefreshErrorPresentation();
    }

    private void SetUpdateError(string message, string logPath, bool writeLog = true)
    {
        _updateErrorText = message;
        _updateErrorLogPath = logPath;
        RefreshErrorPresentation();
        if (writeLog)
        {
            _writeLog(message);
        }
    }

    private void ClearUpdateError()
    {
        _updateErrorText = string.Empty;
        _updateErrorLogPath = string.Empty;
        RefreshErrorPresentation();
    }

    private void RefreshErrorPresentation()
    {
        var hasServiceError = !string.IsNullOrWhiteSpace(_serviceErrorText);
        ErrorText = hasServiceError ? _serviceErrorText : _updateErrorText;
        _errorLogPath = hasServiceError ? _serviceErrorLogPath : _updateErrorLogPath;
    }

    private void AddActivity(ActivityTone tone, string message)
    {
        Activities.Insert(0, new ActivityEntry(tone, message));
        while (Activities.Count > 5)
        {
            Activities.RemoveAt(Activities.Count - 1);
        }

        _writeLog(message);
    }

    private const long ManagerLogRotationThresholdBytes = 1024 * 1024;

    private static void WriteManagerLog(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ManagerDataDirectory);
            RotateManagerLog(AppPaths.ManagerLogPath);
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
            File.AppendAllText(AppPaths.ManagerLogPath, line, new UTF8Encoding(false));
        }
        catch
        {
            // Logging must never block service management.
        }
    }

    private static void RotateManagerLog(string logPath)
    {
        var fileInfo = new FileInfo(logPath);
        if (fileInfo.Exists && fileInfo.Length >= ManagerLogRotationThresholdBytes)
        {
            File.Move(logPath, logPath + ".old", overwrite: true);
        }
    }

    private void HandleUnexpectedException(Exception exception)
    {
        var message = $"操作失败：{exception.Message}";
        SetServiceError(message, AppPaths.ManagerLogPath);
        AddActivity(ActivityTone.Error, message);
    }

    private bool CanRefresh() => !IsBusy;
    private bool CanStart() => !IsBusy && !NeedsConfiguration && CurrentServiceState == ServiceState.Stopped;
    private bool CanStop() => !IsBusy && (_lastProbe?.CanStop ?? false);
    private bool CanCheckUpdates() => !IsBusy && !_confirmingUpdate && !NeedsConfiguration && _updateCheckCancellation is null;
    private bool CanApplyUpdate() => !IsBusy && !_confirmingUpdate && _updateCheckCancellation is null && IsUpdateAvailable &&
        CurrentServiceState is ServiceState.Running or ServiceState.Stopped;
    private bool CanOpenWeb() => !IsBusy && CurrentServiceState == ServiceState.Running;
    private bool CanOpenLog() => !IsBusy && HasError;
    private bool CanOpenSettings() => !IsBusy && !_confirmingUpdate;

    private void NotifyCommandState()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        CheckUpdatesCommand.NotifyCanExecuteChanged();
        ApplyUpdateCommand.NotifyCanExecuteChanged();
        OpenWebCommand.NotifyCanExecuteChanged();
        OpenLogCommand.NotifyCanExecuteChanged();
        OpenSettingsCommand.NotifyCanExecuteChanged();
    }
}
