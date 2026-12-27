using System.Diagnostics;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Providers.ClickHouse;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;

namespace Querithm.Tests;

/// <summary>
/// Phase D5 failure paths against <see cref="FakeClickHouseServer"/> (no Docker): a connection dropped part-way through a
/// row, a response that stops sending, a KILL QUERY the server never acknowledges, Close under a blocked read. Each ends
/// the run with a clear reason and leaves the session usable. The real server's error sent after rows started is covered
/// by ClickHouseIntegrationTests.An_error_after_rows_started_fails_the_run_with_the_servers_message.
/// </summary>
public class ClickHouseFailureTests
{
    static Profile ProfileOf(FakeClickHouseServer server) => new()
    {
        Id = "", Name = "ch-fake", Engine = Engine.ClickHouse, Host = "127.0.0.1", Port = server.Port, Auth = AuthKind.Password, Username = "u",
        DatabaseDefault = "db", TlsMode = TlsMode.Disable, TimeoutS = 5,
    };

    /// <summary>Headers, the header row and one whole UInt64 row: the run is streaming when the script goes on.</summary>
    static async Task StartRowsAsync(Stream s, CancellationToken ct)
    {
        await FakeClickHouseServer.WriteHeadersAsync(s, ct);
        await s.WriteAsync(FakeClickHouseServer.Header(("n", "UInt64")), ct);
        await s.WriteAsync(FakeClickHouseServer.U64(1), ct);
        await s.FlushAsync(ct);
    }

    [Fact]
    public async Task A_connection_dropped_part_way_through_a_row_fails_the_run_with_the_reason_and_the_session_runs_on()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = async (req, s, ct) =>
        {
            if (!req.Sql.Contains("dropped", StringComparison.Ordinal)) { await FakeClickHouseServer.WriteRowsAsync(s, [("one", "UInt8")], [[[1]]], ct: ct); return; }
            await StartRowsAsync(s, ct);
            await s.WriteAsync(new byte[] { 2, 0, 0 }, ct); // three bytes of an eight-byte value, then the connection goes
            await s.FlushAsync(ct);
        };
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(ProfileOf(server), "pw");
        var run = await h.RunAsync(sid, "SELECT dropped", timeoutMs: 15_000);
        Assert.Equal(ExecState.Failed, run.Done.State);
        Assert.False(string.IsNullOrEmpty(run.Done.Error?.Message), run.Why);
        var next = await h.RunAsync(sid, "SELECT 1 AS one", timeoutMs: 15_000);
        Assert.True(next.Done.State == ExecState.Done, next.Why);
    }

    [Fact]
    public async Task Cancel_ends_a_read_the_server_stopped_answering_even_when_it_never_acknowledges_the_kill()
    {
        await using var server = new FakeClickHouseServer();
        var stalled = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var killed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal))
            {
                killed.TrySetResult(req.Query.GetValueOrDefault("param_qid"));
                await Task.Delay(Timeout.Infinite, ct); // never acknowledged
                return;
            }
            if (!req.Sql.Contains("stall", StringComparison.Ordinal)) { await FakeClickHouseServer.WriteRowsAsync(s, [("one", "UInt8")], [[[1]]], ct: ct); return; }
            await StartRowsAsync(s, ct);
            stalled.TrySetResult(req.QueryId);
            await Task.Delay(Timeout.Infinite, ct); // stops sending, never ends the response
        };
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(ProfileOf(server), "pw");
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT stall" });
        var queryId = await stalled.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        Assert.StartsWith("querithm-", queryId);
        var sw = Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!, 15_000);
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"cancel took {sw.Elapsed}");
        // The server was asked to stop exactly that statement, by its query id.
        var kill = await Task.WhenAny(killed.Task, Task.Delay(TestTime.Of(TimeSpan.FromSeconds(10))));
        Assert.True(kill == killed.Task, "no KILL QUERY reached the server; it saw: " + string.Join(" | ", server.Requests.Select(q => q.Sql[..Math.Min(40, q.Sql.Length)])));
        Assert.Equal(queryId, await killed.Task);
        var next = await h.RunAsync(sid, "SELECT 1 AS one", timeoutMs: 15_000);
        Assert.True(next.Done.State == ExecState.Done, next.Why);
    }

    [Fact]
    public async Task The_kill_goes_out_on_a_connection_of_its_own_with_the_statements_query_id()
    {
        await using var server = new FakeClickHouseServer();
        var killed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal)) killed.TrySetResult(req.Query.GetValueOrDefault("param_qid"));
            await Task.Delay(Timeout.Infinite, ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = (ClickHouseHttpConnection)await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        await using var sibling = c.Sibling();
        var kill = sibling.KillQueryAsync("querithm-abc", TimeSpan.FromSeconds(2));
        Assert.Equal("querithm-abc", await killed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        // The server never answers: the kill gives up within its limit instead of waiting for ever.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => kill.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Cancel_on_the_provider_cuts_the_read_and_sends_the_kill()
    {
        await using var server = new FakeClickHouseServer();
        var killed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal)) killed.TrySetResult(req.Query.GetValueOrDefault("param_qid"));
            else await StartRowsAsync(s, ct);
            await Task.Delay(Timeout.Infinite, ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = (ClickHouseHttpConnection)await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT stall";
        provider.PrepareCommand(cmd);
        var queryId = ((ClickHouse.Driver.ADO.ClickHouseCommand)cmd).QueryId;
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(r.Read());
        var read = Task.Run(() => r.Read());
        provider.Cancel(cmd);
        await Assert.ThrowsAnyAsync<Exception>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        var pending = ClickHouseProvider.PendingKills.Keys.ToList();
        var first = await Task.WhenAny(killed.Task, Task.Delay(5000));
        if (first != killed.Task)
        {
            var why = string.Join(" | ", pending.Select(t => $"{t.Status} {t.Exception?.GetBaseException().GetType().Name}: {t.Exception?.GetBaseException().Message}"));
            Assert.Fail($"no kill; pending={pending.Count}: {why}; server saw: " + string.Join(" | ", server.Requests.Select(q => q.Sql[..Math.Min(30, q.Sql.Length)])));
        }
        Assert.Equal(queryId, await killed.Task);
    }

    /// <summary>
    /// Review round 1: the provider's own reads (metadata, plans, database list) end when their token fires, also once the
    /// server has sent the headers and stopped: the driver's synchronous Read() sees no token, so the sockets are cut.
    /// </summary>
    [Fact]
    public async Task A_metadata_read_the_server_stopped_sending_ends_when_its_token_fires()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = async (_, s, ct) =>
        {
            await FakeClickHouseServer.WriteHeadersAsync(s, ct);
            await s.WriteAsync(FakeClickHouseServer.Header(("database", "String"), ("name", "String"), ("engine", "String"), ("marker", "Int64")), ct);
            await s.FlushAsync(ct);
            await Task.Delay(Timeout.Infinite, ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<Exception>(() => provider.Metadata.GetStampsAsync(c, cts.Token).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"the read took {sw.Elapsed} to end");
    }

    /// <summary>Review round 2: a plan cancelled while its estimate is read throws (it was swallowed and the plan sent).</summary>
    [Fact]
    public async Task A_plan_cancelled_while_its_estimate_is_read_throws_instead_of_returning()
    {
        await using var server = new FakeClickHouseServer();
        var estimating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("EXPLAIN ESTIMATE", StringComparison.Ordinal)) estimating.TrySetResult();
            if (req.Sql.StartsWith("EXPLAIN json", StringComparison.Ordinal))
            {
                await FakeClickHouseServer.WriteRowsAsync(s, [("explain", "String")], [[FakeClickHouseServer.Str("[{\"Plan\": {\"Node Type\": \"ReadFromStorage\"}}]")]], ct: ct);
                return;
            }
            await FakeClickHouseServer.WriteHeadersAsync(s, ct);
            await s.WriteAsync(FakeClickHouseServer.Header(("database", "String"), ("table", "String"), ("parts", "UInt64"), ("rows", "UInt64"), ("marks", "UInt64")), ct);
            await s.FlushAsync(ct);
            await Task.Delay(Timeout.Infinite, ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var plan = provider.Plans.GetPlanAsync(c, "SELECT 1", PlanMode.Estimated, cts.Token);
        await estimating.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the estimate is being read when the cancel comes
        await Task.Delay(200);
        cts.Cancel();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => plan.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsNotType<TimeoutException>(ex);
    }

    /// <summary>Review round 2: an open whose server sends the headers and then stops ends within its limit as a timeout.</summary>
    [Fact]
    public async Task An_open_the_server_stops_answering_after_the_headers_is_a_timeout()
    {
        await using var server = new FakeClickHouseServer { StallOpenAfterHeaders = true };
        var provider = new ClickHouseProvider();
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => provider.OpenAsync(ProfileOf(server) with { TimeoutS = 1 }, "pw", null, null, CancellationToken.None));
        Assert.IsType<TimeoutException>(ex);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"open took {sw.Elapsed}");
    }

    /// <summary>
    /// CI run 48278871621 (Linux, macOS): a socket cut by a cancel read as a clean end there, so a response without a length
    /// ended as a whole, empty answer and the cancelled read returned normally. A read that finds the end of a socket this
    /// connection cut now throws, on every platform; a zero-byte read and a socket that ends on its own still return 0.
    /// </summary>
    [Fact]
    public async Task A_read_on_a_socket_the_connection_cut_throws_instead_of_ending_cleanly()
    {
        var cut = new ClickHouseHttpConnection.TrackedStream(new EndsCleanly(), _ => { });
        var buffer = new byte[16];
        Assert.Equal(0, cut.Read(buffer)); // the server ended the response: a clean end
        cut.Dispose(); // what AbortStreams does
        Assert.Throws<IOException>(() => cut.Read(buffer));
        Assert.Throws<IOException>(() => cut.Read(buffer, 0, buffer.Length));
        await Assert.ThrowsAsync<IOException>(async () => await cut.ReadAsync(buffer.AsMemory()));
        Assert.Equal(0, cut.Read(Span<byte>.Empty));
        var timedOut = new ClickHouseHttpConnection.TrackedStream(new EndsCleanly(), _ => { }) { TimeoutS = 7 };
        timedOut.Dispose();
        Assert.IsType<ClickHouseTimeoutException>(Record.Exception(() => timedOut.Read(buffer)));
    }

    /// <summary>A socket as Linux and macOS give it after it is closed under a read: every read is a clean end.</summary>
    sealed class EndsCleanly : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Review round 3: the pool's probe reports a cut read as the cancel it is (the pool then keeps the connection).</summary>
    [Fact]
    public async Task A_probe_cancelled_during_its_read_is_a_cancel_not_a_broken_connection()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = async (_, s, ct) =>
        {
            await FakeClickHouseServer.WriteHeadersAsync(s, ct);
            await s.WriteAsync(FakeClickHouseServer.Header(("1", "UInt8")), ct);
            await s.FlushAsync(ct);
            await Task.Delay(Timeout.Infinite, ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.ValidateAsync(c, cts.Token).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task One_user_cancel_sends_one_kill()
    {
        await using var server = new FakeClickHouseServer();
        var kills = 0;
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal)) Interlocked.Increment(ref kills);
            else await StartRowsAsync(s, ct);
            await Task.Delay(Timeout.Infinite, ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = (ClickHouseHttpConnection)await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT stall";
        provider.PrepareCommand(cmd);
        await using var r = await cmd.ExecuteReaderAsync();
        provider.Cancel(cmd);
        provider.Cancel(cmd); // Core calls it twice for one cancel
        var deadline = Stopwatch.StartNew();
        while (Volatile.Read(ref kills) == 0 && deadline.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(20);
        await Task.Delay(500); // a second kill, if any, would arrive within this
        Assert.Equal(1, Volatile.Read(ref kills));
    }

    [Fact]
    public async Task Close_cuts_a_read_blocked_on_a_server_that_stopped_sending()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = async (_, s, ct) =>
        {
            await StartRowsAsync(s, ct);
            await Task.Delay(Timeout.Infinite, ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = (ClickHouseHttpConnection)await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT stall";
        provider.PrepareCommand(cmd);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(r.Read());
        var read = Task.Run(() => r.Read());
        await Task.Delay(200);
        Assert.False(read.IsCompleted);
        var sw = Stopwatch.StartNew();
        c.Close();
        await Assert.ThrowsAnyAsync<Exception>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Close took {sw.Elapsed} to end the read");
    }

    // ---- lead review: an unreachable server and the command timeout ----

    static int ClosedPort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public async Task An_open_on_a_closed_port_says_the_server_could_not_be_reached()
    {
        var provider = new ClickHouseProvider();
        var p = new Profile
        {
            Id = "", Name = "ch-closed", Engine = Engine.ClickHouse, Host = "127.0.0.1", Port = ClosedPort(), Auth = AuthKind.Password, Username = "u",
            TlsMode = TlsMode.Disable, TimeoutS = 2,
        };
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => provider.OpenAsync(p, "pw", null, null, CancellationToken.None));
        Assert.IsNotAssignableFrom<OperationCanceledException>(ex);
        Assert.IsNotType<TimeoutException>(ex);
        Assert.StartsWith("Could not reach the ClickHouse server", provider.TranslateException(ex).Single().Message);
    }

    /// <summary>A connect that never completes (a dropped SYN) ends at the profile's connect timeout as "could not reach", not as a cancel.</summary>
    [Fact]
    public async Task A_connect_that_never_completes_ends_at_the_connect_timeout_as_could_not_reach()
    {
        var provider = new ClickHouseProvider();
        // RFC 5737 TEST-NET-1: never answers (dropped on the way, or refused at once by a host with no route).
        var p = new Profile
        {
            Id = "", Name = "ch-blackhole", Engine = Engine.ClickHouse, Host = "192.0.2.1", Port = 8123, Auth = AuthKind.Password, Username = "u",
            TlsMode = TlsMode.Disable, TimeoutS = 1,
        };
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => provider.OpenAsync(p, "pw", null, null, CancellationToken.None));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"open took {sw.Elapsed}");
        Assert.IsNotAssignableFrom<OperationCanceledException>(ex);
        var message = provider.TranslateException(ex).Single().Message;
        Assert.StartsWith("Could not reach the ClickHouse server", message);
    }

    /// <summary>The server went away after the open: the run says so, never "cancelled" or "ran longer than the query timeout".</summary>
    [Fact]
    public async Task A_run_whose_server_went_away_says_it_could_not_be_reached()
    {
        var server = new FakeClickHouseServer();
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(ProfileOf(server) with { CommandTimeoutS = 30 }, "pw");
        await server.DisposeAsync();
        var run = await h.RunAsync(sid, "SELECT 1 AS one", timeoutMs: 15_000);
        Assert.Equal(ExecState.Failed, run.Done.State);
        Assert.StartsWith("Could not reach the ClickHouse server", run.Done.Error?.Message);
    }

    /// <summary>
    /// The command timeout is Querithm's own timer, not the max_execution_time setting a readonly = 1 user may not send: when
    /// it fires the read is cut, the statement is killed on the server, and the run says it ran past the timeout.
    /// </summary>
    [Theory]
    [InlineData(true)]  // rows started, then the server stopped sending
    [InlineData(false)] // nothing came back before the timeout
    public async Task The_command_timeout_cuts_the_run_kills_it_and_sends_no_setting(bool rowsStarted)
    {
        await using var server = new FakeClickHouseServer();
        var killed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? stalledId = null;
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal))
            {
                killed.TrySetResult(req.Query.GetValueOrDefault("param_qid"));
                await FakeClickHouseServer.WriteRowsAsync(s, [("kill_status", "String")], [], ct: ct);
                return;
            }
            if (!req.Sql.Contains("stall", StringComparison.Ordinal)) { await FakeClickHouseServer.WriteRowsAsync(s, [("one", "UInt8")], [[[1]]], ct: ct); return; }
            stalledId = req.QueryId;
            if (rowsStarted) await StartRowsAsync(s, ct);
            await Task.Delay(Timeout.Infinite, ct);
        };
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(ProfileOf(server) with { CommandTimeoutS = 1 }, "pw");
        var sw = Stopwatch.StartNew();
        var run = await h.RunAsync(sid, "SELECT stall", timeoutMs: 15_000);
        Assert.Equal(ExecState.Failed, run.Done.State);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6), $"the timeout took {sw.Elapsed}");
        Assert.Contains("ran longer than the query timeout (1 s)", run.Done.Error?.Message);
        Assert.Equal(stalledId, await killed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.DoesNotContain(server.Requests, r => r.Query.ContainsKey("max_execution_time"));
        var next = await h.RunAsync(sid, "SELECT 1 AS one", timeoutMs: 15_000);
        Assert.True(next.Done.State == ExecState.Done, next.Why);
    }

    /// <summary>
    /// Review round 1: a socket that was still connecting when the command's timeout fired is not cut by it (it was in no
    /// list yet): it ends at its connect with the timeout, so its request never reaches the server; the command that left the
    /// timeout is disposed and the connection's next statement runs.
    /// </summary>
    [Fact]
    public async Task A_socket_connecting_when_the_timeout_fires_sends_nothing_and_the_next_statement_runs()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = (_, s, ct) => FakeClickHouseServer.WriteRowsAsync(s, [("one", "UInt8")], [[[1]]], ct: ct);
        var provider = new ClickHouseProvider();
        await using var c = (ClickHouseHttpConnection)await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        c.AbortStreams(1); // the timer fired; no socket is open now
        var before = server.Requests.Count;
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT 1";
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => cmd.ExecuteReaderAsync());
            Assert.NotNull(FindTimeout(ex));
        }
        Assert.Equal(before, server.Requests.Count);
        c.ClearTimeout(); // what the timed-out command's Dispose does
        await using var next = ((System.Data.Common.DbConnection)c).CreateCommand();
        next.CommandText = "SELECT 1";
        await using var r = await next.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
    }

    /// <summary>
    /// Review round 2: the command's own timer through a prepared ClickHouseQueryCommand. A result with a DateTime64(9) column
    /// runs again; when the second run stalls, the timeout ends it (both runs killed) instead of leaving it unbounded.
    /// </summary>
    [Fact]
    public async Task The_timeout_ends_a_second_run_that_stalls_and_kills_both_runs()
    {
        await using var server = new FakeClickHouseServer();
        var kills = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        string? first = null, second = null;
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal))
            {
                kills.Enqueue(req.Query.GetValueOrDefault("param_qid"));
                await FakeClickHouseServer.WriteRowsAsync(s, [("kill_status", "String")], [], ct: ct);
                return;
            }
            if (req.Sql.StartsWith("SELECT * REPLACE", StringComparison.Ordinal))
            {
                second = req.QueryId;
                await Task.Delay(Timeout.Infinite, ct); // the second run never answers
                return;
            }
            first = req.QueryId;
            await FakeClickHouseServer.WriteRowsAsync(s, [("t", "DateTime64(9, 'UTC')")], [[FakeClickHouseServer.I64(1)]], ct: ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = (ClickHouseHttpConnection)await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        System.Data.Common.DbCommand cmd;
        // Both runs have the one timeout together: where the machine is so busy that it passed before the second was sent, again with a longer one.
        for (var timeout = 1; ; timeout *= 4)
        {
            first = second = null;
            cmd = ((System.Data.Common.DbConnection)c).CreateCommand();
            cmd.CommandText = "SELECT t FROM x";
            cmd.CommandTimeout = timeout;
            provider.PrepareCommand(cmd);
            var sw = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => cmd.ExecuteReaderAsync().WaitAsync(TimeSpan.FromSeconds(timeout + 14)));
            Assert.NotNull(FindTimeout(ex));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(timeout) + TestTime.Of(TimeSpan.FromSeconds(5)), $"the timeout took {sw.Elapsed}");
            if (second != null || timeout > 4) break;
            cmd.Dispose();
        }
        var deadline = Stopwatch.StartNew();
        while (!(kills.Contains(first) && kills.Contains(second)) && deadline.Elapsed < TestTime.Of(TimeSpan.FromSeconds(10))) await Task.Delay(20);
        Assert.Contains(first, kills);
        Assert.Contains(second, kills);
        // Disposing the timed-out command clears the connection's timeout: the next statement runs. It is the driver's own
        // command (the typed CreateCommand), which clears nothing itself, as the provider's catalog reads are.
        cmd.Dispose();
        server.Respond = (_, s, ct) => FakeClickHouseServer.WriteRowsAsync(s, [("one", "UInt8")], [[[1]]], ct: ct);
        await using var next = c.CreateCommand();
        next.CommandText = "SELECT 1";
        await using var r = await next.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
    }

    /// <summary>
    /// Review round 2: a command disposed before its timer fires cuts nothing and kills nothing later (Timer.Dispose stops a
    /// timer that has not fired; the lock in ClickHouseQueryCommand covers a callback already running, which a test cannot
    /// time).
    /// </summary>
    [Fact]
    public async Task A_command_disposed_before_its_timeout_leaves_the_connection_alone()
    {
        await using var server = new FakeClickHouseServer();
        var kills = 0;
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal)) Interlocked.Increment(ref kills);
            await FakeClickHouseServer.WriteRowsAsync(s, [("one", "UInt8")], [[[1]]], keepAlive: true, ct: ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = (ClickHouseHttpConnection)await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        await using (var cmd = ((System.Data.Common.DbConnection)c).CreateCommand())
        {
            cmd.CommandText = "SELECT 1";
            cmd.CommandTimeout = 1;
            provider.PrepareCommand(cmd);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
        }
        await Task.Delay(1500); // past the disposed command's timeout
        Assert.Equal(0, Volatile.Read(ref kills));
        await using var next = ((System.Data.Common.DbConnection)c).CreateCommand();
        next.CommandText = "SELECT 1";
        await using var again = await next.ExecuteReaderAsync();
        Assert.True(await again.ReadAsync());
    }

    /// <summary>Review round 3: the identity read on every physical open has a limit of its own: a server that stalls it fails the open.</summary>
    [Fact]
    public async Task An_identity_read_the_server_never_answers_ends_at_its_limit()
    {
        await using var server = new FakeClickHouseServer { StallIdentity = true };
        var provider = new ClickHouseProvider();
        await using var c = await provider.OpenAsync(ProfileOf(server) with { TimeoutS = 1 }, "pw", null, null, CancellationToken.None);
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => provider.Activity!.IdentityAsync(c, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("identity read within 5 s", ex.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(9), $"the identity read took {sw.Elapsed}");
    }

    /// <summary>
    /// Review round 3: the catalog lists a dependent whose engine this user cannot see (or that is gone by the join): it is
    /// taken as the materialized view it most likely is, so a rename that would leave it behind is refused.
    /// </summary>
    [Fact]
    public async Task A_catalog_dependent_whose_engine_is_unseen_is_noted_as_a_materialized_view()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = (req, s, ct) =>
            req.Sql.Contains("'usedBy' AS direction", StringComparison.Ordinal)
                ? FakeClickHouseServer.WriteRowsAsync(s, [("direction", "String"), ("dep_db", "String"), ("dep_name", "String"), ("dep_engine", "String")],
                    [[FakeClickHouseServer.Str("usedBy"), FakeClickHouseServer.Str("other"), FakeClickHouseServer.Str("hidden_mv"), FakeClickHouseServer.Str("")]], ct: ct)
                : FakeClickHouseServer.WriteRowsAsync(s, [("database", "String"), ("name", "String"), ("engine", "String"), ("create_table_query", "String")], [], ct: ct);
        var provider = new ClickHouseProvider();
        await using var c = await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        var deps = await provider.Metadata.GetDependenciesAsync(c, new ObjectRef { Schema = "db", Name = "t", Kind = ObjectKind.Table }, CancellationToken.None);
        var d = Assert.Single(deps);
        Assert.Equal((DependencyDirection.UsedBy, "other", "hidden_mv", "materialized view"), (d.Direction, d.Object.Schema, d.Object.Name, d.Note));
    }

    /// <summary>Lead review 2: more view / dictionary definitions than the cap: the list is refused with the reason, never cut silently.</summary>
    [Fact]
    public async Task Dependencies_beyond_the_definitions_cap_are_refused_not_cut()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = (req, s, ct) =>
            req.Sql.Contains("'usedBy' AS direction", StringComparison.Ordinal)
                ? FakeClickHouseServer.WriteRowsAsync(s, [("direction", "String"), ("dep_db", "String"), ("dep_name", "String"), ("dep_engine", "String")], [], ct: ct)
                : FakeClickHouseServer.WriteRowsAsync(s, [("database", "String"), ("name", "String"), ("engine", "String"), ("create_table_query", "String")],
                    [.. Enumerable.Range(0, 3).Select(i => new[] { FakeClickHouseServer.Str("db"), FakeClickHouseServer.Str($"v{i}"), FakeClickHouseServer.Str("View"), FakeClickHouseServer.Str($"CREATE VIEW db.v{i} AS SELECT * FROM db.t") })], ct: ct);
        var provider = new ClickHouseProvider();
        await using var c = await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        var metadata = (ClickHouseMetadata)provider.Metadata;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => metadata.GetDependenciesAsync(c, new ObjectRef { Schema = "db", Name = "t", Kind = ObjectKind.Table }, 2, CancellationToken.None));
        Assert.Contains("More than 2 view and dictionary definitions", ex.Message);
        Assert.Equal(3, (await metadata.GetDependenciesAsync(c, new ObjectRef { Schema = "db", Name = "t", Kind = ObjectKind.Table }, 3, CancellationToken.None)).Length);
    }

    /// <summary>
    /// Lead review 2: the server's catalog cannot be read for what uses the renamed table (here a refused grant): the rename is
    /// refused with the reason, never previewed as if nothing used it. Through the RPC surface against the fake server.
    /// </summary>
    [Fact]
    public async Task A_rename_whose_dependents_cannot_be_read_is_refused()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = async (req, s, ct) =>
        {
            var sql = req.Sql;
            if (sql.Contains("'usedBy' AS direction", StringComparison.Ordinal))
            {
                await FakeClickHouseServer.WriteErrorAsync(s, 497, "ACCESS_DENIED", "u: Not enough privileges. To execute this query, it's necessary to have the grant SHOW TABLES ON *.*", ct);
                return;
            }
            if (sql.StartsWith("SELECT currentDatabase()", StringComparison.Ordinal))
                await FakeClickHouseServer.WriteRowsAsync(s, [("db", "String")], [[FakeClickHouseServer.Str("db")]], ct: ct);
            else if (sql.Contains("cityHash64(create_table_query", StringComparison.Ordinal))
                await FakeClickHouseServer.WriteRowsAsync(s, [("database", "String"), ("name", "String"), ("engine", "String"), ("marker", "Int64")],
                    [[FakeClickHouseServer.Str("db"), FakeClickHouseServer.Str("t"), FakeClickHouseServer.Str("MergeTree"), FakeClickHouseServer.I64(7)]], ct: ct);
            else if (sql.Contains("FROM system.columns", StringComparison.Ordinal))
                await FakeClickHouseServer.WriteRowsAsync(s,
                    [("table", "String"), ("position", "UInt64"), ("name", "String"), ("type", "String"), ("default_kind", "String"), ("default_expression", "String"), ("comment", "String"), ("is_in_sorting_key", "UInt8"), ("is_in_primary_key", "UInt8"), ("is_in_partition_key", "UInt8")],
                    [[FakeClickHouseServer.Str("t"), FakeClickHouseServer.U64(1), FakeClickHouseServer.Str("a"), FakeClickHouseServer.Str("UInt64"), FakeClickHouseServer.Str(""), FakeClickHouseServer.Str(""), FakeClickHouseServer.Str(""), [0], [0], [0]]], ct: ct);
            else
                await FakeClickHouseServer.WriteRowsAsync(s, [("x", "String")], [], ct: ct);
        };
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(ProfileOf(server), "pw");
        var profileId = h.Services.Sessions.All.Single().Profile.Id;
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = "db", SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(profileId, "db");
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Database = "db", Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = "db", Name = "t" }, NewName = "t2",
        }));
        Assert.Equal("refactorUnsupported", ex.Code);
        Assert.Contains("could not be read from the server's catalog", ex.Message);
    }

    /// <summary>
    /// Lead review 2: the open probes whether the user may kill (a KILL that matches nothing); a cancel on a connection whose
    /// user may not tells the run that the server may still run the statement, and one whose user may says nothing.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_kill_grant_is_probed_at_open_and_a_cancel_says_when_the_server_may_still_run_it(bool refused)
    {
        await using var server = new FakeClickHouseServer { RefuseKillProbe = refused };
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal)) { await FakeClickHouseServer.WriteRowsAsync(s, [("kill_status", "String")], [], ct: ct); return; }
            await StartRowsAsync(s, ct);
            await Task.Delay(Timeout.Infinite, ct);
        };
        var provider = new ClickHouseProvider();
        await using var c = (ClickHouseHttpConnection)await provider.OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        Assert.Equal(!refused, c.CanKill);
        var messages = new System.Collections.Concurrent.ConcurrentQueue<Querithm.Contract.Providers.ProviderMessage>();
        using var sub = provider.SubscribeMessages(c, messages.Enqueue);
        await using var cmd = ((System.Data.Common.DbConnection)c).CreateCommand();
        cmd.CommandText = "SELECT stall";
        provider.PrepareCommand(cmd);
        await using var r = await cmd.ExecuteReaderAsync();
        provider.Cancel(cmd);
        Assert.Equal(refused, messages.Any(m => m.Severity == Severity.Warning && m.Message.Contains("may still run it", StringComparison.Ordinal)));
    }

    static ClickHouseTimeoutException? FindTimeout(Exception? e)
    {
        for (; e != null; e = e.InnerException)
            if (e is ClickHouseTimeoutException t) return t;
        return null;
    }

    [Fact]
    public async Task A_server_that_never_answers_the_open_ends_within_the_connect_limit()
    {
        await using var server = new FakeClickHouseServer { StallOpen = true };
        var provider = new ClickHouseProvider();
        var p = ProfileOf(server) with { TimeoutS = 1 };
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => provider.OpenAsync(p, "pw", null, null, CancellationToken.None));
        // TimeoutS 1: the open query is bounded at max(5 s, 2 × the connect timeout).
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"open took {sw.Elapsed}");
        Assert.IsType<TimeoutException>(ex);
    }
}
