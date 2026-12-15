using System.Diagnostics;
using Querithm.Contract;
using Querithm.Host;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D1 review: a server read stops on its token (the extra driver Cancel runs only on a file engine's own
/// connection), the cancel RPC and a closing tab stop the run off their own thread, and a read still running 5 s later
/// has its pool connection closed. On each server fixture a compare whose source sorts tens of millions of generated
/// rows is cancelled: the cancel RPC answers at once, the compare ends Cancelled without an error, and the session runs
/// a query right after. TiDB and CockroachDB (2026-12-15) run their own cases: they compare through the MySQL and
/// PostgreSQL code but cancel through their own providers.
/// </summary>
[Collection("datacompare")]
public class DataCompareCancelIntegrationTests
{
    static async Task CancelAsync(RpcServer rpc, CapturingNotifier notifier, string sid, string? db, string longQuery, string runAfter, string? targetQuery = null)
    {
        var start = await rpc.DataCompareStart(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = sid, Database = db, Query = longQuery },
            Target = new DataCompareSide { SessionId = sid, Database = db, Query = targetQuery ?? "SELECT 1 AS id" },
            Key = ["id"],
        });
        await Task.Delay(1000);
        var sw = Stopwatch.StartNew();
        if (!(await rpc.DataCompareCancel(new DataCompareRef { CompareId = start.CompareId })).Cancelled)
        {
            // The compare ended before the cancel (CI run 48287445340, Oracle): say how, not only that.
            // Done is set before the done event is sent: wait for the event (bounded) so the message carries the error.
            var eventLimit = TestTime.Of(TimeSpan.FromSeconds(10));
            var ended = await DoneEventAsync(notifier, start.CompareId, eventLimit);
            Assert.Fail("the compare had already ended before the cancel: " + (ended == null
                ? $"its done event was not seen within {eventLimit.TotalSeconds:0} s"
                : ended.Error ?? "without an error"));
        }
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"the cancel RPC took {sw.ElapsedMilliseconds} ms");
        var doneLimit = TestTime.Of(TimeSpan.FromSeconds(90));
        var done = await DoneEventAsync(notifier, start.CompareId, doneLimit);
        Assert.True(done != null, $"the compare's done event was not seen within {doneLimit.TotalSeconds:0} s of the cancel");
        Assert.True(done!.Cancelled, $"not cancelled: {done.Error}");
        Assert.Null(done.Error);
        // The read cancels its command before its reader is disposed: SqlClient drained the rest of this stream (34 s to
        // minutes on the fixture) when the cancel found the source's reader idle behind the merge. Now every engine stops
        // within a few seconds (SQL Server 2–5 s over 3 runs, 2026-12-09).
        Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(10)), $"the compare stopped after {sw.ElapsedMilliseconds} ms");
        var after = await rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = runAfter });
        Assert.Equal(ExecState.Done, (await notifier.WaitDone(after.ExecutionId!)).State);
    }

    /// <summary>The compare's done event, polled every 50 ms until <paramref name="limit"/>; null when it never came.</summary>
    static async Task<DataCompareProgressEvent?> DoneEventAsync(CapturingNotifier notifier, string compareId, TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var done = notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == compareId && e.Done);
            if (done != null || sw.Elapsed >= limit) return done;
            await Task.Delay(50);
        }
    }

    [IntegrationFact]
    public async Task Sql_server()
    {
        await using var h = new TestHost();
        var (_, sid) = await h.OpenMssqlAsync("master");
        await CancelAsync(h.Rpc, h.Notifier, sid, "master",
            "SELECT TOP (50000000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c",
            "SELECT 1");
    }

    [IntegrationFact]
    public async Task Postgres()
    {
        await using var h = new TestHost();
        var (_, sid) = await h.OpenPgAsync("postgres");
        await CancelAsync(h.Rpc, h.Notifier, sid, "postgres", "SELECT g AS id FROM generate_series(1, 50000000) g", "SELECT 1");
    }

    [IntegrationFact]
    public async Task MySql()
    {
        var (h, _, sid) = await MySqlIntegrationTests.OpenAsync("mysql");
        await using var _h = h;
        // No window function and no LIMIT inside: MySQL merges the derived table, so describing the query costs nothing,
        // while the compare's ORDER BY sorts the whole cross join (a ROW_NUMBER() source was materialized just to be
        // described: 2.5 min with the fixture's 3,774 columns).
        await CancelAsync(h.Rpc, h.Notifier, sid, null,
            "SELECT a.ORDINAL_POSITION AS id FROM information_schema.COLUMNS a CROSS JOIN information_schema.COLUMNS b CROSS JOIN information_schema.COLUMNS c",
            "SELECT 1");
    }

    [IntegrationFact]
    public async Task Oracle()
    {
        await using var h = await OracleS11Host.OpenAsync(refresh: false);
        // A cross join streams its rows. CONNECT BY LEVEL <= 50000000 ended the compare before the cancel in CI run 48287445340
        // (cause not captured; suspected: it holds the hierarchy in the session's memory, which a small server refuses at once).
        await CancelAsync(h.Rpc, h.Notifier, h.Sid, OracleS11Host.Db,
            "SELECT ROWNUM AS id FROM all_objects a CROSS JOIN all_objects b CROSS JOIN all_objects c", "SELECT 1 FROM dual", "SELECT 1 AS id FROM dual");
    }

    /// <summary>
    /// TiDB compares through the MySQL code (TiDbProvider over MySqlConnector) but cancels its own way (§16 "TiDB cancel"):
    /// 10^8 generated rows, sorted by the compare's ORDER BY. Not MySQL's cross join of information_schema.COLUMNS: in the
    /// read-only snapshot a compare reads in, TiDB 8.5.8 refuses two information_schema tables in one query (8024).
    /// </summary>
    [IntegrationFact]
    public async Task TiDb()
    {
        var (h, _, sid) = await TiDbIntegrationTests.OpenAsync();
        await using var _h = h;
        await CancelAsync(h.Rpc, h.Notifier, sid, null,
            $"WITH d AS (SELECT 0 AS n{string.Concat(Enumerable.Range(1, 9).Select(i => $" UNION ALL SELECT {i}"))}) SELECT a.n AS id FROM {string.Join(" CROSS JOIN ", "abcdefgh".Select(x => "d " + x))}",
            "SELECT 1");
    }

    /// <summary>CockroachDB compares through the PostgreSQL code (Npgsql) on its own provider: generate_series as PostgreSQL's case.</summary>
    [IntegrationFact]
    public async Task CockroachDb()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        await CancelAsync(h.Rpc, h.Notifier, sid, null, "SELECT g AS id FROM generate_series(1, 50000000) g", "SELECT 1");
    }
}
