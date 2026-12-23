using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Providers.ClickHouse;
using Xunit.Abstractions;

namespace Querithm.Tests.Integration;

/// <summary>
/// A real server's connection cut while it runs a statement (QUERITHM_IT=1), through a loopback relay that drops every
/// socket: a write says that it may have been applied, a read claims nothing, and a write in an open transaction is told
/// as rolled back. ClickHouse also: an INSERT … SELECT that failed part-way kept the rows it had written.
/// </summary>
public sealed class OutcomeUnknownIntegrationTests(ITestOutputHelper output)
{
    static (IDbProvider Provider, Profile Profile, string Secret) Server(string engine) => engine == "clickhouse"
        ? (new ClickHouseProvider(), TestClickHouse.Http(), TestClickHouse.Password())
        : RightRowIntegrationTests.Server(engine);

    /// <summary>A write and a read that each take some seconds on the server.</summary>
    static (string Create, string Write, string Read, string Says) Statements(string engine) => engine switch
    {
        "mssql" => ("CREATE TABLE q_cut (id int)", "WAITFOR DELAY '00:00:05'; INSERT INTO q_cut VALUES (1)", "WAITFOR DELAY '00:00:05'; SELECT * FROM q_cut", ExecutionService.WriteOutcomeUnknown),
        "pg" or "crdb" => ("CREATE TABLE q_cut (id int)", "INSERT INTO q_cut SELECT 1 FROM pg_sleep(5)", "SELECT 1 AS n FROM pg_sleep(5)", ExecutionService.WriteOutcomeUnknown),
        "mysql" or "mariadb" or "tidb" => ("CREATE TABLE q_cut (id int)", "INSERT INTO q_cut SELECT SLEEP(5)", "SELECT SLEEP(5) AS n", ExecutionService.WriteOutcomeUnknown),
        "clickhouse" => ("CREATE TABLE q_cut (id UInt64) ENGINE = MergeTree ORDER BY id", "INSERT INTO q_cut SELECT number + sleepEachRow(0.5) FROM numbers(10) SETTINGS max_block_size = 1",
            "SELECT sum(sleepEachRow(0.5)) AS n FROM numbers(10) SETTINGS max_block_size = 1", ExecutionService.WriteOutcomeUnknown),
        // Oracle sleeps only in PL/SQL, whose text does not show what it does.
        "oracle" => ("CREATE TABLE q_cut (id NUMBER)", "BEGIN DBMS_SESSION.SLEEP(5); INSERT INTO q_cut VALUES (1); COMMIT; END;", "", ExecutionService.MayWriteOutcomeUnknown),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "no statements for this engine"),
    };

    [IntegrationTheory]
    [InlineData("mssql")]
    [InlineData("pg")]
    [InlineData("crdb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("clickhouse")]
    [InlineData("oracle")]
    public async Task A_statement_whose_connection_is_cut_says_what_may_have_happened(string engine)
    {
        var (provider, direct, secret) = Server(engine);
        var (create, write, read, says) = Statements(engine);
        var database = engine == "oracle" ? direct.DatabaseDefault! : $"q_cut_{engine}";
        async Task Admin(params string[] statements)
        {
            await using var c = await provider.OpenAsync(direct, secret, direct.DatabaseDefault, null, CancellationToken.None);
            foreach (var sql in statements)
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                try { await cmd.ExecuteNonQueryAsync(); }
                catch (System.Data.Common.DbException) when (sql.StartsWith("DROP", StringComparison.Ordinal)) { /* not there */ }
            }
        }
        string[] drop = engine == "oracle" ? ["DROP TABLE q_cut PURGE"] : engine == "crdb" ? [$"DROP DATABASE IF EXISTS {database} CASCADE"] : [$"DROP DATABASE IF EXISTS {database}"];
        await Admin(engine == "oracle" ? drop : [.. drop, $"CREATE DATABASE {database}"]);
        try
        {
            await using var relay = new OracleRecoveryTests.Relay(direct.Port!.Value);
            await using var h = new TestHost(provider);
            var p = await h.Rpc.ProfileSave(direct with { DatabaseDefault = database, Host = "127.0.0.1", Port = relay.Port });
            var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = secret, Database = database })).SessionId;
            async Task<(QueryDoneEvent Done, string[] Warnings)> Cut(string sql)
            {
                var id = (await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql })).ExecutionId!;
                await Task.Delay(2000); // running on the server
                relay.DropAll();
                var done = await h.Notifier.WaitDone(id, 60_000);
                string[] warnings = [.. h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id && m.Severity == Severity.Warning).Select(m => m.Message)];
                output.WriteLine($"{engine}: {sql}\n  {done.State}: {done.Error?.Message}\n  {string.Join("\n  ", warnings)}");
                return (done, warnings);
            }
            var made = (await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = create })).ExecutionId!;
            var state = await h.Notifier.WaitDone(made, 60_000);
            Assert.True(state.State == ExecState.Done, state.Error?.Message);

            var wrote = await Cut(write);
            Assert.Equal(ExecState.Failed, wrote.Done.State);
            Assert.Equal([says], wrote.Warnings);

            if (read.Length > 0) Assert.Empty((await Cut(read)).Warnings);

            if (engine is "clickhouse" or "oracle") return; // no transactions; its block commits itself
            await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
            var inside = await Cut(write);
            Assert.Contains("rolled back by the server", Assert.Single(inside.Warnings));
        }
        finally { await Admin(engine == "mssql" ? [$"ALTER DATABASE {database} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", .. drop] : drop); }
    }

    [IntegrationFact]
    public async Task A_ClickHouse_INSERT_that_fails_part_way_keeps_its_rows_and_says_so()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        const string table = "q_partly";
        await h.RunAsync(sid, $"DROP TABLE IF EXISTS {table}", confirmed: true);
        try
        {
            Assert.Equal(ExecState.Done, (await h.RunAsync(sid, $"CREATE TABLE {table} (n UInt64) ENGINE = MergeTree ORDER BY n")).Done.State);
            var stopped = await h.RunAsync(sid, $"INSERT INTO {table} SELECT if(number = 19000000, throwIf(1, 'stop here'), number) FROM numbers(20000000)");
            Assert.Equal(ExecState.Failed, stopped.Done.State);
            var left = await h.RunAsync(sid, $"SELECT toString(count()) AS n FROM {table}");
            var rows = long.Parse(MySqlIntegrationTests.Text(left.Batches[0].Batch, "n")!);
            output.WriteLine($"{rows} rows stayed; {stopped.Why}");
            Assert.InRange(rows, 1, 19_999_999);
            Assert.Contains(ExecutionService.WriteOutcomeUnknown, stopped.Messages.Select(m => m.Message));

            var refused = await h.RunAsync(sid, $"INSERT INTO {table} SELECT nope FROM numbers(1)");
            Assert.Equal(ExecState.Failed, refused.Done.State);
            Assert.DoesNotContain(ExecutionService.WriteOutcomeUnknown, refused.Messages.Select(m => m.Message));
        }
        finally { await h.RunAsync(sid, $"DROP TABLE IF EXISTS {table}", confirmed: true); }
    }
}
