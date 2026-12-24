using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests;

/// <summary>
/// Phase D8, slice S7: a run's own consistency levels and its trace, over the fake node. A trace is read when the run is over and
/// never changes how it ended: late, missing, broken, cancelled or too long, it is at most one line in Messages.
/// </summary>
public sealed class CassandraTraceTests
{
    const string Select = "SELECT k FROM t", Insert = "INSERT INTO t (k) VALUES (1)";
    const string Header = "Trace: coordinator 10.0.0.1, 1.234 ms, 2 events.";
    static readonly ExecuteOptions Traced = new() { Tracing = true };

    static async Task<(TestCassandra.Host Host, string Session)> OpenAsync(FakeCassandraServer server)
    {
        var h = new TestCassandra.Host();
        return (h, await h.OpenAsync(TestCassandra.Fake(server, "ks"), FakeCassandraServer.Password));
    }

    static string[] Infos(TestCassandra.Host.Ran ran) => [.. ran.Messages.Where(m => m.Severity == Severity.Info).Select(m => m.Message)];
    static Request[] User(FakeCassandraServer server) =>
        [.. server.Requests.Where(q => q.Opcode == Execute || (q.Opcode == Query && (q.Text.StartsWith(Select, StringComparison.Ordinal) || q.Text.StartsWith("INSERT", StringComparison.Ordinal))))];
    static bool TraceFlag(Request q) => (q.Flags & 0x02) != 0;

    static Func<Request, Peer, Task<bool>> To(string start, Func<Request, Peer, Task> answer) => async (q, peer) =>
    {
        if (!q.Text.StartsWith(start, StringComparison.Ordinal)) return false;
        await answer(q, peer);
        return true;
    };

    // ---------------------------------------------------------------- levels

    /// <summary>
    /// The run's level, then the profile's, then LOCAL_ONE. Both tabs run on one pooled connection: what the first asked for (levels
    /// and a trace) is not there for the second.
    /// </summary>
    [Fact]
    public async Task What_a_run_asks_for_ends_with_the_run()
    {
        await using var server = new FakeCassandraServer();
        await using var h = new TestCassandra.Host();
        var profile = await h.Rpc.ProfileSave(TestCassandra.Fake(server, "ks") with { Options = new() { [CassandraConnections.ConsistencyOption] = "LOCAL_QUORUM" } });
        string first = await h.OpenAsync(profile, FakeCassandraServer.Password), second = await h.OpenAsync(profile, FakeCassandraServer.Password);
        Assert.Equal(Header, Infos(await h.OkAsync(first, Insert, new ExecuteOptions { Consistency = "ALL", SerialConsistency = "LOCAL_SERIAL", Tracing = true }))[0]);
        Assert.Empty((await h.OkAsync(second, Insert)).Messages);
        Assert.Empty((await h.OkAsync(first, Insert)).Messages);
        Assert.Equal(1, server.Connections);
        Assert.Equal([((int)CqlConsistency.All, (int?)CqlConsistency.LocalSerial, true), ((int)CqlConsistency.LocalQuorum, null, false), ((int)CqlConsistency.LocalQuorum, null, false)],
            User(server).Select(q => (q.Consistency, q.SerialConsistency, TraceFlag(q))));
        // Querithm's own requests never have any of it.
        Assert.All(server.Requests.Where(q => q.Opcode == Query && !q.Text.StartsWith("INSERT", StringComparison.Ordinal)),
            q => Assert.Equal(((int)CqlConsistency.LocalOne, (int?)null, false), (q.Consistency, q.SerialConsistency, TraceFlag(q))));
    }

    [Fact]
    public async Task Every_level_a_run_may_ask_for_is_the_one_that_is_sent()
    {
        await using var server = new FakeCassandraServer();
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        await h.OkAsync(sid, Insert);
        foreach (var level in CassandraConnections.ConsistencyNames) await h.OkAsync(sid, Insert, new ExecuteOptions { Consistency = level });
        Assert.Equal(["LOCAL_ONE", .. CassandraConnections.ConsistencyNames], User(server).Select(q => CqlConsistencies.NameOf((CqlConsistency)q.Consistency)));
        foreach (var level in RunOptionRules.SerialLevels) await h.OkAsync(sid, Insert, new ExecuteOptions { SerialConsistency = level });
        Assert.Equal(RunOptionRules.SerialLevels, User(server).TakeLast(2).Select(q => CqlConsistencies.NameOf((CqlConsistency)q.SerialConsistency!.Value)));
    }

    // ---------------------------------------------------------------- a trace

    [Fact]
    public async Task A_traced_run_shows_the_coordinator_the_duration_and_the_events_in_order()
    {
        await using var server = new FakeCassandraServer();
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.OkAsync(sid, Select, Traced);
        Assert.Equal([Header, "        12 µs  10.0.0.1         Parsing SELECT 'secret'", "     1,100 µs  10.0.0.2         Read 1 live rows"], Infos(ran));
        Assert.Empty(ran.Warnings);
        // Only the user's request is traced.
        Assert.Equal(User(server), server.Requests.Where(TraceFlag));
        Assert.Single(server.Traces);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task A_run_that_does_not_ask_is_not_traced(bool? tracing)
    {
        await using var server = new FakeCassandraServer();
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        Assert.Empty((await h.OkAsync(sid, Select, new ExecuteOptions { Tracing = tracing })).Messages);
        Assert.DoesNotContain(server.Requests, q => TraceFlag(q) || IsTraceRead(q));
    }

    /// <summary>The server keeps a trace for a day, with the statement's text in it, and other roles may read it.</summary>
    [Fact]
    public async Task A_statement_with_a_password_is_not_traced()
    {
        await using var server = new FakeCassandraServer();
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.OkAsync(sid, "ALTER ROLE r WITH PASSWORD = 'hunter2-secret';\n" + Select, Traced);
        Assert.Equal([Select], server.Requests.Where(TraceFlag).Select(q => q.Text.TrimEnd()));
        Assert.Equal([CassandraTraces.Withheld, Header.Replace("Trace:", "Trace of statement 2, page 1:", StringComparison.Ordinal)], Infos(ran).Take(2));
        // Alone, it is told as well: nothing else says why there is no trace.
        Assert.Equal([CassandraTraces.Withheld], Infos(await h.OkAsync(sid, "CREATE ROLE r WITH PASSWORD = 'x' AND LOGIN = true", Traced)));
        Assert.Empty(ran.Warnings);
    }

    /// <summary>A trace keeps the values of the parameters too.</summary>
    [Fact]
    public async Task A_password_given_as_a_parameter_is_not_traced()
    {
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (q.Opcode != Prepare) return false;
                await peer.PreparedAsync([1], ("p", "000D"));
                return true;
            },
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.OkAsync(sid, "UPDATE t SET password = :p WHERE k = 1", Traced with { Parameters = [new() { Name = ":p", Value = "hunter2" }] });
        Assert.False(TraceFlag(Assert.Single(server.Requests, q => q.Opcode == Execute)));
        Assert.Equal([CassandraTraces.Withheld], Infos(ran));
    }

    /// <summary>Statements and pages are told apart, a prepared one included; PREPARE itself is not traced.</summary>
    [Fact]
    public async Task Each_statement_and_page_has_its_own_trace()
    {
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (q.Opcode == Prepare) await peer.PreparedAsync([1], ("k", "0009"));
                else if (q.Text.StartsWith(Select, StringComparison.Ordinal)) await peer.RowsAsync([("k", "0009")], [[I32(1)]], q.PagingState == null ? [9] : null);
                else return false;
                return true;
            },
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.OkAsync(sid, "INSERT INTO t (k) VALUES (:k);\n" + Select, Traced with { Parameters = [new() { Name = ":k", Value = "1" }] });
        Assert.Equal(["Trace of statement 1, page 1", "Trace of statement 2, page 1", "Trace of statement 2, page 2"],
            Infos(ran).Where(m => m.StartsWith("Trace", StringComparison.Ordinal)).Select(m => m[..m.IndexOf(':')]));
        Assert.False(TraceFlag(Assert.Single(server.Requests, q => q.Opcode == Prepare))); // the SELECT has no marker
    }

    /// <summary>The server forgot a prepared statement and ran nothing: that answer's trace is not one of the statement's.</summary>
    [Fact]
    public async Task A_statement_prepared_again_has_one_trace()
    {
        var executed = 0;
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (q.Opcode == Prepare) await peer.PreparedAsync([1], ("k", "0009"));
                else if (q.Opcode == Execute && executed++ == 0) await peer.ErrorAsync(CqlError.Unprepared, "unknown", b => b.ShortBytes([1]));
                else return false;
                return true;
            },
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        Assert.Equal(Header, Infos(await h.OkAsync(sid, "INSERT INTO t (k) VALUES (:k)", Traced with { Parameters = [new() { Name = ":k", Value = "1" }] }))[0]);
        Assert.Equal(2, server.Traces.Count);
    }

    /// <summary>The second of three statements fails: what the server did until then is what the user wants to see most.</summary>
    [Fact]
    public async Task A_run_that_fails_in_the_middle_still_shows_its_traces()
    {
        await using var server = new FakeCassandraServer
        {
            Respond = To("INSERT", (_, peer) => peer.ErrorAsync(CqlError.Unavailable, "Cannot achieve consistency level QUORUM", b => b.Short((int)CqlConsistency.Quorum).Int(2).Int(1))),
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.RunAsync(sid, $"{Select};\n{Insert};\n{Select}", Traced);
        Assert.Equal(ExecState.Failed, ran.Done.State);
        Assert.StartsWith("The server refused the statement: consistency QUORUM needs 2 replicas, and 1 is alive.", ran.Done.Error!.Message);
        Assert.Equal(["Trace of statement 1, page 1", "Trace of statement 2, page 1"], Infos(ran).Where(m => m.StartsWith("Trace", StringComparison.Ordinal)).Select(m => m[..m.IndexOf(':')]));
        Assert.Empty(ran.Warnings);
    }

    [Fact]
    public async Task A_run_cut_by_the_row_limit_still_shows_its_trace()
    {
        await using var server = new FakeCassandraServer { Respond = CassandraConnectionTests.Numbers(100) };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.OkAsync(sid, "SELECT n FROM t", Traced with { MaxRows = 5 });
        Assert.True(ran.Done.Truncated);
        Assert.Contains(Header, Infos(ran));
    }

    /// <summary>Nothing about a trace after a run whose connection went, or that was cancelled in its statement: there is nothing to read it with.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_whose_connection_went_says_nothing_about_a_trace(bool drop)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeCassandraServer { Respond = To(Insert, async (_, peer) => { asked.TrySetResult(); if (drop) peer.Drop(); else await peer.StallAsync(); }) };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var id = await h.StartAsync(sid, $"{Select};\n{Insert}", Traced);
        await asked.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        if (!drop) await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        var ran = await h.WaitAsync(id);
        Assert.Equal(drop ? ExecState.Failed : ExecState.Cancelled, ran.Done.State);
        Assert.DoesNotContain(ran.Messages, m => m.Message.Contains("trac", StringComparison.OrdinalIgnoreCase));
        Assert.Empty((await h.OkAsync(sid, Select)).Messages);
    }

    /// <summary>The server is slow with the trace: the run waits for it, and the time it shows is still the statement's.</summary>
    [Fact]
    public async Task The_time_of_a_run_does_not_count_the_reading_of_its_trace()
    {
        var delay = TestTime.Of(TimeSpan.FromSeconds(1));
        await using var server = new FakeCassandraServer { TraceReadsBeforeDone = 3 };
        var reads = 0;
        server.Respond = async (q, _) => { if (IsTraceRead(q) && reads++ == 0) await Task.Delay(delay); return false; };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var ran = await h.OkAsync(sid, Select, Traced);
        Assert.True(clock.Elapsed >= delay - TimeSpan.FromMilliseconds(50), $"{clock.Elapsed}");
        Assert.True(ran.Done.ElapsedMs < delay.TotalMilliseconds, $"{ran.Done.ElapsedMs} ms");
        // The trace is stamped with the statements' end, not with the end of its reading.
        Assert.True(Time.NowMs() - ran.Messages.Max(m => m.Ts) >= delay.TotalMilliseconds - 50);
        Assert.Equal(Header, Infos(ran)[0]);
        Assert.Equal(4, server.Requests.Count(q => q.Text.Contains("system_traces.sessions", StringComparison.Ordinal)));
    }

    // ---------------------------------------------------------------- what can go wrong with it: the run ends as it ran

    [Fact]
    public async Task A_trace_the_server_never_finishes_ends_with_the_limit()
    {
        await using var server = new FakeCassandraServer { TraceReadsBeforeDone = int.MaxValue };
        await using var c = await ClientAsync(server);
        c.Traces.Limit = TimeSpan.FromMilliseconds(300);
        await TracedAsync(c, Select);
        var said = await c.Traces.ReadAsync(CancellationToken.None).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        Assert.Equal("Trace: the server had not finished writing it after 0.3 s, so it may be incomplete. Coordinator 10.0.0.1, 2 events.", said[0].Message);
        Assert.Equal(3, said.Count);
        Assert.Equal(System.Data.ConnectionState.Open, c.State);
        Assert.Empty(await c.Traces.ReadAsync(CancellationToken.None)); // read once
    }

    /// <summary>The time is one for the whole run, not for each of its traces.</summary>
    [Fact]
    public async Task The_limit_is_the_runs_and_says_what_is_not_shown()
    {
        await using var server = new FakeCassandraServer { TraceReadsBeforeDone = int.MaxValue };
        await using var c = await ClientAsync(server);
        c.Traces.Limit = TimeSpan.Zero;
        for (var i = 0; i < 3; i++) await TracedAsync(c, Select);
        var said = await c.Traces.ReadAsync(CancellationToken.None);
        Assert.StartsWith("Trace of statement 1, page 1: the server had not finished", said[0].Message);
        Assert.Equal("2 more of this run's traces are not shown: the server took too long to write them.", said[^1].Message);
    }

    [Fact]
    public async Task A_run_asks_for_a_limited_number_of_traces_and_shows_a_limited_number_of_events()
    {
        await using var server = new FakeCassandraServer { TraceEvents = [.. Enumerable.Range(0, 400).Select(i => (i, "10.0.0.1", new string('x', 1_200)))] };
        await using var c = await ClientAsync(server);
        c.Traces.Limit = TimeSpan.FromMinutes(1);
        for (var i = 0; i < CassandraTraces.MaxRequests + 3; i++) await TracedAsync(c, Select);
        Assert.Equal(CassandraTraces.MaxRequests, server.Traces.Count);
        var said = (await c.Traces.ReadAsync(CancellationToken.None)).Select(m => m.Message).ToArray();
        Assert.Equal(CassandraTraces.MaxEvents, said.Count(m => m.Contains("xxx", StringComparison.Ordinal)));
        Assert.All(said, m => Assert.InRange(m.Length, 1, 1_100));
        Assert.EndsWith("the first 200 events.", said.Last(m => m.StartsWith("Trace of", StringComparison.Ordinal)));
        Assert.Equal(["17 more of this run's traces are not shown: the limit is 1,000 events.", "Only the first 20 requests of a run are traced; the later ones ran without."], said[^2..]);
    }

    [Theory]
    [InlineData("error", "The trace could not be read: User ro has no SELECT permission")]
    [InlineData("drop", "The trace could not be read: The connection to the server was lost before it answered." + CassandraFailureTests.OneNode)]
    [InlineData("other", "The trace could not be read: the server's trace tables are not the ones Cassandra has.")]
    [InlineData("junk", "The trace could not be read: The server sent a reply Querithm cannot read")]
    [InlineData("none", "Tracing was on, but the server sent no trace.")]
    public async Task A_trace_that_cannot_be_read_is_one_line_and_the_run_is_done(string how, string told)
    {
        await using var server = new FakeCassandraServer { SendsTraceIds = how != "none" };
        server.Respond = async (q, peer) =>
        {
            if (!IsTraceRead(q)) return false;
            if (how == "error") await peer.ErrorAsync(CqlError.Unauthorized, "User ro has no SELECT permission");
            else if (how == "drop") peer.Drop();
            else if (how == "other") await peer.RowsAsync([("coordinator", "000d")], [["x"u8.ToArray()]]);
            else await peer.SendAsync(Result, new Body().Int(2).Int(1).Int(-5));
            return true;
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.OkAsync(sid, Insert, Traced); // a write: nothing puts it in doubt
        Assert.StartsWith(told, Assert.Single(ran.Warnings));
        Assert.Null(ran.Done.Error);
        await h.OkAsync(sid, Select); // the tab goes on, on a new connection where the old one is gone
        Assert.Equal(how is "drop" or "junk" ? 2 : 1, server.Connections);
    }

    /// <summary>
    /// The Cancel ends the wait for a server that is slow with its trace. The statement had its answer, so the run is done and nothing
    /// is said of the write. The tab's next run reads its own answer: between two reads the connection stays, in the middle of one it goes.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancel_ends_the_reading_and_not_the_run(bool inRead)
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeCassandraServer { TraceReadsBeforeDone = int.MaxValue };
        var reads = 0;
        server.Respond = async (q, peer) =>
        {
            if (q.Text.StartsWith(Select, StringComparison.Ordinal)) { await peer.RowsAsync([("k", "0009")], [[I32(42)]]); return true; }
            if (!IsTraceRead(q) || ++reads < 6) return false; // the pauses are 160 ms and more by then
            if (inRead) { reading.TrySetResult(); await peer.StallAsync(); return true; }
            Soon();
            return false;
        };
        async void Soon() { await Task.Delay(50); reading.TrySetResult(); } // after the answer, in the pause
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var id = await h.StartAsync(sid, Insert, Traced);
        await reading.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        var ran = await h.WaitAsync(id);
        Assert.Equal(ExecState.Done, ran.Done.State);
        Assert.Equal(["Cancelled while the trace was read. The statements had already ended."], Infos(ran));
        Assert.Empty(ran.Warnings);
        Assert.Equal(["42"], (await h.OkAsync(sid, Select)).First());
        if (inRead) Assert.Equal(2, server.Connections);
    }

    /// <summary>A read that never comes back ends by itself, a little after the limit.</summary>
    [Fact]
    public async Task A_trace_read_without_an_answer_ends_by_itself()
    {
        await using var server = new FakeCassandraServer { Respond = async (q, peer) => { if (!IsTraceRead(q)) return false; await peer.StallAsync(); return true; } };
        await using var c = await ClientAsync(server);
        (c.Traces.Limit, c.Traces.Grace) = (TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
        await TracedAsync(c, Select);
        var said = await c.Traces.ReadAsync(CancellationToken.None).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        Assert.Equal("The trace could not be read: the server did not answer in time.", Assert.Single(said).Message);
        Assert.Equal(System.Data.ConnectionState.Closed, c.State);
    }

    /// <summary>The next run on a pooled connection never shows another's: what nobody read goes with its run.</summary>
    [Fact]
    public async Task Traces_nobody_read_go_with_their_run()
    {
        await using var server = new FakeCassandraServer();
        await using var c = await ClientAsync(server);
        using (c.Listen(_ => { })) await TracedAsync(c, Select);
        Assert.Empty(await c.Traces.ReadAsync(CancellationToken.None));
        await TracedAsync(c, Select);
        using (c.Listen(_ => { })) Assert.Empty(await c.Traces.ReadAsync(CancellationToken.None));
    }

    static async Task<CassandraConnection> ClientAsync(FakeCassandraServer server)
    {
        var c = CassandraConnections.Create(TestCassandra.Fake(server, "ks"), FakeCassandraServer.Password, null);
        await c.OpenAsync(CancellationToken.None).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        return c;
    }

    static async Task TracedAsync(CassandraConnection c, string cql)
    {
        await using var cmd = new CassandraCommand(c) { CommandText = cql, Writes = false, Tracing = true };
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) { }
    }

    // ---------------------------------------------------------------- round trips (S4's open item)

    /// <summary>A run hands each statement all of its values. Before: 50 PREPAREs here, one per statement; now one, for the statement with a marker.</summary>
    [Fact]
    public async Task Only_a_statement_with_a_marker_is_prepared()
    {
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (q.Opcode != Prepare) return false;
                await peer.PreparedAsync([1], q.Text.Contains(":k", StringComparison.Ordinal) ? [("k", "0009")] : []);
                return true;
            },
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        await h.OkAsync(sid, string.Join(";\n", Enumerable.Repeat(Insert, 49).Append("INSERT INTO t (k) VALUES (:k)")), new ExecuteOptions { Parameters = [new() { Name = ":k", Value = "7" }] });
        Assert.Equal((1, 1, 49), (server.Requests.Count(q => q.Opcode == Prepare), server.Requests.Count(q => q.Opcode == Execute), server.Requests.Count(q => q.Opcode == Query && q.Text == Insert + "\n")));
    }

    /// <summary>9,000 small rows, as the columns of a large schema. Before: the 5 pages a user's statement still takes; now 2.</summary>
    [Fact]
    public async Task The_catalogs_own_reads_start_with_a_full_page()
    {
        await using var server = new FakeCassandraServer { Respond = CassandraConnectionTests.Numbers(9_000) };
        await using var c = await ClientAsync(server);
        async Task<int[]> PagesAsync(CassandraCommand cmd)
        {
            var before = server.Requests.Count;
            await using (cmd)
            await using (var r = await cmd.ExecuteReaderAsync()) while (await r.ReadAsync()) { }
            return [.. server.Requests.Skip(before).Select(q => q.PageSize)];
        }
        int[] own = await PagesAsync(c.OwnCommand("SELECT n FROM x")), users = await PagesAsync(new CassandraCommand(c) { CommandText = "SELECT n FROM x", Writes = false });
        Assert.Equal([5_000, 5_000], own);
        Assert.Equal([10, 100, 1_000, 5_000, 5_000], users);
    }
}
