namespace WinSight.App.Services;

internal readonly record struct TrayIconRegistrationResult(bool Succeeded, int Attempts, int LastWin32Error);

internal static class TrayIconRegistration
{
    internal static readonly int[] DefaultInitialBackoffMs = [100, 250];
    internal static readonly int[] DefaultDeferredBackoffMs = [2000, 5000, 10000, 30000];

    /// <summary>
    /// Attempts to register the tray icon with bounded backoff, deleting any stale shell entry between attempts.
    /// </summary>
    internal static TrayIconRegistrationResult TryAddWithBackoff(
        Func<bool> addIcon,
        Action? deleteStaleIcon,
        Func<int> getLastError,
        Action<int> sleep,
        IReadOnlyList<int>? backoffMs = null)
    {
        var delays = backoffMs ?? DefaultInitialBackoffMs;
        var lastError = 0;

        for (var attempt = 0; attempt <= delays.Count; attempt++)
        {
            if (attempt > 0)
            {
                deleteStaleIcon?.Invoke();
            }

            if (addIcon())
            {
                return new TrayIconRegistrationResult(true, attempt + 1, 0);
            }

            lastError = getLastError();
            if (attempt < delays.Count && delays[attempt] > 0)
            {
                sleep(delays[attempt]);
            }
        }

        return new TrayIconRegistrationResult(false, delays.Count + 1, lastError);
    }
}
