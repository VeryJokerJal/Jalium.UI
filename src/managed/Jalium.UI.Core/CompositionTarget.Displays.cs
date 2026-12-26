namespace Jalium.UI.Media;

public abstract partial class CompositionTarget
{
    // Only renderable windows register here, and unregister on hide/minimize/
    // close. A low-refresh window must not slow other visible windows down.
    private static readonly Dictionary<object, int> _windowRefreshRates =
        new(ReferenceEqualityComparer.Instance);

    internal static bool UpdateWindowRefreshRate(object window, int rate)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (rate < MinimumPlausibleRefreshRate || rate > MaximumPlausibleRefreshRate)
            return false;

        lock (_timerLock)
        {
            _windowRefreshRates[window] = rate;
            UpdateRegisteredRefreshRateLocked();
        }
        return true;
    }

    internal static void RemoveWindowRefreshRate(object window)
    {
        lock (_timerLock)
        {
            if (!_windowRefreshRates.Remove(window))
                return;

            UpdateRegisteredRefreshRateLocked();
            // The remaining screen can have the same Hz as the removed one.
            if (OperatingSystem.IsMacOS())
                NotifyMacOSFrameTimerDisplayChanged();
        }
    }

    private static void UpdateRegisteredRefreshRateLocked()
    {
        int fastest = 0;
        foreach (int rate in _windowRefreshRates.Values)
            fastest = Math.Max(fastest, rate);

        // Keep the last known rate while no surface exists. The visible-window
        // count stops the timer; the next visible window supplies its own rate.
        if (fastest != 0)
            UpdateRefreshRate(fastest);
    }
}
