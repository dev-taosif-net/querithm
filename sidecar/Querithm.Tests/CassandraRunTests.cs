using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Host;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests;

/// <summary>
/// Phase D8: whole runs through Core over the fake node. What the user reads after a run that was cut short is said once: by
/// the connection after a Cancel or a timeout, by Core after a lost connection or the server's own doubt, and by neither
/// where a lightweight transaction's answer settled it.
/// </summary>
public sealed class CassandraRunTests
{
    const string Unknown = ExecutionService.WriteOutcomeUnknown;
    const string Insert = "INSERT INTO t (k) VALUES (1)", Conditional = "INSERT INTO t (k) VALUES (1) IF NOT EXISTS";

    static FakeCassandraServer Answering(string start, Func<Request, Peer, Task> answer) => new()
    {
        Respond = async (q, peer) =>
        {
            if (!q.Text.StartsWith(start, StringComparison.Ordinal)) return false;
            await answer(q, peer);
            return true;
        },
    };

    static Task Applied(Peer peer, bool applied) => peer.RowsAsync([("[applied]", "0004")], [[[applied ? (byte)1 : (byte)0]]]);

    static async Task<(TestCassandra.Host Host, string Session)> OpenAsync(FakeCassandraServer server, IFrameSink? frames = null, string? keyspace = "ks", int timeoutS = 0)
    {
        var h = new TestCassandra.Host(frames);
        return (h, await h.OpenAsync(TestCassandra.Fake(server, keyspace, timeoutS), FakeCassandraServer.Password));
    }

    static async Task<TestCassandra.Host.Ran> CancelAsync(TestCassandra.Host h, string sid, string cql, Task when)
    {
        var id = await h.StartAsync(sid, cql);
        await when.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        return await h.WaitAsync(id);
    }

    // ---------------------------------------------------------------- one sentence

    [Theory]
    [InlineData(Insert, CassandraErrors.StoppedWrite)]
    [InlineData("SELECT k FROM t", CassandraErrors.Stopped)]
    public async Task A_cancel_says_once_what_the_statement_may_still_do(string cql, string told)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = Answering(cql, async (_, peer) => { asked.TrySetResult(); await peer.StallAsync(); });
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await CancelAsync(h, sid, cql, asked.Task);
        Assert.Equal(ExecState.Cancelled, ran.Done.State);
        Assert.Equal([told], ran.Warnings);
        // The next run gets a connection of its own, in the same keyspace.
        Assert.Equal(ExecState.Done, (await h.RunAsync(sid, "SELECT release_version FROM system.local")).Done.State);
        Assert.Equal(2, server.Requests.Count(q => q.Text.StartsWith("USE \"ks\"", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_query_timeout_ends_the_same_way_with_Cores_error()
    {
        await using var server = Answering(Insert, (_, peer) => peer.StallAsync());
        var (h, sid) = await OpenAsync(server, timeoutS: 1);
        await using var _ = h;
        var ran = await h.RunAsync(sid, Insert);
        Assert.Equal((ExecState.Failed, "The statement ran longer than the query timeout (1 s) and was stopped. Raise the timeout in the connection's settings, or set it to 0 for none."), (ran.Done.State, ran.Done.Error?.Message));
        Assert.Equal([CassandraErrors.StoppedWrite], ran.Warnings);
    }

    [Theory]
    [InlineData(Insert, "", new[] { Unknown })]
    [InlineData("BEGIN BATCH " + Insert + "; APPLY BATCH", " Some of the batch may be applied.", new[] { Unknown })]
    [InlineData("SELECT k FROM t", "", new string[0])]
    public async Task A_lost_connection_gets_Cores_sentence(string cql, string more, string[] told)
    {
        await using var server = Answering(cql, (_, peer) => { peer.Drop(); return Task.CompletedTask; });
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.RunAsync(sid, cql);
        Assert.Equal((ExecState.Failed, "The connection to the server was lost before it answered." + more + CassandraFailureTests.OneNode), (ran.Done.State, ran.Done.Error?.Message));
        Assert.Equal(told, ran.Warnings);
    }

    // ---------------------------------------------------------------- an answer settles a statement (EngineTraits.AnswerSettlesStatement)

    /// <summary>The rule must not pass on to an engine that comes later: there the answer may come before the statement has ended.</summary>
    [Fact]
    public void Only_Cassandras_answer_settles_a_statement()
    {
        var dir = Directory.CreateTempSubdirectory("qcas-traits-").FullName;
        try
        {
            var settles = EngineSetup.Providers(dir).ToDictionary(p => p.Engine, p => p.Traits.AnswerSettlesStatement);
            Assert.All(new[] { Engine.Mssql, Engine.Pg, Engine.MySql, Engine.Oracle, Engine.Sqlite, Engine.DuckDb, Engine.ClickHouse, Engine.CockroachDb, Engine.TiDb },
                e => Assert.False(settles[e], $"{e}: an answer is not the end of its statement"));
            Assert.True(settles[Engine.Cassandra]);
            Assert.Equal(10, settles.Count); // a new engine: decide here
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The server's error is an answer too, and one that settles nothing: its replicas may have the write, or part of it.</summary>
    [Theory]
    [InlineData(CqlError.WriteTimeout, true)]
    [InlineData(CqlError.WriteFailure, true)]
    [InlineData(CqlError.CasWriteUnknown, true)]
    [InlineData(CqlError.Truncate, true)]
    [InlineData(CqlError.Unavailable, false)]
    [InlineData(CqlError.Invalid, false)]
    [InlineData(CqlError.Unauthorized, false)]
    public async Task An_error_that_leaves_the_write_in_doubt_is_still_told(int code, bool doubt)
    {
        await using var server = Answering(Insert, (_, peer) => peer.ErrorAsync(code, "said the server", b =>
        {
            if (code is CqlError.WriteTimeout) b.Short(1).Int(0).Int(1).String("SIMPLE");
            if (code is CqlError.WriteFailure) b.Short(1).Int(0).Int(1).Int(1).String("SIMPLE");
            if (code is CqlError.CasWriteUnknown) b.Short(1).Int(0).Int(1);
            if (code is CqlError.Unavailable) b.Short(1).Int(1).Int(0);
        }));
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        // The statement before it was answered: that must not count for this one.
        var ran = await h.RunAsync(sid, "UPDATE t SET v = 1 WHERE k = 1;\n" + Insert);
        Assert.Equal(ExecState.Failed, ran.Done.State);
        Assert.Equal(doubt ? [Unknown] : [], ran.Warnings);
        Assert.Equal(1, server.Connections); // the server's own answer: the connection stays
    }

    [Theory]
    [InlineData(Insert)]
    [InlineData(Conditional)]
    public async Task An_answer_settles_only_its_own_statement(string first)
    {
        await using var server = Answering("INSERT", (q, peer) =>
        {
            if (!q.Text.Contains("other", StringComparison.Ordinal)) return first == Conditional ? Applied(peer, true) : peer.VoidAsync();
            peer.Drop();
            return Task.CompletedTask;
        });
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        Assert.Equal([Unknown], (await h.RunAsync(sid, first + ";\nINSERT INTO other (k) VALUES (1)")).Warnings);
        // The lost one was a read: the write before it has its answer.
        Assert.Empty((await h.RunAsync(sid, first + ";\nSELECT k FROM other;")).Warnings);
    }

    // ---------------------------------------------------------------- lightweight transactions

    /// <summary>The Cancel comes between the answer and the row's way to the window: the connection is idle and stays.</summary>
    [Theory]
    [InlineData(true, CassandraErrors.AppliedAnyway)]
    [InlineData(false, CassandraErrors.NotApplied)]
    public async Task A_cancel_after_the_answer_tells_the_answer_and_nothing_else(bool applied, string told)
    {
        await using var server = Answering("INSERT", (_, peer) => Applied(peer, applied));
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        h.Frames.OnFrame = (_, id) => h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id }).GetAwaiter().GetResult();
        var ran = await h.RunAsync(sid, Conditional);
        Assert.Equal(ExecState.Cancelled, ran.Done.State);
        Assert.Equal([told], ran.Warnings);
        Assert.Single(server.Requests, q => q.Text.StartsWith("INSERT", StringComparison.Ordinal));
        // The tab's next run is on the same connection, which chose its keyspace once.
        var connections = server.Connections;
        h.Frames.OnFrame = null;
        await h.OkAsync(sid, "SELECT release_version FROM system.local");
        Assert.Equal(connections, server.Connections);
        Assert.Single(server.Requests, q => q.Text.StartsWith("USE \"ks\"", StringComparison.Ordinal));
    }

    /// <summary>The window takes no more rows, so the cancelled run does not end and Core closes its connection: "applied" is still all that is said of the write.</summary>
    [Theory]
    [InlineData(true, CassandraErrors.AppliedAnyway)]
    [InlineData(false, CassandraErrors.NotApplied)]
    public async Task A_cancel_that_closes_the_connection_after_the_answer_still_tells_only_the_answer(bool applied, string told)
    {
        await using var server = Answering("INSERT", (_, peer) => Applied(peer, applied));
        var stuck = new StuckFrames();
        var (h, sid) = await OpenAsync(server, stuck);
        await using var _ = h;
        h.Services.Executions.CancelGrace = TimeSpan.FromMilliseconds(100);
        var id = await h.StartAsync(sid, Conditional);
        await stuck.Entered.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        await Eventually(() => h.Notifier.Of<ServerMessage>().Any(m => m.ExecutionId == id && m.Message.StartsWith("The query did not stop within", StringComparison.Ordinal)));
        stuck.Release.TrySetResult();
        var ran = await h.WaitAsync(id);
        Assert.Equal(ExecState.Cancelled, ran.Done.State);
        // Core's own lines about the wait: on a loaded machine the run ends after the second grace too, and there are two of them.
        Assert.Equal([told], ran.Warnings.Where(w => !w.StartsWith("The query did not stop within", StringComparison.Ordinal) && !w.StartsWith("The query has not stopped", StringComparison.Ordinal)));
    }

    /// <summary>The error of a row that could not reach the window asks to run the statement again.</summary>
    [Theory]
    [InlineData(true, CassandraErrors.AppliedNotShown)]
    [InlineData(false, CassandraErrors.NotApplied)]
    public async Task An_answer_that_could_not_be_shown_is_told(bool applied, string told)
    {
        await using var server = Answering("INSERT", (_, peer) => Applied(peer, applied));
        var (h, sid) = await OpenAsync(server, new NoReader());
        await using var _ = h;
        var ran = await h.RunAsync(sid, Conditional);
        Assert.Equal(ExecState.Failed, ran.Done.State);
        Assert.Equal([told], ran.Warnings);
    }

    /// <summary>A schema change is done once it is answered; only the wait for the other nodes was cut.</summary>
    [Fact]
    public async Task A_cancel_while_the_nodes_agree_on_a_schema_does_not_put_the_change_in_doubt()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeCassandraServer();
        server.Peers.Add((System.Net.IPAddress.Parse("10.0.0.2"), Guid.NewGuid()));
        server.Respond = async (q, peer) =>
        {
            if (q.Text.StartsWith("SELECT schema_version FROM system.peers", StringComparison.Ordinal)) asked.TrySetResult();
            if (!q.Text.StartsWith("CREATE", StringComparison.Ordinal)) return false;
            await peer.SchemaChangeAsync();
            return true;
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await CancelAsync(h, sid, "CREATE TABLE t (k int PRIMARY KEY)", asked.Task);
        Assert.Equal([CassandraErrors.AgreementUnknown], ran.Warnings);
    }

    // ---------------------------------------------------------------- what the client is told before it runs a statement

    [Theory]
    [InlineData(7, 8)]
    [InlineData(null, FirstPageOf50000)]
    public async Task The_row_limit_reaches_the_pages(int? maxRows, int firstPage)
    {
        await using var server = new FakeCassandraServer { Respond = CassandraConnectionTests.Numbers(60_000) };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.OkAsync(sid, "SELECT n FROM t", new ExecuteOptions { MaxRows = maxRows });
        Assert.Equal(maxRows ?? 50_000, ran.Batches.Sum(b => b.Batch.Length));
        var pages = server.Requests.Where(q => q.Text.StartsWith("SELECT n", StringComparison.Ordinal)).Select(q => q.PageSize).ToArray();
        Assert.Equal(firstPage, pages[0]);
        Assert.InRange(pages.Sum(), 1, (maxRows ?? 50_000) + 1); // never more than the limit and one
    }

    const int FirstPageOf50000 = CassandraPages.FirstPage;

    /// <summary>
    /// S10 stress: behind thousands of tiny rows a page asks for 5,000, and when those are of 1 MB the server gives up on it (one of 1 GB
    /// of heap died). The same rows are asked for again, fewer at a time: a page is a read, and the paging state says where it goes on.
    /// </summary>
    [Theory]
    [InlineData(0x1200)]
    [InlineData(0x1300)]
    public async Task A_page_the_server_gives_up_on_is_asked_for_again_with_fewer_rows(int code)
    {
        await using var server = new FakeCassandraServer();
        server.Respond = async (q, peer) =>
        {
            if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal) || q.PageSize <= 100) return await CassandraConnectionTests.Numbers(3_000)(q, peer);
            await peer.ErrorAsync(code, "Operation timed out", b => { b.Short(1).Int(0).Int(1); if (code == 0x1300) b.Int(1); b.Raw([0]); });
            return true;
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.OkAsync(sid, "SELECT n FROM t");
        Assert.Equal(Enumerable.Range(0, 3_000).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)), ran.First());
        Assert.Equal([10, 100, 1_000, 20, 200, 10, 40, 40], server.Requests.Where(q => q.Text.StartsWith("SELECT n", StringComparison.Ordinal)).Select(q => q.PageSize).Take(8));
        Assert.Equal(2, ran.Warnings.Length); // the size stays below the ones that failed
        Assert.Contains("could not read 1,000 rows at a time, so Querithm asked for 20.", ran.Warnings[0], StringComparison.Ordinal);
    }

    /// <summary>Where the smallest page fails too, the error is the server's. A write's own error is no page's.</summary>
    [Fact]
    public async Task A_page_is_not_asked_for_again_without_end()
    {
        await using var server = new FakeCassandraServer();
        server.Respond = async (q, peer) =>
        {
            if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal) && !q.Text.StartsWith("UPDATE", StringComparison.Ordinal)) return false;
            if (q.PageSize == 10 && !server.Requests.Any(r => r.PageSize == 100)) return await CassandraConnectionTests.Numbers(3_000)(q, peer);
            await peer.ErrorAsync(0x1200, "Operation timed out", b => b.Short(1).Int(0).Int(1).Raw([0]));
            return true;
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.RunAsync(sid, "SELECT n FROM t");
        Assert.Equal(ExecState.Failed, ran.Done.State);
        Assert.Equal([10, 100, 10], server.Requests.Where(q => q.Text.StartsWith("SELECT n", StringComparison.Ordinal)).Select(q => q.PageSize));
        Assert.Equal(ExecState.Failed, (await h.RunAsync(sid, "UPDATE t SET v = 1 WHERE k = 1")).Done.State);
        Assert.Single(server.Requests, q => q.Text.StartsWith("UPDATE", StringComparison.Ordinal));
    }

    /// <summary>A statement that writes, or of which nobody knows, is sent once, also where its first page is a large one.</summary>
    [Theory]
    [InlineData(false, new[] { 5_000, 100, 10 })]
    [InlineData(true, new[] { 5_000 })]
    [InlineData(null, new[] { 5_000 })]
    public async Task Only_a_read_is_asked_for_again(bool? writes, int[] pages)
    {
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal)) return false;
                await peer.ErrorAsync(0x1200, "Operation timed out", b => b.Short(1).Int(0).Int(1).Raw([0]));
                return true;
            },
        };
        var (connection, _) = await CassandraConnectionTests.OpenAsync(server);
        await using var _c = connection;
        await using var command = new CassandraCommand(connection) { CommandText = "SELECT n FROM t", Writes = writes, FullPages = true };
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(async () => await command.ExecuteReaderAsync());
        Assert.Equal(pages, server.Requests.Where(q => q.Text.StartsWith("SELECT n", StringComparison.Ordinal)).Select(q => q.PageSize));
    }

    [Fact]
    public async Task An_aggregate_asks_its_tables_size_and_other_reads_do_not()
    {
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (q.Text.Contains("size_estimates", StringComparison.Ordinal))
                    await peer.RowsAsync([("mean_partition_size", "0002"), ("partitions_count", "0002")], [[Bigint(8_192), Bigint(1_000)]]);
                else if (q.Text.Contains("FROM t", StringComparison.Ordinal)) await peer.RowsAsync([("count", "0002")], [[Bigint(5)]]);
                else return false;
                return true;
            },
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        await h.OkAsync(sid, "SELECT COUNT(*) FROM t");
        Assert.Equal(4_096, server.Requests.Single(q => q.Text.StartsWith("SELECT COUNT", StringComparison.Ordinal)).PageSize);
        await h.OkAsync(sid, "SELECT count FROM t");
        Assert.Single(server.Requests, q => q.Text.Contains("size_estimates", StringComparison.Ordinal));
    }

    static byte[] Bigint(long v) => [.. I32((int)(v >> 32)), .. I32((int)v)];

    /// <summary>The profile's consistency goes with the user's statements, and never with Querithm's own.</summary>
    [Fact]
    public async Task The_profiles_consistency_is_the_users_statements()
    {
        await using var server = new FakeCassandraServer();
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(TestCassandra.Fake(server, "ks") with { Options = new() { [CassandraConnections.ConsistencyOption] = "LOCAL_QUORUM" } }, FakeCassandraServer.Password);
        await h.OkAsync(sid, Insert);
        Assert.Equal((int)CqlConsistency.LocalQuorum, server.Requests.Single(q => q.Text.StartsWith("INSERT", StringComparison.Ordinal)).Consistency);
        Assert.All(server.Requests.Where(q => q.Opcode == Query && !q.Text.StartsWith("INSERT", StringComparison.Ordinal)), q => Assert.Equal((int)CqlConsistency.LocalOne, q.Consistency));
    }

    [Fact]
    public async Task A_product_Querithm_is_not_tested_with_says_so_once_per_connection()
    {
        await using var server = new FakeCassandraServer();
        server.Supports["SCYLLA_SHARD"] = ["0"];
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var notice = (await h.OkAsync(sid, "SELECT k FROM t")).Messages.Where(m => m.Severity == Severity.Info).Select(m => m.Message).ToArray();
        Assert.Contains("Querithm is tested with Apache Cassandra only", Assert.Single(notice));
        Assert.DoesNotContain((await h.OkAsync(sid, "SELECT k FROM t")).Messages, m => m.Message == notice[0]);
    }

    /// <summary>The hook that hands a command its run's options changes nothing for the engines that prepare a command without them.</summary>
    [Fact]
    public void Only_Cassandra_prepares_a_command_from_the_runs_options()
    {
        var dir = Directory.CreateTempSubdirectory("qcas-prepare-").FullName;
        try
        {
            Type[] signature = [typeof(System.Data.Common.DbCommand), typeof(ExecuteOptions), typeof(int)];
            var hook = typeof(IDbProvider).GetMethod(nameof(IDbProvider.PrepareCommand), signature)!;
            // By the interface's map, which holds an explicit implementation too.
            bool Overrides(IDbProvider p)
            {
                var map = p.GetType().GetInterfaceMap(typeof(IDbProvider));
                return map.TargetMethods[Array.IndexOf(map.InterfaceMethods, hook)]?.DeclaringType is { IsInterface: false };
            }
            Assert.Equal([Engine.Cassandra], EngineSetup.Providers(dir).Where(Overrides).Select(p => p.Engine));
        }
        finally { Directory.Delete(dir, true); }
        var fake = new FakeDbProvider();
        using var command = new FakeDbConnection((_, _) => Task.FromResult(FakeResult.None)).CreateCommand();
        command.CommandText = "SELECT 1";
        ((IDbProvider)fake).PrepareCommand(command, new ExecuteOptions(), 10);
        Assert.Equal(["SELECT 1"], fake.Prepared); // the default goes to the one Oracle has
    }

    // ---------------------------------------------------------------- a result that fails part-way

    /// <summary>
    /// Pages of 10 and 100 rows came, the third did not (see PendingRowsTests). The text says that the rows shown are the
    /// ones that came before, so they must be there.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_result_that_fails_between_pages_shows_the_rows_that_came(bool lost)
    {
        var pages = 0;
        await using var server = new FakeCassandraServer();
        server.Respond = async (q, peer) =>
        {
            if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal) || pages++ < 2) return await CassandraConnectionTests.Numbers(5_000)(q, peer);
            if (lost) peer.Drop();
            else await peer.ErrorAsync(0x2200, "the third page fails");
            return true;
        };
        var (h, sid) = await OpenAsync(server);
        await using var _ = h;
        var ran = await h.RunAsync(sid, "SELECT n FROM t");
        Assert.Equal(ExecState.Failed, ran.Done.State);
        Assert.Equal(lost ? "The connection to the server was lost while the rows were being read. The rows shown are the ones that came before; the rest was not read." + CassandraFailureTests.OneNode
            : "the third page fails", ran.Done.Error?.Message);
        Assert.Equal(Enumerable.Range(0, 110).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)), ran.First());
    }

    static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(30));
        while (!condition()) { Assert.True(DateTime.UtcNow < deadline, "it did not happen"); await Task.Delay(10); }
    }

    sealed class NoReader : IFrameSink
    {
        public ValueTask WriteFrameAsync(byte kind, Ulid executionId, ushort resultIndex, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
            ValueTask.FromException(new DataPlaneUnavailableException());
    }

    sealed class StuckFrames : IFrameSink
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask WriteFrameAsync(byte kind, Ulid executionId, ushort resultIndex, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task;
        }
    }
}
