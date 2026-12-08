namespace NewApiManager.Models;

internal enum UpdateCheckState
{
    Idle,
    Checking,
    Current,
    Available,
    Unavailable,
    Updating,
    Failed
}

internal enum UpdatePhase
{
    None,
    Checking,
    Downloading,
    Verifying,
    BackingUp,
    Stopping,
    Installing,
    Starting,
    HealthChecking,
    Succeeded,
    UpToDate,
    RolledBack,
    Failed
}

internal sealed record UpdateCheck(
    UpdateCheckState State,
    string CurrentVersion,
    string LatestVersion,
    string Detail,
    OfficialRelease? Release = null,
    bool AllowUnknownVersion = false);

internal sealed record UpdateProgress(
    UpdatePhase Phase,
    string StatusText,
    string CurrentVersion,
    string LatestVersion,
    bool IsTerminal,
    bool Succeeded,
    bool RolledBack,
    long DownloadedBytes = 0,
    long? TotalBytes = null,
    double BytesPerSecond = 0)
{
    public static UpdateProgress Initial(UpdateCheck check) => new(
        UpdatePhase.Checking,
        "正在准备更新",
        check.CurrentVersion,
        check.LatestVersion,
        false,
        false,
        false);
}
