namespace Querithm.Core;

/// <summary>
/// The metadata calls the user can stop (Script as, Modify, Count rows: the status bar's Cancel, busy-feedback plan).
/// The webview names a call with a <c>CancelId</c>; <c>meta.cancel</c> with that id cancels its token, which the call
/// passes to the driver like its deadline. A cancel that arrives before its call (the two requests can overtake each
/// other) is remembered for a short while, so the call starts cancelled instead of running to the end.
/// </summary>
public sealed class CallCancellation
{
    public const int MaxIdLength = 64;
    /// <summary>Running calls with an id; the webview runs a handful at once, so more is a misbehaving client.</summary>
    public const int MaxRunning = 256;
    /// <summary>How many early cancels (no such call yet) are remembered, oldest forgotten first.</summary>
    public const int MaxEarly = 64;
    /// <summary>How long an early cancel is remembered.</summary>
    public static readonly TimeSpan EarlyLimit = TimeSpan.FromSeconds(30);

    readonly Lock _gate = new();
    readonly Dictionary<string, CancellationTokenSource> _running = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> _early = new(StringComparer.Ordinal);
    /// <summary>Early cancels oldest first, with the time each was remembered; an entry whose time no longer matches is stale.</summary>
    readonly Queue<(string Id, long At)> _earlyOrder = new();
    readonly TimeProvider _time;

    public CallCancellation(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>The id as sent, or a refusal: 1–64 characters of letters, digits, '-' and '_'.</summary>
    public static string Valid(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw QuerithmException.Invalid($"cancelId must be 1–{MaxIdLength} letters, digits, '-' or '_'.");
        return id;
    }

    /// <summary>
    /// Registers a call named <paramref name="id"/> (null: a call nobody can cancel, <see cref="Call.None"/>). Dispose
    /// the result when the call ends. Refuses an id that is already running.
    /// </summary>
    public Call Begin(string? id)
    {
        if (id == null) return Call.None;
        Valid(id);
        CancellationTokenSource cts;
        bool early;
        lock (_gate)
        {
            if (_running.ContainsKey(id)) throw QuerithmException.Invalid("A call with this cancelId is already running.");
            if (_running.Count >= MaxRunning) throw new QuerithmException("busy", "Too many metadata calls are running. Wait for some to finish.");
            early = _early.Remove(id, out var at) && _time.GetElapsedTime(at) <= EarlyLimit;
            _running[id] = cts = new CancellationTokenSource();
        }
        if (early) cts.Cancel(); // no callback registered yet: nothing runs under the cancel
        return new Call(this, id, cts);
    }

    /// <summary>
    /// Cancels the call named <paramref name="id"/>: true when it was running. Its token's callbacks (the drivers' cancel,
    /// a network round trip on some engines) run off this thread, and never under the lock.
    /// </summary>
    public bool Cancel(string id)
    {
        Valid(id);
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (!_running.TryGetValue(id, out cts))
            {
                Remember(id);
                return false;
            }
        }
        _ = Task.Run(() =>
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { /* the call ended in between */ }
            catch (AggregateException) { /* a driver's cancel callback failed: the call's deadline still ends it */ }
        });
        return true;
    }

    void Remember(string id)
    {
        // Every remembered id has its latest entry in the queue, so the queue (at most MaxEarly) bounds both.
        while (_earlyOrder.Count >= MaxEarly)
        {
            var (old, at) = _earlyOrder.Dequeue();
            if (_early.TryGetValue(old, out var mine) && mine == at) _early.Remove(old);
        }
        var now = _time.GetTimestamp();
        _earlyOrder.Enqueue((id, now));
        _early[id] = now;
    }

    /// <summary>Calls running now (tests).</summary>
    public int Running
    {
        get { lock (_gate) return _running.Count; }
    }

    void End(string id, CancellationTokenSource cts)
    {
        lock (_gate)
            if (_running.TryGetValue(id, out var mine) && mine == cts) _running.Remove(id);
        cts.Dispose();
    }

    /// <summary>One registered call: its <see cref="Token"/> fires on <c>meta.cancel</c>.</summary>
    public sealed class Call : IDisposable
    {
        readonly CallCancellation? _owner;
        readonly string? _id;
        readonly CancellationTokenSource? _cts;

        /// <summary>A call without an id: nothing cancels it but its deadline.</summary>
        public static readonly Call None = new(null, null, null);

        internal Call(CallCancellation? owner, string? id, CancellationTokenSource? cts) => (_owner, _id, _cts) = (owner, id, cts);

        /// <summary>The source to link a call's token to; null for <see cref="None"/>.</summary>
        public CancellationTokenSource? Source => _cts;

        public bool IsCancellationRequested => _cts?.IsCancellationRequested == true;

        public void Dispose()
        {
            if (_owner != null && _id != null && _cts != null) _owner.End(_id, _cts);
        }
    }
}
