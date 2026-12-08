namespace NewApiManager.Models;

internal enum ServiceState
{
    Stopped,
    Starting,
    Running,
    CheckFailed
}

internal sealed record ServiceProbe(
    ServiceState State,
    bool ProcessCheckSucceeded,
    bool ManagedProcessFound,
    int ManagedProcessCount,
    int? ManagedProcessId,
    int ForeignSameNameCount,
    bool PortListening,
    bool HttpRequestCompleted,
    bool HttpHealthy,
    int? HttpStatusCode,
    string? ErrorMessage,
    DateTimeOffset? ProcessStartedAt = null,
    long? WorkingSetBytes = null)
{
    public bool CanStop => ProcessCheckSucceeded && ManagedProcessCount == 1 && ManagedProcessId.HasValue;
}

internal sealed record OperationResult(bool Succeeded, string Message, ServiceProbe? Probe = null);
