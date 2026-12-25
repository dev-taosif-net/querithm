using Apache.Arrow;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Host;
using Querithm.Providers.DuckDb;
using Xunit.Abstractions;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// How long Cancel takes on the file engines. Alone (the "timing" collection): their statements run on the thread pool, and beside
/// other test classes that keep it busy the wait for a free thread was measured, not Cancel (CI, 2026-12-25: 585 ms of 500; alone 0 to 2 ms).
/// The tests from <see cref="Host"/> on are about that wait: the service must have a thread for Cancel however many queries run.
/// </summary>
[Collection("timing")]
public sealed class FileEngineCancelTimingTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Sqlite_cancel_interrupts_a_long_query_and_the_connection_is_reused()
    {
        await using var h = new SqliteHost();
        var (_, sid) = await h.OpenMemoryAsync();
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n" });
        await Task.Delay(200);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!);
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.True(sw.ElapsedMilliseconds < TestTime.Budget(500), $"cancel took {sw.ElapsedMilliseconds} ms");
        var (again, b, _) = await h.RunAsync(sid, "SELECT 41 + 1 AS x");
        Assert.Null(again.Error);
        Assert.Equal((1, "42"), (b.Single().Length, ((StringArray)b.Single().Column("x")).GetString(0)));
    }

    [Fact]
    public async Task Duckdb_cancel_interrupts_a_long_query_and_the_connection_is_reused()
    {
        await using var h = new DuckDbHost();
        var (_, sid) = await h.OpenMemoryAsync();
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT count(*) FROM range(100000000000) a" });
        await Task.Delay(300);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!);
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.True(sw.ElapsedMilliseconds < TestTime.Budget(1000), $"cancel took {sw.ElapsedMilliseconds} ms");
        var (again, b, _) = await h.RunAsync(sid, "SELECT 41 + 1 AS x");
        Assert.Null(again.Error);
        Assert.Equal((1, 42), (b.Single().Length, ((Int32Array)b.Single().Column("x")).GetValue(0)));
    }

    /// <summary>One engine behind the RPC surface, for the tests that ask the same of both.</summary>
    sealed record Host(RpcServer Rpc, CapturingNotifier Notifier, Func<Task<(Profile Profile, string SessionId)>> OpenAsync,
        Func<string, Task<(Profile Profile, string SessionId)>> OpenFileAsync, string Dir, IAsyncDisposable Owner, CapturingFrames Frames, string Endless) : IAsyncDisposable
    {
        const string Numbers = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n)";
        /// <summary>SQLite sends 30,000 rows and then looks for more without end. (DuckDB's driver reads the whole result before the first row.)</summary>
        public const string RowsThenEndless = $"{Numbers} SELECT i FROM n WHERE i < 30000 OR i < 0";

        public async ValueTask DisposeAsync()
        {
            await Owner.DisposeAsync();
            try { Directory.Delete(Dir, true); } catch { /* best effort; SQLite's host has removed its own */ }
        }

        public static Host Of(string engine)
        {
            if (engine == "sqlite")
            {
                var s = new SqliteHost();
                return new(s.Rpc, s.Notifier, s.OpenMemoryAsync, f => s.OpenFileAsync(f), s.Dir, s, s.Frames, $"{Numbers} SELECT count(*) FROM n");
            }
            // One thread for each database, not one per CPU as the service has it: 24 queries on 12 CPUs are 288 threads then, every new
            // thread of the pool waits 0.1 s for a CPU among them, and the test would measure that. The bench does (#15busy.duckdb).
            var dir = Directory.CreateTempSubdirectory("qduckdb-").FullName;
            var d = new TestHost(new DuckDbProvider(Path.Combine(dir, "appdata"), threads: 1));
            async Task<(Profile, string)> Open(LocationKind where, string? file)
            {
                var p = await d.Rpc.ProfileSave(new Profile
                {
                    Id = "", Name = "scratch", Engine = Engine.DuckDb, Auth = AuthKind.None, Location = where,
                    File = file == null ? null : new FileLocation { GrantId = "g1", DisplayName = Path.GetFileName(file) },
                });
                return (p, (await d.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, FileGrant = file == null ? null : DuckDbHost.Grant(file) })).SessionId);
            }
            return new(d.Rpc, d.Notifier, () => Open(LocationKind.Memory, null), f => Open(LocationKind.File, f), dir, d, d.Frames,
                "SELECT count(*) FROM range(100000000000000) a WHERE a.range % 7 = 3");
        }

        public string Start(string sessionId, string sql) =>
            Rpc.QueryExecute(new QueryExecuteParams { SessionId = sessionId, Sql = sql, Options = new ExecuteOptions { NoHistory = true } }).GetAwaiter().GetResult().ExecutionId!;

        /// <summary>Waits on the thread that asks: an await would need a free thread of the pool itself and hide that there is none.</summary>
        public double WaitFor<T>(Func<T, bool> what, TimeSpan limit, string label)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!Notifier.Of<T>().Any(what))
            {
                if (sw.Elapsed > limit) throw new Xunit.Sdk.XunitException($"{label}: nothing within {limit.TotalSeconds:0} s ({ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} waiting, {Environment.ProcessorCount} CPUs)");
                Thread.Sleep(2);
            }
            return sw.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>Runs the test on a thread that is not one of the pool's.</summary>
    static Task OffThePool(Action test) => Task.Factory.StartNew(test, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>
    /// The drivers of the file engines run a statement to its end on the thread that calls them, one of the pool's, and Cancel and
    /// every other request need one too. With as many long queries as CPUs none was left, and the pool adds one only after
    /// seconds while the CPUs are busy: no answer within 100 s with 16 tabs on 12 CPUs (2026-12-25). Also after the first rows were
    /// sent, where a run goes on with whatever pool thread sent them. The limit is the 5 s after which a run counts as not stopped
    /// (§7 step 4); the 500 ms of §14 are the bench's (#15busy). Every Cancel counts: the first one is the one that found no thread.
    /// </summary>
    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    [InlineData("duckdb", false)]
    public async Task Cancel_and_other_requests_are_answered_with_twice_as_many_long_queries_as_CPUs(string engine, bool rowsFirst)
    {
        await using var h = Host.Of(engine);
        h.Frames.Yields = true; // as the socket does: what follows a frame runs on another thread of the pool
        var tabs = new List<string>();
        for (var i = 0; i < Math.Max(3, 2 * Environment.ProcessorCount); i++) tabs.Add((await h.OpenAsync()).SessionId); // each connection is opened by its first query
        await OffThePool(() =>
        {
            var limit = TestTime.Of(TimeSpan.FromSeconds(10));
            var asked = System.Diagnostics.Stopwatch.StartNew();
            var runs = tabs.ConvertAll(t => h.Start(t, rowsFirst ? Host.RowsThenEndless : h.Endless));
            try
            {
                h.WaitFor<QueryStartedEvent>(e => e.ExecutionId == runs[0], limit, "the first query has not started");
                Thread.Sleep(300); // by now every query that found a thread runs, and the others wait for one
                if (rowsFirst) Assert.True(SpinWait.SpinUntil(() => h.Frames.For(runs[0]).Any(f => f.Kind == FrameKind.Batch), limit), "the first query has sent no rows");
                var took = new List<double>();
                for (var i = 0; i < 3; i++)
                {
                    var run = runs[i];
                    h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = run }).GetAwaiter().GetResult();
                    took.Add(h.WaitFor<QueryDoneEvent>(e => e.ExecutionId == run, limit, "Cancel has not ended its query"));
                    Assert.Equal(ExecState.Cancelled, h.Notifier.Of<QueryDoneEvent>().Single(e => e.ExecutionId == run).State);
                    runs[i] = h.Start(tabs[i], h.Endless); // as many as before for the next one
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var other = h.OpenAsync().WaitAsync(limit).GetAwaiter().GetResult().SessionId;
                var small = h.Start(other, "SELECT 42 AS x");
                h.WaitFor<QueryDoneEvent>(e => e.ExecutionId == small, limit, "another tab's small query has not ended");
                var opened = sw.Elapsed.TotalMilliseconds;
                foreach (var run in runs) h.WaitFor<QueryStartedEvent>(e => e.ExecutionId == run, limit, "a query that was asked for has not started");

                var said = $"{engine}, {runs.Count} queries on {Environment.ProcessorCount} CPUs: cancel {string.Join(", ", took.Select(t => $"{t:0}"))} ms; a new tab and its small query {opened:0} ms; all started after {asked.Elapsed.TotalMilliseconds:0} ms";
                output.WriteLine(said);
                Assert.True(Math.Max(took.Max(), opened) < TestTime.Budget(5000), said);
            }
            finally
            {
                foreach (var run in runs) h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = run }).GetAwaiter().GetResult();
                // Throws nothing: a failure above is the one to show.
                SpinWait.SpinUntil(() => h.Notifier.Of<QueryDoneEvent>().Select(e => e.ExecutionId).ToHashSet().IsSupersetOf(runs), TestTime.Of(TimeSpan.FromSeconds(30)));
            }
        });
    }

    /// <summary>
    /// What the test above rests on, without a clock: the pool adds threads at once up to its minimum, so that grows by one for each
    /// open connection of an engine that runs in this process (a connection runs one statement at a time), and goes back with it.
    /// </summary>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public async Task The_pool_keeps_a_thread_more_for_each_open_connection_of_a_file_engine(string engine)
    {
        var before = Least();
        await using (var h = Host.Of(engine))
        {
            var tabs = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                tabs.Add((await h.OpenAsync()).SessionId);
                await h.Notifier.WaitDone(h.Start(tabs[i], "SELECT 1")); // the connection is dialled by the first run
            }
            var open = Least();
            Assert.True(open >= Environment.ProcessorCount + 5, $"{open} threads with 5 open connections, {before} before");
            foreach (var t in tabs) await h.Rpc.SessionClose(new SessionCloseParams { SessionId = t, Force = true });
            await FallsTo(open - 5);
        }
    }

    /// <summary>The file is gone when the first run opens it: its connection never opens, and the thread kept for it is given back all the same.</summary>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public async Task The_thread_of_a_connection_that_does_not_open_is_given_back(string engine)
    {
        await using var h = Host.Of(engine);
        var before = Least();
        for (var i = 0; i < 5; i++)
        {
            var file = Path.Combine(h.Dir, $"gone-{i}.db");
            await File.WriteAllTextAsync(file, "");
            var (_, sid) = await h.OpenFileAsync(file);
            File.Delete(file);
            Assert.Equal(ExecState.Failed, (await h.Notifier.WaitDone(h.Start(sid, "SELECT count(*) FROM t"))).State);
        }
        await FallsTo(before);
    }

    /// <summary>How many threads the pool starts at once, before it waits between one and the next.</summary>
    static int Least()
    {
        ThreadPool.GetMinThreads(out var workers, out _);
        return workers;
    }

    /// <summary>At most: a connection of an earlier test that closes only now lowers it too.</summary>
    static async Task FallsTo(int expected)
    {
        var end = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(10));
        while (Least() > expected)
        {
            Assert.True(DateTime.UtcNow < end, $"the pool still keeps {Least()} threads, not {expected}");
            await Task.Delay(10);
        }
    }
}
