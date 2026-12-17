using System.Data.Common;
using DuckDB.NET.Data;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.DuckDb;
using Querithm.Providers.Sqlite;
using Xunit.Abstractions;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// lang.check against real SQLite and DuckDB files (<see cref="LiveCheckJudge"/>): a statement the engine runs gives no
/// warning, whatever it looks like. QUERITHM_CHECK_SEED picks another seed, QUERITHM_CHECK_COUNT more statements.
/// </summary>
public sealed class LiveCheckFileEngineTests(ITestOutputHelper output)
{
    internal static int Seed => int.TryParse(Environment.GetEnvironmentVariable("QUERITHM_CHECK_SEED"), out var s) ? s : 20261216;
    internal static int Count => int.TryParse(Environment.GetEnvironmentVariable("QUERITHM_CHECK_COUNT"), out var n) ? n : 3000;

    static async Task<(IAsyncDisposable Host, DbConnection Connection, LiveCheckJudge Judge)> OpenAsync(string engine)
    {
        var setup = string.Join(";\n", RightRow.Setup("VARCHAR(50)").Append("CREATE VIEW nv AS SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.id + 1").Concat(LiveCheckJudge.Tables("VARCHAR(50)", engine))) + ";";
        if (engine == "sqlite")
        {
            var h = new SqliteHost();
            var path = h.NewDatabase(setup: setup);
            var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "main", SessionId = sid, Full = true });
            await h.Services.Metadata.WaitAsync(p.Id, "main", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
            var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "main", SessionId = sid });
            var provider = new SqliteProvider();
            var c = await provider.OpenAsync(p, null, "main", SqliteHost.Grant(path, FileAccessMode.ReadWrite), default);
            return (h, c, new LiveCheckJudge(provider, c, snap));
        }
        else
        {
            var h = new DuckDbHost();
            var path = h.NewDatabase("check.duckdb", setup);
            var (p, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "check", SessionId = sid, Full = true });
            await h.Services.Metadata.WaitAsync(p.Id, "check", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
            var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "check", SessionId = sid });
            var c = new DuckDBConnection($"Data Source={path}");
            c.Open();
            return (h, c, new LiveCheckJudge(new DuckDbProvider(), c, snap));
        }
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public async Task A_statement_the_engine_runs_gives_no_warning(string engine)
    {
        var (host, connection, judge) = await OpenAsync(engine);
        await using var _ = host;
        using var c = connection;
        var usual = new RandomQuery(new Random(Seed), engine);
        judge.Judge(engine, Count, () => usual.Next(0.5), output.WriteLine, atLeast: 0.5);
        // The generator of the grid edit tests: shapes nobody writes, many of them refused.
        var odd = new RandomSelect(new Random(Seed), engine);
        judge.Judge(engine + ", odd", Count, () => (odd.Next(), null), output.WriteLine);
    }
}
