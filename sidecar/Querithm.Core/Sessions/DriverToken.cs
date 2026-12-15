using System.Data.Common;
using System.Runtime.CompilerServices;
using Querithm.Contract.Providers;

namespace Querithm.Core.Sessions;

/// <summary>
/// The token Querithm gives a driver call on <c>connection</c> (Phase D7). For a provider whose driver cancel breaks the
/// connection (<see cref="EngineTraits.CancelsOnlyThroughProvider"/>: TiDB, where MySqlConnector's cancel ends with a
/// statement TiDB cannot parse), the caller's cancel first stops whatever the connection runs through the provider
/// (<see cref="IDbProvider.Cancel"/>: TiDB's KILL QUERY on a side connection), and reaches the driver only
/// <see cref="Delay"/> later — the fallback for a KILL that did not land, which then closes the connection as before.
/// Every other provider gets the caller's token unchanged.
/// <para>
/// The stop is sent off the cancelling thread (a KILL is a side-connection round trip: <c>Cancel()</c> never waits for it).
/// Dispose when the driver work on the connection ends: <see cref="DisposeAsync"/> waits for a stop still in flight, at most
/// <see cref="StopWaitLimit"/>, so it can never reach the connection's next statement — an undo, a COMMIT, a state read.
/// </para>
/// </summary>
public sealed class DriverToken : IAsyncDisposable
{
    /// <summary>How long the driver's own cancel waits behind the provider's (ExecutionService.DriverCancelDelay for a run).</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(4);

    /// <summary>
    /// How long disposing (and a run's undo, commit or cleanup) waits for stops in flight: TiDB's KILL is bounded by 3 s to
    /// connect and 3 s to run, and a run can queue two for one Cancel (its token's and the direct one, the second sent only
    /// when the first failed): 2 × 6 s, with room.
    /// </summary>
    public static readonly TimeSpan StopWaitLimit = TimeSpan.FromSeconds(15);

    readonly CancellationTokenSource? _late;
    readonly CancellationTokenRegistration _stop, _fallback;
    readonly CancellationToken _caller;
    Task _stopping = Task.CompletedTask;

    public CancellationToken Token { get; }

    DriverToken(CancellationToken token) => Token = _caller = token;

    DriverToken(IDbProvider provider, DbConnection connection, CancellationToken ct, TimeSpan delay, bool stop)
    {
        _caller = ct;
        _late = new CancellationTokenSource();
        Token = _late.Token;
        // Registered first, so it runs last: the fallback is armed before the stop is queued (callbacks run newest first).
        if (stop && !ct.IsCancellationRequested) _stop = ct.Register(() =>
        {
            var stopping = Task.Run(() =>
            {
                try
                {
                    using var cmd = connection.CreateCommand();
                    provider.Cancel(cmd); // a connection-wide stop: TiDB's KILL QUERY names the connection, not the command
                }
                catch { /* the fallback below still ends the call */ }
            });
            Volatile.Write(ref _stopping, stopping);
            Pending(connection, stopping);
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
    /// <c>Execution.CurrentCommand</c>), so a second, connection-wide stop is not sent.
    /// The stop reaches whatever the connection runs while this is alive: dispose it before a COMMIT or an undo a cancel
    /// must not reach. Also makes <paramref name="ct"/> the <see cref="CallerCancel"/> of the provider code the calling
    /// method awaits next, which checks it between its statements (a stop that finds nothing running does nothing on TiDB).
    /// </summary>
    public static DriverToken For(IDbProvider provider, DbConnection connection, CancellationToken ct, TimeSpan? delay = null, bool stopThroughProvider = true)
    {
        CallerCancel.Set(ct);
        return !provider.Traits.CancelsOnlyThroughProvider || !ct.CanBeCanceled || ct.IsCancellationRequested
            ? new DriverToken(ct)
            : new DriverToken(provider, connection, ct, delay ?? Delay, stopThroughProvider);
    }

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

    /// <summary>
    /// <paramref name="work"/>'s result as <see cref="Run{T}"/> gives it, with this token disposed before the result or the
    /// failure goes back: what the caller does next on the connection (PinnedReadAsync's state read) is never stopped.
    /// </summary>
    public async Task<T> RunAndEnd<T>(Func<CancellationToken, Task<T>> work)
    {
        try { return await Run(work(Token)).ConfigureAwait(false); }
        finally { await DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// The stops sent for each connection and maybe still on their way (weak: a closed connection is not kept). A read on a
    /// tab's pinned connection takes no ExecLock, so while its token waits for its stop (<see cref="DisposeAsync"/>) the
    /// tab's next run could start there and meet that stop (TiDB: 1317 on the run); <see cref="StopsSettledOnAsync"/> is
    /// how a run (<see cref="SessionManager.AcquireAsync"/>) waits for them first.
    /// </summary>
    static readonly ConditionalWeakTable<DbConnection, Task> PendingStops = new();
    static readonly Lock PendingGate = new();

    static void Pending(DbConnection connection, Task stopping)
    {
        lock (PendingGate)
            PendingStops.AddOrUpdate(connection, PendingStops.TryGetValue(connection, out var before) && !before.IsCompleted
                ? Task.WhenAll(before, stopping) : stopping);
    }

    /// <summary>
    /// Waits for the stops sent for <paramref name="connection"/> that are still on their way, at most <see cref="StopWaitLimit"/>
    /// (or until <paramref name="ct"/>): what runs next on it is then never stopped by them. Nothing to wait for on providers
    /// whose stop is the driver's own (no stop is queued for them).
    /// </summary>
    public static async Task StopsSettledOnAsync(DbConnection connection, CancellationToken ct)
    {
        Task? pending;
        lock (PendingGate)
        {
            if (!PendingStops.TryGetValue(connection, out pending)) return;
            if (pending.IsCompleted)
            {
                PendingStops.Remove(connection);
                return;
            }
        }
        try { await pending.WaitAsync(StopWaitLimit, ct).ConfigureAwait(false); }
        catch (TimeoutException) { /* bounded: a stop past its own timeouts is not waited for longer */ }
    }

    Task? _disposal;

    /// <summary>
    /// Idempotent: work disposes it early, before its commit or undo, and its <c>await using</c> again at the end. Waits for a
    /// stop in flight at most <see cref="StopWaitLimit"/>; past that the connection's next statement may meet it, as before.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (_late == null) return ValueTask.CompletedTask;
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Interlocked.CompareExchange(ref _disposal, mine.Task, null);
        if (first != null) return new ValueTask(first);
        return new ValueTask(Finish(mine));
    }

    async Task Finish(TaskCompletionSource done)
    {
        try
        {
            _fallback.Dispose();
            _stop.Dispose(); // the callback only queues the stop; no new stop can be queued after this
            try { await Volatile.Read(ref _stopping).WaitAsync(StopWaitLimit).ConfigureAwait(false); }
            catch (TimeoutException) { /* bounded: a stop past its own timeouts is not waited for longer */ }
            _late!.Dispose();
        }
        finally { done.TrySetResult(); }
    }
}
