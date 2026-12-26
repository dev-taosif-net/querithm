using System.Diagnostics;
using System.Globalization;
using System.Text;
using Apache.Arrow;
using Querithm.Contract;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D6: importing files into the pinned CockroachDB node (QUERITHM_IT=1, fixture profile <c>cockroach</c>). The load
/// runs no DDL (a new table is created first by its own statement), rows go in multi-row INSERTs in one transaction or in
/// self-committing batches, a bad value rejects its row, and a failure, a cancel or a 40001 leaves nothing of the open
/// transaction behind and is never sent again.
/// </summary>
[Collection("cockroach")]
public class CockroachDbImportTests
{
    static async Task Ok(TestHost h, string sid, string sql)
    {
        var r = await h.RunAsync(sid, sql);
        Assert.True(r.Done.State == ExecState.Done, $"{sql}\n{string.Join("\n", h.Messages(r.ExecutionId))}\n{r.Done.Error?.Message}");
    }

    static async Task<long> Count(TestHost h, string sid, string sql)
    {
        var r = await h.RunAsync(sid, sql);
        Assert.True(r.Done.State == ExecState.Done, r.Done.Error?.Message);
        return ((Int64Array)r.Batches[0].Column(0)).GetValue(0)!.Value;
    }

    static async Task<ImportProgressEvent> WaitImportAsync(TestHost h, string jobId)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromMinutes(3))
        {
            if (h.Notifier.Of<ImportProgressEvent>().FirstOrDefault(e => e.JobId == jobId && e.Done) is { } done) return done;
            await Task.Delay(25);
        }
        throw new TimeoutException($"import {jobId} did not finish");
    }

    static async Task RefreshAsync(TestHost h, Profile p)
    {
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);
    }

    static async Task<ImportProgressEvent> ImportAsync(TestHost h, string sid, string csv, string schema, string table, ImportRunOptions? options = null)
    {
        var ins = await h.Rpc.ImportInspect(new ImportInspectParams { FileToken = csv, FilePath = csv });
        var run = await h.Rpc.ImportRun(new ImportRunParams { SessionId = sid, InspectionId = ins.InspectionId, FileToken = csv, FilePath = csv, Schema = schema, Table = table, Options = options });
        return await WaitImportAsync(h, run.JobId!);
    }

    [IntegrationFact]
    public async Task A_new_table_is_created_first_then_loaded_with_copy_and_a_second_load_of_the_same_keys_leaves_nothing()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}");
        var dir = Directory.CreateTempSubdirectory("qcrdb-import-").FullName;
        try
        {
            var csv = Path.Combine(dir, "items.csv");
            var sb = new StringBuilder("id,name,qty,price,born,ok\n");
            for (var i = 1; i <= 3000; i++) sb.Append(CultureInfo.InvariantCulture, $"{i},item {i},{i % 50},{i}.25,2026-01-{1 + i % 28:00} 10:00:00,{(i % 2 == 0 ? "true" : "false")}\n");
            await File.WriteAllTextAsync(csv, sb.ToString(), new UTF8Encoding(false));
            var ins = await h.Rpc.ImportInspect(new ImportInspectParams { FileToken = csv, FilePath = csv });
            var target = await h.Rpc.ImportCheckTarget(new ImportTargetParams
            {
                SessionId = sid, InspectionId = ins.InspectionId, Schema = s, Table = "items", NewTable = true, PrimaryKey = ["id"],
            });
            // The DDL is the wizard's own statement, before the load (it commits on CockroachDB).
            Assert.StartsWith("CREATE TABLE", target.CreateTableSql!.TrimStart());
            await Ok(h, sid, target.CreateTableSql!);
            await RefreshAsync(h, p);
            var run = await h.Rpc.ImportRun(new ImportRunParams { SessionId = sid, InspectionId = ins.InspectionId, FileToken = csv, FilePath = csv, Schema = s, Table = "items" });
            var done = await WaitImportAsync(h, run.JobId!);
            Assert.Null(done.Error);
            Assert.Equal(3000L, done.RowsLoaded);
            Assert.Equal(3000L, await Count(h, sid, $"SELECT count(*) FROM {s}.items"));
            Assert.Equal(1500L, await Count(h, sid, $"SELECT count(*) FROM {s}.items WHERE ok"));
            // Rows from the start, the middle and the end of the COPY keep their own values.
            foreach (var i in new[] { 1, 499, 500, 1501, 3000 })
                Assert.Equal(i % 50, await Count(h, sid, $"SELECT qty::INT8 FROM {s}.items WHERE id = {i} AND name = 'item {i}' AND price = {i}.25"));
            // A second load of the same keys fails on the primary key: one transaction, so not one row of it stays.
            var again = await ImportAsync(h, sid, csv, s, "items");
            Assert.NotNull(again.Error);
            Assert.Equal(3000L, await Count(h, sid, $"SELECT count(*) FROM {s}.items"));
            Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
            // The history holds the import once per run: nothing was sent again after the failure.
            Assert.Equal(2, h.Services.History.List(new HistoryListParams { Limit = 50 }).Count(e => e.Sql.StartsWith("-- Import items.csv", StringComparison.Ordinal)));
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task A_bad_value_rejects_its_row_and_batches_keep_what_they_committed_when_a_later_one_fails()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}; CREATE TABLE {s}.ids (id INT8 PRIMARY KEY, name STRING, qty INT4); INSERT INTO {s}.ids VALUES (1800, 'taken', 0)");
        await RefreshAsync(h, p);
        var dir = Directory.CreateTempSubdirectory("qcrdb-import-").FullName;
        try
        {
            // A value INT4 cannot take rejects its row before anything is sent; the rest load.
            var bad = Path.Combine(dir, "bad.csv");
            await File.WriteAllTextAsync(bad, "id,name,qty\n5001,a,1\n5002,b,99999999999\n5003,c,abc\n5004,d,4\n", new UTF8Encoding(false));
            var partial = await ImportAsync(h, sid, bad, s, "ids", new ImportRunOptions { MaxRejects = 5 });
            Assert.Null(partial.Error);
            Assert.Equal((2L, 2L), (partial.RowsLoaded, partial.Rejected));
            Assert.Equal(2L, await Count(h, sid, $"SELECT count(*) FROM {s}.ids WHERE id > 5000"));

            // Batches: each batch's COPY commits on its own; row 1800 fails its statement, the ones before it stay committed
            // and are reported as such, nothing after it is sent.
            var csv = Path.Combine(dir, "ids.csv");
            var sb = new StringBuilder("id,name,qty\n");
            for (var i = 1; i <= 2500; i++) sb.Append(CultureInfo.InvariantCulture, $"{i},item {i},{i}\n");
            await File.WriteAllTextAsync(csv, sb.ToString(), new UTF8Encoding(false));
            var failed = await ImportAsync(h, sid, csv, s, "ids", new ImportRunOptions { TransactionMode = ImportTransactionMode.Batches, CommitEvery = 1000 });
            Assert.NotNull(failed.Error);
            Assert.True(failed.CommittedRows is > 0 and < 1800, $"committed {failed.CommittedRows}");
            Assert.Equal(failed.CommittedRows, await Count(h, sid, $"SELECT count(*) FROM {s}.ids WHERE id < 1800"));
            Assert.Equal(0L, await Count(h, sid, $"SELECT count(*) FROM {s}.ids WHERE id > 1800 AND id <= 2500"));
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    // Review of the COPY loader: inside the user's open transaction a cancel or a reject limit ends the COPY normally and
    // goes back to the service's savepoint, so the user's transaction and its own rows stay (no broken connection).
    [IntegrationFact]
    public async Task Inside_an_open_transaction_a_cancel_or_a_reject_limit_keeps_the_user_s_work()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}; CREATE TABLE {s}.t (id INT8 PRIMARY KEY, v INT4)");
        await RefreshAsync(h, p);
        var dir = Directory.CreateTempSubdirectory("qcrdb-import-").FullName;
        try
        {
            await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
            await Ok(h, sid, $"INSERT INTO {s}.t VALUES (0, 0)"); // the user's own row, uncommitted
            var bad = Path.Combine(dir, "bad.csv");
            await File.WriteAllTextAsync(bad, "id,v\n1,1\n2,x\n3,y\n4,4\n", new UTF8Encoding(false));
            var rejected = await ImportAsync(h, sid, bad, s, "t", new ImportRunOptions { MaxRejects = 1 });
            Assert.NotNull(rejected.Error);
            Assert.Equal(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
            Assert.Equal(1L, await Count(h, sid, $"SELECT count(*) FROM {s}.t")); // the user's row only

            var csv = Path.Combine(dir, "big.csv");
            var sb = new StringBuilder("id,v\n");
            for (var i = 1; i <= 200_000; i++) sb.Append(CultureInfo.InvariantCulture, $"{i},{i % 1000}\n");
            await File.WriteAllTextAsync(csv, sb.ToString(), new UTF8Encoding(false));
            var ins = await h.Rpc.ImportInspect(new ImportInspectParams { FileToken = csv, FilePath = csv });
            var run = await h.Rpc.ImportRun(new ImportRunParams { SessionId = sid, InspectionId = ins.InspectionId, FileToken = csv, FilePath = csv, Schema = s, Table = "t" });
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (!h.Notifier.Of<ImportProgressEvent>().Any(e => e.JobId == run.JobId && (e.RowsLoaded >= 5000 || e.Done)) && DateTime.UtcNow < deadline) await Task.Delay(5);
            Assert.True((await h.Rpc.ImportCancel(new ImportJobRef { JobId = run.JobId! })).Cancelled);
            var done = await WaitImportAsync(h, run.JobId!);
            Assert.True(done.Cancelled, done.Error);
            Assert.Equal(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
            Assert.Equal(1L, await Count(h, sid, $"SELECT count(*) FROM {s}.t"));
            await h.Rpc.TxCommit(new SessionRef { SessionId = sid });
            Assert.Equal(1L, await Count(h, sid, $"SELECT count(*) FROM {s}.t WHERE id = 0"));
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    // Review round 2: batches mode ends an aborted COPY with CopyFail, which CockroachDB does not answer mid-stream; the
    // bounded wait then breaks the connection. The run ends, the committed batches are reported, and the tab runs again.
    [IntegrationFact]
    public async Task A_cancel_in_batches_mode_ends_the_run_and_reports_the_committed_batches()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}; CREATE TABLE {s}.b (id INT8 PRIMARY KEY, a STRING)");
        await RefreshAsync(h, p);
        var dir = Directory.CreateTempSubdirectory("qcrdb-import-").FullName;
        try
        {
            var csv = Path.Combine(dir, "b.csv");
            var sb = new StringBuilder("id,a\n");
            for (var i = 1; i <= 300_000; i++) sb.Append(CultureInfo.InvariantCulture, $"{i},value number {i}\n");
            await File.WriteAllTextAsync(csv, sb.ToString(), new UTF8Encoding(false));
            var ins = await h.Rpc.ImportInspect(new ImportInspectParams { FileToken = csv, FilePath = csv });
            var run = await h.Rpc.ImportRun(new ImportRunParams
            {
                SessionId = sid, InspectionId = ins.InspectionId, FileToken = csv, FilePath = csv, Schema = s, Table = "b",
                Options = new ImportRunOptions { TransactionMode = ImportTransactionMode.Batches, CommitEvery = 20_000 },
            });
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (!h.Notifier.Of<ImportProgressEvent>().Any(e => e.JobId == run.JobId && (e.RowsLoaded >= 30_000 || e.Done)) && DateTime.UtcNow < deadline) await Task.Delay(5);
            var cancelled = Stopwatch.StartNew();
            Assert.True((await h.Rpc.ImportCancel(new ImportJobRef { JobId = run.JobId! })).Cancelled);
            var done = await WaitImportAsync(h, run.JobId!);
            Assert.True(done.Cancelled || done.ErrorCode == "outcomeUnknown", done.Error);
            Assert.True(cancelled.Elapsed < TimeSpan.FromSeconds(60), $"the cancel took {cancelled.Elapsed}");
            var stored = await Count(h, sid, $"SELECT count(*) FROM {s}.b");
            Assert.True(stored % 20_000 == 0 && stored >= done.CommittedRows.GetValueOrDefault(), $"stored {stored}, reported {done.CommittedRows}"); // whole batches only
            await Ok(h, sid, "SELECT 1");
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task A_cancel_mid_import_leaves_nothing_and_the_tab_runs_again()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}; CREATE TABLE {s}.big (id INT8 PRIMARY KEY, a STRING, b DECIMAL(12,2))");
        await RefreshAsync(h, p);
        var dir = Directory.CreateTempSubdirectory("qcrdb-import-").FullName;
        try
        {
            var csv = Path.Combine(dir, "big.csv");
            var sb = new StringBuilder("id,a,b\n");
            for (var i = 1; i <= 200_000; i++) sb.Append(CultureInfo.InvariantCulture, $"{i},value number {i},{i}.5\n");
            await File.WriteAllTextAsync(csv, sb.ToString(), new UTF8Encoding(false));
            var ins = await h.Rpc.ImportInspect(new ImportInspectParams { FileToken = csv, FilePath = csv });
            var run = await h.Rpc.ImportRun(new ImportRunParams { SessionId = sid, InspectionId = ins.InspectionId, FileToken = csv, FilePath = csv, Schema = s, Table = "big" });
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (!h.Notifier.Of<ImportProgressEvent>().Any(e => e.JobId == run.JobId && (e.RowsLoaded >= 5000 || e.Done)) && DateTime.UtcNow < deadline) await Task.Delay(5);
            Assert.True((await h.Rpc.ImportCancel(new ImportJobRef { JobId = run.JobId! })).Cancelled);
            var done = await WaitImportAsync(h, run.JobId!);
            Assert.True(done.Cancelled, done.Error);
            Assert.Equal(0L, await Count(h, sid, $"SELECT count(*) FROM {s}.big"));
            Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
            await Ok(h, sid, "SELECT 1");
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: a 40001 during a COPY, from real contention. The tab's transaction reads a row, another tab
    /// changes it, and the COPY writes the same key: the transaction cannot move forward in time past its own read. The import
    /// ends with the explanation and is not sent again.
    /// </summary>
    [IntegrationFact]
    public async Task A_COPY_that_loses_to_another_transaction_ends_with_the_retry_explanation()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var (_, other) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}; CREATE TABLE {s}.c (id INT8 PRIMARY KEY, name STRING); INSERT INTO {s}.c VALUES (1, 'first')");
        await RefreshAsync(h, p);
        var dir = Directory.CreateTempSubdirectory("qcrdb-import-").FullName;
        try
        {
            await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
            Assert.Equal(1L, await Count(h, sid, $"SELECT count(*) FROM {s}.c"));
            await Ok(h, other, $"DELETE FROM {s}.c WHERE id = 1");
            var csv = Path.Combine(dir, "c.csv");
            await File.WriteAllTextAsync(csv, "id,name\n1,mine\n2,mine\n", new UTF8Encoding(false));
            var done = await ImportAsync(h, sid, csv, s, "c");
            Assert.StartsWith(CockroachDbErrors.RetryExplanation, done.Error);
            await h.Rpc.TxRollback(new SessionRef { SessionId = sid });
            Assert.Equal(0L, await Count(h, sid, $"SELECT count(*) FROM {s}.c"));
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task Injected_retry_errors_do_not_reach_the_COPY_and_the_rows_load_once()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}; CREATE TABLE {s}.r (id INT8 PRIMARY KEY, name STRING)");
        await RefreshAsync(h, p);
        var dir = Directory.CreateTempSubdirectory("qcrdb-import-").FullName;
        try
        {
            var csv = Path.Combine(dir, "r.csv");
            await File.WriteAllTextAsync(csv, "id,name\n1,a\n2,b\n", new UTF8Encoding(false));
            // inject_retry_errors_enabled fails ordinary statements in an explicit transaction with 40001; COPY is not one of
            // them (measured v26.2.13, since import loads with COPY), so the import loads, once, and nothing replays it. A
            // 40001 from the server ends an import like any server error, with the retry explanation (CockroachDbTests).
            await Ok(h, sid, "SET inject_retry_errors_enabled = true");
            var done = await ImportAsync(h, sid, csv, s, "r");
            await Ok(h, sid, "SET inject_retry_errors_enabled = false");
            Assert.Null(done.Error);
            Assert.Equal(2L, done.RowsLoaded);
            Assert.Equal(2L, await Count(h, sid, $"SELECT count(*) FROM {s}.r"));
            Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }
}
