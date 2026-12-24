using Microsoft.Extensions.Logging;

namespace Querithm.Core.Diagnostics;

/// <summary>
/// Gives memory back to the OS once the engine has gone quiet after work (performance stress 2026-11-30 P4). An idle
/// engine allocates nothing, so it never collects, and the GC keeps what the work committed; ConserveMemory
/// (Querithm.Host.csproj) only shapes collections that happen. Measured on the Release build (i5-1335U, Windows, SQL
/// Server fixture): 15 rounds of diagnostics, folding and completion on a 12,000-line procedure, then lang.forget —
/// private bytes 60 s later 173 MB before, 26.5 MB with this trim and the folding-tree fix in TSqlParsing.Forget (log:
/// "gave back 53 MB", committed 59 → 6 MB).
/// <para>
/// Every <see cref="Interval"/> it reads how much the process allocated: under <see cref="QuietBytes"/> is a quiet tick
/// (any RPC, a streaming result, completion or a monitor allocates more). After <see cref="QuietTicks"/> quiet ticks that
/// follow activity, when the GC has grown by <see cref="MinGrowthBytes"/> or more since the last trim (or the start), it
/// runs one aggressive collection (compact, then decommit). Values the engine kept and then let go of (the full cells of
/// a closed result tab) count as growth too, and as activity: closing a tab allocates nothing, so without that an engine
/// whose last act was a close kept them until the next work (performance stress 2026-12-25: 336 MB with 35 MB of it
/// alive). Growth, not an estimate of what is live: until a full
/// collection runs, the last collection's heap size still counts every dead tree (closed documents, finished results), so
/// a "committed minus live" test saw little slack and never trimmed. Once per quiet spell: the next one needs new activity
/// first. Nothing runs or waits on it — it happens only when nothing else does — and its timer ends with the engine.
/// </para>
/// </summary>
public sealed class IdleMemoryTrim : IAsyncDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    public const int QuietTicks = 2;
    public const long QuietBytes = 1L * 1024 * 1024;
    public const long MinGrowthBytes = 32L * 1024 * 1024;

    readonly Func<long> _allocated;
    readonly Func<long> _committed;
    readonly Action _collect;
    readonly Func<bool> _busy;
    readonly Func<long> _released;
    readonly ILogger _log;
    readonly CancellationTokenSource _stop = new();
    readonly Task? _loop;
    long _lastAllocated;
    long _baseline;
    long _lastReleased;
    int _quiet;
    bool _armed;

    /// <summary>How many trims ran (tests, diagnostics).</summary>
    public int Trims { get; private set; }

    /// <param name="log">Where a trim says what it gave back.</param>
    /// <param name="busy">
    /// Work that waits without allocating (a query on the server): no trim then, so nothing that answers the user meets the
    /// collection's pause (sidecar audit 2026-11-30).
    /// </param>
    /// <param name="released">The bytes of kept values the engine has let go of since its start.</param>
    public IdleMemoryTrim(ILogger log, Func<bool> busy, Func<long> released)
        : this(log, () => GC.GetTotalAllocatedBytes(false), () => GC.GetGCMemoryInfo().TotalCommittedBytes, Collect, start: true, busy, released) { }

    /// <summary>Tests: the counters and the collection are given, and <see cref="Tick"/> is driven by hand.</summary>
    public IdleMemoryTrim(ILogger log, Func<long> allocated, Func<long> committed, Action collect, bool start, Func<bool>? busy = null, Func<long>? released = null)
    {
        _busy = busy ?? (() => false);
        _released = released ?? (() => 0);
        _lastReleased = _released();
        _log = log;
        _allocated = allocated;
        _committed = committed;
        _collect = collect;
        _lastAllocated = allocated();
        _baseline = committed();
        if (start) _loop = RunAsync(_stop.Token);
    }

    static void Collect() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

    async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // A tick that throws must not end the timer, nor fault the engine's shutdown that awaits this loop.
                try { Tick(); }
                catch (Exception ex) { _log.LogWarning("Idle memory check failed: {Message}", ex.Message); }
            }
        }
        catch (OperationCanceledException) { /* the engine is stopping */ }
    }

    /// <summary>One check (the timer's, or a test's). Returns whether it trimmed.</summary>
    public bool Tick()
    {
        var now = _allocated();
        var busy = now - _lastAllocated >= QuietBytes;
        _lastAllocated = now;
        var released = _released();
        if (released != _lastReleased)
        {
            // What was alive at the last trim is no longer part of the floor. Values kept and let go since then count
            // twice (their growth, and here), which costs at most one collection too many per MinGrowthBytes of them.
            _baseline -= released - _lastReleased;
            _lastReleased = released;
            _quiet = 0;
            _armed = true;
        }
        if (busy)
        {
            _quiet = 0;
            _armed = true;
            return false;
        }
        if (!_armed || ++_quiet < QuietTicks || _busy()) return false;
        var committed = _committed();
        if (committed - _baseline < MinGrowthBytes) return false;
        _armed = false;
        try
        {
            _collect();
            Trims++;
            var after = _committed();
            _baseline = after;
            _log.LogInformation("Idle: gave back {Freed:N0} MB of GC memory ({Committed:N0} MB committed before, {After:N0} MB after)",
                (committed - after) / 1048576, committed / 1048576, after / 1048576);
            // The collection itself allocated: that is not new work.
            _lastAllocated = _allocated();
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Idle memory trim failed: {Message}", ex.Message);
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop != null) await _loop.ConfigureAwait(false);
        _stop.Dispose();
    }
}
