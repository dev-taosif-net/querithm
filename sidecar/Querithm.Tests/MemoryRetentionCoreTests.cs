using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Apache.Arrow;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Metadata;
using Querithm.Core.Monitoring;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Providers.SqlServer;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// Memory audit 2026-11-27 (§3 C1, H9, H10, L5 and §8 N-S8), Querithm.Core: buffers and caches that grew or stayed after
/// they could be used again. Each test failed before its fix.
/// </summary>
public class MemoryRetentionCoreTests
{
    // ------------------------------------------------------------------ C1: the Arrow encoder

    static DataTableReader Rows(int count)
    {
        var t = new DataTable();
        t.Columns.Add("Id", typeof(long));
        t.Columns.Add("Name", typeof(string)).MaxLength = 50;
        for (var i = 0; i < count; i++) t.Rows.Add((long)i, "name " + i);
        return t.CreateDataReader();
    }

    [Fact]
    public void C1_an_encoder_writes_each_batch_into_one_reused_buffer_without_a_copy()
    {
        using var r = Rows(10_000);
        var enc = new ResultSetEncoder(r, new SqlServerProvider(), new TruncatedCellStore(), 0);
        long row = 0;
        while (r.Read()) enc.AppendRow(r, row++);
        using var batch = enc.Flush();

        var first = enc.ToIpc(batch).ToArray(); // grows the buffer once
        var before = GC.GetAllocatedBytesForCurrentThread();
        var again = enc.ToIpc(batch);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Before: a new MemoryStream per batch (regrown from 64 KB) and a ToArray copy — more than the frame itself.
        Assert.True(allocated < first.Length / 4, $"{allocated:N0} B allocated for a {first.Length:N0} B frame");
        Assert.Equal(first, again.ToArray());
        Assert.Equal(first, ResultSetEncoder.ToIpc(enc.Schema, batch)); // the same bytes as the standalone encoding
        Assert.Equal(10_000, TestHost.ReadBatch(again.ToArray()).Length);

        // The schema frame reuses the same buffer and still decodes on its own.
        using var schemaOnly = new Apache.Arrow.Ipc.ArrowStreamReader(new MemoryStream(enc.ToIpc(null).ToArray()));
        Assert.Null(schemaOnly.ReadNextRecordBatch());
        Assert.Equal("Id", schemaOnly.Schema.FieldsList[0].Name);
    }

    [Fact]
    public void C1_a_text_column_takes_no_chunk_buffer_unless_a_large_value_streams()
    {
        _ = new TextEncoder(0, false, new TruncatedCellStore(), 0, null); // JIT and static init outside the measurement
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 8; i++) _ = new TextEncoder(i, i % 2 == 0, new TruncatedCellStore(), 0, null);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // Before: a 128 KB char[] per column (an LOH size), also for short varchar columns: ≥ 1 MB here.
        Assert.True(allocated < 64 * 1024, $"{allocated:N0} B for 8 text columns");
    }

    // ------------------------------------------------------------------ N-S8: large values once the cell store is full

    static DbDataReader OneRow()
    {
        var t = new DataTable();
        t.Columns.Add("V", typeof(string));
        t.Rows.Add("placeholder");
        var r = t.CreateDataReader();
        Assert.True(r.Read());
        return r;
    }

    static TruncatedCellStore Full()
    {
        var cells = new TruncatedCellStore();
        Assert.True(cells.TryAdd(9, 0, 0, "other cells", TruncatedCellStore.BudgetBytes));
        Assert.Equal(0, cells.Remaining);
        return cells;
    }

    static (long Allocated, StringArray Values, BooleanArray Flags) EncodeText(TruncatedCellStore cells, string value, int resultIndex = 0)
    {
        using var r = OneRow();
        var enc = new TextEncoder(0, true, cells, resultIndex, null, default, (_, _) => new StringReader(value));
        var before = GC.GetAllocatedBytesForCurrentThread();
        enc.Append(r, 0);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var arrays = new List<IArrowArray>();
        enc.BuildInto(arrays);
        return (allocated, (StringArray)arrays[0], (BooleanArray)arrays[1]);
    }

    [Fact]
    public void N_S8_a_long_text_that_cannot_be_kept_is_drained_without_being_buffered()
    {
        var big = new string('x', 16 * 1024 * 1024);
        EncodeText(Full(), "warm-up " + new string('y', 2 * 1024 * 1024)); // pool and JIT outside the measurement

        var cells = Full();
        var (allocated, values, flags) = EncodeText(cells, big);
        // Before: the whole 16M characters were buffered (32 MB) and copied into a string (32 MB more), then refused.
        Assert.True(allocated < 16L * 1024 * 1024, $"{allocated:N0} B allocated for a value that is not kept");
        Assert.Equal(ResultSetEncoder.TextLimitChars, values.GetString(0).Length);
        Assert.True(flags.GetValue(0));
        Assert.Null(cells.Get(0, 0, 0)); // as when TryAdd refuses it: query.cell answers "unavailable"
    }

    [Fact]
    public void N_S8_a_long_text_that_fits_the_budget_is_still_kept_whole_and_one_that_does_not_fit_is_not()
    {
        var big = new string('x', 16 * 1024 * 1024);
        var cells = new TruncatedCellStore();
        var (_, values, flags) = EncodeText(cells, big);
        Assert.Equal(ResultSetEncoder.TextLimitChars, values.GetString(0).Length);
        Assert.True(flags.GetValue(0));
        Assert.Equal(big, cells.Get(0, 0, 0));

        // 32 MB of the budget is left: one byte less and another 16M-character value (32 MB) no longer fits.
        Assert.Equal(TruncatedCellStore.BudgetBytes - 2L * big.Length, cells.Remaining);
        Assert.True(cells.TryAdd(5, 0, 0, "filler", 1));
        var (_, v2, f2) = EncodeText(cells, big, resultIndex: 1);
        Assert.True(f2.GetValue(0));
        Assert.Equal(ResultSetEncoder.TextLimitChars, v2.GetString(0).Length);
        Assert.Null(cells.Get(1, 0, 0));
        Assert.Equal(big, cells.Get(0, 0, 0)); // the first one is untouched

        // Exactly the room left: kept.
        var exact = new TruncatedCellStore();
        Assert.True(exact.TryAdd(5, 0, 0, "filler", TruncatedCellStore.BudgetBytes - 2L * big.Length));
        EncodeText(exact, big);
        Assert.Equal(big, exact.Get(0, 0, 0));
        Assert.Equal(0, exact.Remaining);
    }

    static (long Allocated, BinaryArray Values, BooleanArray Flags) EncodeBinary(TruncatedCellStore cells, byte[] value)
    {
        using var r = OneRow();
        var enc = new BinaryEncoder(0, cells, 0, default, (_, _) => new MemoryStream(value, writable: false));
        var before = GC.GetAllocatedBytesForCurrentThread();
        enc.Append(r, 0);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var arrays = new List<IArrowArray>();
        enc.BuildInto(arrays);
        return (allocated, (BinaryArray)arrays[0], (BooleanArray)arrays[1]);
    }

    [Fact]
    public void N_S8_a_large_binary_that_cannot_be_kept_is_drained_without_being_buffered()
    {
        var big = new byte[16 * 1024 * 1024];
        big[1] = 7;
        EncodeBinary(Full(), new byte[200_000]); // warm-up

        var cells = Full();
        var (allocated, values, flags) = EncodeBinary(cells, big);
        // Before: a MemoryStream grown to 16 MB (≈ 32 MB allocated on the way) and a 16 MB ToArray copy.
        Assert.True(allocated < 4L * 1024 * 1024, $"{allocated:N0} B allocated for a value that is not kept");
        Assert.Equal(ResultSetEncoder.BinaryLimitBytes, values.GetBytes(0).Length);
        Assert.Equal(7, values.GetBytes(0)[1]);
        Assert.True(flags.GetValue(0));
        Assert.Null(cells.Get(0, 0, 0));
    }

    [Fact]
    public void N_S8_binary_values_that_fit_are_kept_whole_and_small_ones_are_not_flagged()
    {
        var cells = new TruncatedCellStore();
        var big = Enumerable.Range(0, 3 * 1024 * 1024).Select(i => (byte)i).ToArray();
        var (_, values, flags) = EncodeBinary(cells, big);
        Assert.True(flags.GetValue(0));
        Assert.Equal(big.AsSpan(0, ResultSetEncoder.BinaryLimitBytes).ToArray(), values.GetBytes(0).ToArray());
        Assert.Equal(big, (byte[])cells.Get(0, 0, 0)!);

        var (_, small, smallFlags) = EncodeBinary(cells, [1, 2, 3]);
        Assert.Equal(new byte[] { 1, 2, 3 }, small.GetBytes(0).ToArray());
        Assert.False(smallFlags.GetValue(0));

        // Exactly the limit: shown whole, not truncated, nothing kept.
        var edge = new byte[ResultSetEncoder.BinaryLimitBytes];
        var (_, e, ef) = EncodeBinary(new TruncatedCellStore(), edge);
        Assert.Equal(edge.Length, e.GetBytes(0).Length);
        Assert.False(ef.GetValue(0));
    }

    // ------------------------------------------------------------------ H9: the schema snapshot cache

    static readonly ObjectStamp T = new(1, "main", "t", ObjectKind.Table, 1, null);

    static void Apply(MetadataStore store, string db) =>
        store.ApplyRefresh("p", db, true, [T], [], new MetadataBundle([], [], [], []), "1");

    [Fact]
    public void H9_the_shared_snapshot_cache_keeps_the_most_recently_read_databases_only()
    {
        var store = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(store) { MaxSnapshots = 2 };
        foreach (var db in new[] { "a", "b", "c" }) Apply(store, db);
        var a = cache.Get("p", "a")!;
        cache.Get("p", "b");
        Assert.Same(a, cache.Get("p", "a")); // a is now the most recent one
        cache.Get("p", "c");
        // Before: every database ever read stayed (3 here, unbounded in the app).
        Assert.Equal(2, cache.SnapshotCount);
        Assert.Same(a, cache.Get("p", "a")); // kept: read more recently than b
        // b was dropped: reading it again loads it from the store, with the same content.
        Assert.Equal(["t"], cache.Get("p", "b")!.Objects.Select(o => o.Name));
        Assert.Equal(2, cache.SnapshotCount);
    }

    [Fact]
    public void H9_an_evicted_snapshot_is_read_fresh_from_the_store()
    {
        var store = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(store) { MaxSnapshots = 1 };
        Apply(store, "a");
        Assert.Equal(["t"], cache.Get("p", "a")!.Objects.Select(o => o.Name));
        cache.Get("p", "b");
        store.ApplyRefresh("p", "a", true, [T, new ObjectStamp(2, "main", "u", ObjectKind.Table, 1, null)], [], new MetadataBundle([], [], [], []), "2");
        Assert.Equal(["t", "u"], cache.Get("p", "a")!.Objects.Select(o => o.Name).Order());
    }

    [Fact]
    public void H9_invalidating_a_database_drops_the_session_views_merged_over_it()
    {
        var store = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(store);
        Apply(store, "main");
        Apply(store, "other");
        cache.AddScope("s1", "p", inMemory: false);
        cache.Ephemeral.ApplyRefresh("p", SchemaCache.SessionDatabase("main", "s1"), true, [new ObjectStamp(2, "temp", "tmp", ObjectKind.Table, 1, null)], [], new MetadataBundle([], [], [], []), "1");
        cache.Ephemeral.ApplyRefresh("p", SchemaCache.SessionDatabase("other", "s1"), true, [new ObjectStamp(3, "temp", "tmp2", ObjectKind.Table, 1, null)], [], new MetadataBundle([], [], [], []), "1");
        var merged = cache.Get("p", "main", "s1")!;
        cache.Get("p", "other", "s1");
        Assert.Equal(2, cache.MergedCount);

        cache.Invalidate("p", "main");
        // Before: the merged view (holding the old shared snapshot) stayed until the session's next read.
        Assert.Equal(1, cache.MergedCount);
        Assert.NotSame(merged, cache.Get("p", "main", "s1"));

        cache.InvalidateSession("p", "other", "s1");
        Assert.Equal(1, cache.MergedCount); // main's new view only
    }

    // ------------------------------------------------------------------ H10: the monitor

    /// <summary>The fake clock, recording every job time limit the scheduler takes.</summary>
    sealed class RecordingClock(FakeMonitorClock inner) : IMonitorClock
    {
        public readonly List<CancellationTokenSource> Limits = [];
        public long NowMs => inner.NowMs;
        public Task WaitUntilAsync(long dueMs, CancellationToken ct) => inner.WaitUntilAsync(dueMs, ct);

        public CancellationTokenSource After(long ms)
        {
            var cts = inner.After(ms);
            lock (Limits) Limits.Add(cts);
            return cts;
        }
    }

    static bool Disposed(CancellationTokenSource cts)
    {
        try { _ = cts.Token; return false; }
        catch (ObjectDisposedException) { return true; }
    }

    [Fact]
    public Task H10_each_job_s_time_limit_is_disposed_when_the_job_ends() => Task.Run(async () =>
    {
        var fake = new FakeMonitorClock();
        var clock = new RecordingClock(fake);
        var s = new MonitorScheduler(clock, ct => fake.WaitUntilAsync(fake.NowMs + 100, ct), 2_000, inlineContinuations: true);
        s.AddPeriodic("locks", 10_000, 5_000, ct => fake.WaitUntilAsync(fake.NowMs + 200, ct), 1);
        s.Start();
        fake.Run(60_000);
        await s.StopAsync();
        List<CancellationTokenSource> limits;
        lock (clock.Limits) limits = [.. clock.Limits];
        Assert.True(limits.Count > 30, $"{limits.Count} jobs ran");
        // Before: a limit that never fired stayed undisposed (only a cancel of the linked token disposed it).
        Assert.All(limits, l => Assert.True(Disposed(l)));
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference InternRaw(TextStore store, SessionKey key)
    {
        // A fresh string object, longer than the 4 KB preview, so the store's own entry is a different string.
        var raw = "ALTER LOGIN app WITH PASSWORD = 'hunter2' -- " + new string('x', 5_000) + Guid.NewGuid();
        var id = store.InternForSession(key, raw);
        Assert.Equal(id, store.InternForSession(key, string.Concat(raw.AsSpan(0, 10), raw.AsSpan(10)))); // equal text: same id
        return new WeakReference(raw);
    }

    [Fact]
    public void H10_the_text_store_does_not_keep_a_session_s_raw_unredacted_text()
    {
        var store = new TextStore { Redact = t => t.Replace("hunter2", "***", StringComparison.Ordinal) };
        var key = new SessionKey { Id = 1, Instance = "i" };
        var weak = InternRaw(store, key);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        // Before: the last raw text of every session on screen stayed in _lastBySession, secrets and all.
        Assert.False(weak.IsAlive);
        Assert.Equal(1, store.SessionEntries);
        Assert.DoesNotContain(store.Get([store.InternForSession(key, "SELECT 1")]).Found.Values, v => v.Contains("hunter2"));
    }

    [Fact]
    public void H10_a_changed_session_text_still_gets_a_new_id_and_an_unchanged_one_is_not_hashed_again()
    {
        var store = new TextStore();
        var key = new SessionKey { Id = 1, Instance = "i" };
        var a = store.InternForSession(key, "SELECT 1");
        var hashes = store.HashCount;
        Assert.Equal(a, store.InternForSession(key, "SELECT 1"));
        Assert.Equal(hashes, store.HashCount);
        var b = store.InternForSession(key, "SELECT 2");
        Assert.NotEqual(a, b);
        Assert.Equal(b, store.InternForSession(key, "SELECT 2"));
        Assert.NotEqual(a, store.InternForSession(key, "SELECT 1 ")); // one character more is a change
        Assert.NotEqual(TextStore.Fingerprint("ab"), TextStore.Fingerprint("ba"));
        Assert.NotEqual(TextStore.Fingerprint(""), TextStore.Fingerprint("\0"));
    }

    // ------------------------------------------------------------------ L5: empty pools

    sealed class PoolRig : IAsyncDisposable
    {
        public FakeDbProvider Provider { get; } = new();
        public SessionManager Sessions { get; }
        public Profile Profile { get; }

        public PoolRig()
        {
            var profiles = new ProfileStore(LocalStore.InMemory());
            Profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u", DatabaseDefault = "db" });
            Sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), new CapturingNotifier(), Log.Null);
            Sessions.RememberSecret(Profile.Id, "x");
        }

        public Pool Pool() => Sessions.PoolFor(Profile, Provider, "db");

        public async ValueTask DisposeAsync() => await Sessions.DisposeAsync();
    }

    [Fact]
    public async Task L5_the_sweep_drops_a_pool_whose_connections_all_idled_out_and_the_next_borrow_works()
    {
        await using var rig = new PoolRig();
        var pool = rig.Pool();
        var conn = await pool.BorrowAsync("db", null, CancellationToken.None);
        pool.Return(conn);
        await rig.Sessions.SweepNowAsync();
        Assert.Equal(1, rig.Sessions.PoolCount); // a fresh idle connection stays, and so does its pool

        conn.LastUsedMs = Time.NowMs() - 10 * 60_000;
        await rig.Sessions.SweepNowAsync();
        Assert.Equal(0, pool.Total);
        // Before: the empty pool stayed listed for good, one per profile (and database) ever used.
        Assert.Equal(0, rig.Sessions.PoolCount);

        var next = rig.Pool();
        Assert.NotSame(pool, next);
        var again = await next.BorrowAsync("db", null, CancellationToken.None);
        Assert.True(again.IsOpen);
        next.Return(again);
        Assert.Equal(1, next.IdleCount);
    }

    [Fact]
    public async Task L5_a_borrower_that_took_the_pool_just_before_it_was_dropped_still_works_and_leaves_no_idle_connection_behind()
    {
        await using var rig = new PoolRig();
        var pool = rig.Pool();
        await rig.Sessions.SweepNowAsync(); // empty: retired and dropped
        Assert.Equal(0, rig.Sessions.PoolCount);
        Assert.True(pool.Retired);

        var conn = await pool.BorrowAsync("db", null, CancellationToken.None);
        Assert.True(conn.IsOpen);
        pool.Return(conn);
        // Closed on return: no connection idles in a pool nobody sweeps any more.
        Assert.True(SpinWait.SpinUntil(() => pool.Total == 0, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, pool.IdleCount);
        Assert.Equal(ConnLifecycle.Discarded, conn.State);
    }

    [Fact]
    public async Task L5_a_pool_with_a_leased_connection_is_never_dropped()
    {
        await using var rig = new PoolRig();
        var pool = rig.Pool();
        var conn = await pool.BorrowAsync("db", null, CancellationToken.None);
        await rig.Sessions.SweepNowAsync();
        Assert.Equal(1, rig.Sessions.PoolCount);
        Assert.False(pool.Retired);
        pool.Return(conn);
        Assert.Equal(1, pool.IdleCount);
    }
}
