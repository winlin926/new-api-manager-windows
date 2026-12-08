using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using NewApiManager.Commands;
using NewApiManager.Infrastructure;
using NewApiManager.Models;
using NewApiManager.Services;

namespace NewApiManager.ViewModels;

internal sealed record LogFileOption(string DisplayName, string FullPath);

internal sealed class MainViewModel : ObservableObject
{
    private const long ManagerLogRotationThresholdBytes = 1024 * 1024;
    private const int ActivityLimit = 8;

    private readonly NewApiService _service = new();
    private readonly NewApiUpdateService _updates;
    private readonly OfficialReleaseStore _releaseStore;
    private readonly Action<ManagerSettings> _saveSettings;
    private readonly Action<string> _writeLog;
    private readonly Action<ManagerSettings>? _applyPlatformSettings;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _updateCheckGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    private ServiceProbe? _lastProbe;
    private ServiceState? _lastObservedServiceState;
    private OfficialRelease? _lastRelease;
    private bool _releaseFresh;
    private bool _startupCheckStarted;
    private bool _confirmingUpdate;
    private bool _syncingSettingsFields;
    private CancellationTokenSource? _updateCheckCancellation;
    private int _updateCheckGeneration;
    private UpdatePhase _lastUpdatePhase;
    private DateTime? _lastIntentionalStopAt;

    private NavigationSection _selectedSection = NavigationSection.Overview;
    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private ServiceState _serviceState = ServiceState.Stopped;
    private UpdateCheckState _updateState = UpdateCheckState.Idle;
    private string _serviceStatus = "等待检查";
    private string _serviceDetail = "端口 3000 · 等待启动";
    private string _currentVersion = "未读取";
    private string _latestVersion = "尚无更新信息";
    private string _updateStatus = "尚未检查更新";
    private string _lastCheckText = "上次成功检查：尚无记录";
    private string _errorText = string.Empty;
    private string _errorLogPath = string.Empty;
    private string _serviceErrorText = string.Empty;
    private string _serviceErrorLogPath = string.Empty;
    private string _updateErrorText = string.Empty;
    private string _updateErrorLogPath = string.Empty;

    private string _pidDisplay = "—";
    private string _uptimeDisplay = "—";
    private string _memoryDisplay = "—";
    private string _copyUrlFeedback = "复制";

    private bool _isDownloadIndeterminate = true;
    private double _downloadProgressPercent;
    private string _updateProgressDetail = string.Empty;
    private string _backupSummaryText = "暂无历史备份";

    private LogSourceKind _selectedLogSource = LogSourceKind.ManagerLog;
    private LogFileOption? _selectedServiceLogFile;
    private string _logFilterText = string.Empty;
    private string _displayedLogText = string.Empty;
    private string _logSummaryText = string.Empty;
    private string _copyLogFeedback = "复制";

    private string _draftNewApiRoot = string.Empty;
    private string _draftServicePort = "3000";
    private string _draftProxyUrl = string.Empty;
    private string _draftValidationMessage = string.Empty;
    private bool _isDraftValid;
    private bool _hasUnsavedConnectionChanges;
    private string _connectionSavedNotice = string.Empty;

    private bool _settingGuardianEnabled;
    private bool _settingAutoStartService;
    private bool _settingLaunchAtStartup;
    private bool _settingStartMinimized;
    private bool _settingMinimizeToTray;
    private bool _settingEnableServiceFileLog;
    private ThemePreference _settingTheme = ThemePreference.System;

    public MainViewModel(
        NewApiUpdateService? updates = null,
        OfficialReleaseStore? releaseStore = null,
        Action<ManagerSettings>? saveSettings = null,
        Action<string>? writeLog = null,
        Action<ManagerSettings>? applyPlatformSettings = null)
    {
        _updates = updates ?? new NewApiUpdateService(_service);
        _releaseStore = releaseStore ?? new OfficialReleaseStore();
        _saveSettings = saveSettings ?? SettingsStore.Save;
        _writeLog = writeLog ?? WriteManagerLog;
        _applyPlatformSettings = applyPlatformSettings;
        _lastRelease = _releaseStore.Load();

        Activities.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasActivities));
        Backups.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasBackups));
            OnPropertyChanged(nameof(CanPruneBackups));
            PruneBackupsCommand?.NotifyCanExecuteChanged();
        };
        ServiceLogFiles.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasServiceLogFiles));
            OnPropertyChanged(nameof(HasMultipleServiceLogFiles));
        };

        var currentVersion = _updates.ReadCurrentVersion();
        if (!string.IsNullOrWhiteSpace(currentVersion))
        {
            CurrentVersion = currentVersion;
        }

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, CanRefresh, HandleUnexpectedException);
        StartCommand = new AsyncRelayCommand(StartAsync, CanStart, HandleUnexpectedException);
        StopCommand = new AsyncRelayCommand(StopAsync, CanStop, HandleUnexpectedException);
        RestartCommand = new AsyncRelayCommand(RestartAsync, CanRestart, HandleUnexpectedException);
        CheckUpdatesCommand = new AsyncRelayCommand(CheckUpdatesAsync, CanCheckUpdates, HandleUnexpectedException);
        ApplyUpdateCommand = new AsyncRelayCommand(ApplyUpdateAsync, CanApplyUpdate, HandleUnexpectedException);
        OpenWebCommand = new RelayCommand(OpenWeb, CanOpenWeb);
        CopyWebUrlCommand = new RelayCommand(CopyWebUrl);
        OpenLogCommand = new RelayCommand(OpenLog, CanOpenLog);
        OpenSettingsCommand = new RelayCommand(NavigateToSettings, CanOpenSettings);
        OpenInstallFolderCommand = new RelayCommand(OpenInstallFolder);

        NavigateCommand = new RelayCommand<NavigationSection>(section => SelectedSection = section);
        GoToSettingsCommand = new RelayCommand(() => SelectedSection = NavigationSection.Settings);
        GoToUpdatesCommand = new RelayCommand(() => SelectedSection = NavigationSection.Updates);
        GoToLogsCommand = new RelayCommand(() => SelectedSection = NavigationSection.Logs);

        RefreshLogsCommand = new RelayCommand(RefreshLogs);
        CopyLogsCommand = new RelayCommand(CopyLogs, () => !string.IsNullOrEmpty(DisplayedLogText));
        ClearManagerLogCommand = new RelayCommand(ClearManagerLog, () => SelectedLogSource == LogSourceKind.ManagerLog);
        OpenLogDirectoryCommand = new RelayCommand(OpenLogDirectory);
        EnableAndRestartServiceLogCommand = new AsyncRelayCommand(EnableAndRestartServiceLogAsync, CanEnableServiceLog, HandleUnexpectedException);

        RefreshBackupsCommand = new RelayCommand(RefreshBackups);
        OpenBackupFolderCommand = new RelayCommand(OpenBackupFolder);
        PruneBackupsCommand = new AsyncRelayCommand(PruneBackupsAsync, () => CanPruneBackups && !IsBusy, HandleUnexpectedException);

        BrowseRootCommand = new RelayCommand(BrowseNewApiRoot);
        SaveConnectionSettingsCommand = new AsyncRelayCommand(SaveConnectionSettingsAsync, CanSaveConnectionSettings, HandleUnexpectedException);

        SyncSettingsFieldsFromCurrent();
        PresentRelease();
        RefreshBackups();
    }

    public ObservableCollection<ActivityEntry> Activities { get; } = [];
    public ObservableCollection<BackupEntry> Backups { get; } = [];
    public ObservableCollection<LogFileOption> ServiceLogFiles { get; } = [];

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand StartCommand { get; }
    public AsyncRelayCommand StopCommand { get; }
    public AsyncRelayCommand RestartCommand { get; }
    public AsyncRelayCommand CheckUpdatesCommand { get; }
    public AsyncRelayCommand ApplyUpdateCommand { get; }
    public RelayCommand OpenWebCommand { get; }
    public RelayCommand CopyWebUrlCommand { get; }
    public RelayCommand OpenLogCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenInstallFolderCommand { get; }

    public RelayCommand<NavigationSection> NavigateCommand { get; }
    public RelayCommand GoToSettingsCommand { get; }
    public RelayCommand GoToUpdatesCommand { get; }
    public RelayCommand GoToLogsCommand { get; }

    public RelayCommand RefreshLogsCommand { get; }
    public RelayCommand CopyLogsCommand { get; }
    public RelayCommand ClearManagerLogCommand { get; }
    public RelayCommand OpenLogDirectoryCommand { get; }
    public AsyncRelayCommand EnableAndRestartServiceLogCommand { get; }

    public RelayCommand RefreshBackupsCommand { get; }
    public RelayCommand OpenBackupFolderCommand { get; }
    public AsyncRelayCommand PruneBackupsCommand { get; }

    public RelayCommand BrowseRootCommand { get; }
    public AsyncRelayCommand SaveConnectionSettingsCommand { get; }

    public Func<string, string, Task<bool>>? ConfirmUpdate { get; set; }
    public Func<string, string, Task<bool>>? ConfirmStop { get; set; }
    public Func<string, string?>? PickFolder { get; set; }
    public Action<string>? CopyToClipboard { get; set; }
    public Action? OpenSettings { get; set; }

    public ManagerSettings CurrentSettings => AppPaths.Settings;
    public bool NeedsConfiguration => !AppPaths.IsConfigured;
    public string BrowserUrlDisplay => AppPaths.BrowserUrl.TrimEnd('/');
    public string NewApiRootDisplay => AppPaths.Root;
    public string ListenEndpointDisplay => $"localhost:{AppPaths.ServicePort}";
    public string GuardianStatusDisplay => AppPaths.Settings.GuardianEnabled ? "守护已开启" : "守护已关闭";
    public string SidebarFooterEndpoint => CurrentServiceState == ServiceState.Running
        ? $"运行中 · :{AppPaths.ServicePort}"
        : ServiceStatus;

    public NavigationSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value))
            {
                OnPropertyChanged(nameof(SectionTitle));
                if (value == NavigationSection.Logs)
                {
                    RefreshLogs();
                }
                else if (value == NavigationSection.Updates)
                {
                    RefreshBackups();
                }
                else if (value == NavigationSection.Settings)
                {
                    ConnectionSavedNotice = string.Empty;
                }
            }
        }
    }

    public string SectionTitle => SelectedSection switch
    {
        NavigationSection.Overview => "概览",
        NavigationSection.Logs => "日志",
        NavigationSection.Updates => "更新",
        NavigationSection.Settings => "设置",
        _ => "New API"
    };

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(ActiveServiceSubtitle));
                NotifyCommandState();
            }
        }
    }

    public string BusyMessage
    {
        get => _busyMessage;
        private set
        {
            if (SetProperty(ref _busyMessage, value))
            {
                OnPropertyChanged(nameof(ActiveServiceSubtitle));
            }
        }
    }

    public string ActiveServiceSubtitle => IsBusy && !string.IsNullOrWhiteSpace(BusyMessage)
        ? BusyMessage
        : ServiceDetail;

    public ServiceState CurrentServiceState
    {
        get => _serviceState;
        private set
        {
            if (SetProperty(ref _serviceState, value))
            {
                OnPropertyChanged(nameof(IsServiceRunning));
                OnPropertyChanged(nameof(SidebarFooterEndpoint));
                NotifyCommandState();
            }
        }
    }

    public bool IsServiceRunning => CurrentServiceState == ServiceState.Running;

    public UpdateCheckState UpdateState
    {
        get => _updateState;
        private set
        {
            if (SetProperty(ref _updateState, value))
            {
                OnPropertyChanged(nameof(IsUpdateAvailable));
                OnPropertyChanged(nameof(IsUpdating));
                NotifyCommandState();
            }
        }
    }

    public bool IsUpdating => UpdateState == UpdateCheckState.Updating;

    public string ServiceStatus
    {
        get => _serviceStatus;
        private set
        {
            if (SetProperty(ref _serviceStatus, value))
            {
                OnPropertyChanged(nameof(SidebarFooterEndpoint));
            }
        }
    }

    public string ServiceDetail
    {
        get => _serviceDetail;
        private set
        {
            if (SetProperty(ref _serviceDetail, value))
            {
                OnPropertyChanged(nameof(ActiveServiceSubtitle));
            }
        }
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

    public string PidDisplay
    {
        get => _pidDisplay;
        private set => SetProperty(ref _pidDisplay, value);
    }

    public string UptimeDisplay
    {
        get => _uptimeDisplay;
        private set => SetProperty(ref _uptimeDisplay, value);
    }

    public string MemoryDisplay
    {
        get => _memoryDisplay;
        private set => SetProperty(ref _memoryDisplay, value);
    }

    public string CopyUrlFeedback
    {
        get => _copyUrlFeedback;
        private set => SetProperty(ref _copyUrlFeedback, value);
    }

    public bool HasMultipleServiceLogFiles => ServiceLogFiles.Count > 1;

    public bool IsDownloadIndeterminate
    {
        get => _isDownloadIndeterminate;
        private set => SetProperty(ref _isDownloadIndeterminate, value);
    }

    public double DownloadProgressPercent
    {
        get => _downloadProgressPercent;
        private set => SetProperty(ref _downloadProgressPercent, value);
    }

    public string UpdateProgressDetail
    {
        get => _updateProgressDetail;
        private set => SetProperty(ref _updateProgressDetail, value);
    }

    public string BackupSummaryText
    {
        get => _backupSummaryText;
        private set => SetProperty(ref _backupSummaryText, value);
    }

    public bool HasBackups => Backups.Count > 0;
    public bool CanPruneBackups => Backups.Count(entry => !entry.HasPreservedMigratedDatabase) > 2;

    public LogSourceKind SelectedLogSource
    {
        get => _selectedLogSource;
        set
        {
            if (SetProperty(ref _selectedLogSource, value))
            {
                OnPropertyChanged(nameof(IsServiceLogSelected));
                OnPropertyChanged(nameof(IsManagerLogSelected));
                OnPropertyChanged(nameof(ShowServiceLogEmptyState));
                ClearManagerLogCommand.NotifyCanExecuteChanged();
                RefreshLogs();
            }
        }
    }

    public bool IsServiceLogSelected => SelectedLogSource == LogSourceKind.ServiceLog;
    public bool IsManagerLogSelected => SelectedLogSource == LogSourceKind.ManagerLog;
    public bool HasServiceLogFiles => ServiceLogFiles.Count > 0;
    public bool ShowServiceLogEmptyState => IsServiceLogSelected && !HasServiceLogFiles;

    public LogFileOption? SelectedServiceLogFile
    {
        get => _selectedServiceLogFile;
        set
        {
            if (SetProperty(ref _selectedServiceLogFile, value) && IsServiceLogSelected)
            {
                LoadSelectedLogContent();
            }
        }
    }

    public string LogFilterText
    {
        get => _logFilterText;
        set
        {
            if (SetProperty(ref _logFilterText, value))
            {
                LoadSelectedLogContent();
            }
        }
    }

    public string DisplayedLogText
    {
        get => _displayedLogText;
        private set
        {
            if (SetProperty(ref _displayedLogText, value))
            {
                CopyLogsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string LogSummaryText
    {
        get => _logSummaryText;
        private set => SetProperty(ref _logSummaryText, value);
    }

    public string CopyLogFeedback
    {
        get => _copyLogFeedback;
        private set => SetProperty(ref _copyLogFeedback, value);
    }

    public string DraftNewApiRoot
    {
        get => _draftNewApiRoot;
        set
        {
            if (SetProperty(ref _draftNewApiRoot, value) && !_syncingSettingsFields)
            {
                ConnectionSavedNotice = string.Empty;
                ValidateConnectionDraft();
            }
        }
    }

    public string DraftServicePort
    {
        get => _draftServicePort;
        set
        {
            if (SetProperty(ref _draftServicePort, value) && !_syncingSettingsFields)
            {
                ConnectionSavedNotice = string.Empty;
                ValidateConnectionDraft();
            }
        }
    }

    public string DraftProxyUrl
    {
        get => _draftProxyUrl;
        set
        {
            if (SetProperty(ref _draftProxyUrl, value) && !_syncingSettingsFields)
            {
                ConnectionSavedNotice = string.Empty;
                ValidateConnectionDraft();
            }
        }
    }

    public string DraftValidationMessage
    {
        get => _draftValidationMessage;
        private set => SetProperty(ref _draftValidationMessage, value);
    }

    public bool IsDraftValid
    {
        get => _isDraftValid;
        private set
        {
            if (SetProperty(ref _isDraftValid, value))
            {
                OnPropertyChanged(nameof(ShowConnectionFooter));
                SaveConnectionSettingsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasUnsavedConnectionChanges
    {
        get => _hasUnsavedConnectionChanges;
        private set
        {
            if (SetProperty(ref _hasUnsavedConnectionChanges, value))
            {
                OnPropertyChanged(nameof(ShowConnectionFooter));
                SaveConnectionSettingsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool ShowConnectionFooter => HasUnsavedConnectionChanges || !IsDraftValid;

    public string ConnectionSavedNotice
    {
        get => _connectionSavedNotice;
        private set => SetProperty(ref _connectionSavedNotice, value);
    }

    public bool SettingGuardianEnabled
    {
        get => _settingGuardianEnabled;
        set
        {
            if (SetProperty(ref _settingGuardianEnabled, value) && !_syncingSettingsFields)
            {
                SaveImmediatePreference(settings => settings.GuardianEnabled = value,
                    value ? "已开启服务异常自动拉起" : "已关闭服务异常自动拉起");
                OnPropertyChanged(nameof(GuardianStatusDisplay));
            }
        }
    }

    public bool SettingAutoStartService
    {
        get => _settingAutoStartService;
        set
        {
            if (SetProperty(ref _settingAutoStartService, value) && !_syncingSettingsFields)
            {
                SaveImmediatePreference(settings => settings.AutoStartService = value,
                    value ? "已开启启动管理器时自动运行服务" : "已关闭启动管理器时自动运行服务");
            }
        }
    }

    public bool SettingLaunchAtStartup
    {
        get => _settingLaunchAtStartup;
        set
        {
            if (SetProperty(ref _settingLaunchAtStartup, value) && !_syncingSettingsFields)
            {
                SaveImmediatePreference(settings => settings.LaunchAtStartup = value,
                    value ? "已开启 Windows 开机自启" : "已关闭 Windows 开机自启");
            }
        }
    }

    public bool SettingStartMinimized
    {
        get => _settingStartMinimized;
        set
        {
            if (SetProperty(ref _settingStartMinimized, value) && !_syncingSettingsFields)
            {
                SaveImmediatePreference(settings => settings.StartMinimized = value,
                    value ? "已开启开机自启静默驻留托盘" : "已关闭开机自启静默驻留托盘");
            }
        }
    }

    public bool SettingMinimizeToTray
    {
        get => _settingMinimizeToTray;
        set
        {
            if (SetProperty(ref _settingMinimizeToTray, value) && !_syncingSettingsFields)
            {
                SaveImmediatePreference(settings => settings.MinimizeToTray = value,
                    value ? "已开启关闭窗口隐藏到系统托盘" : "已关闭窗口托盘最小化");
            }
        }
    }

    public bool SettingEnableServiceFileLog
    {
        get => _settingEnableServiceFileLog;
        set
        {
            if (SetProperty(ref _settingEnableServiceFileLog, value) && !_syncingSettingsFields)
            {
                SaveImmediatePreference(settings => settings.EnableServiceFileLog = value,
                    value ? "已开启 New API 文件日志（下次启动生效）" : "已关闭 New API 文件日志");
            }
        }
    }

    public ThemePreference SettingTheme
    {
        get => _settingTheme;
        set
        {
            if (SetProperty(ref _settingTheme, value) && !_syncingSettingsFields)
            {
                SaveImmediatePreference(settings => settings.Theme = value, null);
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasActivities => Activities.Count > 0;
    public bool IsUpdateAvailable => _lastRelease is not null &&
        (!OfficialRelease.IsValidTag(CurrentVersion) ||
         SemanticVersionComparer.Compare(_lastRelease.TagName, CurrentVersion) > 0);
    public string ReleaseVersionLabel => _releaseFresh ? "官方最新版本" : "上次获取版本";
    public string InstallButtonText => _lastRelease is null
        ? "执行更新"
        : $"安装 {_lastRelease.TagName}{(_releaseFresh ? string.Empty : "（上次获取）")}";

    public async Task InitializeAsync()
    {
        AddActivity(ActivityTone.Info, "管理器已启动");
        if (NeedsConfiguration)
        {
            SetServiceError("未找到 new-api.exe，请先在设置中选择 New API 安装目录。", AppPaths.ManagerLogPath, writeLog: false);
            AddActivity(ActivityTone.Warning, "需要选择 New API 安装目录");
            SelectedSection = NavigationSection.Settings;
            return;
        }

        await RefreshAsync();
        RefreshBackups();

        if (LogReaderService.ListServiceLogFiles(AppPaths.ServiceLogDirectory).Count > 0)
        {
            _selectedLogSource = LogSourceKind.ServiceLog;
            OnPropertyChanged(nameof(SelectedLogSource));
            OnPropertyChanged(nameof(IsServiceLogSelected));
            OnPropertyChanged(nameof(IsManagerLogSelected));
        }

        if (!NeedsConfiguration && AppPaths.Settings.AutoStartService && CurrentServiceState == ServiceState.Stopped)
        {
            AddActivity(ActivityTone.Info, "已按配置自动启动 New API 服务");
            await StartAsync();
        }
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
        _applyPlatformSettings?.Invoke(normalized);
        SyncSettingsFieldsFromCurrent();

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
        OnPropertyChanged(nameof(ListenEndpointDisplay));
        OnPropertyChanged(nameof(GuardianStatusDisplay));
        ClearServiceError();
        ClearUpdateError();
        AddActivity(ActivityTone.Info, rootChanged ? $"已切换 New API 安装目录：{AppPaths.Root}" : "已保存设置");
        NotifyCommandState();
        RefreshBackups();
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

        if (SelectedSection == NavigationSection.Logs)
        {
            RefreshLogs();
        }

        if (needsGuardianRestart)
        {
            await RestartAfterUnexpectedExitAsync();
        }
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

    public void RefreshBackups()
    {
        var items = BackupCatalog.ListBackups(AppPaths.BackupDirectory);
        Backups.Clear();
        long totalBytes = 0;
        foreach (var item in items)
        {
            Backups.Add(item);
            totalBytes += item.TotalSizeBytes;
        }

        BackupSummaryText = items.Count == 0
            ? "暂无历史备份（首次执行官方更新时将自动创建）"
            : $"共 {items.Count} 份备份 · 占用 {BackupEntry.FormatBytes(totalBytes)}";
        OnPropertyChanged(nameof(HasBackups));
        OnPropertyChanged(nameof(CanPruneBackups));
        PruneBackupsCommand.NotifyCanExecuteChanged();
    }

    public void RefreshLogs()
    {
        var files = LogReaderService.ListServiceLogFiles(AppPaths.ServiceLogDirectory);
        var previousPath = SelectedServiceLogFile?.FullPath;
        ServiceLogFiles.Clear();
        foreach (var file in files)
        {
            ServiceLogFiles.Add(new LogFileOption(Path.GetFileName(file), file));
        }

        if (ServiceLogFiles.Count > 0)
        {
            _selectedServiceLogFile = ServiceLogFiles.FirstOrDefault(item =>
                AppPaths.PathsEqual(item.FullPath, previousPath)) ?? ServiceLogFiles[0];
        }
        else
        {
            _selectedServiceLogFile = null;
        }

        OnPropertyChanged(nameof(SelectedServiceLogFile));
        OnPropertyChanged(nameof(HasServiceLogFiles));
        OnPropertyChanged(nameof(ShowServiceLogEmptyState));
        LoadSelectedLogContent();
    }

    private void LoadSelectedLogContent()
    {
        var targetPath = SelectedLogSource == LogSourceKind.ServiceLog
            ? SelectedServiceLogFile?.FullPath
            : AppPaths.ManagerLogPath;

        if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
        {
            DisplayedLogText = string.Empty;
            LogSummaryText = SelectedLogSource == LogSourceKind.ServiceLog
                ? $"目录 {AppPaths.ServiceLogDirectory} 中尚无 .log 文件"
                : "尚无管理器日志记录";
            return;
        }

        var lines = LogReaderService.ReadTail(targetPath, maxLines: 500);
        var filter = LogFilterText.Trim();
        var filtered = string.IsNullOrEmpty(filter)
            ? lines
            : lines.Where(line => line.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        DisplayedLogText = string.Join(Environment.NewLine, filtered);
        LogSummaryText = string.IsNullOrEmpty(filter)
            ? $"{Path.GetFileName(targetPath)} · 最近 {filtered.Count} 行"
            : $"{Path.GetFileName(targetPath)} · 匹配 {filtered.Count} / {lines.Count} 行";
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
        var accepted = ConfirmStop is not null && await ConfirmStop(
            "停止会立即终止唯一匹配当前设置目录的 New API 进程及其子进程，正在进行的请求可能中断。是否继续？",
            "确认停止服务");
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

    private async Task RestartAsync()
    {
        await RunOperationAsync("正在重启服务", async cancellationToken =>
        {
            _lastIntentionalStopAt = DateTime.UtcNow;
            var result = await _service.RestartAsync(cancellationToken);
            if (result.Probe is not null)
            {
                ApplyProbe(result.Probe, recordTransition: false);
            }

            if (result.Succeeded)
            {
                ClearServiceError();
                AddActivity(ActivityTone.Success, "服务已重启并通过健康检查");
            }
            else
            {
                SetServiceError(result.Message, AppPaths.ManagerLogPath);
                AddActivity(ActivityTone.Error, result.Message);
            }
        });
    }

    private void PresentRelease(bool unavailable = false)
    {
        var current = _updates.ReadCurrentVersion();
        CurrentVersion = string.IsNullOrWhiteSpace(current) ? "未读取" : current;
        LatestVersion = _lastRelease?.TagName ?? "尚无更新信息";
        LastCheckText = _lastRelease is null
            ? "上次成功检查：尚无记录"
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
            accepted = ConfirmUpdate is not null && await ConfirmUpdate(message, "确认更新");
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
            IsDownloadIndeterminate = true;
            DownloadProgressPercent = 0;
            UpdateProgressDetail = "正在连接官方发布源…";
            _lastUpdatePhase = UpdatePhase.None;

            var reporter = new Progress<UpdateProgress>(ApplyUpdateProgress);
            var check = new UpdateCheck(
                UpdateCheckState.Available,
                currentVersion,
                release.TagName,
                message,
                release,
                AllowUnknownVersion: unknownVersion);
            var finalProgress = await _updates.RunUpdaterAsync(check, reporter, cancellationToken);
            var probe = await _service.ProbeAsync(cancellationToken);
            ApplyProbe(probe, recordTransition: false);
            RefreshBackups();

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
        UpdateProgressTelemetry(progress);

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

    private void UpdateProgressTelemetry(UpdateProgress progress)
    {
        if (progress.Phase == UpdatePhase.Downloading)
        {
            if (progress.TotalBytes is > 0)
            {
                IsDownloadIndeterminate = false;
                var percent = Math.Clamp(progress.DownloadedBytes * 100d / progress.TotalBytes.Value, 0, 100);
                DownloadProgressPercent = percent;
                var speedText = progress.BytesPerSecond >= 1024
                    ? $" · {BackupEntry.FormatBytes((long)progress.BytesPerSecond)}/s"
                    : string.Empty;
                UpdateProgressDetail =
                    $"{BackupEntry.FormatBytes(progress.DownloadedBytes)} / {BackupEntry.FormatBytes(progress.TotalBytes.Value)} ({percent:0}%){speedText}";
            }
            else if (progress.DownloadedBytes > 0)
            {
                IsDownloadIndeterminate = true;
                UpdateProgressDetail = $"已下载 {BackupEntry.FormatBytes(progress.DownloadedBytes)}";
            }
            else
            {
                IsDownloadIndeterminate = true;
                UpdateProgressDetail = "正在建立下载连接…";
            }

            return;
        }

        if (progress.IsTerminal)
        {
            IsDownloadIndeterminate = false;
            DownloadProgressPercent = progress.Succeeded ? 100 : 0;
            UpdateProgressDetail = string.Empty;
            return;
        }

        IsDownloadIndeterminate = true;
        UpdateProgressDetail = progress.StatusText;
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

        UpdateRuntimeTelemetry(probe);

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

    private void UpdateRuntimeTelemetry(ServiceProbe probe)
    {
        if (probe.ManagedProcessFound && probe.ManagedProcessId.HasValue)
        {
            PidDisplay = probe.ManagedProcessId.Value.ToString();
            UptimeDisplay = probe.ProcessStartedAt.HasValue
                ? FormatUptime(DateTimeOffset.Now - probe.ProcessStartedAt.Value)
                : "—";
            MemoryDisplay = probe.WorkingSetBytes.HasValue
                ? BackupEntry.FormatBytes(probe.WorkingSetBytes.Value)
                : "—";
            return;
        }

        PidDisplay = "—";
        UptimeDisplay = "—";
        MemoryDisplay = "—";
    }

    private static string FormatUptime(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        if (duration.TotalDays >= 1)
        {
            return $"{(int)duration.TotalDays}天 {duration.Hours:D2}:{duration.Minutes:D2}";
        }

        return $"{(int)duration.TotalHours:D2}:{duration.Minutes:D2}:{duration.Seconds:D2}";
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

    private void SyncSettingsFieldsFromCurrent()
    {
        var current = AppPaths.Settings;
        _syncingSettingsFields = true;
        try
        {
            DraftNewApiRoot = current.NewApiRoot;
            DraftServicePort = current.ServicePort.ToString();
            DraftProxyUrl = current.ProxyUrl ?? string.Empty;
            SettingGuardianEnabled = current.GuardianEnabled;
            SettingAutoStartService = current.AutoStartService;
            SettingLaunchAtStartup = current.LaunchAtStartup;
            SettingStartMinimized = current.StartMinimized;
            SettingMinimizeToTray = current.MinimizeToTray;
            SettingEnableServiceFileLog = current.EnableServiceFileLog;
            SettingTheme = current.Theme;
        }
        finally
        {
            _syncingSettingsFields = false;
        }

        ValidateConnectionDraft();
    }

    private void ValidateConnectionDraft()
    {
        var current = AppPaths.Settings;
        var root = DraftNewApiRoot.Trim();
        var proxy = DraftProxyUrl.Trim();
        var portValid = int.TryParse(DraftServicePort.Trim(), out var port) && port is >= 1 and <= 65535;
        var rootValid = !string.IsNullOrWhiteSpace(root) && Directory.Exists(root) && File.Exists(Path.Combine(root, "new-api.exe"));
        var proxyValid = string.IsNullOrWhiteSpace(proxy) ||
            (Uri.TryCreate(proxy, UriKind.Absolute, out var proxyUri) && proxyUri.Scheme is "http" or "https");

        if (!rootValid)
        {
            IsDraftValid = false;
            DraftValidationMessage = "请选择实际包含 new-api.exe 的安装目录。";
        }
        else if (!portValid)
        {
            IsDraftValid = false;
            DraftValidationMessage = "服务端口必须在 1 到 65535 之间。";
        }
        else if (!proxyValid)
        {
            IsDraftValid = false;
            DraftValidationMessage = "代理地址必须以 http:// 或 https:// 开头，或保持留空。";
        }
        else
        {
            IsDraftValid = true;
            DraftValidationMessage = $"已识别 {Path.Combine(root, "new-api.exe")}";
        }

        var normalizedProxy = string.IsNullOrWhiteSpace(proxy) ? null : proxy;
        HasUnsavedConnectionChanges =
            !AppPaths.PathsEqual(root, current.NewApiRoot) ||
            !portValid ||
            port != current.ServicePort ||
            !string.Equals(normalizedProxy, current.ProxyUrl, StringComparison.Ordinal);
    }

    private void BrowseNewApiRoot()
    {
        var initial = Directory.Exists(DraftNewApiRoot.Trim())
            ? DraftNewApiRoot.Trim()
            : AppContext.BaseDirectory;
        var picked = PickFolder?.Invoke(initial);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            DraftNewApiRoot = picked;
        }
    }

    private async Task SaveConnectionSettingsAsync()
    {
        ValidateConnectionDraft();
        if (!IsDraftValid)
        {
            return;
        }

        var next = AppPaths.Settings;
        next.NewApiRoot = DraftNewApiRoot.Trim();
        next.ServicePort = int.Parse(DraftServicePort.Trim());
        var proxy = DraftProxyUrl.Trim();
        next.ProxyUrl = string.IsNullOrWhiteSpace(proxy) ? null : proxy;

        await ApplySettingsAsync(next);
        ConnectionSavedNotice = "连接设置已保存";
        await CheckUpdatesOnStartupAsync();
    }

    private void SaveImmediatePreference(Action<ManagerSettings> mutate, string? activityMessage)
    {
        var updated = AppPaths.Settings;
        mutate(updated);
        var normalized = ManagerSettings.Normalize(updated, AppContext.BaseDirectory);
        AppPaths.Configure(normalized);
        _saveSettings(normalized);
        _applyPlatformSettings?.Invoke(normalized);
        OnPropertyChanged(nameof(CurrentSettings));
        if (!string.IsNullOrWhiteSpace(activityMessage))
        {
            AddActivity(ActivityTone.Info, activityMessage);
        }
    }

    private async Task PruneBackupsAsync()
    {
        var deleted = BackupCatalog.PruneOldBackups(AppPaths.BackupDirectory, keepCount: 2);
        RefreshBackups();
        if (deleted > 0)
        {
            AddActivity(ActivityTone.Success, $"已清理 {deleted} 份历史旧备份");
        }

        await Task.CompletedTask;
    }

    private async Task EnableAndRestartServiceLogAsync()
    {
        SettingEnableServiceFileLog = true;
        if (CurrentServiceState == ServiceState.Running)
        {
            await RestartAsync();
        }
        else if (CurrentServiceState == ServiceState.Stopped && !NeedsConfiguration)
        {
            await StartAsync();
        }

        RefreshLogs();
    }

    private void NavigateToSettings()
    {
        if (OpenSettings is not null)
        {
            OpenSettings();
            return;
        }

        SelectedSection = NavigationSection.Settings;
    }

    private void OpenWeb()
    {
        OpenShellTarget(AppPaths.BrowserUrl, "无法打开本地网页");
    }

    private async void CopyWebUrl()
    {
        try
        {
            CopyToClipboard?.Invoke(BrowserUrlDisplay);
            CopyUrlFeedback = "已复制";
            await Task.Delay(1600);
            CopyUrlFeedback = "复制";
        }
        catch
        {
            CopyUrlFeedback = "复制";
        }
    }

    private async void CopyLogs()
    {
        if (string.IsNullOrEmpty(DisplayedLogText))
        {
            return;
        }

        try
        {
            CopyToClipboard?.Invoke(DisplayedLogText);
            CopyLogFeedback = "已复制";
            await Task.Delay(1600);
            CopyLogFeedback = "复制";
        }
        catch
        {
            CopyLogFeedback = "复制";
        }
    }

    private void ClearManagerLog()
    {
        try
        {
            if (File.Exists(AppPaths.ManagerLogPath))
            {
                File.WriteAllText(AppPaths.ManagerLogPath, string.Empty, new UTF8Encoding(false));
            }

            RefreshLogs();
        }
        catch (Exception exception)
        {
            SetServiceError($"无法清空管理器日志：{exception.Message}", AppPaths.ManagerLogPath);
        }
    }

    private void OpenInstallFolder()
    {
        var target = Directory.Exists(AppPaths.Root) ? AppPaths.Root : AppContext.BaseDirectory;
        OpenShellTarget(target, "无法打开安装目录");
    }

    private void OpenBackupFolder()
    {
        var target = Directory.Exists(AppPaths.BackupDirectory)
            ? AppPaths.BackupDirectory
            : AppPaths.Root;
        OpenShellTarget(target, "无法打开备份目录");
    }

    private void OpenLogDirectory()
    {
        var target = SelectedLogSource == LogSourceKind.ServiceLog
            ? (Directory.Exists(AppPaths.ServiceLogDirectory) ? AppPaths.ServiceLogDirectory : AppPaths.Root)
            : AppPaths.ManagerDataDirectory;
        Directory.CreateDirectory(target);
        OpenShellTarget(target, "无法打开日志目录");
    }

    private void OpenLog()
    {
        var target = _errorLogPath;
        if (string.IsNullOrWhiteSpace(target))
        {
            SelectedSection = NavigationSection.Logs;
            return;
        }

        if (!File.Exists(target) && !Directory.Exists(target))
        {
            target = Path.GetDirectoryName(target) ?? AppPaths.ManagerDataDirectory;
        }

        OpenShellTarget(target, "无法打开日志位置");
    }

    private void OpenShellTarget(string target, string errorPrefix)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            SetServiceError($"{errorPrefix}：{exception.Message}", AppPaths.ManagerLogPath);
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
        while (Activities.Count > ActivityLimit)
        {
            Activities.RemoveAt(Activities.Count - 1);
        }

        _writeLog(message);
    }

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
    private bool CanRestart() => !IsBusy && !NeedsConfiguration && (_lastProbe?.CanStop ?? false);
    private bool CanCheckUpdates() => !IsBusy && !_confirmingUpdate && !NeedsConfiguration && _updateCheckCancellation is null;
    private bool CanApplyUpdate() => !IsBusy && !_confirmingUpdate && _updateCheckCancellation is null && IsUpdateAvailable &&
        CurrentServiceState is ServiceState.Running or ServiceState.Stopped;
    private bool CanOpenWeb() => !IsBusy && CurrentServiceState == ServiceState.Running;
    private bool CanOpenLog() => !IsBusy && HasError;
    private bool CanOpenSettings() => !IsBusy && !_confirmingUpdate;
    private bool CanSaveConnectionSettings() => !IsBusy && IsDraftValid && HasUnsavedConnectionChanges;
    private bool CanEnableServiceLog() => !IsBusy && !NeedsConfiguration;

    private void NotifyCommandState()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
        CheckUpdatesCommand.NotifyCanExecuteChanged();
        ApplyUpdateCommand.NotifyCanExecuteChanged();
        OpenWebCommand.NotifyCanExecuteChanged();
        OpenLogCommand.NotifyCanExecuteChanged();
        OpenSettingsCommand.NotifyCanExecuteChanged();
        SaveConnectionSettingsCommand.NotifyCanExecuteChanged();
        PruneBackupsCommand.NotifyCanExecuteChanged();
        EnableAndRestartServiceLogCommand.NotifyCanExecuteChanged();
    }
}
