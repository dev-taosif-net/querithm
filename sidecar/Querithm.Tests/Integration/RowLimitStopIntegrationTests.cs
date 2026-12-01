using Querithm.Contract;

namespace Querithm.Tests.Integration;

/// <summary>
/// Performance stress 2026-11-30 P2 against the Docker fixture (QUERITHM_IT=1), on each engine whose driver reads the
/// rest of a result set. SQL Server and MySQL / MariaDB: a plain query cut by the row limit is stopped on the server, the
/// run ends Done, and the connection stays healthy for the next run — run after run, so a cancel that landed late would
/// kill a follow-up (MySQL's KILL QUERY goes over a side connection). Inside an open transaction nothing is cancelled: the
/// transaction and what it did survive (a cancel would roll it back on SQL Server with XACT_ABORT ON). PostgreSQL is never
/// stopped (decision 2026-12-01: hidden code no text shows); it reads on and says so. Oracle, SQLite and DuckDB stop by
/// themselves (FileEngines / Oracle tests).
/// </summary>
public sealed class RowLimitStopIntegrationTests
{
    const string Stopped = "the statement was stopped on the server";
    const string ReadOn = "read and dropped";
    static readonly ExecuteOptions Capped = new() { MaxRows = 1_000 };

    // Two million generated rows: read to the end they take seconds, stopped they take a fraction of one.
    const string MssqlRows = "SELECT TOP (2000000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id, REPLICATE('x', 40) AS pad FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c";
    const string PgRows = "SELECT n AS id, repeat('x', 40) AS pad FROM generate_series(1, 2000000) AS g(n)";
    const string MySqlRows = "SELECT a.n + b.n * 100 + c.n * 10000 AS id, REPEAT('x', 40) AS pad FROM "
        + "(SELECT 0 n UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9) d, "
        + "(WITH RECURSIVE s(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM s WHERE n < 99) SELECT n FROM s) a, "
        + "(WITH RECURSIVE s(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM s WHERE n < 99) SELECT n FROM s) b, "
        + "(WITH RECURSIVE s(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM s WHERE n < 19) SELECT n FROM s) c";

    static async Task AssertStoppedAndHealthy(Func<string, ExecuteOptions?, Task<(QueryDoneEvent Done, string Id)>> run, Func<string, ServerMessage[]> all, string rows)
    {
        string[] messages(string id) => all(id).Select(m => m.Message).ToArray();
        for (var i = 0; i < 5; i++)
        {
            var (done, id) = await run(rows, Capped);
            Assert.Equal(ExecState.Done, done.State);
            Assert.Null(done.Error);
            Assert.True(done.Truncated);
            Assert.Contains(messages(id), m => m.Contains(Stopped, StringComparison.Ordinal));
            // Round-2 audit 2026-11-30: MariaDB lists the stop as error 1317 in SHOW WARNINGS; it is not the run's error.
            Assert.DoesNotContain(all(id), m => m.Severity == Severity.Error);
            // The next run on the same session must not meet the cancel.
            var (next, nextId) = await run("SELECT 1 AS ok", null);
            Assert.True(next.State == ExecState.Done && next.Error == null, $"run {i}: the follow-up failed: {next.Error?.Message} {string.Join(" | ", messages(nextId))}");
        }
    }

    [IntegrationFact]
    public async Task SqlServer_stops_a_plain_query_at_the_row_limit_and_the_session_stays_healthy()
    {
        await using var h = new TestHost();
        var (_, sid) = await h.OpenMssqlAsync();
        await AssertStoppedAndHealthy(async (sql, o) => { var (d, _, id) = await h.RunAsync(sid, sql, o); return (d, id); }, Of(h.Notifier), MssqlRows);
    }

    [IntegrationFact]
    public async Task SqlServer_inside_a_transaction_reads_on_and_the_transaction_survives()
    {
        await using var h = new TestHost();
        var (_, sid) = await h.OpenMssqlAsync();
        Assert.Null((await h.RunAsync(sid, "SET XACT_ABORT ON; BEGIN TRAN; CREATE TABLE #kept (v int); INSERT #kept VALUES (7);")).Done.Error);
        var (done, _, id) = await h.RunAsync(sid, MssqlRows, Capped);
        Assert.Equal(ExecState.Done, done.State);
        Assert.Contains(h.Messages(id), m => m.Contains(ReadOn, StringComparison.Ordinal));
        var (after, batches, _) = await h.RunAsync(sid, "SELECT @@TRANCOUNT AS tc, (SELECT v FROM #kept) AS v");
        Assert.Null(after.Error);
        Assert.Equal(1, ((Apache.Arrow.Int32Array)batches[0].Column(0)).GetValue(0));
        Assert.Equal(7, ((Apache.Arrow.Int32Array)batches[0].Column(1)).GetValue(0));
        await h.RunAsync(sid, "ROLLBACK");
    }

    [IntegrationFact]
    public async Task SqlServer_a_batch_with_a_later_statement_still_runs_it()
    {
        await using var h = new TestHost();
        var (_, sid) = await h.OpenMssqlAsync();
        var (done, batches, id) = await h.RunAsync(sid, MssqlRows + "; SELECT 42 AS after_it", Capped);
        Assert.Equal(ExecState.Done, done.State);
        Assert.Equal(2, done.ResultSetCount);
        Assert.Contains(h.Messages(id), m => m.Contains(ReadOn, StringComparison.Ordinal));
        Assert.Equal(42, ((Apache.Arrow.Int32Array)batches[^1].Column(0)).GetValue(0));
    }

    static Func<string, ServerMessage[]> Of(CapturingNotifier n) => id => n.Of<ServerMessage>().Where(m => m.ExecutionId == id).ToArray();

    /// <summary>
    /// Round-2 audit 2026-11-30, end to end: a function that writes a row per call, in a query whose
    /// <c>timestamp with time zone</c> once made the scanner skip its checks — stopped, its writes were rolled back (0 of
    /// 300,000 rows stayed). It must read on, and every row it wrote stays.
    /// </summary>
    [IntegrationFact]
    public async Task Postgres_a_query_calling_a_writing_function_is_never_stopped_and_its_writes_stay()
    {
        await using var h = new TestHost();
        var (p, sid) = await h.OpenPgAsync();
        Assert.Null((await h.RunAsync(sid, "DROP TABLE IF EXISTS q_rowlimit_log; CREATE TABLE q_rowlimit_log (n int)")).Done.Error);
        Assert.Null((await h.RunAsync(sid, "CREATE OR REPLACE FUNCTION q_rowlimit_write(n int) RETURNS int VOLATILE LANGUAGE plpgsql AS $f$ BEGIN INSERT INTO q_rowlimit_log VALUES (n); RETURN n; END $f$")).Done.Error);
        try
        {
            await LoadSchemaAsync(h.Rpc, p.Id, "postgres", sid);
            var (done, _, id) = await h.RunAsync(sid, "SELECT n, q_rowlimit_write(n), now()::timestamp with time zone AS t FROM generate_series(1, 20000) AS g(n)", Capped);
            Assert.Equal(ExecState.Done, done.State);
            Assert.Contains(h.Messages(id), m => m.Contains(ReadOn, StringComparison.Ordinal));
            var (_, batches, _) = await h.RunAsync(sid, "SELECT count(*)::int FROM q_rowlimit_log");
            Assert.Equal(20000, ((Apache.Arrow.Int32Array)batches[0].Column(0)).GetValue(0));
        }
        finally
        {
            await h.RunAsync(sid, "DROP FUNCTION IF EXISTS q_rowlimit_write(int); DROP TABLE IF EXISTS q_rowlimit_log");
        }
    }

    static async Task LoadSchemaAsync(Querithm.Host.RpcServer rpc, string profileId, string database, string sid)
    {
        await rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = database, SessionId = sid, Full = true });
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var snap = await rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = database, SessionId = sid });
            if (snap.Status == SnapshotStatus.Fresh) return;
            await Task.Delay(50);
        }
        Assert.Fail("the schema did not load within 30 s");
    }

    [IntegrationFact]
    public async Task Postgres_reads_on_at_the_row_limit_says_so_and_the_session_stays_healthy()
    {
        // Decision 2026-12-01: never stopped, even with the schema read and the plainest query — the old, always-safe path.
        await using var h = new TestHost();
        var (p, sid) = await h.OpenPgAsync();
        await LoadSchemaAsync(h.Rpc, p.Id, "postgres", sid);
        var (done, _, id) = await h.RunAsync(sid, PgRows, Capped);
        Assert.Equal(ExecState.Done, done.State);
        Assert.True(done.Truncated);
        Assert.Contains(h.Messages(id), m => m.Contains(ReadOn, StringComparison.Ordinal));
        Assert.DoesNotContain(h.Messages(id), m => m.Contains(Stopped, StringComparison.Ordinal));
        Assert.Null((await h.RunAsync(sid, "SELECT 1 AS ok")).Done.Error);
    }

    [IntegrationFact]
    public async Task Postgres_inside_a_transaction_reads_on_and_the_transaction_is_not_aborted()
    {
        await using var h = new TestHost();
        var (p, sid) = await h.OpenPgAsync();
        await LoadSchemaAsync(h.Rpc, p.Id, "postgres", sid);
        Assert.Null((await h.RunAsync(sid, "BEGIN")).Done.Error);
        Assert.Null((await h.RunAsync(sid, "CREATE TEMP TABLE kept (v int) ON COMMIT DROP")).Done.Error);
        Assert.Null((await h.RunAsync(sid, "INSERT INTO kept VALUES (7)")).Done.Error);
        var (done, _, id) = await h.RunAsync(sid, PgRows, Capped);
        Assert.Equal(ExecState.Done, done.State);
        Assert.Contains(h.Messages(id), m => m.Contains(ReadOn, StringComparison.Ordinal));
        // A cancel would have aborted the transaction: "current transaction is aborted" here.
        var (after, batches, _) = await h.RunAsync(sid, "SELECT v FROM kept");
        Assert.Null(after.Error);
        Assert.Equal(7, ((Apache.Arrow.Int32Array)batches[0].Column(0)).GetValue(0));
        await h.RunAsync(sid, "ROLLBACK");
    }

    [IntegrationFact]
    public async Task Postgres_a_query_through_a_view_reads_on()
    {
        await using var h = new TestHost();
        var (p, sid) = await h.OpenPgAsync();
        Assert.Null((await h.RunAsync(sid, "CREATE OR REPLACE VIEW q_rowlimit_view AS " + PgRows)).Done.Error);
        try
        {
            await LoadSchemaAsync(h.Rpc, p.Id, "postgres", sid);
            // A view may call a function that writes: never stopped.
            var (done, _, id) = await h.RunAsync(sid, "SELECT * FROM q_rowlimit_view", Capped);
            Assert.Equal(ExecState.Done, done.State);
            Assert.Contains(h.Messages(id), m => m.Contains(ReadOn, StringComparison.Ordinal));
        }
        finally { await h.RunAsync(sid, "DROP VIEW IF EXISTS q_rowlimit_view"); }
    }

    [IntegrationTheory]
    [MemberData(nameof(MySqlIntegrationTests.Products), MemberType = typeof(MySqlIntegrationTests))]
    public async Task MySql_stops_a_plain_query_at_the_row_limit_and_the_session_stays_healthy(string product)
    {
        var (h, p, sid) = await MySqlIntegrationTests.OpenAsync(product);
        await using var _ = h;
        await LoadSchemaAsync(h.Rpc, p.Id, MySqlIntegrationTests.Db(product), sid);
        await AssertStoppedAndHealthy(async (sql, o) =>
        {
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql, Options = o });
            return (await h.Notifier.WaitDone(r.ExecutionId!), r.ExecutionId!);
        }, Of(h.Notifier), MySqlRows);
    }

    /// <summary>P1 on a real server: a loop sends a statistics pair per statement; the run keeps 1,000 and exact totals.</summary>
    [IntegrationFact]
    public async Task SqlServer_statistics_of_a_loop_are_capped_with_exact_totals()
    {
        await using var h = new TestHost();
        var (_, sid) = await h.OpenMssqlAsync();
        var (done, _, _) = await h.RunAsync(sid, "DECLARE @i int = 0; WHILE @i < 3000 SET @i += 1;", new ExecuteOptions { StatisticsTime = true });
        Assert.Equal(ExecState.Done, done.State);
        Assert.Equal(Querithm.Core.Execution.StatisticsCollector.MaxKept, done.Statistics!.Length);
        Assert.True(done.StatisticsOmitted > 3_000, $"{done.StatisticsOmitted} omitted");
        Assert.Equal(done.Statistics.Length + done.StatisticsOmitted, done.StatisticsTotals!.TimeRows);
    }

    [IntegrationTheory]
    [MemberData(nameof(MySqlIntegrationTests.Products), MemberType = typeof(MySqlIntegrationTests))]
    public async Task MySql_inside_a_transaction_reads_on(string product)
    {
        var (h, p, sid) = await MySqlIntegrationTests.OpenAsync(product);
        await using var _ = h;
        await LoadSchemaAsync(h.Rpc, p.Id, MySqlIntegrationTests.Db(product), sid);
        Assert.Null((await MySqlIntegrationTests.Run(h, sid, "START TRANSACTION")).Done.Error);
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = MySqlRows, Options = Capped });
        var done = await h.Notifier.WaitDone(r.ExecutionId!);
        Assert.Equal(ExecState.Done, done.State);
        Assert.Contains(h.Notifier.Of<ServerMessage>(), m => m.ExecutionId == r.ExecutionId && m.Message.Contains(ReadOn, StringComparison.Ordinal));
        await MySqlIntegrationTests.Run(h, sid, "ROLLBACK");
    }
}
