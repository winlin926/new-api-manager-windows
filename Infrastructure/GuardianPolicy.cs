using NewApiManager.Wpf.Models;

namespace NewApiManager.Wpf.Infrastructure;

internal static class GuardianPolicy
{
    public static readonly TimeSpan IntentionalStopCooldown = TimeSpan.FromSeconds(15);

    public static bool ShouldRestart(
        ServiceState? previousState,
        ServiceState currentState,
        bool guardianEnabled,
        DateTime? lastIntentionalStopAt,
        DateTime now)
    {
        return guardianEnabled
            && previousState == ServiceState.Running
            && currentState == ServiceState.Stopped
            && (lastIntentionalStopAt is null
                || now - lastIntentionalStopAt.Value > IntentionalStopCooldown);
    }
}
