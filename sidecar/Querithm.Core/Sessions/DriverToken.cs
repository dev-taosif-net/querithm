using System.Data.Common;
using Querithm.Contract.Providers;

namespace Querithm.Core.Sessions;

/// <summary>
/// The token Querithm gives a driver call on <c>connection</c> (Phase D7). For a provider whose driver cancel breaks the
/// connection (<see cref="EngineTraits.CancelsOnlyThroughProvider"/>: TiDB, where MySqlConnector's cancel ends with a
/// statement TiDB cannot parse), the caller's cancel first stops whatever the connection runs through the provider
/// (<see cref="IDbProvider.Cancel"/>: TiDB's KILL QUERY on a side connection), and reaches the driver only
/// <see cref="Delay"/> later — the fallback for a KILL that did not land, which then closes the connection as before.
/// Every other provider gets the caller's token unchanged. Dispose when the driver work on the connection ends: a KILL
/// still in flight is waited for (bounded by the provider's own timeouts), so it can never reach the connection's next user.
/// </summary>
public sealed class DriverToken : IDisposable
{
    /// <summary>How long the driver's own cancel waits behind the provider's (ExecutionService.DriverCancelDelay for a run).</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(4);

    readonly CancellationTokenSource? _late;
    readonly CancellationTokenRegistration _stop, _fallback;
    readonly CancellationToken _caller;

    public CancellationToken Token { get; }

    DriverToken(CancellationToken token) => Token = _caller = token;

    DriverToken(IDbProvider provider, DbConnection connection, CancellationToken ct, TimeSpan delay, bool stop)
    {
        _caller = ct;
        _late = new CancellationTokenSource();
        Token = _late.Token;
        // Registered first, so it runs last: the fallback is armed before the KILL's round trip (callbacks run newest first).
        if (stop && !ct.IsCancellationRequested) _stop = ct.Register(() =>
        {
            try
            {
                using var cmd = connection.CreateCommand();
                provider.Cancel(cmd); // a connection-wide stop: TiDB's KILL QUERY names the connection, not the command
            }
            catch { /* the fallback below still ends the call */ }
        });
        var late = _late;
        _fallback = ct.Register(() =>
        {
            try { late.CancelAfter(delay); }
            catch (ObjectDisposedException) { /* the work ended meanwhile */ }
        });
        // Cancelled between the check in For and the registrations: nothing runs yet, so the driver may refuse at once.
        if (ct.IsCancellationRequested) _late.Cancel();
    }

    /// <summary>
    /// The driver token for work on <paramref name="connection"/> under <paramref name="ct"/>. A token already cancelled is
    /// passed on as it is: the driver refuses to start a command then, before anything reaches the server.
    /// <paramref name="stopThroughProvider"/> false: the caller stops its running command itself (a run's Cancel stops
    /// <c>Execution.CurrentCommand</c>), so a second, connection-wide stop is not sent — it could reach the undo that follows.
    /// The stop reaches whatever the connection runs while this is alive: dispose it before a COMMIT or an undo a cancel
    /// must not reach, and check <paramref name="ct"/> before each statement of multi-statement work (a stop that finds
    /// nothing running does nothing on TiDB).
    /// </summary>
    public static DriverToken For(IDbProvider provider, DbConnection connection, CancellationToken ct, TimeSpan? delay = null, bool stopThroughProvider = true) =>
        !provider.Traits.CancelsOnlyThroughProvider || !ct.CanBeCanceled || ct.IsCancellationRequested
            ? new DriverToken(ct)
            : new DriverToken(provider, connection, ct, delay ?? Delay, stopThroughProvider);

    /// <summary>
    /// After work under <see cref="Token"/> returned: throws when the caller cancelled and the stop went through the provider.
    /// A KILL QUERY may end a read as a result instead of an error (TiDB: an interrupted SLEEP returns 1, measured), where
    /// the driver's own cancel would have thrown; so the work is still reported as cancelled, not as a finished read.
    /// </summary>
    public void ThrowIfStopped()
    {
        if (_late != null) _caller.ThrowIfCancellationRequested();
    }

    /// <summary><paramref name="work"/>'s result, or <see cref="OperationCanceledException"/> when it was stopped meanwhile (<see cref="ThrowIfStopped"/>).</summary>
    public async Task<T> Run<T>(Task<T> work)
    {
        var result = await work.ConfigureAwait(false);
        ThrowIfStopped();
        return result;
    }

    int _disposed;

    /// <summary>Idempotent: work disposes it early, before its commit or undo, and its <c>using</c> again at the end.</summary>
    public void Dispose()
    {
        if (_late == null || Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _fallback.Dispose();
        _stop.Dispose(); // waits for a KILL in flight
        _late.Dispose();
    }
}
