using System.Diagnostics;
using System.Globalization;
using System.Text;
using Querithm.Contract;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D5, §14 rows 3.clickhouse / 9.clickhouse / 15.clickhouse (DOTNET_gcServer=0 QUERITHM_IT=1 QUERITHM_PERF=1): on the pinned ClickHouse
/// 26.8 fixture over plain HTTP, through the RPC surface as the webview drives it. Execute → first batch and the whole
/// 1M-row read; Cancel of a running aggregation until the run is Cancelled and until the server no longer lists the query;
/// a metadata refresh of 600 tables × 15 columns. Medians of five runs, written to querithm-clickhouse-measure.txt in the
/// temp folder (xUnit swallows console output).
/// </summary>
[Collection("clickhouse")]
public sealed class ClickHouseMeasureTests
{
    static double Median(List<double> xs) { xs.Sort(); return xs[xs.Count / 2]; }

    [IntegrationFact("QUERITHM_PERF")]
    public async Task Measure_first_batch_full_read_cancel_and_metadata()
    {
        Work.NeedsTheProductsCollector();
        var report = new StringBuilder();
        void Line(string s) => report.AppendLine(s);
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        await h.RunAsync(sid, "SELECT 1 AS warm");

        // Execute → first batch (the query.resultSet event, before the first Arrow batch) and the whole read.
        var first = new List<double>();
        var whole = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT number, toString(number) AS s FROM numbers(1000000)", Options = new ExecuteOptions { MaxRows = 2_000_000 } });
            while (!h.Notifier.Of<QueryResultSetEvent>().Any(e => e.ExecutionId == r.ExecutionId)) await Task.Delay(1);
            first.Add(sw.Elapsed.TotalMilliseconds);
            var done = await h.Notifier.WaitDone(r.ExecutionId!, 120_000);
            whole.Add(sw.Elapsed.TotalMilliseconds);
            Assert.Equal(ExecState.Done, done.State);
        }
        Line(FormattableString.Invariant($"3.clickhouse execute -> first result set (1M rows SELECT): median {Median(first):0.0} ms; whole 1M-row read median {Median(whole):0} ms"));

        // Lead review 2: what keeping nanoseconds in Dynamic / JSON costs. A Dynamic column runs again as toString; the same
        // query written with toString runs once. JSON travels as text for this (admin) user, and runs again for a readonly one.
        async Task<(double First, double Whole)> Timed(string session, string sql)
        {
            var f = new List<double>();
            var w = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                var sw = Stopwatch.StartNew();
                var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = session, Sql = sql, Options = new ExecuteOptions { MaxRows = 2_000_000 } });
                while (!h.Notifier.Of<QueryResultSetEvent>().Any(e => e.ExecutionId == r.ExecutionId)) await Task.Delay(1);
                f.Add(sw.Elapsed.TotalMilliseconds);
                var done = await h.Notifier.WaitDone(r.ExecutionId!, 120_000);
                w.Add(sw.Elapsed.TotalMilliseconds);
                Assert.True(done.State == ExecState.Done, done.Error?.Message);
            }
            return (Median(f), Median(w));
        }
        var dynRerun = await Timed(sid, "SELECT number::Dynamic AS d FROM numbers(1000000)");
        var dynOnce = await Timed(sid, "SELECT toString(number::Dynamic) AS d FROM numbers(1000000)");
        // Review: a query that blocks before its first block (ORDER BY over 10^8 rows) does all its work in the first run too.
        var dynBlockRerun = await Timed(sid, "SELECT number::Dynamic AS d FROM numbers(100000000) ORDER BY number DESC LIMIT 10");
        var dynBlockOnce = await Timed(sid, "SELECT toString(number::Dynamic) AS d FROM numbers(100000000) ORDER BY number DESC LIMIT 10");
        Line(FormattableString.Invariant($"ns.dynamic.blocking ORDER BY over 10^8 rows: run again as text: whole {dynBlockRerun.Whole:0} ms; written as toString (one run): whole {dynBlockOnce.Whole:0} ms"));
        Line(FormattableString.Invariant($"ns.dynamic 1M rows: run again as text: first {dynRerun.First:0} ms, whole {dynRerun.Whole:0} ms; written as toString (one run): first {dynOnce.First:0} ms, whole {dynOnce.Whole:0} ms"));
        const string json = "SELECT concat('{\"n\":', toString(number), ',\"t\":\"2026-12-08 01:02:03.123456789\"}')::JSON(t DateTime64(9, 'UTC')) AS j FROM numbers(200000)";
        var jsonText = await Timed(sid, json);
        var ro = await h.OpenAsync(TestClickHouse.Http(TestClickHouse.ReadOnly));
        var jsonRerun = await Timed(ro, json);
        Line(FormattableString.Invariant($"ns.json 200k rows: as text (admin, one run): first {jsonText.First:0} ms, whole {jsonText.Whole:0} ms; run again as toString (readonly user): first {jsonRerun.First:0} ms, whole {jsonRerun.Whole:0} ms"));

        // Cancel: until the run is Cancelled, and until system.processes no longer lists the query.
        var cancelled = new List<double>();
        var gone = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var heavy = $"SELECT sum(cityHash64(number)) FROM numbers({100_000_000_000L + i})";
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = heavy });
            await ClickHouseIntegrationTests.WaitRunningAsync(heavy);
            await Task.Delay(200);
            var sw = Stopwatch.StartNew();
            await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
            Assert.Equal(ExecState.Cancelled, (await h.Notifier.WaitDone(r.ExecutionId!, 30_000)).State);
            cancelled.Add(sw.Elapsed.TotalMilliseconds);
            await ClickHouseIntegrationTests.WaitGoneAsync(heavy);
            gone.Add(sw.Elapsed.TotalMilliseconds);
        }
        Line(FormattableString.Invariant($"15.clickhouse query.cancel -> Cancelled: median {Median(cancelled):0.0} ms (max {cancelled.Max():0.0}); -> gone from system.processes: median {Median(gone):0} ms"));

        // Metadata: 600 tables × 15 columns in a database of their own, read whole.
        await TestClickHouse.ExecAsync("DROP DATABASE IF EXISTS q_meta_perf SYNC");
        await TestClickHouse.ExecAsync("CREATE DATABASE q_meta_perf");
        var cols = string.Join(", ", Enumerable.Range(1, 15).Select(c => $"c{c} {(c % 3 == 0 ? "Nullable(String)" : c % 3 == 1 ? "UInt64" : "Decimal(18, 4)")}"));
        for (var t = 0; t < 600; t++)
            await TestClickHouse.ExecAsync($"CREATE TABLE q_meta_perf.t{t:000} ({cols}) ENGINE = MergeTree ORDER BY c1");
        var profileId = h.Services.Sessions.All.Single(x => x.Profile.Username != TestClickHouse.ReadOnly).Profile.Id;
        var refresh = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = "q_meta_perf", Full = true });
            await h.Services.Metadata.WaitAsync(profileId, "q_meta_perf");
            refresh.Add(sw.Elapsed.TotalMilliseconds);
            var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = "q_meta_perf" });
            Assert.Equal(600, snap.Objects.Length);
            Assert.All(snap.Objects, o => Assert.Equal(15, o.Columns!.Length));
        }
        Line(FormattableString.Invariant($"9.clickhouse full metadata refresh, 600 tables x 15 columns: median {Median(refresh):0} ms"));

        // Lead review: a refresh after one table changed reads that table's details only (9b).
        var oneChanged = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            await TestClickHouse.ExecAsync($"ALTER TABLE q_meta_perf.t{i:000} ADD COLUMN extra UInt8");
            var sw = Stopwatch.StartNew();
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = "q_meta_perf" });
            await h.Services.Metadata.WaitAsync(profileId, "q_meta_perf");
            oneChanged.Add(sw.Elapsed.TotalMilliseconds);
            var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = "q_meta_perf" });
            Assert.Equal(16, snap.Objects.Single(o => o.Name == $"t{i:000}").Columns!.Length);
        }
        Line(FormattableString.Invariant($"9b.clickhouse metadata refresh after 1 of 600 tables changed: median {Median(oneChanged):0} ms"));
        await TestClickHouse.ExecAsync("DROP DATABASE IF EXISTS q_meta_perf SYNC");

        var path = Path.Combine(Path.GetTempPath(), "querithm-clickhouse-measure.txt");
        await File.WriteAllTextAsync(path, report.ToString());
    }
}
