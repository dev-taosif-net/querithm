using System.Data;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Contract.Providers;
using Querithm.Tests.Fakes;
using Querithm.Tests.Security;

namespace Querithm.Tests;

/// <summary>
/// Cancel always ends a run (§7 step 4, §14 #15b), whatever its dependencies do: a data plane nobody reads, a server that
/// never acknowledges the driver's cancel, a run queued or still connecting, a grid / import write. Each case failed
/// (hung) before its fix: the tab spun forever, Cancel did nothing and the session stayed locked.
/// </summary>
[Collection("timing")] // Cooperative cancellation must finish before the 300 ms escalation timer.
public class CancelRecoveryTests
{
    static readonly TimeSpan Wait = TestTime.Of(TimeSpan.FromSeconds(10));
    static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);
    const string Stuck = "WAITFOR DELAY '01:00:00'";

    /// <summary>A data plane with no reader: every write waits until its token is cancelled.</summary>
    sealed class StalledFrames : IFrameSink
    {
        public readonly TaskCompletionSource FirstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask WriteFrameAsync(byte kind, Ulid executionId, ushort resultIndex, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            FirstWrite.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    /// <summary>The data plane server's answer when no reader attached in time.</summary>
    sealed class UnavailableFrames : IFrameSink
    {
        public ValueTask WriteFrameAsync(byte kind, Ulid executionId, ushort resultIndex, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
            ValueTask.FromException(new DataPlaneUnavailableException());
    }

    sealed class Rig : IAsyncDisposable
    {
        public FakeDbProvider Provider { get; } = new();
        public SessionManager Sessions { get; }
        public CapturingNotifier Notifier { get; } = new();
        public ExecutionService Executions { get; }
        readonly Profile _profile;

        public Rig(IFrameSink? frames = null)
        {
            var store = LocalStore.InMemory();
            var profiles = new ProfileStore(store);
            _profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
            Sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), Notifier, Log.Null);
            Sessions.RememberSecret(_profile.Id, "x");
            Executions = new ExecutionService(Sessions, frames ?? new CapturingFrames(), Notifier, new HistoryStore(store), Log.Null)
            {
                FrameDrainLimit = Grace, CancelGrace = Grace, StuckLimit = Grace,
            };
        }

        /// <summary>Set when a run reaches the stuck server call (see <see cref="StuckOn"/>).</summary>
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Commands containing <paramref name="text"/> run <paramref name="stuck"/>; everything else returns one row.</summary>
        public void StuckOn(string text, Func<FakeDbCommand, CancellationToken, Task<FakeResult>> stuck) =>
            Provider.Handler = (cmd, ct) =>
            {
                if (!cmd.CommandText.Contains(text)) return Task.FromResult(FakeResult.Rows(("a", typeof(int))));
                Entered.TrySetResult();
                return stuck(cmd, ct);
            };

        public Session Open() => Sessions.Get(Sessions.Open(new SessionOpenParams { ProfileId = _profile.Id, Secret = "x" }).SessionId);

        public string Run(Session s, string sql) => Executions.Execute(new QueryExecuteParams { SessionId = s.Id, Sql = sql }).ExecutionId!;

        public Task<QueryDoneEvent> Done(string id) => Notifier.WaitDone(id, (int)Wait.TotalMilliseconds);

        public IEnumerable<ServerMessage> Messages(string id) => Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id);

        public async Task Until(Func<bool> condition)
        {
            var end = DateTime.UtcNow + Wait;
            while (!condition())
            {
                if (DateTime.UtcNow > end) throw new TimeoutException("condition not met");
                await Task.Delay(10);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Executions.DisposeAsync();
            await Sessions.DisposeAsync();
        }
    }

    /// <summary>A server that never acknowledges the cancel: the call ends only when its connection is closed under it.</summary>
    static async Task<FakeResult> UntilClosed(FakeDbCommand cmd)
    {
        while (cmd.Fake.State == ConnectionState.Open) await Task.Delay(10);
        throw new InvalidOperationException("The connection was closed.");
    }

    // ------------------------------------------------------------------ data plane

    [Fact]
    public async Task Cancel_ends_a_run_whose_frames_nobody_reads_and_frees_the_session()
    {
        var frames = new StalledFrames();
        await using var rig = new Rig(frames);
        rig.Provider.Handler = (_, _) => Task.FromResult(FakeResult.Rows(("a", typeof(int))));
        var s = rig.Open();

        var run = rig.Run(s, "SELECT 1 AS a");
        await frames.FirstWrite.Task.WaitAsync(Wait); // parked on the schema frame
        Assert.True(rig.Executions.Cancel(run).Cancelled);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
        Assert.Null(s.ActiveExecutionId);
        await rig.Until(() => s.ExecLock.CurrentCount == 1); // the next run on this tab is not queued behind it
    }

    [Fact]
    public async Task A_cancelled_runs_end_frame_waits_the_cancel_grace_not_the_long_drain_limit()
    {
        var frames = new StalledFrames();
        await using var rig = new Rig(frames);
        // The drain limit outlasts the shell's paused reader (35 s, §5); a cancelled run must still end within 10 s (§14 #15b).
        rig.Executions.FrameDrainLimit = TimeSpan.FromMinutes(5);
        rig.Provider.Handler = (_, _) => Task.FromResult(FakeResult.Rows(("a", typeof(int))));
        var s = rig.Open();

        var run = rig.Run(s, "SELECT 1 AS a");
        await frames.FirstWrite.Task.WaitAsync(Wait);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        rig.Executions.Cancel(run);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
        Assert.True(sw.Elapsed < Wait / 2, $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task With_no_data_plane_reader_the_run_fails_once_with_the_reason_and_runs_no_later_batch()
    {
        await using var rig = new Rig(new UnavailableFrames());
        var ran = new List<string>();
        rig.Provider.Handler = (cmd, _) =>
        {
            lock (ran) ran.Add(cmd.CommandText.Trim());
            return Task.FromResult(FakeResult.Rows(("a", typeof(int))));
        };
        var s = rig.Open();

        var run = rig.Run(s, "SELECT 1 AS a\nGO\nSELECT 2 AS a");
        var done = await rig.Done(run);

        Assert.Equal(ExecState.Failed, done.State);
        Assert.Contains("results channel", done.Error!.Message);
        Assert.Single(rig.Messages(run), m => m.Severity == Severity.Error);
        Assert.DoesNotContain(ran, t => t.Contains("SELECT 2"));
        await rig.Until(() => s.ExecLock.CurrentCount == 1); // released just after query.done (ExecutionService)
    }

    [Fact]
    public async Task The_data_plane_refuses_a_frame_when_no_client_attaches_in_time_then_at_once_until_one_does()
    {
        await using var server = new DataPlaneServer("unused", "t", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TimeSpan.FromMilliseconds(200));
        var states = new List<bool>();
        server.StateChanged += states.Add;
        await Assert.ThrowsAsync<DataPlaneUnavailableException>(() =>
            server.WriteFrameAsync(FrameKind.EndOfExecution, Ulid.New(), 0, ReadOnlyMemory<byte>.Empty, CancellationToken.None).AsTask().WaitAsync(Wait));

        // Already known to be missing: no second wait, no second notification.
        var again = server.WriteFrameAsync(FrameKind.EndOfExecution, Ulid.New(), 0, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        Assert.True(again.IsFaulted);
        await Assert.ThrowsAsync<DataPlaneUnavailableException>(() => again.AsTask());
        Assert.Equal([false], states);

        var client = new MemoryStream();
        await server.AttachAsync(client);
        Assert.Equal([false, true], states);
        await server.WriteFrameAsync(FrameKind.EndOfExecution, Ulid.New(), 0, ReadOnlyMemory<byte>.Empty, CancellationToken.None).AsTask().WaitAsync(Wait);
        Assert.Equal(23, client.Length);
    }

    [Fact]
    public async Task A_frame_written_before_the_client_attaches_waits_for_it()
    {
        await using var server = new DataPlaneServer("unused", "t", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TimeSpan.FromSeconds(10));
        var write = server.WriteFrameAsync(FrameKind.EndOfExecution, Ulid.New(), 0, ReadOnlyMemory<byte>.Empty, CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.False(write.IsCompleted);
        var client = new MemoryStream();
        await server.AttachAsync(client);
        await write.WaitAsync(Wait);
        Assert.Equal(23, client.Length);
    }

    // ------------------------------------------------------------------ a frame cut off mid-write (H2)

    /// <summary>
    /// A shell that took <c>allow</c> bytes and then stopped reading (its queue for that run is full): each later write
    /// waits until its token fires or <see cref="Drain"/> lets everything through. Records every byte it received.
    /// </summary>
    sealed class ChokedStream(int allow) : Stream
    {
        readonly MemoryStream _got = new();
        readonly TaskCompletionSource _drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _allow = allow;
        public readonly TaskCompletionSource Choked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Disposed;
        /// <summary>Stopwatch timestamp of the moment the parked write saw its token cancelled (0 = never).</summary>
        public long SawCancelAt;

        public byte[] Bytes { get { lock (_got) return _got.ToArray(); } }
        public void Drain() => _drain.TrySetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            while (!buffer.IsEmpty)
            {
                var n = _drain.Task.IsCompleted ? buffer.Length : Math.Min(buffer.Length, _allow);
                lock (_got) _got.Write(buffer.Span[..n]);
                _allow -= n;
                buffer = buffer[n..];
                if (buffer.IsEmpty) break;
                Choked.TrySetResult();
                try { await _drain.Task.WaitAsync(ct); }
                catch (OperationCanceledException) { Interlocked.CompareExchange(ref SawCancelAt, System.Diagnostics.Stopwatch.GetTimestamp(), 0); throw; }
                ObjectDisposedException.ThrowIf(Disposed, this);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    /// <summary>The whole frames at the start of <paramref name="bytes"/> (kind, execution id) and the bytes left after them.</summary>
    static (List<(byte Kind, string Id)> Frames, int Left) Parse(byte[] bytes)
    {
        var frames = new List<(byte, string)>();
        var at = 0;
        while (bytes.Length - at >= 4)
        {
            var len = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));
            if (bytes.Length - at - 4 < len) break;
            frames.Add((bytes[at + 4], new Ulid(bytes.AsSpan(at + 5, 16).ToArray()).ToString()));
            at += 4 + len;
        }
        return (frames, bytes.Length - at);
    }

    static DataPlaneServer Server(TimeSpan grace) =>
        new("unused", "t", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Wait) { FrameGrace = grace };

    [Fact]
    public async Task A_frame_cancelled_mid_write_drops_the_client_instead_of_leaving_it_torn_before_the_next_frame()
    {
        await using var server = Server(Grace);
        var choked = new ChokedStream(allow: 23 + 1000);
        await server.AttachAsync(choked);
        using var cts = new CancellationTokenSource();
        var write = server.WriteFrameAsync(FrameKind.Batch, Ulid.New(), 0, new byte[1_000_000], cts.Token).AsTask();
        await choked.Choked.Task.WaitAsync(Wait);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var cancelledAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var (threads, pending) = (ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Wait));
        var callerAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var seen = Volatile.Read(ref choked.SawCancelAt);
        string Ms(long a, long b) => $"{System.Diagnostics.Stopwatch.GetElapsedTime(a, b).TotalMilliseconds:0} ms";
        // the grace, not the reader, bounds it
        Assert.True(sw.Elapsed < Wait / 2, $"took {sw.Elapsed}: cancel to the stream seeing it {(seen == 0 ? "never" : Ms(cancelledAt, seen))} (grace {Grace.TotalMilliseconds} ms)," +
            $" then to the caller {(seen == 0 ? "-" : Ms(seen, callerAt))}; thread pool at cancel {threads} threads {pending} pending," +
            $" now {ThreadPool.ThreadCount} threads {ThreadPool.PendingWorkItemCount} pending, cpus {Environment.ProcessorCount}");
        Assert.True(choked.Disposed); // the connection holding part of a frame is gone: the shell reconnects
        var torn = choked.Bytes.Length;
        Assert.Equal(23 + 1000, torn);

        // The next frame waits for the reconnect and arrives whole on the new connection; nothing follows the torn one.
        using var bound = new CancellationTokenSource(Wait);
        var id = Ulid.New();
        var next = server.WriteFrameAsync(FrameKind.EndOfExecution, id, 0, ReadOnlyMemory<byte>.Empty, bound.Token).AsTask();
        var fresh = new MemoryStream();
        await server.AttachAsync(fresh);
        await next.WaitAsync(Wait);
        var (frames, rest) = Parse(fresh.ToArray());
        Assert.Equal([(FrameKind.EndOfExecution, id.ToString())], frames);
        Assert.Equal(0, rest);
        Assert.Equal(torn, choked.Bytes.Length);
    }

    [Fact]
    public async Task A_frame_cancelled_mid_write_still_completes_when_the_reader_catches_up_within_the_grace()
    {
        await using var server = Server(Wait);
        var choked = new ChokedStream(allow: 23 + 1000);
        await server.AttachAsync(choked);
        using var cts = new CancellationTokenSource();
        var id = Ulid.New();
        var write = server.WriteFrameAsync(FrameKind.Batch, id, 0, new byte[100_000], cts.Token).AsTask();
        await choked.Choked.Task.WaitAsync(Wait);

        cts.Cancel();
        await Task.Delay(100);
        Assert.False(write.IsCompleted); // a cancel never cuts a frame that has started
        choked.Drain();
        await write.WaitAsync(Wait);
        Assert.False(choked.Disposed);

        await server.WriteFrameAsync(FrameKind.EndOfExecution, id, 0, ReadOnlyMemory<byte>.Empty, CancellationToken.None).AsTask().WaitAsync(Wait);
        var (frames, rest) = Parse(choked.Bytes);
        Assert.Equal([(FrameKind.Batch, id.ToString()), (FrameKind.EndOfExecution, id.ToString())], frames);
        Assert.Equal(0, rest);
    }

    [Fact]
    public async Task A_frame_the_shell_would_refuse_as_too_long_fails_its_run_before_a_byte_is_written()
    {
        await using var server = Server(Grace);
        var client = new MemoryStream();
        await server.AttachAsync(client);
        var big = new PhantomPayload().Of(FrameLimits.MaxLength - FrameLimits.HeaderBody + 1);
        var ex = await Assert.ThrowsAsync<FrameTooLargeException>(() => server.WriteFrameAsync(FrameKind.Batch, Ulid.New(), 0, big, CancellationToken.None).AsTask());
        Assert.Contains("Select fewer or shorter columns", ex.Message);
        Assert.Equal(0, client.Length);
        // The connection is untouched: the next frame goes out as usual.
        await server.WriteFrameAsync(FrameKind.EndOfExecution, Ulid.New(), 0, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        Assert.Equal(23, client.Length);
    }

    /// <summary>A payload with a length and no bytes behind it (256 MB is not allocated just to be refused).</summary>
    sealed class PhantomPayload : System.Buffers.MemoryManager<byte>
    {
        public Memory<byte> Of(int length) => CreateMemory(length);
        public override Span<byte> GetSpan() => throw new InvalidOperationException("the refused payload was read");
        public override System.Buffers.MemoryHandle Pin(int elementIndex = 0) => throw new InvalidOperationException("the refused payload was read");
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    [Fact]
    public async Task Cancel_under_backpressure_ends_the_run_promptly_and_another_tab_s_results_arrive_whole()
    {
        // The frame's grace is shorter than the cancel escalation's first step, as in the app (3 s and 5 s).
        await using var server = Server(Grace / 3);
        await using var rig = new Rig(server);
        // About 6 MB of text: the first batch (4 MB) is far more than the stalled shell takes.
        var wide = Enumerable.Range(0, 6_000).Select(i => new object?[] { new string('x', 1_000) }).ToArray();
        rig.Provider.Handler = (cmd, _) => Task.FromResult(cmd.CommandText.Contains("big")
            ? new FakeResult([FakeResult.Table([("t", typeof(string))], wide)])
            : new FakeResult([FakeResult.Table([("a", typeof(int))], new object?[] { 1 })]));
        var choked = new ChokedStream(allow: 100_000);
        await server.AttachAsync(choked);
        var s1 = rig.Open();
        var s2 = rig.Open();

        var big = rig.Run(s1, "SELECT big");
        await choked.Choked.Task.WaitAsync(Wait); // parked mid-batch: the shell stopped reading
        var sw = System.Diagnostics.Stopwatch.StartNew();
        rig.Executions.Cancel(big);
        Assert.Equal(ExecState.Cancelled, (await rig.Done(big)).State);
        Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(5)), $"took {sw.Elapsed}");
        await rig.Until(() => s1.ExecLock.CurrentCount == 1); // released just after query.done (ExecutionService)

        // The torn connection was dropped, not reused: only whole frames, then the cut one, and nothing after it.
        Assert.True(choked.Disposed);
        var cut = choked.Bytes;
        var (old, rest) = Parse(cut);
        Assert.Equal([(FrameKind.Schema, big)], old);
        Assert.True(rest > 0);

        // The shell reconnects; the other tab's run streams on the new connection, every frame whole and in order.
        var fresh = new MemoryStream();
        await server.AttachAsync(fresh);
        var other = rig.Run(s2, "SELECT 1 AS a");
        Assert.Equal(ExecState.Done, (await rig.Done(other)).State);
        var (frames, left) = Parse(fresh.ToArray());
        Assert.Equal(0, left);
        Assert.Equal([FrameKind.Schema, FrameKind.Batch, FrameKind.EndOfResultSet, FrameKind.EndOfExecution], frames.Where(f => f.Id == other).Select(f => f.Kind));
        Assert.Equal(cut.Length, choked.Bytes.Length); // nothing more reached the old connection
    }

    // ------------------------------------------------------------------ server ignores the cancel

    [Fact]
    public async Task A_cancelled_run_whose_earlier_batch_ran_DDL_still_refreshes_the_schema()
    {
        // Regression: the refresh ran only when the run was not cancelled, so a CREATE TABLE committed by an earlier batch
        // stayed missing from completion until a manual refresh.
        await using var rig = new Rig();
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Executions.DdlExecuted += (_, _, _) => refreshed.TrySetResult();
        rig.StuckOn("WAITFOR", (cmd, _) => UntilClosed(cmd));
        var s = rig.Open();

        var run = rig.Run(s, "CREATE TABLE dbo.t (a int);\nGO\n" + Stuck);
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
        await refreshed.Task.WaitAsync(Wait);
    }

    /// <summary>
    /// Phase D5: ClickHouse over HTTP. The statement has sent its first rows and then stops; the server never acknowledges the
    /// KILL QUERY either. Cancel still ends the run at once (the connection's sockets are cut) and the tab runs the next query.
    /// </summary>
    [Fact]
    public async Task A_clickhouse_read_whose_server_never_acknowledges_the_kill_ends_on_cancel_and_the_tab_runs_on()
    {
        await using var server = new FakeClickHouseServer();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Respond = async (req, s, ct) =>
        {
            if (!req.Sql.Contains("stall", StringComparison.Ordinal) && !req.Sql.StartsWith("KILL", StringComparison.Ordinal))
            {
                await FakeClickHouseServer.WriteRowsAsync(s, [("one", "UInt8")], [[[1]]], ct: ct);
                return;
            }
            if (req.Sql.Contains("stall", StringComparison.Ordinal))
            {
                await FakeClickHouseServer.WriteHeadersAsync(s, ct);
                await s.WriteAsync(FakeClickHouseServer.Header(("n", "UInt64")), ct);
                await s.WriteAsync(FakeClickHouseServer.U64(7), ct);
                await s.FlushAsync(ct);
                stalled.TrySetResult();
            }
            await Task.Delay(Timeout.Infinite, ct);
        };
        await using var h = new Integration.TestClickHouse.Host();
        var sid = await h.OpenAsync(new Profile
        {
            Id = "", Name = "ch-cancel", Engine = Engine.ClickHouse, Host = "127.0.0.1", Port = server.Port, Auth = AuthKind.Password, Username = "u",
            DatabaseDefault = "db", TlsMode = TlsMode.Disable, TimeoutS = 5,
        }, "pw");
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT stall" });
        await stalled.Task.WaitAsync(Wait);
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!, (int)Wait.TotalMilliseconds);
        Assert.Equal(ExecState.Cancelled, done.State);
        var next = await h.RunAsync(sid, "SELECT 1 AS one", timeoutMs: (int)Wait.TotalMilliseconds);
        Assert.Equal(ExecState.Done, next.Done.State);
    }

    /// <summary>
    /// Phase D8: Cassandra has no cancel message. A read whose first page came and whose next one never does ends on Cancel at
    /// once, because the client closes its own socket; Core's escalation is not needed, and the tab runs the next query.
    /// </summary>
    [Fact]
    public async Task A_cassandra_read_that_stops_between_its_pages_ends_on_cancel_and_the_tab_runs_on()
    {
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal)) return false;
                if (q.PagingState == null) await peer.RowsAsync([("n", "0009")], [[FakeCassandraServer.I32(7)]], next: [1]);
                else { stalled.TrySetResult(); await peer.StallAsync(); }
                return true;
            },
        };
        await using var h = new Integration.TestCassandra.Host();
        h.Services.Executions.CancelGrace = TimeSpan.FromMinutes(5); // the escalation would hide a client that does not stop by itself
        var sid = await h.OpenAsync(Integration.TestCassandra.Fake(server, "ks"), FakeCassandraServer.Password);
        var id = await h.StartAsync(sid, "SELECT n FROM t");
        await stalled.Task.WaitAsync(Wait);
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        var done = await h.Notifier.WaitDone(id, (int)Wait.TotalMilliseconds);
        Assert.Equal(ExecState.Cancelled, done.State);
        await h.OkAsync(sid, "SELECT release_version FROM system.local");
        Assert.Equal(2, server.Connections);
    }

    [Fact]
    public async Task A_server_that_ignores_cancel_gets_its_connection_closed_and_the_tab_is_free_again()
    {
        await using var rig = new Rig();
        rig.StuckOn("WAITFOR", (cmd, _) => UntilClosed(cmd));
        var s = rig.Open();

        var run = rig.Run(s, Stuck);
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
        Assert.Contains(rig.Messages(run), m => m.Severity == Severity.Warning && m.Message.Contains("closed this tab's connection"));
        Assert.NotEqual(ConnectionState.Open, rig.Provider.Opened.Single().State);
        await rig.Until(() => s.ExecLock.CurrentCount == 1); // released just after query.done (ExecutionService)

        // The next run gets a fresh connection and works.
        var next = rig.Run(s, "SELECT 1 AS a");
        Assert.Equal(ExecState.Done, (await rig.Done(next)).State);
        Assert.Equal(2, rig.Provider.Opened.Count);
    }

    /// <summary>§6 rule 8: the connection another tab left something on is reset before this run gets it. A server that never answers that must not hold Cancel.</summary>
    [Fact]
    public async Task Cancel_ends_a_run_whose_connection_is_still_being_reset_and_the_tab_runs_on()
    {
        await using var rig = new Rig();
        rig.Sessions.MaxPerProfile = 1;
        rig.StuckOn("nothing", (_, _) => Task.FromResult(FakeResult.None));
        rig.Provider.Leaves = text => text.StartsWith("SET", StringComparison.Ordinal) ? SessionTrace.Kept : SessionTrace.None;
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(rig.Open(), "SET LANGUAGE French"))).State);

        var resetting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnReset = async (_, _) => { resetting.TrySetResult(); await Task.Delay(Timeout.Infinite, CancellationToken.None); return true; }; // deaf to its token
        var s = rig.Open();
        var run = rig.Run(s, "SELECT 1 AS a");
        await resetting.Task.WaitAsync(Wait);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        rig.Executions.Cancel(run);
        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
        Assert.True(clock.Elapsed < TestTime.Of(TimeSpan.FromSeconds(2)), $"the cancel took {clock.ElapsedMilliseconds} ms"); // well inside the reset's own 5 s
        await rig.Until(() => s.ExecLock.CurrentCount == 1);

        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "SELECT 1 AS a"))).State);
        Assert.Equal([1, 0], rig.Provider.Opened.Select(c => c.DisposeCount));
    }

    // ------------------------------------------------------------------ closing a connection under a read that does not stop (StuckReadClose)

    /// <summary>The read ends just as the close under it begins: its owner disposed the connection while another thread still closed it.</summary>
    [Fact]
    public async Task A_read_that_ends_as_its_connection_is_being_closed_waits_for_that_close()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        var c = new FakeDbConnection((_, _) => Task.FromResult(FakeResult.None)) { OnClose = () => { closing.TrySetResult(); gate.Wait(Wait); } };
        using var cts = new CancellationTokenSource();
        var stuck = StuckReadClose.Arm(new FakeDbProvider(), c, TimeSpan.Zero, cts.Token)!;
        cts.Cancel();
        await closing.Task.WaitAsync(Wait);
        var ended = stuck.DisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(ended.IsCompleted);
        gate.Set();
        await ended.WaitAsync(Wait);
        Assert.Equal(ConnectionState.Closed, c.State);
    }

    [Fact]
    public async Task A_close_that_never_ends_holds_the_reads_owner_only_for_the_limit()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        var c = new FakeDbConnection((_, _) => Task.FromResult(FakeResult.None)) { OnClose = () => { closing.TrySetResult(); gate.Wait(); } };
        using var cts = new CancellationTokenSource();
        var stuck = StuckReadClose.Arm(new FakeDbProvider(), c, TimeSpan.Zero, cts.Token, closeLimit: TimeSpan.FromMilliseconds(50))!;
        cts.Cancel();
        await closing.Task.WaitAsync(Wait);
        await stuck.DisposeAsync().AsTask().WaitAsync(Wait);
        gate.Set();
    }

    /// <summary>Whoever comes first, the read's end or the grace's: afterwards nobody closes the connection any more.</summary>
    [Fact]
    public async Task Once_a_read_has_ended_nobody_closes_its_connection()
    {
        var closedByStuck = 0;
        for (var i = 0; i < 300; i++)
        {
            var c = new FakeDbConnection((_, _) => Task.FromResult(FakeResult.None)) { OnClose = () => { Interlocked.Increment(ref closedByStuck); Thread.SpinWait(200); } };
            using var cts = new CancellationTokenSource();
            var stuck = StuckReadClose.Arm(new FakeDbProvider(), c, TimeSpan.Zero, cts.Token)!;
            var cancel = Task.Run(cts.Cancel);
            if (i % 3 == 0) await cancel;
            if (i % 3 == 1) await Task.Yield();
            await stuck.DisposeAsync().AsTask().WaitAsync(Wait);
            var (state, closes) = (c.State, Volatile.Read(ref closedByStuck));
            await cancel;
            Thread.SpinWait(2_000);
            Assert.Equal((state, closes), (c.State, Volatile.Read(ref closedByStuck)));
        }
        Assert.Null(StuckReadClose.Arm(new FakeDbProvider { CloseAbortsCommand = false }, new FakeDbConnection((_, _) => Task.FromResult(FakeResult.None)), TimeSpan.Zero, new CancellationTokenSource().Token));
    }

    // ------------------------------------------------------------------ cancel racing completion (M10)

    [Fact]
    public async Task A_cancel_that_lands_after_the_last_statement_completed_reports_the_run_as_done()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        var id = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The statement completed (its rows were read); the cancel arrives while the run reads the batch's warnings.
        rig.Provider.AfterBatch = async ct =>
        {
            rig.Executions.Cancel(await id.Task);
            ct.ThrowIfCancellationRequested();
        };
        var run = rig.Run(s, "UPDATE t SET a = 1");
        id.SetResult(run);

        var done = await rig.Done(run);
        Assert.Equal(ExecState.Done, done.State);
        Assert.Null(done.Error);
    }

    /// <summary>Phase D8 (Cassandra's trace): what is read about a run after its last statement can fail, and the run ended as it ran.</summary>
    [Theory]
    [InlineData(false, ExecState.Done)]
    [InlineData(true, ExecState.Failed)]
    public async Task Messages_about_a_run_that_cannot_be_read_are_one_line(bool fails, ExecState ended)
    {
        await using var rig = new Rig();
        if (fails) rig.Provider.Handler = (_, _) => throw new InvalidOperationException("boom failed");
        rig.Provider.AfterRun = _ => throw new InvalidOperationException("SELECT 'user data'");
        var run = rig.Run(rig.Open(), "SELECT 1 AS a");
        var done = await rig.Done(run);
        Assert.Equal((ended, fails ? "boom failed" : null), (done.State, done.Error?.Message));
        Assert.Equal("What the server recorded about this run could not be read.", Assert.Single(rig.Messages(run), m => m.Severity == Severity.Warning).Message);
        Assert.DoesNotContain(rig.Messages(run), m => m.Message.Contains("user data"));
    }

    /// <summary>The same reading joins the escalation: one that ignores the Cancel ends with its connection, and the tab goes on.</summary>
    [Fact]
    public async Task A_cancel_ends_the_reading_of_messages_about_a_run_that_does_not_listen()
    {
        await using var rig = new Rig();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.AfterRun = async _ =>
        {
            var c = rig.Provider.Opened.Last();
            reading.TrySetResult();
            while (c.State == ConnectionState.Open) await Task.Delay(10, CancellationToken.None);
            throw new InvalidOperationException("closed");
        };
        var s = rig.Open();
        var run = rig.Run(s, "SELECT 1 AS a");
        await reading.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);
        Assert.Equal(ExecState.Done, (await rig.Done(run)).State);
        rig.Provider.AfterRun = null;
        await rig.Until(() => s.ExecLock.CurrentCount == 1);
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "SELECT 1 AS a"))).State);
        Assert.Equal(2, rig.Provider.Opened.Count);
    }

    [Fact]
    public async Task A_cancel_mid_statement_whose_driver_then_returns_normally_reports_the_run_as_cancelled()
    {
        await using var rig = new Rig();
        // MySQL's KILL QUERY makes SELECT SLEEP(n) return 1 with no error: the driver call ends normally after the cancel.
        rig.StuckOn("SLEEP", async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return FakeResult.Rows(("s", typeof(int)));
        });
        var s = rig.Open();

        var run = rig.Run(s, "SELECT SLEEP(30)");
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        var done = await rig.Done(run);
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.Null(done.Error);
        await rig.Until(() => s.ExecLock.CurrentCount == 1); // released just after query.done (ExecutionService)
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "SELECT 1 AS a"))).State);
    }

    [Fact]
    public async Task A_late_cancel_after_a_failed_batch_reports_the_failure_with_its_first_error()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        var id = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = (cmd, _) => cmd.CommandText.Contains("boom") ? throw new InvalidOperationException("boom failed") : Task.FromResult(FakeResult.Rows(("b", typeof(int))));
        // The first batch fails, the last one completes, then the cancel arrives: the run failed, and says why.
        rig.Provider.AfterBatch = async ct =>
        {
            rig.Executions.Cancel(await id.Task);
            ct.ThrowIfCancellationRequested();
        };
        var run = rig.Run(s, "SELECT boom\nGO\nSELECT 2 AS b");
        id.SetResult(run);

        var done = await rig.Done(run);
        Assert.Equal(ExecState.Failed, done.State);
        Assert.Equal("boom failed", done.Error?.Message);
    }

    [Fact]
    public async Task A_cancel_between_batches_still_stops_the_run()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        var id = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = 0;
        rig.Provider.AfterBatch = async ct =>
        {
            if (Interlocked.Increment(ref batches) == 1) rig.Executions.Cancel(await id.Task);
            ct.ThrowIfCancellationRequested();
        };
        var run = rig.Run(s, "SELECT 1 AS a\nGO\nSELECT 2 AS b");
        id.SetResult(run);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
        Assert.Equal(1, batches);
    }

    [Fact]
    public async Task Closing_the_connection_of_a_run_inside_an_open_transaction_says_the_transaction_is_gone()
    {
        await using var rig = new Rig();
        rig.StuckOn("WAITFOR", (cmd, _) => UntilClosed(cmd));
        var s = rig.Open();
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "BEGIN TRAN"))).State);
        Assert.NotNull(s.Pinned);

        var run = rig.Run(s, Stuck);
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        await rig.Done(run);
        Assert.Contains(rig.Messages(run), m => m.Message.Contains("any open transaction was rolled back"));
        Assert.Null(s.Pinned);
        Assert.Equal(TxState.None, s.TxState);
        await rig.Until(() => s.ExecLock.CurrentCount == 1); // released just after query.done (ExecutionService)
    }

    [Fact]
    public async Task A_run_that_stops_on_cancel_keeps_its_connection_and_the_escalation_never_closes_it_later()
    {
        await using var rig = new Rig();
        rig.StuckOn("WAITFOR", async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return FakeResult.None; });
        var s = rig.Open();

        var run = rig.Run(s, Stuck);
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);
        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);

        await Task.Delay(Grace * 3); // past both escalation steps
        var conn = rig.Provider.Opened.Single();
        Assert.Equal(ConnectionState.Open, conn.State);
        Assert.DoesNotContain(rig.Messages(run), m => m.Message.Contains("closed this tab's connection") || m.Message.Contains("has not stopped"));
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "SELECT 1 AS a"))).State);
        Assert.Single(rig.Provider.Opened); // reused, not replaced
    }

    // ------------------------------------------------------------------ cancel only through the provider (Phase D7, TiDB)

    [Fact]
    public async Task A_provider_that_cancels_only_itself_stops_the_run_without_the_driver_seeing_a_cancelled_token()
    {
        // TiDB: MySqlConnector's own cancel (on a cancelled token) breaks the connection, so the driver call must not see
        // the user's Cancel; the provider's KILL QUERY stops the statement and the connection stays as it was.
        await using var rig = new Rig();
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        rig.Executions.DriverCancelDelay = TimeSpan.FromSeconds(30);
        bool? driverTokenCancelled = null;
        rig.StuckOn("SLEEP", async (cmd, ct) =>
        {
            while (!cmd.CancelCalled) await Task.Delay(5, CancellationToken.None);
            driverTokenCancelled = ct.IsCancellationRequested;
            throw new InvalidOperationException("Query execution was interrupted (cancelled by user)");
        });
        var s = rig.Open();
        var run = rig.Run(s, "SELECT SLEEP(60)");
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
        Assert.False(driverTokenCancelled);
        await rig.Until(() => s.ExecLock.CurrentCount == 1);
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "SELECT 1 AS a"))).State);
        Assert.Single(rig.Provider.Opened); // the connection was kept, not broken and replaced
    }

    /// <summary>
    /// Fourth review, TiDB: a Cancel in the first milliseconds met SHOW WARNINGS (or the question about names), whose driver call
    /// had the user's token; the driver's own cancel left the connection, and the open transaction pinned to it, refusing every
    /// later statement, ROLLBACK too.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Querithms_own_statements_around_a_batch_never_hand_the_users_cancel_to_such_a_driver(bool after)
    {
        await using var rig = new Rig();
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        rig.Executions.DriverCancelDelay = TimeSpan.FromSeconds(30);
        rig.Provider.Changes = sql => sql.StartsWith("USE", StringComparison.Ordinal);
        var s = rig.Open();
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "USE x"))).State);
        bool? seen = null;
        var id = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Own(CancellationToken ct)
        {
            rig.Executions.Cancel(await id.Task);
            await Task.Delay(50, CancellationToken.None);
            seen = ct.IsCancellationRequested;
        }
        if (after) rig.Provider.AfterBatch = Own; else rig.Provider.Asking = Own;
        var run = rig.Run(s, "SELECT 1 AS a; SELECT 2 AS a");
        id.SetResult(run);
        var done = await rig.Done(run);
        Assert.False(seen);
        Assert.Equal(after ? ExecState.Done : ExecState.Cancelled, done.State);
        (rig.Provider.AfterBatch, rig.Provider.Asking) = (null, null);
        await rig.Until(() => s.ExecLock.CurrentCount == 1);
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "SELECT 1 AS a"))).State);
        Assert.Single(rig.Provider.Opened);
    }

    [Fact]
    public async Task A_provider_that_cancels_only_itself_still_ends_a_statement_its_cancel_did_not_stop()
    {
        // The provider's KILL never lands (the server does not answer it): the driver's own cancel, delayed, still ends the
        // run — a lost connection rather than a tab busy forever.
        await using var rig = new Rig();
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        rig.Executions.DriverCancelDelay = Grace;
        FakeDbCommand? stuck = null;
        rig.StuckOn("SLEEP", async (cmd, ct) => { stuck = cmd; await Task.Delay(Timeout.Infinite, ct); return FakeResult.None; });
        var s = rig.Open();
        var run = rig.Run(s, "SELECT SLEEP(60)");
        await rig.Entered.Task.WaitAsync(Wait);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        rig.Executions.Cancel(run);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
        Assert.True(sw.Elapsed >= Grace - TimeSpan.FromMilliseconds(50), $"ended after {sw.ElapsedMilliseconds} ms, before the driver's delay");
        Assert.True(stuck!.CancelCalled); // the provider's cancel went first
    }

    [Fact]
    public async Task A_run_that_even_closing_its_connection_cannot_stop_is_reported_with_the_way_out()
    {
        await using var rig = new Rig();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.StuckOn("WAITFOR", async (_, _) => { await release.Task; throw new InvalidOperationException("gone"); });
        var s = rig.Open();

        var run = rig.Run(s, Stuck);
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        await rig.Until(() => rig.Messages(run).Any(m => m.Severity == Severity.Error && m.Message.Contains("Restart the engine")));
        release.SetResult();
        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
    }

    [Fact]
    public async Task A_cancelled_run_still_finishing_its_cleanup_is_told_so_and_not_sent_to_restart_the_engine()
    {
        await using var rig = new Rig();
        rig.Executions.StuckLimit = TimeSpan.FromSeconds(30);
        var cancelled = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText.Contains("WAITFOR")) { rig.Entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }
            // The state read after the cancelled statement: slow on a busy server, bounded by Cleanup.Limit in the run.
            if (cmd.CommandText == "SELECT @@TRANCOUNT" && Volatile.Read(ref cancelled) == 1) await release.Task;
            return FakeResult.Rows(("a", typeof(int)));
        };
        var s = rig.Open();

        var run = rig.Run(s, Stuck);
        await rig.Entered.Task.WaitAsync(Wait);
        Volatile.Write(ref cancelled, 1);
        rig.Executions.Cancel(run);

        await rig.Until(() => rig.Messages(run).Any(m => m.Message.Contains("still finishing up")));
        Assert.DoesNotContain(rig.Messages(run), m => m.Message.Contains("estart the engine"));
        release.SetResult();
        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
    }

    [Fact]
    public async Task A_run_still_in_its_driver_call_is_told_it_may_end_by_itself_before_it_is_reported_stuck()
    {
        await using var rig = new Rig();
        rig.Provider.CloseAbortsCommand = false;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.StuckOn("WAITFOR", async (_, _) => { await release.Task; throw new InvalidOperationException("gone"); });
        var s = rig.Open();

        var run = rig.Run(s, Stuck);
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        await rig.Until(() => rig.Messages(run).Any(m => m.Severity == Severity.Warning && m.Message.Contains("may still end by itself")));
        await rig.Until(() => rig.Messages(run).Any(m => m.Severity == Severity.Error && m.Message.Contains("Restart the engine")));
        var order = rig.Messages(run).Select(m => m.Message).ToList();
        Assert.True(order.FindIndex(m => m.Contains("may still end by itself")) < order.FindIndex(m => m.Contains("Restart the engine")));
        release.SetResult();
        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
    }

    [Fact]
    public async Task On_an_engine_where_closing_mid_command_is_unsafe_the_connection_is_kept_and_the_stuck_run_is_reported()
    {
        await using var rig = new Rig();
        rig.Provider.CloseAbortsCommand = false; // SQLite / DuckDB: in-process native engines
        rig.StuckOn("WAITFOR", (cmd, _) => UntilClosed(cmd));
        var s = rig.Open();

        var run = rig.Run(s, Stuck);
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        await rig.Until(() => rig.Messages(run).Any(m => m.Severity == Severity.Error && m.Message.Contains("Restart the engine")));
        var conn = rig.Provider.Opened.Single();
        Assert.Equal(ConnectionState.Open, conn.State);
        Assert.DoesNotContain(rig.Messages(run), m => m.Message.Contains("closed this tab's connection"));
        conn.Close(); // what a restart does
        await rig.Done(run);
    }

    /// <summary>
    /// D4 S03: ODP.NET's Close is no abort — measured against the fixture, Close() under a running
    /// <c>DBMS_SESSION.SLEEP(30)</c> returned only when the block ended (28.5 s, 3 of 3) — so Oracle is never closed
    /// mid-command: a run whose break the server never acknowledges is reported with the way out, its connection kept.
    /// (A cancel the server acknowledges ends the run and keeps the connection: OracleProviderIntegrationTests.)
    /// </summary>
    [Fact]
    public async Task Oracle_whose_close_waits_for_the_running_call_is_never_closed_and_an_unacknowledged_cancel_is_reported()
    {
        await using var rig = new Rig();
        Assert.False(((IDbProvider)TestOracle.Supported()).CloseAbortsCommand);
        rig.Provider.CloseAbortsCommand = ((IDbProvider)TestOracle.Supported()).CloseAbortsCommand;
        rig.StuckOn("WAITFOR", (cmd, _) => UntilClosed(cmd));
        var s = rig.Open();

        var run = rig.Run(s, Stuck);
        await rig.Entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        await rig.Until(() => rig.Messages(run).Any(m => m.Severity == Severity.Error && m.Message.Contains("Restart the engine")));
        var conn = rig.Provider.Opened.Single();
        Assert.Equal(ConnectionState.Open, conn.State);
        Assert.DoesNotContain(rig.Messages(run), m => m.Message.Contains("closed this tab's connection"));
        conn.Close(); // what a restart does
        await rig.Done(run);
    }

    /// <summary>
    /// D4 S04: a large value streamed in chunks (an Oracle CLOB through the provider's reader) is a long-running path of
    /// its own — the driver's command is done, only the value's reads go on. The cancel stops it between chunks; before
    /// the check a never-ending value read until the per-execution budget ran out, and Cancel waited for it.
    /// </summary>
    [Fact]
    public async Task Cancel_stops_a_large_value_streamed_in_chunks_and_frees_the_session()
    {
        await using var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = (_, _) => Task.FromResult(new FakeResult([FakeResult.Table([("c", typeof(string))], ["x"])]));
        rig.Provider.Shapes = _ =>
        [
            new ColumnShape(typeof(string), "CLOB", ColumnHint.LargeText)
            {
                OpenText = (_, _) => new OracleExecuteTests.EndlessText(() => { entered.TrySetResult(); Thread.Sleep(1); }),
            },
        ];
        var s = rig.Open();

        var run = rig.Run(s, "SELECT c FROM big");
        await entered.Task.WaitAsync(Wait);
        Assert.True(rig.Executions.Cancel(run).Cancelled);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(run)).State);
        Assert.Null(s.ActiveExecutionId);
        await rig.Until(() => s.ExecLock.CurrentCount == 1); // released just after query.done (ExecutionService)
        Assert.Equal(ConnectionState.Open, rig.Provider.Opened.Single().State); // stopped by the run's token, not by closing the connection
    }

    // ------------------------------------------------------------------ queued, connecting, tool runs

    [Fact]
    public async Task Cancelling_a_run_queued_behind_a_stuck_one_ends_it_at_once()
    {
        await using var rig = new Rig();
        rig.StuckOn("WAITFOR", (cmd, _) => UntilClosed(cmd));
        var s = rig.Open();
        var first = rig.Run(s, Stuck);
        await rig.Entered.Task.WaitAsync(Wait);

        var queued = rig.Run(s, "SELECT 1 AS a");
        await rig.Until(() => rig.Notifier.Of<QueryQueuedEvent>().Any(q => q.ExecutionId == queued));
        rig.Executions.Cancel(queued);
        var done = await rig.Done(queued).WaitAsync(Grace); // well before any escalation
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.Equal(first, s.ActiveExecutionId); // the stuck run is untouched

        rig.Executions.Cancel(first);
        await rig.Done(first);
    }

    [Fact]
    public async Task Cancel_while_the_connection_is_still_opening_ends_the_run()
    {
        await using var rig = new Rig();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnOpen = async ct => { opening.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
        var s = rig.Open();

        var run = rig.Run(s, "SELECT 1 AS a");
        await opening.Task.WaitAsync(Wait);
        rig.Executions.Cancel(run);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(run).WaitAsync(Grace)).State);
        await rig.Until(() => s.ExecLock.CurrentCount == 1); // released just after query.done (ExecutionService)
    }

    [Fact]
    public async Task A_grid_or_import_write_stuck_on_its_connection_is_ended_by_cancel()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var write = rig.Executions.RunToolAsync<int>(s, "-- write", async ctx =>
        {
            entered.TrySetResult();
            while (ctx.Connection.Db.State == ConnectionState.Open) await Task.Delay(10); // ignores ctx.Ct, like an unacknowledged cancel
            throw new InvalidOperationException("The connection was closed.");
        }, n => (n, null), started.SetResult);

        var id = await started.Task.WaitAsync(Wait);
        await entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(id);

        await Assert.ThrowsAsync<InvalidOperationException>(() => write.WaitAsync(Wait));
        Assert.Equal(ExecState.Cancelled, (await rig.Done(id)).State);
        await rig.Until(() => s.ExecLock.CurrentCount == 1); // released just after query.done (ExecutionService)
    }

    // ------------------------------------------------------------------ plans and interactive RPCs (M5)

    /// <summary>A plan provider whose EXPLAIN is one command on the run's connection (what every real one does).</summary>
    sealed class CommandPlans : Contract.Providers.IPlanProvider
    {
        public async Task<PlanResult> GetPlanAsync(System.Data.Common.DbConnection c, string sql, PlanMode mode, CancellationToken ct)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "EXPLAIN " + sql;
            await cmd.ExecuteNonQueryAsync(ct);
            return new PlanResult { Plan = new PlanTree { Statements = [] }, Raw = "[]", Format = "test" };
        }

        public PlanTree Parse(string raw) => new() { Statements = [] };
    }

    /// <summary>
    /// D7: a plan of several statements on a provider whose stop finds nothing to stop between two of them (TiDB keeps no
    /// pending KILL): the provider code sees the caller's cancel before the next statement (CallerCancel), so the plan ends
    /// at once, the next statement is never sent, and the driver's own cancel (4 s later) never has to close the connection.
    /// </summary>
    [Fact]
    public async Task A_cancel_between_the_statements_of_a_plan_stops_it_before_the_next_and_keeps_the_connection()
    {
        await using var rig = new Rig();
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        rig.Executions.DriverCancelDelay = TimeSpan.FromSeconds(30);
        rig.Provider.PlansImpl = new Querithm.Providers.MySql.TiDbPlans();
        string? id = null;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var explains = new List<string>();
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (!cmd.CommandText.StartsWith("EXPLAIN", StringComparison.Ordinal)) return FakeResult.None;
            lock (explains) explains.Add(cmd.CommandText);
            await ready.Task;
            if (explains.Count == 1) rig.Executions.Cancel(id!); // the first statement is done; the cancel lands before the second
            return FakeResult.Rows(("id", typeof(string)), ("estRows", typeof(string)), ("task", typeof(string)), ("access object", typeof(string)), ("operator info", typeof(string)));
        };
        var s = rig.Open();
        id = rig.Executions.Plan(new PlanParams { SessionId = s.Id, Sql = "SELECT 1; SELECT 2", Mode = PlanMode.Estimated }).ExecutionId!;
        ready.SetResult();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(ExecState.Cancelled, (await rig.Done(id)).State);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "ended by the driver's delayed cancel, not between the statements");
        Assert.Equal(["EXPLAIN FORMAT='verbose' SELECT 1"], explains);
        var conn = Assert.Single(rig.Provider.Opened);
        Assert.Equal(ConnectionState.Open, conn.State); // kept, not broken by the driver's cancel
    }

    /// <summary>
    /// D7: a read on the tab's pinned connection (definition, script, row counts) stopped by its deadline, where the read
    /// ends before the provider's stop has (TiDB: the KILL's round trip): the state read that follows the stopped read
    /// (PinnedReadAsync) starts only after the stop ended, so the stop never meets it and the tab is not told its
    /// transaction state is unknown when nothing changed.
    /// </summary>
    [Fact]
    public async Task The_state_read_after_a_stopped_pinned_read_waits_for_the_stop()
    {
        await using var rig = new Rig();
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long stopEnded = 0, stateReadAt = 0;
        rig.Provider.OnCancel = _ =>
        {
            stopStarted.TrySetResult();
            Thread.Sleep(300);
            Interlocked.Exchange(ref stopEnded, System.Diagnostics.Stopwatch.GetTimestamp());
        };
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        Assert.Equal(TxState.Open, s.TxState);
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (cmd.CommandText == "SELECT @@TRANCOUNT")
            {
                Interlocked.CompareExchange(ref stateReadAt, System.Diagnostics.Stopwatch.GetTimestamp(), 0);
                return FakeResult.Value(1);
            }
            if (cmd.CommandText != "SLOW READ") return FakeResult.None;
            await stopStarted.Task; // the read ends by itself as the stop goes out, before the stop's round trip ended
            throw new InvalidOperationException("Query execution was interrupted");
        };
        var objects = new Querithm.Core.Metadata.ObjectService(rig.Sessions, null!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<Exception>(() => objects.OnConnectionAsync(s.Id, null, async (c, dct) =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SLOW READ";
            return await cmd.ExecuteScalarAsync(dct);
        }, deadline.Token));
        Assert.True(Interlocked.Read(ref stateReadAt) > Interlocked.Read(ref stopEnded) && Interlocked.Read(ref stopEnded) > 0,
            "the state read started while the stop was still on its way");
        Assert.Equal(TxState.Open, s.TxState); // read as it is, not "unknown"
    }

    /// <summary>
    /// D7: a read on the tab's pinned connection is stopped at its deadline (TiDB: KILL QUERY over a side connection, which
    /// names the connection). What the tab does next there — a run, COMMIT, a database switch — starts only after that stop
    /// and the read's own state read are over: nothing is stopped in its place (1317), and no two commands overlap on the
    /// connection, which the driver refuses (OPEN-ITEMS 2026-12-09).
    /// </summary>
    [Theory]
    [InlineData("run")]
    [InlineData("commit")]
    [InlineData("use")]
    public async Task What_the_tab_does_next_waits_for_a_stopped_pinned_read_to_be_over(string next)
    {
        await using var rig = new Rig();
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long stopEnded = 0, nextAt = 0;
        int running = 0, overlaps = 0;
        rig.Provider.OnCancel = _ =>
        {
            stopStarted.TrySetResult();
            Thread.Sleep(600);
            Interlocked.Exchange(ref stopEnded, System.Diagnostics.Stopwatch.GetTimestamp());
        };
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (Interlocked.Increment(ref running) > 1) Interlocked.Increment(ref overlaps);
            try
            {
                if (cmd.CommandText == "SELECT @@TRANCOUNT") { await Task.Delay(100); return FakeResult.Value(Volatile.Read(ref nextAt) != 0 && next == "commit" ? 0 : 1); }
                if (cmd.CommandText == "SLOW READ") { await stopStarted.Task; throw new InvalidOperationException("Query execution was interrupted"); }
                if (cmd.CommandText == "UPDATE t SET v = 1" || cmd.CommandText.StartsWith("COMMIT", StringComparison.Ordinal) || cmd.CommandText.StartsWith("USE", StringComparison.Ordinal))
                    Interlocked.CompareExchange(ref nextAt, System.Diagnostics.Stopwatch.GetTimestamp(), 0);
                return FakeResult.None;
            }
            finally { Interlocked.Decrement(ref running); }
        };
        var read = SlowRead(rig, s);
        await stopStarted.Task.WaitAsync(Wait);
        if (next == "run") Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "UPDATE t SET v = 1"))).State);
        else if (next == "commit") await rig.Sessions.TxAsync(s.Id, "commit", default);
        else
        {
            await rig.Sessions.ChangeDatabaseAsync(new ChangeDatabaseParams { SessionId = s.Id, Database = "other" }, default);
            Interlocked.CompareExchange(ref nextAt, System.Diagnostics.Stopwatch.GetTimestamp(), 0);
        }
        await Assert.ThrowsAnyAsync<Exception>(() => read);
        Assert.True(Interlocked.Read(ref stopEnded) > 0 && Interlocked.Read(ref nextAt) > Interlocked.Read(ref stopEnded), $"{next} started while the read's stop was still on its way");
        Assert.Equal(0, overlaps);
        Assert.Equal(1, s.ExecLock.CurrentCount);
    }

    sealed class ReadError(string? state) : System.Data.Common.DbException("the read failed")
    {
        public override string? SqlState => state;
    }

    /// <summary>
    /// A read on the tab's connection that failed without a cancel. The server may have ended the transaction with it (a deadlock's victim), or
    /// the driver (SqlClient's time limit, whose stop rolls back under XACT_ABORT ON): it is asked. "A command is already in progress" means
    /// that the tab's query has the connection, and nothing is asked on it; Npgsql gives that as a database error, the other drivers do not.
    /// </summary>
    [Theory]
    [InlineData(false, "the server's error", true)]
    [InlineData(false, "the driver's time limit", true)]
    [InlineData(false, "busy", false)]
    [InlineData(true, "the server's error", true)]
    [InlineData(true, "busy", false)]
    public async Task A_read_that_failed_asks_for_the_transaction_unless_the_connection_is_busy(bool pg, string how, bool asks)
    {
        await using var rig = new Rig();
        if (pg) rig.Provider.Transactions = new FakePgTransactions();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var stateReads = 0;
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText.StartsWith("SAVEPOINT", StringComparison.Ordinal)) return Task.FromException<FakeResult>(new ReadError(null)); // so nothing guards the read
            if (cmd.CommandText is "SELECT @@TRANCOUNT" or "SELECT pg_current_xact_id_if_assigned()") stateReads++;
            return Task.FromResult(FakeResult.None);
        };
        Exception error = how == "busy" && !pg ? new InvalidOperationException("already in use") : new ReadError(how == "the server's error" ? "40P01" : null);
        Task<int> Read()
        {
            if (asks) ((FakeDbConnection)s.Pinned!.Db).TxDepth = 0; // rolled back
            return Task.FromException<int>(error);
        }
        var why = await Assert.ThrowsAnyAsync<Exception>(() => rig.Sessions.PinnedReadAsync(s, s.Pinned!, Read, CancellationToken.None));
        Assert.Equal(asks, stateReads > 0);
        Assert.Equal(asks ? TxState.None : TxState.Open, s.TxState);
        if (asks) Assert.Contains("the transaction that was open on this tab has ended", Assert.IsType<QuerithmException>(why).Message);
        else Assert.Same(error, why);
    }

    /// <summary>
    /// The state read after a failed read gives the connection back to the pool where no transaction is left. While a run of the tab has the
    /// connection that would hand it to a second borrower: the run reads the state itself when it ends.
    /// </summary>
    [Fact]
    public async Task A_read_that_failed_beside_the_tabs_run_leaves_the_connection_to_the_run()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var conn = s.Pinned!;
        var stateReads = 0;
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText == "SELECT @@TRANCOUNT") stateReads++;
            return Task.FromResult(FakeResult.None);
        };
        var error = new ReadError("40001");
        Task<int> Read()
        {
            ((FakeDbConnection)conn.Db).TxDepth = 0; // the run's COMMIT, between two of its batches
            return Task.FromException<int>(error);
        }
        await s.ExecLock.WaitAsync(); // the run
        try
        {
            Assert.Same(error, await Assert.ThrowsAnyAsync<Exception>(() => rig.Sessions.PinnedReadAsync(s, conn, Read, CancellationToken.None)));
            Assert.Equal((0, conn, ConnLifecycle.Leased), (stateReads, s.Pinned, conn.State));
            // The run ended meanwhile and gave the connection back: nothing is asked on what may be somebody else's.
            Assert.Same(error, await Assert.ThrowsAnyAsync<Exception>(() => rig.Sessions.PinnedReadAsync(s, conn, () => { s.Pinned = null; return Read(); }, CancellationToken.None)));
            Assert.Equal(0, stateReads);
        }
        finally { s.ExecLock.Release(); }
        // Nor with the tab free again: the connection is not the tab's any more.
        s.Pinned = conn;
        Assert.Same(error, await Assert.ThrowsAnyAsync<Exception>(() => rig.Sessions.PinnedReadAsync(s, conn, () => { s.Pinned = null; return Read(); }, CancellationToken.None)));
        Assert.Equal((0, 1), (stateReads, s.ExecLock.CurrentCount));
    }

    /// <summary>A trace that takes part in nothing: the server has it, and it reports no event.</summary>
    sealed class QuietTrace : ITraceProvider
    {
        public int Dropped;
        public Func<CancellationToken, Task>? Starting;
        public Task<CapabilityInfo> CheckAsync(System.Data.Common.DbConnection connection, CancellationToken ct) => Task.FromResult(CapabilityInfo.Yes);
        public Task StartAsync(System.Data.Common.DbConnection control, string sessionName, int spid, CancellationToken ct) => Starting?.Invoke(ct) ?? Task.CompletedTask;
        public Task<IReadOnlyList<TraceEvent>> PollAsync(System.Data.Common.DbConnection control, string sessionName, long afterSeq, CancellationToken ct) => Task.FromResult<IReadOnlyList<TraceEvent>>([]);
        public Task StopAsync(System.Data.Common.DbConnection control, string sessionName, CancellationToken ct) { Interlocked.Increment(ref Dropped); return Task.CompletedTask; }
        public Task DropOrphansAsync(System.Data.Common.DbConnection control, string prefix, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// A trace stopped while the tab runs a script with no transaction open. Before: the pinned connection went back to the pool at
    /// once, another tab got it, and the script's next batch ran on it beside that tab's query.
    /// </summary>
    [Fact]
    public async Task A_trace_stopped_in_the_middle_of_a_run_leaves_the_connection_to_the_run()
    {
        await using var rig = new Rig();
        rig.Provider.Trace = new QuietTrace();
        await using var traces = new Core.Diagnostics.TraceService(rig.Sessions, rig.Notifier, Log.Null);
        var (s, other) = (rig.Open(), rig.Open());
        var trace = await traces.StartAsync(new TraceStartParams { SessionId = s.Id }, default);
        var conn = s.Pinned!;
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Data.Common.DbConnection? second = null, others = null;
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (cmd.CommandText.Contains("FIRST")) { rig.Entered.TrySetResult(); await stopped.Task; }
            else if (cmd.CommandText.Contains("SECOND")) second = cmd.Fake;
            else if (cmd.CommandText.Contains("OTHER")) others = cmd.Fake;
            return FakeResult.None;
        };
        var run = rig.Run(s, "SELECT 'FIRST'\nGO\nSELECT 'SECOND'");
        await rig.Entered.Task.WaitAsync(Wait);
        await traces.StopAsync(trace).WaitAsync(Wait);
        Assert.Equal((conn, ConnLifecycle.Leased, false), (s.Pinned, conn.State, s.TracePinned));
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(other, "SELECT 'OTHER'"))).State);
        stopped.TrySetResult();
        Assert.Equal(ExecState.Done, (await rig.Done(run)).State);
        Assert.Same(conn.Db, second);
        Assert.NotSame(conn.Db, others);
        // The run's end gives it back: nothing stays leased.
        var pool = rig.Sessions.PoolFor(s);
        await rig.Until(() => s.Pinned == null && pool.IdleCount == pool.Total);
        Assert.Equal(1, s.ExecLock.CurrentCount);
    }

    /// <summary>With the tab at rest, the end of the trace gives the connection back itself; a transaction the user has open keeps it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_trace_stopped_with_the_tab_at_rest_gives_the_connection_back_unless_a_transaction_is_open(bool open)
    {
        await using var rig = new Rig();
        rig.Provider.Trace = new QuietTrace();
        await using var traces = new Core.Diagnostics.TraceService(rig.Sessions, rig.Notifier, Log.Null);
        var s = rig.Open();
        var trace = await traces.StartAsync(new TraceStartParams { SessionId = s.Id }, default);
        var conn = s.Pinned!;
        if (open) await rig.Sessions.TxAsync(s.Id, "begin", default);
        await traces.StopAsync(trace).WaitAsync(Wait);
        Assert.Equal((open ? conn : null, open ? ConnLifecycle.Leased : ConnLifecycle.Idle, 1), (s.Pinned, conn.State, s.ExecLock.CurrentCount));
        if (!open) return;
        await rig.Sessions.TxAsync(s.Id, "commit", default);
        Assert.Equal((null, ConnLifecycle.Idle), (s.Pinned, conn.State));
    }

    /// <summary>
    /// A session that closes and the app's end wait for no tab: the caller of the first may have the tab in hand itself, and the second
    /// has 2 s in all to take every trace off the server.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_trace_ended_by_its_session_or_by_the_app_waits_for_no_tab(bool app)
    {
        await using var rig = new Rig();
        var provider = new QuietTrace();
        rig.Provider.Trace = provider;
        await using var traces = new Core.Diagnostics.TraceService(rig.Sessions, rig.Notifier, Log.Null) { TabWait = Timeout.InfiniteTimeSpan };
        var (s, other) = (rig.Open(), rig.Open());
        foreach (var x in new[] { s, other })
        {
            await traces.StartAsync(new TraceStartParams { SessionId = x.Id }, default);
            await x.ExecLock.WaitAsync(); // a run that does not stop, or the caller
        }
        if (app) await traces.DisposeAsync().AsTask().WaitAsync(Wait);
        else await traces.StopForSessionAsync(s.Id).WaitAsync(Wait);
        Assert.Equal((app ? 2 : 1, false, !app), (provider.Dropped, s.TracePinned, other.TracePinned));
        foreach (var x in new[] { s, other }) x.ExecLock.Release();
    }

    /// <summary>
    /// A tab closed while the server makes its trace: the statement is cut short, but what it had made by then is taken off the server.
    /// Nothing else would: the app drops the traces it knows of, and this one never got that far.
    /// </summary>
    [Fact]
    public async Task A_trace_cut_short_as_the_server_makes_it_is_dropped_there()
    {
        await using var rig = new Rig();
        var making = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new QuietTrace { Starting = async ct => { making.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); } };
        rig.Provider.Trace = provider;
        await using var traces = new Core.Diagnostics.TraceService(rig.Sessions, rig.Notifier, Log.Null);
        var s = rig.Open();
        rig.Open(); // the profile stays in use
        var pool = rig.Sessions.PoolFor(s);
        var starting = traces.StartAsync(new TraceStartParams { SessionId = s.Id }, default);
        await making.Task.WaitAsync(Wait);
        await traces.StopForSessionAsync(s.Id).WaitAsync(Wait);
        await rig.Sessions.CloseAsync(new SessionCloseParams { SessionId = s.Id }).WaitAsync(Wait);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting.WaitAsync(Wait));
        await rig.Until(() => pool.IdleCount == pool.Total);
        Assert.Equal((1, null, false), (provider.Dropped, s.Pinned, s.TracePinned));
    }

    /// <summary>A trace whose tab closed without a word to it (its start registered it between the close's look for traces and the close) ends by itself.</summary>
    [Fact]
    public async Task A_trace_ends_by_itself_once_its_tab_is_gone()
    {
        await using var rig = new Rig();
        var provider = new QuietTrace();
        rig.Provider.Trace = provider;
        await using var traces = new Core.Diagnostics.TraceService(rig.Sessions, rig.Notifier, Log.Null);
        var s = rig.Open();
        rig.Open(); // the profile stays in use
        var pool = rig.Sessions.PoolFor(s);
        await traces.StartAsync(new TraceStartParams { SessionId = s.Id }, default);
        await rig.Sessions.CloseAsync(new SessionCloseParams { SessionId = s.Id }).WaitAsync(Wait);
        await rig.Until(() => Volatile.Read(ref provider.Dropped) == 1 && pool.IdleCount == pool.Total);
    }

    /// <summary>
    /// A tab closed while its trace still signs in, whether the sign-in hears of it or not. Before: the trace began for a tab that was
    /// gone, and kept its two connections until the app ended.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tab_closed_while_its_trace_starts_leaves_no_trace_and_no_connection_behind(bool hears)
    {
        await using var rig = new Rig();
        var provider = new QuietTrace();
        rig.Provider.Trace = provider;
        await using var traces = new Core.Diagnostics.TraceService(rig.Sessions, rig.Notifier, Log.Null);
        var s = rig.Open();
        rig.Open(); // the profile stays in use
        var pool = rig.Sessions.PoolFor(s);
        var (signingIn, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        rig.Provider.OnOpen = async ct => { signingIn.TrySetResult(); await go.Task.WaitAsync(hears ? ct : default); };
        var starting = traces.StartAsync(new TraceStartParams { SessionId = s.Id }, default);
        await signingIn.Task.WaitAsync(Wait);
        await traces.StopForSessionAsync(s.Id).WaitAsync(Wait);
        await rig.Sessions.CloseAsync(new SessionCloseParams { SessionId = s.Id }).WaitAsync(Wait);
        if (!hears) go.TrySetResult();
        await Assert.ThrowsAnyAsync<Exception>(() => starting.WaitAsync(Wait));
        await rig.Until(() => pool.IdleCount == pool.Total);
        Assert.Equal((null, false, 0), (s.Pinned, s.TracePinned, provider.Dropped));
    }

    /// <summary>
    /// A write of Querithm's own on a tab that a trace keeps on its connection. The end of the user's transaction is told though the
    /// connection stays; a connection lost behind the write's own COMMIT is not told as a rollback, and one lost in that COMMIT is left to
    /// the write's error, which says that the outcome is unknown.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_write_on_a_traced_tab_tells_what_really_happened(bool transaction, bool fails)
    {
        await using var rig = new Rig();
        rig.Provider.Trace = new QuietTrace();
        await using var traces = new Core.Diagnostics.TraceService(rig.Sessions, rig.Notifier, Log.Null);
        var s = rig.Open();
        await traces.StartAsync(new TraceStartParams { SessionId = s.Id }, default);
        var conn = s.Pinned!;
        if (transaction) await rig.Sessions.TxAsync(s.Id, "begin", default);
        string? id = null;
        var write = rig.Executions.RunToolAsync(s, "grid save", async _ =>
        {
            if (transaction) await LostTransaction(conn);
            else conn.Db.Close();
            if (fails) throw new QuerithmException("connLost", "Whether the rows were written is unknown.");
            return 1;
        }, r => ((long?)r, null), x => id = x);
        if (fails) await Assert.ThrowsAnyAsync<Exception>(() => write);
        else await write.WaitAsync(Wait);
        var done = await rig.Done(id!);
        if (transaction) Assert.Equal([ExecutionService.EndedMeanwhile], done.Notices!);
        else if (fails) Assert.Null(done.Notices);
        else Assert.Equal([ExecutionService.KeptConnectionLost], done.Notices!);
        Assert.DoesNotContain(rig.Messages(id!), m => m.Message == SessionManager.TransactionGone);
        Assert.Equal((fails ? ExecState.Failed : ExecState.Done, TxState.None), (done.State, s.TxState));
        Assert.Equal(transaction ? conn : null, s.Pinned);
    }

    /// <summary>
    /// The same tab, where the server says that no transaction is open: the write has its own COMMIT, so a connection lost behind it takes
    /// nothing back, and one lost in the COMMIT is left to the write's error.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_of_its_own_on_a_tab_that_did_not_know_its_state_is_not_told_as_rolled_back(bool fails)
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var conn = s.Pinned!;
        ((FakeDbConnection)conn.Db).TxDepth = 0;
        s.TxState = TxState.Unknown;
        string? id = null;
        var write = rig.Executions.RunToolAsync(s, "grid save", async ctx =>
        {
            Assert.False(await ctx.InTransactionAsync("write"));
            conn.Db.Close();
            if (fails) throw new QuerithmException("outcomeUnknown", "Whether the rows were written is unknown.");
            return 1;
        }, r => ((long?)r, null), x => id = x);
        if (fails) await Assert.ThrowsAsync<QuerithmException>(() => write.WaitAsync(Wait));
        else await write.WaitAsync(Wait);
        var done = await rig.Done(id!);
        if (fails) Assert.Null(done.Notices);
        else Assert.Equal([ExecutionService.KeptConnectionLost], done.Notices!);
        Assert.DoesNotContain(rig.Messages(id!), m => m.Message == SessionManager.TransactionGone);
        Assert.Equal((TxState.None, null), (s.TxState, s.Pinned));
    }

    /// <summary>A plan runs the same way as such a write, and writes nothing: its connection lost in the user's transaction is told without one.</summary>
    [Fact]
    public async Task A_connection_lost_behind_a_plan_is_not_told_as_a_lost_write()
    {
        await using var rig = new Rig();
        rig.Provider.PlansImpl = new CommandPlans();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var conn = s.Pinned!;
        rig.Provider.Handler = (cmd, _) => { conn.Db.Close(); return Task.FromResult(FakeResult.None); };
        var id = rig.Executions.Plan(new PlanParams { SessionId = s.Id, Sql = "SELECT 1", Mode = PlanMode.Estimated }).ExecutionId!;
        var done = await rig.Done(id);
        Assert.Equal((ExecState.Done, null), (done.State, done.Notices));
        Assert.Equal([SessionManager.TransactionGone], rig.Messages(id).Select(m => m.Message));
        Assert.Equal((TxState.None, null), (s.TxState, s.Pinned));
    }

    /// <summary>
    /// A tab that did not know its transaction's state ("TX ?"): the write asks the server, goes into the open transaction, and the
    /// connection is lost behind it, before or while the state is read. Before: nothing was said, or that only temporary tables were gone.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_write_that_went_into_a_transaction_the_tab_did_not_know_of_is_told_as_lost_with_it(bool known, bool whileTheStateIsRead)
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var conn = s.Pinned!;
        if (!known) s.TxState = TxState.Unknown;
        string? id = null;
        await rig.Executions.RunToolAsync(s, "grid save", async ctx =>
        {
            Assert.True(await ctx.InTransactionAsync("write"));
            if (!whileTheStateIsRead) conn.Db.Close();
            else rig.Provider.Handler = (cmd, _) =>
            {
                if (!cmd.CommandText.Contains("@@TRANCOUNT")) return Task.FromResult(FakeResult.None);
                conn.Db.Close();
                throw new InvalidOperationException("the connection is broken");
            };
            return 1;
        }, r => ((long?)r, null), x => id = x).WaitAsync(Wait);
        var done = await rig.Done(id!);
        Assert.Equal([ExecutionService.WrittenAndLost], done.Notices!);
        Assert.Equal((ExecState.Done, TxState.None, null, 1), (done.State, s.TxState, s.Pinned, s.LostTransactions));
    }

    /// <summary>
    /// A run that begins while the trace still signs in. Before: it signed in on a second connection, and with a transaction left open
    /// there it took the pin: the trace watched a connection that the tab did not use, and nobody gave that one back.
    /// </summary>
    [Fact]
    public async Task A_run_that_begins_while_a_trace_starts_waits_and_runs_on_the_traced_connection()
    {
        await using var rig = new Rig();
        rig.Provider.Trace = new QuietTrace();
        await using var traces = new Core.Diagnostics.TraceService(rig.Sessions, rig.Notifier, Log.Null);
        var s = rig.Open();
        var (signingIn, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        rig.Provider.OnOpen = async ct => { signingIn.TrySetResult(); await go.Task.WaitAsync(ct); };
        System.Data.Common.DbConnection? used = null;
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText.Contains("BEGIN TRAN")) { used = cmd.Fake; cmd.Fake.TxDepth = 1; }
            return Task.FromResult(FakeResult.None);
        };
        var starting = traces.StartAsync(new TraceStartParams { SessionId = s.Id }, default);
        await signingIn.Task.WaitAsync(Wait);
        var run = rig.Run(s, "BEGIN TRAN");
        await Task.Delay(100); // time for the run to sign in on its own, as it did
        go.TrySetResult();
        var trace = await starting.WaitAsync(Wait);
        Assert.Equal(ExecState.Done, (await rig.Done(run)).State);
        Assert.Same(s.Pinned!.Db, used);
        Assert.Equal((TxState.Open, 2), (s.TxState, rig.Sessions.PoolFor(s).Total)); // the tab's connection and the trace's own
        await rig.Sessions.TxAsync(s.Id, "rollback", default);
        await traces.StopAsync(trace).WaitAsync(Wait);
        Assert.Null(s.Pinned);
    }

    /// <summary>With the tab in hand the transaction is asked for, whether the read took the tab itself or its caller has it (a lease, the grid's row tokens).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_read_that_failed_with_the_tab_in_hand_asks_and_leaves_the_lock_as_it_was(bool lockHeld)
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var conn = s.Pinned!;
        if (lockHeld) await s.ExecLock.WaitAsync();
        var why = await Assert.ThrowsAsync<QuerithmException>(() => rig.Sessions.PinnedReadAsync(s, conn, () => LostTransaction(conn), CancellationToken.None, lockHeld));
        Assert.Equal("txLost", why.Code);
        Assert.Equal((null, ConnLifecycle.Idle, lockHeld ? 0 : 1), (s.Pinned, conn.State, s.ExecLock.CurrentCount));
    }

    /// <summary>What the server answers a read that it chose as a deadlock's victim: the transaction went with it.</summary>
    static Task<int> LostTransaction(PhysicalConnection conn)
    {
        ((FakeDbConnection)conn.Db).TxDepth = 0;
        return Task.FromException<int>(new ReadError("40001"));
    }

    /// <summary>
    /// A read ended the tab's transaction and a run of the tab took the tab before the read could ask: the run's own statement was saved on
    /// its own. It succeeded, so nothing but the read's word tells it that the work before it is gone, and the run queued behind it too.
    /// </summary>
    [Fact]
    public async Task A_transaction_that_a_read_lost_beside_a_run_is_told_by_that_run()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.StuckOn("UPDATE a", async (_, _) => { await goOn.Task; return FakeResult.None; });
        var first = rig.Run(s, "UPDATE a SET v = 1");
        await rig.Entered.Task.WaitAsync(Wait);
        var queued = rig.Run(s, "UPDATE b SET v = 1");
        await Assert.ThrowsAsync<ReadError>(() => rig.Sessions.PinnedReadAsync(s, s.Pinned!, () => LostTransaction(s.Pinned!), CancellationToken.None));
        goOn.SetResult();
        Assert.Equal(ExecState.Done, (await rig.Done(first)).State);
        Assert.Contains(rig.Messages(first), m => m.Severity == Severity.Warning && m.Message.Contains("what this run changed was saved on its own"));
        var refused = await rig.Done(queued);
        Assert.Equal(ExecState.Failed, refused.State);
        Assert.Contains("ended while this run waited", refused.Error!.Message);
    }

    /// <summary>
    /// The run beside the read ends the transaction itself, by its COMMIT or by DDL where that commits, and the read failed for a reason of
    /// its own: nothing was lost, nothing is said, and the run queued behind it runs.
    /// </summary>
    [Theory]
    [InlineData("COMMIT", false)]
    [InlineData("CREATE TABLE t (id int)", true)]
    public async Task A_run_that_ends_the_transaction_itself_beside_a_failed_read_tells_of_no_loss(string sql, bool ddlCommits)
    {
        await using var rig = new Rig();
        if (ddlCommits) rig.Provider.Transactions = new CommittingDdl();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.StuckOn(sql, async (cmd, _) => { await goOn.Task; cmd.Fake.TxDepth = 0; return FakeResult.None; });
        var ends = rig.Run(s, sql);
        await rig.Entered.Task.WaitAsync(Wait);
        var queued = rig.Run(s, "SELECT 1");
        await Assert.ThrowsAsync<ReadError>(() => rig.Sessions.PinnedReadAsync(s, s.Pinned!, () => Task.FromException<int>(new ReadError("HY000")), CancellationToken.None));
        goOn.SetResult();
        Assert.Equal((ExecState.Done, ExecState.Done), ((await rig.Done(ends)).State, (await rig.Done(queued)).State));
        Assert.DoesNotContain(rig.Messages(ends), m => m.Severity == Severity.Warning);
        Assert.Equal((TxState.None, 0), (s.TxState, s.LostTransactions));
    }

    /// <summary>
    /// The connection breaks while the state is read at the end of a run beside such a read: the run's changes went with the transaction, so
    /// they are not said to be saved. The loss of the connection is.
    /// </summary>
    [Fact]
    public async Task A_run_whose_connection_breaks_at_its_end_is_not_told_that_its_changes_were_saved()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.StuckOn("UPDATE a", async (_, _) => { await goOn.Task; return FakeResult.None; });
        var update = rig.Run(s, "UPDATE a SET v = 1");
        await rig.Entered.Task.WaitAsync(Wait);
        await Assert.ThrowsAsync<ReadError>(() => rig.Sessions.PinnedReadAsync(s, s.Pinned!, () => Task.FromException<int>(new ReadError("HY000")), CancellationToken.None));
        var handle = rig.Provider.Handler;
        rig.Provider.Handler = (cmd, ct) =>
        {
            if (cmd.CommandText != "SELECT @@TRANCOUNT") return handle(cmd, ct);
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(new InvalidOperationException("the connection is broken"));
        };
        goOn.SetResult();
        await rig.Done(update);
        Assert.DoesNotContain(rig.Messages(update), m => m.Message.Contains("saved on its own"));
        Assert.Contains(rig.Messages(update), m => m.Severity != Severity.Info && m.Message.Contains("connection"));
        Assert.Equal((TxState.None, null), (s.TxState, s.Pinned));
    }

    /// <summary>
    /// The read's word is still there when the user presses Commit (something else than a run had the tab): the server is asked first, so a
    /// COMMIT with nothing open, which MySQL answers with success, never reads as saved work. One that commits counts nothing as lost.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Commit_asks_first_when_a_failed_read_put_the_transaction_in_doubt(bool lost)
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var commits = 0;
        rig.Provider.Handler = (cmd, _) => { if (cmd.CommandText.StartsWith("COMMIT", StringComparison.Ordinal)) commits++; return Task.FromResult(FakeResult.None); };
        await s.ExecLock.WaitAsync(); // a change of the tab's database, say
        await Assert.ThrowsAsync<ReadError>(() => rig.Sessions.PinnedReadAsync(s, s.Pinned!,
            () => lost ? LostTransaction(s.Pinned!) : Task.FromException<int>(new ReadError("HY000")), CancellationToken.None));
        s.ExecLock.Release();
        if (lost) Assert.Equal("txNone", (await Assert.ThrowsAsync<QuerithmException>(() => rig.Sessions.TxAsync(s.Id, "commit", default))).Code);
        else await rig.Sessions.TxAsync(s.Id, "commit", default);
        Assert.Equal((lost ? 0 : 1, TxState.None, 0), (commits, s.TxState, s.LostTransactions));
    }

    /// <summary>A grid edit or an import has the tab when the read loses the transaction: it went well, but outside of it, and says so.</summary>
    [Fact]
    public async Task A_write_of_Querithms_own_tells_of_a_transaction_that_a_read_lost_beside_it()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var (entered, goOn) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var write = rig.Executions.RunToolAsync(s, "grid save", async _ => { entered.SetResult(); await goOn.Task; return 1; }, r => ((long?)r, null));
        await entered.Task.WaitAsync(Wait);
        await Assert.ThrowsAsync<ReadError>(() => rig.Sessions.PinnedReadAsync(s, s.Pinned!, () => LostTransaction(s.Pinned!), CancellationToken.None));
        goOn.SetResult();
        var (_, id) = await write.WaitAsync(Wait);
        Assert.Contains(rig.Messages(id), m => m.Severity == Severity.Warning && m.Message.Contains("what this run changed was saved on its own"));
        Assert.Contains("what this run changed was saved on its own", Assert.Single((await rig.Done(id)).Notices!));
        Assert.Equal((TxState.None, 1), (s.TxState, s.LostTransactions));
    }

    /// <summary>A write whose statement the server ended the transaction with (a deadlock's victim): its error speaks of the statement, and the work before it is gone too.</summary>
    [Fact]
    public async Task A_failed_write_of_Querithms_own_tells_of_the_transaction_that_ended_with_it()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        string? id = null;
        await Assert.ThrowsAsync<ReadError>(() => rig.Executions.RunToolAsync(s, "grid save", _ => LostTransaction(s.Pinned!), r => ((long?)r, null), x => id = x));
        var done = await rig.Done(id!);
        Assert.Equal(ExecState.Failed, done.State);
        Assert.Equal([ExecutionService.EndedMeanwhile], done.Notices!);
        Assert.Equal((TxState.None, null, 1), (s.TxState, s.Pinned, s.LostTransactions));
        // With no transaction open there is nothing to tell but the error.
        await Assert.ThrowsAsync<ReadError>(() => rig.Executions.RunToolAsync(s, "grid save", _ => Task.FromException<int>(new ReadError("40001")), r => ((long?)r, null), x => id = x));
        Assert.Null((await rig.Done(id!)).Notices);
    }

    /// <summary>A procedure that ends the transaction: the text does not show it, so only the read's word decides what is said.</summary>
    static void EndsInAProcedure(Rig rig) => rig.Provider.Handler = (cmd, _) =>
    {
        if (cmd.CommandText.Contains("EXEC finish")) cmd.Fake.TxDepth = 0;
        return Task.FromResult(FakeResult.None);
    };

    /// <summary>The word of such a read is about the transaction it ran in. One begun since, with BEGIN in a run or with the button, is not said to be lost when it ends.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reads_word_about_one_transaction_is_not_told_of_the_next(bool button)
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        await s.ExecLock.WaitAsync(); // something that has the tab, reads the state and leaves the read's word where it is
        await Assert.ThrowsAsync<ReadError>(() => rig.Sessions.PinnedReadAsync(s, s.Pinned!, () => LostTransaction(s.Pinned!), CancellationToken.None));
        await rig.Sessions.RefreshTxStateAsync(s, s.Pinned!, CancellationToken.None);
        s.ExecLock.Release();
        var lost = s.LostTransactions;
        if (button) await rig.Sessions.TxAsync(s.Id, "begin", default);
        else await rig.Done(rig.Run(s, "BEGIN TRAN"));
        Assert.Equal(TxState.Open, s.TxState);
        EndsInAProcedure(rig);
        var ends = rig.Run(s, "EXEC finish");
        Assert.Equal(ExecState.Done, (await rig.Done(ends)).State);
        Assert.Equal(TxState.None, s.TxState);
        Assert.DoesNotContain(rig.Messages(ends), m => m.Severity == Severity.Warning);
        Assert.Equal(lost, s.LostTransactions);
    }

    /// <summary>A read that failed for a reason that left the transaction alone (a lock not given in time): the run that has the tab finds it open, and nobody is told of a loss, then or when it ends.</summary>
    [Fact]
    public async Task A_transaction_that_outlived_a_failed_read_beside_a_run_is_not_told_as_lost()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.StuckOn("UPDATE a", async (_, _) => { await goOn.Task; return FakeResult.None; });
        var update = rig.Run(s, "UPDATE a SET v = 1");
        await rig.Entered.Task.WaitAsync(Wait);
        await Assert.ThrowsAsync<ReadError>(() => rig.Sessions.PinnedReadAsync(s, s.Pinned!, () => Task.FromException<int>(new ReadError("HY000")), CancellationToken.None));
        goOn.SetResult();
        await rig.Done(update);
        Assert.Equal(TxState.Open, s.TxState);
        EndsInAProcedure(rig);
        var ends = rig.Run(s, "EXEC finish");
        Assert.Equal(ExecState.Done, (await rig.Done(ends)).State);
        Assert.DoesNotContain(rig.Messages(update).Concat(rig.Messages(ends)), m => m.Severity == Severity.Warning);
        Assert.Equal(0, s.LostTransactions);
    }

    /// <summary>
    /// A tab closed while a background read (a definition, row counts) holds it: the close stops the read instead of waiting
    /// for its deadline, and closes the connection after it, not under it. TiDB's pinned read and a file database's read.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_the_tab_stops_the_read_that_holds_it(bool sessionOwned)
    {
        await using var rig = new Rig();
        if (sessionOwned) rig.Provider.Lifetime = ConnectionLifetime.SessionOwned;
        else rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        rig.Sessions.CloseWaitLimit = Wait;
        var (started, stopped) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        rig.Provider.OnCancel = _ => stopped.TrySetResult(); // the provider's stop ends the statement (TiDB)
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var (openWhenRead, stateReads) = (false, 0);
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText == "SELECT @@TRANCOUNT") stateReads++;
            if (cmd.CommandText != "SLOW READ") return FakeResult.None;
            started.TrySetResult();
            using var _ = ct.Register(() => stopped.TrySetResult());
            await stopped.Task;
            openWhenRead = cmd.Fake.State == ConnectionState.Open;
            throw new InvalidOperationException("Query execution was interrupted");
        };
        var read = SlowRead(rig, s, deadlineMs: 60_000);
        await started.Task.WaitAsync(Wait);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await rig.Sessions.CloseAsync(new SessionCloseParams { SessionId = s.Id, Force = true }).WaitAsync(Wait);
        Assert.True(sw.Elapsed < Wait / 2, $"the close took {sw.Elapsed}");
        await Assert.ThrowsAnyAsync<Exception>(() => read.WaitAsync(Wait));
        Assert.True(openWhenRead);
        Assert.Equal(0, stateReads); // the connection goes: nothing is read on it any more
        Assert.Equal(1, Assert.Single(rig.Provider.Opened).DisposeCount);
    }

    /// <summary>
    /// The server ended the open transaction and the connection lives (a deadlock: SQL Server 1205, MySQL / TiDB 1213;
    /// XACT_ABORT ON). A run that waited behind the failed one was meant for that transaction: it is refused, not committed
    /// on its own. A run sent afterwards is not concerned, also when the failed run ended the transaction itself.
    /// </summary>
    [Theory]
    [InlineData("query", "DEADLOCK")]
    [InlineData("query", "COMMIT; DEADLOCK")]
    [InlineData("tool", "DEADLOCK")]
    public async Task A_run_that_waited_behind_one_whose_transaction_the_server_ended_is_not_run_on_its_own(string kind, string sql)
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var (started, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var ran = 0;
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (cmd.CommandText == "UPDATE t SET v = 1") Interlocked.Increment(ref ran);
            if (!cmd.CommandText.Contains("DEADLOCK")) return FakeResult.None;
            started.TrySetResult();
            await go.Task;
            cmd.Fake.TxDepth = 0; // rolled back by the server; the connection stays
            throw new InvalidOperationException("deadlock victim");
        };
        Task first;
        if (kind == "query") first = rig.Done(rig.Run(s, sql));
        else
            first = rig.Executions.RunToolAsync(s, "grid save", async ctx =>
            {
                await using var cmd = ctx.Connection.Db.CreateCommand();
                cmd.CommandText = sql;
                return await cmd.ExecuteNonQueryAsync();
            }, r => (r, null));
        await started.Task.WaitAsync(Wait);
        var waiting = rig.Run(s, "UPDATE t SET v = 1");
        await rig.Until(() => rig.Notifier.Of<QueryQueuedEvent>().Any(q => q.ExecutionId == waiting));
        go.SetResult();
        Assert.Equal(kind == "tool", await Record.ExceptionAsync(() => first.WaitAsync(Wait)) is InvalidOperationException);
        var done = await rig.Done(waiting);
        Assert.Equal(ExecState.Failed, done.State);
        Assert.Contains("nothing was run", done.Error!.Message);
        Assert.Contains("the run before this one stopped early and left no transaction open", done.Error.Message); // true also where that run committed it
        Assert.Equal((0, TxState.None, ConnectionState.Open), (ran, s.TxState, Assert.Single(rig.Provider.Opened).State));
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "UPDATE t SET v = 1"))).State);
        Assert.Equal(1, ran);
    }

    /// <summary>No transaction was open when the failed run began: it opened the one the waiting run was sent into itself.</summary>
    [Theory]
    [InlineData("BEGIN TRAN; UPDATE t SET v = 0\nGO\nDEADLOCK", false, true)]
    [InlineData("BEGIN TRAN; UPDATE t SET v = 0; DEADLOCK", false, true)]
    [InlineData("BEGIN TRAN; UPDATE t SET v = 0\nGO\nDEADLOCK", true, true)] // the connection goes with it
    [InlineData("DEADLOCK", false, false)]
    [InlineData("BEGIN TRAN; UPDATE t SET v = 0; COMMIT\nGO\nSELECT 'DEADLOCK'", false, false)] // it ended its own: the next one never was in it
    [InlineData("BEGIN TRAN; UPDATE t SET v = 0; COMMIT; SELECT 'DEADLOCK'", false, false)]
    [InlineData("BEGIN TRY BEGIN TRAN; UPDATE t SET v = 0; COMMIT; SELECT 'DEADLOCK' END TRY BEGIN CATCH ROLLBACK; THROW END CATCH", false, false)]
    [InlineData("BEGIN TRAN; UPDATE t SET v = 0; COMMIT; BEGIN TRAN; SELECT 'DEADLOCK'", false, true)]
    [InlineData("SET IMPLICIT_TRANSACTIONS ON; UPDATE t SET v = 0\nGO\nDEADLOCK", false, true)] // no BEGIN: the UPDATE began it
    [InlineData("SET IMPLICIT_TRANSACTIONS ON; UPDATE t SET v = 0\nGO\nDEADLOCK", true, true)]
    [InlineData("SET IMPLICIT_TRANSACTIONS ON; SET IMPLICIT_TRANSACTIONS OFF; UPDATE t SET v = 0\nGO\nDEADLOCK", false, false)]
    [InlineData("SET IMPLICIT_TRANSACTIONS ON; UPDATE t SET v = 0; COMMIT\nGO\nUPDATE t SET v = 2\nGO\nDEADLOCK", false, true)] // after the COMMIT the next UPDATE began one
    [InlineData("DEADLOCK\nGO\nBEGIN TRAN; UPDATE t SET v = 0", true, true)] // stopped before the BEGIN
    [InlineData("DEADLOCK\nGO\nBEGIN TRAN; UPDATE t SET v = 0", false, false)] // the run went on, and the next one is in its transaction
    [InlineData("DEADLOCK\nGO\nBEGIN TRAN; UPDATE t SET v = 0; COMMIT", true, false)]
    public async Task A_run_that_waited_behind_one_that_lost_a_transaction_of_its_own_is_not_run_on_its_own(string sql, bool connectionGoes, bool refused)
    {
        await using var rig = new Rig();
        var reader = new Querithm.Providers.SqlServer.SqlServerProvider();
        rig.Provider.Moved = (text, after) => reader.MovesTables(text, after, null);
        var s = rig.Open();
        var (started, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var ran = 0;
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (cmd.CommandText == "UPDATE t SET v = 1") Interlocked.Increment(ref ran);
            if (!cmd.CommandText.Contains("DEADLOCK")) return FakeResult.None;
            started.TrySetResult();
            await go.Task;
            cmd.Fake.TxDepth = 0;
            if (connectionGoes) cmd.Fake.Break();
            throw new InvalidOperationException("deadlock victim");
        };
        var first = rig.Run(s, sql);
        await started.Task.WaitAsync(Wait);
        var waiting = rig.Run(s, "UPDATE t SET v = 1");
        await rig.Until(() => rig.Notifier.Of<QueryQueuedEvent>().Any(q => q.ExecutionId == waiting));
        go.SetResult();
        Assert.Equal(ExecState.Failed, (await rig.Done(first)).State);
        var done = await rig.Done(waiting);
        Assert.Equal((refused ? ExecState.Failed : ExecState.Done, refused ? 0 : 1), (done.State, ran));
        if (refused) Assert.Contains("nothing was run", done.Error!.Message);
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "UPDATE t SET v = 1"))).State); // asked for after it ended
    }

    [Fact]
    public async Task A_run_that_waited_behind_one_that_failed_and_left_the_transaction_open_runs_in_it()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (cmd.CommandText != "BAD") return FakeResult.None;
            await go.Task;
            throw new InvalidOperationException("syntax error");
        };
        var bad = rig.Run(s, "BAD");
        var waiting = rig.Run(s, "UPDATE t SET v = 1");
        await rig.Until(() => rig.Notifier.Of<QueryQueuedEvent>().Any(q => q.ExecutionId == waiting));
        go.SetResult();
        Assert.Equal(ExecState.Failed, (await rig.Done(bad)).State);
        Assert.Equal((ExecState.Done, TxState.Open), ((await rig.Done(waiting)).State, s.TxState));
    }

    /// <summary>Calls <see cref="OnClassify"/> before the engine's classification, which takes a moment on a large script.</summary>
    public class SlowClassify : System.Reflection.DispatchProxy
    {
        internal IDialectService Inner = null!;
        internal Action OnClassify = null!;
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IDialectService.Classify)) OnClassify();
            return method.Invoke(Inner, args);
        }
    }

    /// <summary>
    /// The transaction is lost after a run was asked for and before it waits for the tab (its text is being classified, its
    /// task not started): it was still meant for that transaction, so it is refused as one that waited is.
    /// </summary>
    [Theory]
    [InlineData("query")]
    [InlineData("plan")]
    [InlineData("tool")]
    public async Task A_transaction_lost_while_a_run_is_being_prepared_counts_as_lost_while_it_waited(string kind)
    {
        await using var rig = new Rig();
        rig.Provider.PlansImpl = new CommandPlans();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var lost = false;
        void Lose()
        {
            if (lost) return;
            lost = true;
            rig.Sessions.ConnectionLostAsync(s, s.Pinned!).GetAwaiter().GetResult();
        }
        var language = System.Reflection.DispatchProxy.Create<IDialectService, SlowClassify>();
        ((SlowClassify)(object)language).Inner = rig.Provider.Language;
        ((SlowClassify)(object)language).OnClassify = Lose;
        rig.Provider.Language = language;
        const string sql = "UPDATE t SET v = 1 WHERE id = 1";
        string message;
        if (kind == "tool")
            message = (await Assert.ThrowsAsync<QuerithmException>(() => rig.Executions.RunToolAsync(s, "grid save", _ => Task.FromResult(1), r => (r, null), _ => Lose()))).Message;
        else
        {
            var id = kind == "query" ? rig.Run(s, sql)
                : rig.Executions.Plan(new PlanParams { SessionId = s.Id, Sql = sql, Mode = PlanMode.Actual, ConfirmedRun = true }).ExecutionId!;
            var done = await rig.Done(id);
            Assert.Equal(ExecState.Failed, done.State);
            message = done.Error!.Message;
        }
        Assert.True(lost);
        Assert.Contains("nothing was run", message);
        Assert.DoesNotContain(rig.Provider.Opened, c => c.Log.Contains(sql));
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, sql))).State); // asked for afterwards: not concerned
    }

    /// <summary>
    /// A COMMIT's unknown outcome is about that transaction. One begun in the editor afterwards and lost for certain is
    /// reported as that: its changes were rolled back.
    /// </summary>
    [Fact]
    public async Task An_unknown_commit_outcome_does_not_outlive_the_next_transaction_begun_in_the_editor()
    {
        await using var rig = new Rig();
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnCancel = _ => { stopStarted.TrySetResult(); Thread.Sleep(400); };
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.StartsWith("COMMIT", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            cmd.Fake.Break();
            throw new InvalidOperationException("The connection was closed.");
        };
        await Assert.ThrowsAsync<QuerithmException>(() => rig.Sessions.TxAsync(s.Id, "commit", default));
        Assert.True(s.CommitOutcomeUnknown);

        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "BEGIN TRANSACTION"))).State);
        Assert.Equal((TxState.Open, false), (s.TxState, s.CommitOutcomeUnknown));
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (cmd.CommandText != "SLOW READ") return FakeResult.None;
            await stopStarted.Task;
            cmd.Fake.Break();
            throw new InvalidOperationException("Connection was closed");
        };
        var read = SlowRead(rig, s);
        await stopStarted.Task.WaitAsync(Wait);
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => rig.Sessions.TxAsync(s.Id, "commit", default));
        Assert.Equal("txLost", ex.Code);
        Assert.Contains("rolled its changes back", ex.Message);
        await Assert.ThrowsAnyAsync<Exception>(() => read);
    }

    /// <summary>A COMMIT whose connection broke may have committed: a second one that waited behind it must not say it did not.</summary>
    [Fact]
    public async Task A_commit_that_waited_behind_one_with_an_unknown_outcome_does_not_say_the_changes_were_rolled_back()
    {
        await using var rig = new Rig();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var (started, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (!cmd.CommandText.StartsWith("COMMIT", StringComparison.Ordinal)) return FakeResult.None;
            started.TrySetResult();
            await go.Task;
            cmd.Fake.Break();
            throw new InvalidOperationException("The connection was closed.");
        };
        var first = rig.Sessions.TxAsync(s.Id, "commit", default);
        await started.Task.WaitAsync(Wait);
        var second = rig.Sessions.TxAsync(s.Id, "commit", default); // waits for the tab
        Assert.False(second.IsCompleted);
        go.SetResult();
        await Assert.ThrowsAsync<QuerithmException>(() => first);
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => second);
        Assert.Equal("txNone", ex.Code);
        Assert.Contains("either committed it or the server rolled it back", ex.Message);
    }

    static Task<object?> SlowRead(Rig rig, Session s, int deadlineMs = 200, CancellationToken? stop = null)
    {
        var objects = new Querithm.Core.Metadata.ObjectService(rig.Sessions, null!);
        var deadline = stop ?? new CancellationTokenSource(deadlineMs).Token;
        return objects.OnConnectionAsync(s.Id, null, async (c, dct) =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SLOW READ";
            return await cmd.ExecuteScalarAsync(dct);
        }, deadline);
    }

    /// <summary>
    /// D7: the stopped read took the connection and the open transaction with it while the tab's next statement waited. Sent
    /// on a fresh connection it would commit on its own, so it is refused: nothing runs, and a COMMIT is not called done.
    /// </summary>
    [Theory]
    [InlineData("run")]
    [InlineData("commit")]
    public async Task A_statement_that_waited_for_a_transaction_that_was_lost_is_not_run_on_its_own(string next)
    {
        await using var rig = new Rig();
        rig.Provider.Traits = rig.Provider.Traits with { CancelsOnlyThroughProvider = true, FixedCommandTimeoutS = 0 };
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnCancel = _ => stopStarted.TrySetResult();
        var s = rig.Open();
        await rig.Sessions.TxAsync(s.Id, "begin", default);
        var ran = 0;
        rig.Provider.Handler = async (cmd, _) =>
        {
            if (cmd.CommandText == "UPDATE t SET v = 1") Interlocked.Increment(ref ran);
            if (cmd.CommandText != "SLOW READ") return FakeResult.None;
            reading.TrySetResult();
            await stopStarted.Task.WaitAsync(Wait);
            cmd.Fake.Break(); // the driver closed it: the KILL did not land
            throw new InvalidOperationException("Connection was closed");
        };
        // Queue the request while the read owns the transaction, before cancellation can lose it.
        using var stop = new CancellationTokenSource(Wait);
        var read = SlowRead(rig, s, stop: stop.Token);
        await reading.Task.WaitAsync(Wait);
        if (next == "run")
        {
            var id = rig.Run(s, "UPDATE t SET v = 1");
            stop.Cancel();
            var done = await rig.Done(id);
            Assert.Equal(ExecState.Failed, done.State);
            Assert.Contains("nothing was run", done.Error!.Message);
        }
        else
        {
            var commit = rig.Sessions.TxAsync(s.Id, "commit", default);
            stop.Cancel();
            Assert.Contains("nothing was committed", (await Assert.ThrowsAsync<QuerithmException>(() => commit)).Message);
        }
        Assert.Contains("transaction", (await Assert.ThrowsAsync<QuerithmException>(() => read)).Message);
        Assert.Equal((0, TxState.None), (ran, s.TxState));
        // Asked for again, it runs.
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "UPDATE t SET v = 1"))).State);
        Assert.Equal(1, ran);
    }

    [Fact]
    public async Task Cancel_ends_an_actual_plan_on_a_server_that_never_acknowledges_the_cancel()
    {
        await using var rig = new Rig();
        rig.Provider.PlansImpl = new CommandPlans();
        rig.StuckOn("EXPLAIN", (cmd, _) => UntilClosed(cmd));
        var s = rig.Open();

        var id = rig.Executions.Plan(new PlanParams { SessionId = s.Id, Sql = "DELETE FROM t WHERE id > 0", Mode = PlanMode.Actual, ConfirmedRun = true }).ExecutionId!;
        await rig.Entered.Task.WaitAsync(Wait);
        Assert.Equal(id, s.ActiveExecutionId); // a run the tab's Cancel reaches
        Assert.True(rig.Executions.Cancel(id).Cancelled);

        var done = await rig.Done(id);
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.Null(done.Notices); // a plan has a window of its own: its messages are shown there
        await rig.Until(() => s.ExecLock.CurrentCount == 1); // released just after query.done (ExecutionService)
        Assert.Null(s.ActiveExecutionId);
        // The escalation closed the connection the plan's transaction was on: it is discarded, never pooled again.
        var conn = Assert.Single(rig.Provider.Opened);
        Assert.NotEqual(ConnectionState.Open, conn.State);
        Assert.Contains("BEGIN TRANSACTION", conn.Log);
    }

    [Fact]
    public async Task A_cancel_that_lands_during_the_actual_plans_begin_still_rolls_its_transaction_back()
    {
        await using var rig = new Rig();
        rig.Provider.PlansImpl = new CommandPlans();
        string? id = null;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The server ran BEGIN; the cancel arrives before its reply, so the driver reports the command cancelled.
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText == "BEGIN TRANSACTION")
            {
                cmd.Fake.TxDepth++;
                await ready.Task;
                rig.Executions.Cancel(id!);
                throw new OperationCanceledException(ct);
            }
            return FakeResult.None;
        };
        var s = rig.Open();

        id = rig.Executions.Plan(new PlanParams { SessionId = s.Id, Sql = "DELETE FROM t WHERE id > 0", Mode = PlanMode.Actual, ConfirmedRun = true }).ExecutionId!;
        ready.SetResult();

        Assert.Equal(ExecState.Cancelled, (await rig.Done(id)).State);
        var conn = Assert.Single(rig.Provider.Opened);
        Assert.Contains("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION", conn.Log);
        Assert.DoesNotContain(conn.Log, l => l.StartsWith("EXPLAIN", StringComparison.Ordinal));
        Assert.Equal(0, conn.TxDepth);
        // Never pinned as the tab's "open transaction": the plan's own BEGIN was undone.
        Assert.Equal((TxState.None, (PhysicalConnection?)null), (s.TxState, s.Pinned));
    }

    [Fact]
    public async Task A_cancel_that_lands_during_the_actual_plans_savepoint_leaves_the_users_transaction_open()
    {
        await using var rig = new Rig();
        rig.Provider.PlansImpl = new CommandPlans();
        var s = rig.Open();
        Assert.Equal(ExecState.Done, (await rig.Done(rig.Run(s, "BEGIN TRAN"))).State);
        string? id = null;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText.StartsWith("SAVE TRANSACTION", StringComparison.Ordinal))
            {
                await ready.Task;
                rig.Executions.Cancel(id!);
                throw new OperationCanceledException(ct);
            }
            return FakeResult.None;
        };

        id = rig.Executions.Plan(new PlanParams { SessionId = s.Id, Sql = "DELETE FROM t WHERE id > 0", Mode = PlanMode.Actual, ConfirmedRun = true }).ExecutionId!;
        ready.SetResult();

        Assert.Equal(ExecState.Cancelled, (await rig.Done(id)).State);
        var conn = (FakeDbConnection)s.Pinned!.Db;
        // No rollback to a savepoint that may not exist, and never the user's whole transaction.
        Assert.DoesNotContain(conn.Log, l => l.Contains("ROLLBACK", StringComparison.Ordinal));
        Assert.Equal(TxState.Open, s.TxState);
    }

    /// <summary>A catalog that reads definitions with one command (the RPC path every engine's metadata takes).</summary>
    sealed class CommandCatalog : Contract.Providers.IMetadataProvider
    {
        public async Task<string?> GetDefinitionAsync(System.Data.Common.DbConnection c, ObjectRef obj, CancellationToken ct)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT definition FROM catalog";
            return (string?)await cmd.ExecuteScalarAsync(ct);
        }

        public Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(System.Data.Common.DbConnection c, CancellationToken ct) => throw new NotSupportedException();
        public Task<MetadataBundle> GetDetailsAsync(System.Data.Common.DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(System.Data.Common.DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dependency[]> GetDependenciesAsync(System.Data.Common.DbConnection c, ObjectRef obj, CancellationToken ct) => throw new NotSupportedException();
        public string ToEditableScript(string definition, Capabilities caps) => definition;
        public async Task<RowCount[]> GetRowCountsAsync(System.Data.Common.DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT definition_rows FROM catalog";
            await cmd.ExecuteScalarAsync(ct);
            return [.. objectIds.Select(id => new RowCount { ObjectId = id, Rows = 1 })];
        }
    }

    /// <summary>Script as with one catalog command, as every engine's scripter reads the catalog.</summary>
    sealed class CommandScripter : Contract.Providers.IObjectScripter
    {
        public async Task<string> ScriptAsync(System.Data.Common.DbConnection c, ObjectRef obj, ScriptKind kind, CancellationToken ct)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT definition_script FROM catalog";
            await cmd.ExecuteScalarAsync(ct);
            return "CREATE VIEW v AS SELECT 1";
        }
    }

    static async Task<(TestHostWithFake Host, string SessionId)> CatalogHost(Func<FakeDbCommand, CancellationToken, Task<FakeResult>> definitionRead, bool closeAborts,
        TimeSpan? deadline = null)
    {
        var h = new TestHostWithFake(deadline ?? TimeSpan.FromMilliseconds(300));
        h.Provider.ScripterImpl = new CommandScripter();
        h.Services.Objects.StopGrace = TimeSpan.FromMilliseconds(100);
        h.Provider.CloseAbortsCommand = closeAborts;
        h.Provider.MetadataImpl = new CommandCatalog();
        h.Provider.Handler = (cmd, ct) => cmd.CommandText.Contains("definition") ? definitionRead(cmd, ct) : Task.FromResult(FakeResult.Rows(("a", typeof(int))));
        var p = await h.Rpc.ProfileSave(new Profile { Id = "", Name = "srv", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        var s = await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "x" });
        return (h, s.SessionId);
    }

    static Task<DefinitionResult> ReadDefinition(TestHostWithFake h, string sid) =>
        h.Rpc.MetaDefinition(new DefinitionParams { SessionId = sid, Object = new ObjectRef { Schema = "dbo", Name = "v", Kind = ObjectKind.View } });

    [Fact]
    public async Task A_catalog_read_on_a_server_that_never_answers_ends_at_its_deadline_and_frees_the_connection()
    {
        var (h, sid) = await CatalogHost((cmd, _) => UntilClosed(cmd), closeAborts: true); // SQL Server: the cancel is never acknowledged
        await using var _ = h;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<QuerithmException>(() => ReadDefinition(h, sid)).WaitAsync(Wait);

        Assert.Equal("timeout", ex.Code);
        Assert.Contains("did not finish within", ex.Message);
        Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(5)), $"took {sw.Elapsed}");
        // The connection under the stuck read was closed, so the pool slot is not held for good.
        Assert.Contains(h.Provider.Opened, c => c.State != ConnectionState.Open);
    }

    [Fact]
    public async Task A_catalog_read_ends_at_its_deadline_where_the_driver_honours_the_token()
    {
        var (h, sid) = await CatalogHost(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return FakeResult.None; }, closeAborts: false);
        await using var _ = h;
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => ReadDefinition(h, sid)).WaitAsync(Wait);
        Assert.Equal("timeout", ex.Code);
        Assert.All(h.Provider.Opened, c => Assert.Equal(ConnectionState.Open, c.State)); // nothing closed: the cancel ended it
    }

    // ------------------------------------------------------------------ Cancel on Script as / Modify / Count rows

    /// <summary>
    /// The deadline is far away (the shipped 60 s): only meta.cancel can end these calls within the test's wait. Before
    /// the fix nothing could stop them, and the status item counted until the deadline.
    /// </summary>
    static readonly TimeSpan FarDeadline = TimeSpan.FromSeconds(60);

    static async Task<T> CancelledMidCall<T>(TestHostWithFake h, Func<string, Task<T>> call)
    {
        var running = h.Provider.Handler;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Provider.Handler = (cmd, ct) =>
        {
            if (cmd.CommandText.Contains("definition")) entered.TrySetResult();
            return running!(cmd, ct);
        };
        var id = "c" + Guid.NewGuid().ToString("N");
        var task = call(id);
        await entered.Task.WaitAsync(Wait);
        Assert.True((await h.Rpc.MetaCancel(new CallCancelParams { CancelId = id })).Cancelled);
        return await task.WaitAsync(Wait);
    }

    public static TheoryData<string> MetaCalls => new() { "script", "definition", "dependencies", "rowCounts" };

    static Task<object> Call(TestHostWithFake h, string sid, string what, string? cancelId)
    {
        var obj = new ObjectRef { Schema = "dbo", Name = "v", Kind = ObjectKind.View, ObjectId = 7 };
        return what switch
        {
            "script" => h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = obj, Kind = ScriptKind.Create, CancelId = cancelId }).ContinueWith(t => (object)t.GetAwaiter().GetResult(), TaskScheduler.Default),
            "definition" => h.Rpc.MetaDefinition(new DefinitionParams { SessionId = sid, Object = obj, CancelId = cancelId }).ContinueWith(t => (object)t.GetAwaiter().GetResult(), TaskScheduler.Default),
            "dependencies" => h.Rpc.MetaDependencies(new DefinitionParams { SessionId = sid, Object = obj, CancelId = cancelId }).ContinueWith(t => (object)t.GetAwaiter().GetResult(), TaskScheduler.Default),
            _ => h.Rpc.MetaRowCounts(new RowCountsParams { SessionId = sid, ObjectIds = [7], CancelId = cancelId }).ContinueWith(t => (object)t.GetAwaiter().GetResult(), TaskScheduler.Default),
        };
    }

    [Theory]
    [MemberData(nameof(MetaCalls))]
    public async Task Cancel_ends_a_metadata_call_on_a_server_that_never_acknowledges_it_and_frees_the_connection(string what)
    {
        var (h, sid) = await CatalogHost((cmd, _) => UntilClosed(cmd), closeAborts: true, FarDeadline); // SQL Server-like
        await using var _ = h;
        h.Provider.MetadataImpl = new CommandCatalog();
        if (what == "dependencies") h.Provider.MetadataImpl = new DependencyCatalog();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<QuerithmException>(() => CancelledMidCall(h, id => Call(h, sid, what, id)));

        Assert.Equal("cancelled", ex.Code);
        Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(5)), $"took {sw.Elapsed}");
        // The connection under the stuck read was closed, so the pool slot is not held for good, and nothing stays registered.
        Assert.Contains(h.Provider.Opened, c => c.State != ConnectionState.Open);
        Assert.Equal(0, h.Services.Calls.Running);
    }

    [Theory]
    [MemberData(nameof(MetaCalls))]
    public async Task Cancel_ends_a_metadata_call_where_the_driver_honours_the_token_and_the_next_call_works(string what)
    {
        var stuck = true;
        var (h, sid) = await CatalogHost(async (_, ct) =>
        {
            if (stuck) await Task.Delay(Timeout.Infinite, ct);
            return FakeResult.Value("CREATE VIEW v AS SELECT 1");
        }, closeAborts: false, FarDeadline);
        await using var _ = h;
        if (what == "dependencies") h.Provider.MetadataImpl = new DependencyCatalog();

        var ex = await Assert.ThrowsAsync<QuerithmException>(() => CancelledMidCall(h, id => Call(h, sid, what, id)));
        Assert.Equal("cancelled", ex.Code);
        Assert.All(h.Provider.Opened, c => Assert.Equal(ConnectionState.Open, c.State)); // nothing closed: the cancel ended it

        stuck = false;
        await Call(h, sid, what, "next-" + what).WaitAsync(Wait);
        Assert.Equal(0, h.Services.Calls.Running);
    }

    [Fact]
    public async Task A_cancel_that_overtakes_its_call_stops_the_call_as_it_starts()
    {
        var reads = 0;
        var (h, sid) = await CatalogHost((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(FakeResult.Value("CREATE VIEW v AS SELECT 1")); },
            closeAborts: false, FarDeadline);
        await using var _ = h;

        Assert.False((await h.Rpc.MetaCancel(new CallCancelParams { CancelId = "early" })).Cancelled);
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => Call(h, sid, "script", "early").WaitAsync(Wait));

        Assert.Equal("cancelled", ex.Code);
        Assert.Equal(0, reads);
        // The early cancel was used up: the same id runs normally next time.
        await Call(h, sid, "script", "early").WaitAsync(Wait);
    }

    [Fact]
    public async Task Without_a_cancel_id_a_metadata_call_still_ends_at_its_deadline()
    {
        var (h, sid) = await CatalogHost(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return FakeResult.None; }, closeAborts: false);
        await using var _ = h;
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => Call(h, sid, "rowCounts", null).WaitAsync(Wait));
        Assert.Equal("timeout", ex.Code);
    }

    /// <summary>Dependencies read with one command (Modify of a PostgreSQL trigger reads them first).</summary>
    sealed class DependencyCatalog : Contract.Providers.IMetadataProvider
    {
        readonly CommandCatalog _inner = new();
        public async Task<Dependency[]> GetDependenciesAsync(System.Data.Common.DbConnection c, ObjectRef obj, CancellationToken ct)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT definition_deps FROM catalog";
            await cmd.ExecuteScalarAsync(ct);
            return [];
        }

        public Task<string?> GetDefinitionAsync(System.Data.Common.DbConnection c, ObjectRef obj, CancellationToken ct) => _inner.GetDefinitionAsync(c, obj, ct);
        public Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(System.Data.Common.DbConnection c, CancellationToken ct) => throw new NotSupportedException();
        public Task<MetadataBundle> GetDetailsAsync(System.Data.Common.DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(System.Data.Common.DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
        public string ToEditableScript(string definition, Capabilities caps) => definition;
        public Task<RowCount[]> GetRowCountsAsync(System.Data.Common.DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) => _inner.GetRowCountsAsync(c, objectIds, ct);
    }

    /// <summary>
    /// Phase D6: a CockroachDB catalog read of Querithm's own that the cluster asked to retry (40001) waits before it runs
    /// again; a cancel in that pause (a refresh cancelled, the sidecar shutting down) ends it at once instead of after the
    /// pause, and it never runs again.
    /// </summary>
    [Fact]
    public async Task Cancel_during_a_CockroachDB_retry_pause_ends_the_read_at_once_and_it_never_runs_again()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var read = Querithm.Providers.Postgres.CockroachDb.CockroachDbErrors.ReadAsync<int>(_ =>
        {
            calls++;
            cts.CancelAfter(Grace);
            throw new Npgsql.PostgresException("restart transaction", "ERROR", "ERROR", "40001");
        }, cts.Token, _ => TimeSpan.FromHours(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Wait));
        Assert.Equal(1, calls);
    }

    /// <summary>A connection whose Close ends whatever read is waiting on it, as SqlClient's does for a command.</summary>
    sealed class ClosingConnection : System.Data.Common.DbConnection
    {
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        [System.Diagnostics.CodeAnalysis.AllowNull] public override string ConnectionString { get; set; } = "";
        public override string Database => "db";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => Closed.Task.IsCompleted ? ConnectionState.Closed : ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => Closed.TrySetResult();
        public override void Open() { }
        protected override System.Data.Common.DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override System.Data.Common.DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    [Fact]
    public async Task Test_connections_database_list_on_a_server_that_never_acknowledges_the_cancel_still_ends()
    {
        // The editor's Database list (TestDatabaseList): a SQL Server read whose cancel is never acknowledged ignores its
        // token; a grace after the limit the test's own connection is closed under it, so profile.test always answers.
        var conn = new ClosingConnection();
        var provider = new MetadataRefreshTests.FakeProvider(new MetadataRefreshTests.SlowMetadata())
        {
            CloseAbortsCommand = true,
            Databases = async _ => { await conn.Closed.Task; throw new InvalidOperationException("A severe error occurred on the current command."); },
        };
        using var cts = new CancellationTokenSource(Wait);
        var r = await TestDatabaseList.ReadAsync(provider, conn, cts.Token, TimeSpan.FromMilliseconds(50), Grace).WaitAsync(Wait);
        Assert.True(conn.Closed.Task.IsCompleted);
        Assert.Null(r.Databases);
        Assert.Contains("took too long", r.Note);
    }

    [Fact]
    public async Task Test_connections_database_list_leaves_the_connection_open_where_closing_is_unsafe_or_the_read_stopped()
    {
        // An engine where closing does not abort the command keeps its connection, even under a read that ignores the
        // token past the grace; a read that stops in time keeps it everywhere.
        var slow = new ClosingConnection();
        var unsafeClose = new MetadataRefreshTests.FakeProvider(new MetadataRefreshTests.SlowMetadata())
        {
            CloseAbortsCommand = false,
            Databases = async _ => { await Task.Delay(Grace * 3); return []; },
        };
        using (var cts = new CancellationTokenSource(Wait))
            await TestDatabaseList.ReadAsync(unsafeClose, slow, cts.Token, TimeSpan.FromMilliseconds(50), Grace).WaitAsync(Wait);
        Assert.False(slow.Closed.Task.IsCompleted, "closed where closing does not abort the command");

        var quick = new ClosingConnection();
        var stopsInTime = new MetadataRefreshTests.FakeProvider(new MetadataRefreshTests.SlowMetadata())
        {
            CloseAbortsCommand = true,
            Databases = async ct => { await Task.Delay(Timeout.Infinite, ct); return []; },
        };
        using (var cts = new CancellationTokenSource(Wait))
        {
            var r = await TestDatabaseList.ReadAsync(stopsInTime, quick, cts.Token, TimeSpan.FromMilliseconds(50), Grace).WaitAsync(Wait);
            Assert.Contains("took too long", r.Note);
        }
        await Task.Delay(Grace + Grace);
        Assert.False(quick.Closed.Task.IsCompleted, "closed after the read had stopped");
    }
}
