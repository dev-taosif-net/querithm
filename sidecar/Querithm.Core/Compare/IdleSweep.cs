namespace Querithm.Core.Compare;

/// <summary>
/// A periodic sweep of a service's kept state (H11: compares nobody closes). The timer holds its owner weakly, so a
/// service that is dropped (tests make many) lets its timer stop instead of being kept alive by it.
/// </summary>
internal static class IdleSweep
{
    /// <summary>How often a service looks for state idle past its limit.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromMinutes(1);

    public static Timer Start<T>(T owner, Action<T> sweep) where T : class
    {
        var weak = new WeakReference<T>(owner);
        Timer? timer = null;
        timer = new Timer(_ =>
        {
            if (!weak.TryGetTarget(out var o))
            {
                timer?.Dispose();
                return;
            }
            try { sweep(o); }
            catch { /* a sweep never takes the process down; the next one tries again */ }
        }, null, Period, Period);
        return timer;
    }
}
