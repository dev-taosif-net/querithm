using Microsoft.Data.SqlClient;
using Querithm.Contract;
using Querithm.Tests.FileEngines;
using Xunit.Abstractions;

namespace Querithm.Tests.Integration;

/// <summary>
/// lang.check against the server engines (QUERITHM_IT=1), as <see cref="LiveCheckFileEngineTests"/> against the file engines:
/// on the metadata each provider read, a statement the server runs gives no warning.
/// </summary>
[Collection("q_rightrow")] // RightRowIntegrationTests makes and drops the same database
public sealed class LiveCheckIntegrationTests(ITestOutputHelper output)
{
    [IntegrationTheory]
    [InlineData("pg")]
    [InlineData("pg17")]
    [InlineData("crdb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("oracle")]
    [InlineData("mssql")]
    public async Task A_statement_the_server_runs_gives_no_warning(string engine)
    {
        await using var o = await RightRowIntegrationTests.OpenAsync(engine, [.. LiveCheckJudge.Tables(engine == "oracle" ? "VARCHAR2(50)" : "VARCHAR(50)", engine)]);
        string? raised = null;
        // The provider's connections report a statement's errors as messages, so that a batch runs on.
        if (o.Connection is SqlConnection sql) sql.InfoMessage += (_, e) => raised ??= e.Errors.Cast<SqlError>().FirstOrDefault(x => x.Class > 10)?.Message;
        var judge = new LiveCheckJudge(o.Provider, o.Connection, o.Snapshot, engine == "oracle" ? OracleIntegrationTests.AppUser.ToUpperInvariant() : null)
        {
            Raised = () => { var message = raised; raised = null; return message; },
        };
        var dialect = engine == "pg17" ? "pg" : engine;
        var usual = new RandomQuery(new Random(LiveCheckFileEngineTests.Seed), dialect);
        judge.Judge(engine, LiveCheckFileEngineTests.Count, () => usual.Next(0.5), output.WriteLine, atLeast: 0.5);
        var odd = new RandomSelect(new Random(LiveCheckFileEngineTests.Seed), dialect);
        judge.Judge(engine + ", odd", LiveCheckFileEngineTests.Count, () => (odd.Next(), null), output.WriteLine);
    }

    /// <summary>ClickHouse beside them: its grid is read-only, so <see cref="RightRowIntegrationTests"/> has no tables there.</summary>
    [IntegrationFact]
    public async Task Clickhouse_a_statement_the_server_runs_gives_no_warning()
    {
        const string own = RandomQuery.LiveCheckIntegrationDatabase;
        await TestClickHouse.ExecAsync($"DROP DATABASE IF EXISTS {own}");
        await TestClickHouse.ExecAsync($"CREATE DATABASE {own}");
        try
        {
            foreach (var (table, columns, key) in new[]
            {
                ("emp", "id Int32, name String, mgr Nullable(Int32)", "id"), ("dept", "id Int32, title String, head Nullable(Int32)", "id"),
                ("ord", "id Int32, emp_id Int32, dept_id Nullable(Int32), amount Int32, state String", "id"), ("ord_line", "ord_id Int32, line_no Int32, amount Nullable(Int32), note Nullable(String)", "ord_id, line_no"),
            })
                await TestClickHouse.ExecAsync($"CREATE TABLE {own}.{table} ({columns}) ENGINE = MergeTree ORDER BY ({key})");
            await TestClickHouse.ExecAsync($"CREATE VIEW {own}.nv AS SELECT a.id AS id, b.name AS name FROM {own}.emp a JOIN {own}.emp b ON b.id = a.id + 1");
            foreach (var row in new[] { "emp VALUES (101, 'e1', NULL), (102, 'e2', 101), (103, 'e3', 101)", "dept VALUES (101, 'd1', 102), (102, 'd2', 103)", "ord VALUES (1, 101, 101, 10, 's1'), (2, 102, 101, 20, 's2')", "ord_line VALUES (1, 1, 1, 'n1'), (2, 1, 2, 'n2')" })
                await TestClickHouse.ExecAsync($"INSERT INTO {own}.{row}");
            await using var h = new TestClickHouse.Host();
            var profile = TestClickHouse.Http() with { DatabaseDefault = own };
            var sid = await h.OpenAsync(profile);
            var p = (await h.Rpc.ProfileList()).Single();
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = own, SessionId = sid, Full = true });
            await h.Services.Metadata.WaitAsync(p.Id, own, sid);
            var snapshot = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = own, SessionId = sid });
            var provider = h.Services.Sessions.Providers.Get(Engine.ClickHouse);
            await using var connection = await provider.OpenAsync(profile, TestClickHouse.Password(), own, null, default);
            var judge = new LiveCheckJudge(provider, connection, snapshot);
            var usual = new RandomQuery(new Random(LiveCheckFileEngineTests.Seed), "clickhouse");
            judge.Judge("clickhouse", LiveCheckFileEngineTests.Count, () => usual.Next(0.5), output.WriteLine, atLeast: 0.5);
            var odd = new RandomSelect(new Random(LiveCheckFileEngineTests.Seed), "clickhouse");
            judge.Judge("clickhouse, odd", LiveCheckFileEngineTests.Count, () => (odd.Next(), null), output.WriteLine);
        }
        finally { await TestClickHouse.ExecAsync($"DROP DATABASE IF EXISTS {own}"); }
    }
}
