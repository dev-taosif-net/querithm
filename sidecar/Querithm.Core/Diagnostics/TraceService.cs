using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Sessions;

namespace Querithm.Core.Diagnostics;

/// <summary>
/// SQL Server Trace (§11): an Extended Events session filtered on the session's SPID, polled every 500 ms.
/// The session's connection is pinned for the trace's lifetime so the SPID filter stays valid.
/// This is a trace, not a debugger; the UI never calls it one.
/// </summary>
public sealed class TraceService(SessionManager sessions, INotifier notifier, ILogger log) : IAsyncDisposable
{
    public const string Prefix = "querithm_trace_";

    sealed class ActiveTrace(string id, Session session, PhysicalConnection control, string name)
    {
        public string Id { get; } = id;
        public Session Session { get; } = session;
        public PhysicalConnection Control { get; } = control;
        public string Name { get; } = name;
        public CancellationTokenSource Stop { get; } = new();
        public Task? Poller { get; set; }
        public long LastSeq { get; set; }
    }

    readonly ConcurrentDictionary<string, ActiveTrace> _traces = new();

    /// <summary>How long the end of a trace waits for the tab; a run that has it longer gives the connection back itself.</summary>
    internal TimeSpan TabWait { get; set; } = TimeSpan.FromSeconds(2);

    public async Task<TraceRef> StartAsync(TraceStartParams p, CancellationToken ct)
    {
        var s = sessions.Get(p.SessionId);
        var provider = s.Provider.Trace ?? throw new QuerithmException("unsupported", "Trace is only available for SQL Server.");
        if (_traces.Values.FirstOrDefault(t => t.Session.Id == s.Id) is { } existing) return new TraceRef { TraceId = existing.Id };
        if (s.ActiveExecutionId != null) throw new QuerithmException("busy", "The session is executing a query.");

        // A tab that closes ends the wait for it and the sign-ins: nothing is opened for a tab that is gone.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Closing.Token);
        ct = linked.Token;
        PhysicalConnection? control = null;
        int spid;
        var name = "";
        try
        {
            // Pin the user's connection so subsequent executions keep the traced SPID. With the tab in hand (ExecLock): a run that
            // began meanwhile would sign in on a second connection, and one that leaves a transaction open there takes the pin.
            await s.ExecLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (s.Pinned == null)
                {
                    var (conn, _) = await sessions.AcquireAsync(s, null, ct).ConfigureAwait(false);
                    sessions.Pin(s, conn);
                }
                if (s.Closed) throw QuerithmException.NotFound("Session", s.Id); // closed while this signed in: its close found nothing to end
                s.TracePinned = true;
                spid = await s.Provider.GetSpidAsync(s.Pinned!.Db, ct).ConfigureAwait(false)
                       ?? throw new QuerithmException("noSpid", "Could not determine the session's SPID.");
                s.Spid = spid;
            }
            finally { s.ExecLock.Release(); }
            control = await sessions.PoolFor(s).BorrowAsync(s.Database, null, ct).ConfigureAwait(false);
            var check = await provider.CheckAsync(control.Db, ct).ConfigureAwait(false);
            if (!check.Available) throw new QuerithmException("permission", check.Reason ?? "Trace is not available.");
            name = $"{Prefix}{spid}";
            await provider.StartAsync(control.Db, name, spid, ct).ConfigureAwait(false);
        }
        catch
        {
            // M8: whatever failed (the SPID read, the borrow, the check, the start, or a cancel), the borrowed control
            // goes back and the session is no longer pinned for a trace. A start cut short may have made the trace on the server.
            if (control != null && name.Length > 0)
                try
                {
                    using var cleanup = Cleanup.Start();
                    await provider.StopAsync(control.Db, name, cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception ex) { log.LogWarning("Trace drop after a failed start failed: {Message}", ex.Message); }
            if (control != null) await control.Pool.ReturnAsync(control).ConfigureAwait(false);
            await UnpinAsync(s, TabWait).ConfigureAwait(false);
            throw;
        }
        var trace = new ActiveTrace(Ulid.NewId(), s, control, name);
        _traces[trace.Id] = trace;
        trace.Poller = Task.Run(() => PollAsync(trace));
        notifier.Notify("session.stateChanged", s.State());
        return new TraceRef { TraceId = trace.Id };
    }

    async Task PollAsync(ActiveTrace t)
    {
        var provider = t.Session.Provider.Trace!;
        while (!t.Stop.IsCancellationRequested)
        {
            if (t.Session.Closed)
            {
                _ = StopAsync(t.Id, TimeSpan.Zero); // closed as the trace began: its close found none to stop. This poller ends here, so the stop does not wait for itself.
                return;
            }
            try
            {
                await Task.Delay(500, t.Stop.Token).ConfigureAwait(false);
                var events = await provider.PollAsync(t.Control.Db, t.Name, t.LastSeq, t.Stop.Token).ConfigureAwait(false);
                if (events.Count > 0)
                {
                    t.LastSeq = events.Max(e => e.Seq);
                    notifier.Notify("trace.event", new TraceEventsEvent { TraceId = t.Id, SessionId = t.Session.Id, Events = events.ToArray() });
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                log.LogWarning("Trace poll failed: {Message}", ex.Message);
                notifier.Notify("trace.event", new TraceEventsEvent { TraceId = t.Id, SessionId = t.Session.Id, Events = [], Error = ex.Message });
                await Task.Delay(2000, t.Stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    public Task StopAsync(TraceRef p) => StopAsync(p.TraceId, TabWait);

    async Task StopAsync(string id, TimeSpan tabWait)
    {
        if (!_traces.TryRemove(id, out var t)) return;
        t.Stop.Cancel();
        try { if (t.Poller != null) await t.Poller.ConfigureAwait(false); } catch { /* stopped */ }
        try
        {
            using var cleanup = Cleanup.Start();
            await t.Session.Provider.Trace!.StopAsync(t.Control.Db, t.Name, cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { log.LogWarning("Trace drop failed: {Message}", ex.Message); }
        await t.Control.Pool.ReturnAsync(t.Control).ConfigureAwait(false);
        await UnpinAsync(t.Session, tabWait).ConfigureAwait(false);
        notifier.Notify("trace.event", new TraceEventsEvent { TraceId = t.Id, SessionId = t.Session.Id, Events = [], Stopped = true });
        notifier.Notify("session.stateChanged", t.Session.State());
    }

    /// <summary>The session closes. Its connection goes with it, and the caller may have the tab in hand already, so a busy tab is not waited for.</summary>
    public Task StopForSessionAsync(string sessionId) =>
        Task.WhenAll(_traces.Values.Where(t => t.Session.Id == sessionId).Select(t => StopAsync(t.Id, TimeSpan.Zero)));

    /// <summary>
    /// The connection is no longer kept for the trace. With no transaction open it goes back to the pool, and only with the tab in
    /// hand (<see cref="Session.ExecLock"/>): between two batches of a run there may be none, and the run would go on with its next
    /// batches on a connection that another tab has. A run that keeps the tab longer than <see cref="TabWait"/> reads the state as
    /// it ends, and gives the connection back itself.
    /// </summary>
    async Task UnpinAsync(Session s, TimeSpan tabWait)
    {
        s.TracePinned = false;
        if (s.Pinned == null || s.TxState == TxState.Open || !await s.ExecLock.WaitAsync(tabWait).ConfigureAwait(false)) return;
        try
        {
            if (s.Pinned is not { } pinned || s.TxState == TxState.Open) return;
            using var cleanup = Cleanup.Start();
            try { await sessions.RefreshTxStateAsync(s, pinned, cleanup.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { if (s.Pinned == pinned) s.TxState = TxState.Unknown; } // no answer in time: the trace has ended all the same
        }
        finally { s.ExecLock.Release(); }
    }

    /// <summary>Drops any querithm_trace_* sessions this sidecar owns (§11, on shutdown).</summary>
    public async ValueTask DisposeAsync() =>
        // All at once and without a wait for a tab: the shell gives the whole shutdown 2 s, and a trace not dropped by then stays on the server.
        await Task.WhenAll(_traces.Keys.Select(id => StopAsync(id, TimeSpan.Zero))).ConfigureAwait(false);
}
