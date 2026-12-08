namespace Querithm.Contract.Providers;

/// <summary>
/// The caller's own cancel, for provider code that issues several statements one after the other (Phase D7). Where the
/// driver's cancel breaks the connection (<see cref="EngineTraits.CancelsOnlyThroughProvider"/>, TiDB), Core hands provider
/// code a driver token that fires only seconds after the caller's cancel, and stops the running statement through the
/// provider instead — a stop that finds nothing running (between two statements) does nothing on TiDB. Code that runs
/// statements in a loop checks <see cref="ThrowIfRequested"/> before each, so a cancel between two of them ends the work at
/// once. Core sets it (an async-local value: it flows into the provider calls the setting method awaits) when it builds a
/// driver token; elsewhere it holds no token and the check does nothing.
/// </summary>
public static class CallerCancel
{
    static readonly AsyncLocal<CancellationToken> Current = new();

    /// <summary>The caller's token for the work in progress, or none.</summary>
    public static CancellationToken Token => Current.Value;

    /// <summary>Set by Core where it builds a driver token; flows into what the calling async method awaits next.</summary>
    public static void Set(CancellationToken ct) => Current.Value = ct;

    /// <summary>Throws <see cref="OperationCanceledException"/> when the caller cancelled: call before each further statement.</summary>
    public static void ThrowIfRequested() => Current.Value.ThrowIfCancellationRequested();
}
