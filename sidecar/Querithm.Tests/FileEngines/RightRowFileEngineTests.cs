using System.Data.Common;
using DuckDB.NET.Data;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.DuckDb;
using Querithm.Providers.Sqlite;
using Xunit.Abstractions;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// <see cref="RightRow"/> on real SQLite and DuckDB files: statements that once edited another row than the one shown, and
/// a few thousand random ones of a fixed seed (QUERITHM_RIGHTROW_SEED picks another, QUERITHM_RIGHTROW_COUNT more).
/// </summary>
public sealed class RightRowFileEngineTests(ITestOutputHelper output)
{
    static readonly string View = "CREATE VIEW nv AS SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.id + 1";

    /// <summary>The tab's own way: query.execute, then data.applyPatch.</summary>
    sealed record Way(string Session, Func<string, Task<(string Id, ResultEditInfo? Edit)>> Run, Func<GridPatchParams, Task<GridApplyResult>> Apply, Func<RowTokensParams, Task<RowTokensResult>> Tokens);

    static async Task<(IAsyncDisposable Host, RightRow Check, Way Rpc)> OpenAsync(string engine, params string[] more)
    {
        var setup = string.Join(";\n", RightRow.Setup("VARCHAR(50)").Append(View).Concat(RightRow.More(engine))) + ";";
        IDbProvider provider;
        IAsyncDisposable host;
        SchemaSnapshot snap;
        DbConnection c;
        Way way;
        if (engine == "sqlite")
        {
            var h = new SqliteHost();
            var path = h.NewDatabase(setup: setup);
            var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "main", SessionId = sid, Full = true });
            await h.Services.Metadata.WaitAsync(p.Id, "main", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
            snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "main", SessionId = sid });
            (provider, host) = (new SqliteProvider(), h);
            way = new Way(sid, async sql => { var r = await h.RunAsync(sid, sql); return (r.ExecutionId, h.Notifier.Of<QueryResultSetEvent>().SingleOrDefault(e => e.ExecutionId == r.ExecutionId)?.Edit); }, x => h.Rpc.DataApplyPatch(x), x => h.Rpc.DataRowTokens(x));
            c = await provider.OpenAsync(p, null, "main", SqliteHost.Grant(path, FileAccessMode.ReadWrite), default);
        }
        else
        {
            var h = new DuckDbHost();
            var path = h.NewDatabase("right.duckdb", setup);
            var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "right", SessionId = sid, Full = true });
            await h.Services.Metadata.WaitAsync(p.Id, "right", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
            snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "right", SessionId = sid });
            (provider, host) = (new DuckDbProvider(), h);
            way = new Way(sid, async sql => { var r = await h.RunAsync(sid, sql); return (r.ExecutionId, h.Notifier.Of<QueryResultSetEvent>().SingleOrDefault(e => e.ExecutionId == r.ExecutionId)?.Edit); }, x => h.Rpc.DataApplyPatch(x), x => h.Rpc.DataRowTokens(x));
            c = new DuckDBConnection($"Data Source={path}");
            c.Open();
        }
        Assert.Contains(snap.Objects, o => o.Name == "nv" && o.Kind == ObjectKind.View);
        foreach (var sql in more)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        return (host, new RightRow(provider, c, snap), way);
    }

    static int Seed => int.TryParse(Environment.GetEnvironmentVariable("QUERITHM_RIGHTROW_SEED"), out var s) ? s : 20261216;
    static int Count => int.TryParse(Environment.GetEnvironmentVariable("QUERITHM_RIGHTROW_COUNT"), out var n) ? n : 3000;

    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public async Task Random_selects_edit_only_the_row_they_show(string engine)
    {
        var (host, check, rpc) = await OpenAsync(engine);
        await using var own = host;
        using var c = check.Connection;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        check.CheckRandom(engine, Seed, Count, Count / 100, output.WriteLine);
        await check.ApplyRandomAsync(engine, Seed, 40, rpc.Run, rpc.Apply, rpc.Tokens, rpc.Session, output.WriteLine);
        output.WriteLine($"{watch.Elapsed.TotalSeconds:F1} s");
    }

    /// <summary>Each of these was editable and showed another row's value under the key (review of slice 1c, 2026-12-16).</summary>
    public static readonly string[] SqliteWrong =
    [
        "SELECT e.id, 'm'.'name' FROM emp e JOIN emp m ON m.id = e.mgr",
        "SELECT e.id, 'm'.* FROM emp e JOIN emp m ON m.id = e.mgr",
        "SELECT 'v'.id, 'v'.name FROM nv v, emp e",
        "WITH a AS (SELECT * FROM b), b AS (SELECT * FROM emp) SELECT a.id, b.name FROM a JOIN b ON b.id = a.mgr",
        "SELECT e.id, (last) FROM emp e JOIN (SELECT id AS k, name AS last FROM emp) m ON m.k = e.mgr",
        "SELECT v.id, v.name FROM emp e JOIN dept d ON d.id <> e.id, nv v",
        "SELECT v.id, v.name FROM emp e JOIN dept d USING (id), nv v",
        "SELECT a.id, b.name FROM 'emp' a JOIN emp b ON b.id = a.mgr",
        "SELECT v.id, v.name FROM 'nv' v",
        "SELECT e.id, d.name FROM emp e JOIN (SELECT m.name, m.id AS k FROM emp m) d ON d.k = e.mgr",
        "SELECT * FROM nv",
        "SELECT id, (SELECT name FROM emp p WHERE p.id = emp.id + 1) FROM emp",
    ];

    [Fact]
    public async Task Sqlite_statements_that_edited_another_row_are_refused()
    {
        var (host, check, _) = await OpenAsync("sqlite");
        await using var own = host;
        using var c = check.Connection;
        Assert.All(SqliteWrong, sql =>
        {
            var v = check.Check(sql);
            Assert.True(v.Ran, $"{sql}: {v.Reason}");
            // Refused, or the column that showed another row's value is locked.
            Assert.True(v.Wrong == null, $"{sql}: {v.Wrong}");
        });
    }

    [Fact]
    public async Task A_temporary_view_that_hides_a_table_is_never_edited_as_it()
    {
        // The shared metadata does not hold it: SQLite reads temp first, and names emp for both columns.
        var (host, check, _) = await OpenAsync("sqlite", "CREATE TEMP VIEW dept AS SELECT a.id, b.name AS title, a.mgr AS head FROM main.emp a JOIN main.emp b ON b.id = a.id + 1", "CREATE TEMP VIEW emp AS SELECT a.id, b.name, a.mgr FROM main.emp a JOIN main.emp b ON b.id = a.id + 1");
        await using var own = host;
        using var c = check.Connection;
        foreach (var sql in new[] { "SELECT * FROM emp", "SELECT id, title FROM dept", "SELECT e.id, e.name FROM emp e", "SELECT d.id, e.name FROM dept d JOIN main.emp e ON e.id = d.id" })
            Assert.False(check.Check(sql).Editable, sql);
        Assert.True(check.Check("SELECT id, name FROM main.emp").Editable);
    }
}
