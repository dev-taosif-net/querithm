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

    /// <summary>
    /// Open items of 2026-12-23, on real servers. MySQL, MariaDB: a transaction with a row in a MyISAM table, cut in its SELECT: the server rolled back
    /// the other row and kept this one, and the user is told which table. SQL Server: a session that is killed in a batch of writes that
    /// each commit by themselves: the first one stands, and the user is told that part of the batch may.
    /// </summary>
    [IntegrationTheory]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("mssql")]
    public async Task What_a_lost_session_leaves_behind_is_told(string engine)
    {
        var (provider, direct, secret) = Server(engine);
        var database = $"q_left_{engine}";
        await using var admin = await provider.OpenAsync(direct, secret, direct.DatabaseDefault, null, CancellationToken.None);
        async Task<object?> Ask(string sql)
        {
            await using var cmd = admin.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }
        var mssql = engine == "mssql";
        await Ask($"DROP DATABASE IF EXISTS {database}");
        await Ask($"CREATE DATABASE {database}");
        var dbo = mssql ? $"{database}.dbo" : database;
        try
        {
            await Ask($"CREATE TABLE {dbo}.q_log (id int){(mssql ? "" : " ENGINE=MyISAM")}");
            await Ask($"CREATE TABLE {dbo}.q_row (id int)");
            await using var relay = new OracleRecoveryTests.Relay(direct.Port!.Value);
            await using var h = new TestHost(provider);
            var p = await h.Rpc.ProfileSave(direct with { DatabaseDefault = database, Host = "127.0.0.1", Port = relay.Port });
            var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = secret, Database = database })).SessionId;
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = database, SessionId = sid, Full = true });
            await h.Services.Metadata.WaitAsync(p.Id, database, sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
            var sql = mssql ? "INSERT INTO q_log VALUES (1); WAITFOR DELAY '00:00:20'; INSERT INTO q_row VALUES (1)" : "BEGIN;\nINSERT INTO q_log VALUES (1);\nINSERT INTO q_row VALUES (1);\nSELECT SLEEP(20) AS n";
            var id = (await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql })).ExecutionId!;
            await Task.Delay(2000); // in the wait
            if (mssql) await Ask($"DECLARE @k nvarchar(50) = (SELECT TOP 1 'KILL ' + CONVERT(varchar(10), session_id) FROM sys.dm_exec_requests WHERE wait_type = 'WAITFOR' AND database_id = DB_ID('{database}')); EXEC (@k)");
            else relay.DropAll();
            var done = await h.Notifier.WaitDone(id, 60_000);
            string[] warnings = [.. h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id && m.Severity == Severity.Warning).Select(m => m.Message)];
            output.WriteLine($"{engine}: {done.State}: {done.Error?.Message}\n  {string.Join("\n  ", warnings)}");
            Assert.Equal(ExecState.Failed, done.State);
            Assert.Contains(mssql ? ExecutionService.BatchEndedPartway : ExecutionService.NotRolledBack(["q_log (MyISAM)"]), warnings);
            // The server ends the session a moment later.
            for (var i = 0; i < 50 && !mssql && Convert.ToInt32(await Ask($"SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE DB = '{database}'"), System.Globalization.CultureInfo.InvariantCulture) > 0; i++) await Task.Delay(500);
            Assert.Equal((1, 0), (Convert.ToInt32(await Ask($"SELECT COUNT(*) FROM {dbo}.q_log"), System.Globalization.CultureInfo.InvariantCulture), Convert.ToInt32(await Ask($"SELECT COUNT(*) FROM {dbo}.q_row"), System.Globalization.CultureInfo.InvariantCulture)));
        }
        finally
        {
            if (mssql) await Ask($"ALTER DATABASE {database} SET SINGLE_USER WITH ROLLBACK IMMEDIATE");
            await Ask($"DROP DATABASE IF EXISTS {database}");
        }
    }

    /// <summary>
    /// What the dialect readers take for a commit is one on the server: a row inserted in an open transaction, then the
    /// statement, then a look from another connection. A reader that misses one tells the user of a rollback that did not
    /// happen. The list holds what the servers' documentation names, and near misses; what stands before <c>=></c> runs before the row.
    /// </summary>
    [IntegrationTheory]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("crdb")]
    [InlineData("oracle")]
    public async Task What_the_reader_calls_a_commit_is_one_on_the_server(string engine)
    {
        string[] statements = engine switch
        {
            "mysql" or "mariadb" or "tidb" =>
            [
                "CREATE TABLE q_more (id int)", "ALTER TABLE q_more ADD b int", "CREATE INDEX q_ix ON q_more (b)", "RENAME TABLE q_more TO q_more2", "TRUNCATE TABLE q_more2", "DROP TABLE q_more2",
                "CREATE TEMPORARY TABLE q_temp (id int)", "DROP TEMPORARY TABLE q_temp", "CREATE VIEW q_view AS SELECT 1 AS a", "DROP VIEW q_view",
                "CREATE TABLE q_more (id int)", "ALTER IGNORE TABLE q_more ADD c int", "ALTER ONLINE TABLE q_more ADD d int", "DROP TABLE q_more",
                "CREATE SERVER q_server FOREIGN DATA WRAPPER mysql OPTIONS (HOST '127.0.0.1')", "DROP SERVER q_server",
                "ANALYZE TABLE q_commit", "CACHE INDEX q_commit IN default", "OPTIMIZE TABLE q_commit", "REPAIR TABLE q_commit", "CHECK TABLE q_commit", "CHECKSUM TABLE q_commit",
                "FLUSH TABLES", "FLUSH STATUS", "LOCK TABLES q_commit READ", "UNLOCK TABLES", "BEGIN", "START TRANSACTION", "SET @x = 1", "SET autocommit = 0; SET autocommit = 1",
                "GRANT SELECT ON *.* TO 'q_nobody'@'%'", "SELECT 1", "SAVEPOINT a", "PREPARE s FROM 'SELECT 1'", "PREPARE s FROM 'SELECT 1' => DROP PREPARE s", "PREPARE s FROM 'SELECT 1' => DEALLOCATE PREPARE s", "EXPLAIN ANALYZE SELECT * FROM q_commit", "SHOW TABLES", "KILL QUERY 4294967290",
                "LOAD INDEX INTO CACHE q_commit", engine == "mariadb" ? "SET DEFAULT ROLE NONE" : "SET DEFAULT ROLE NONE TO 'q_nobody'@'%'",
                .. engine == "tidb" ? Array.Empty<string>() : ["CREATE TABLE q_place (p point NOT NULL)", "CREATE SPATIAL INDEX q_sx ON q_place (p)", "DROP TABLE q_place"],
                .. engine == "mysql" ? ["LOCK INSTANCE FOR BACKUP", "UNLOCK INSTANCE", "SET ROLE NONE", "SET completion_type = 0"] : Array.Empty<string>(),
                .. engine == "mariadb" ? ["SET STATEMENT max_statement_time = 0 FOR CREATE TABLE q_for (id int)", "SET STATEMENT max_statement_time = 0 FOR SELECT 1", "BEGIN NOT ATOMIC SELECT 1; END", "BEGIN NOT ATOMIC COMMIT; END"] : Array.Empty<string>(),
                .. engine == "tidb" ? ["TRACE SELECT 1", "ADMIN CHECK TABLE q_commit", "BEGIN PESSIMISTIC", "BEGIN OPTIMISTIC", "SPLIT TABLE q_commit BETWEEN (0) AND (1000) REGIONS 2",
                                     "DROP STATS q_commit", "CREATE SESSION BINDING FOR SELECT id FROM q_commit USING SELECT id FROM q_commit", "CREATE GLOBAL BINDING FOR SELECT id FROM q_commit USING SELECT id FROM q_commit"] : Array.Empty<string>(),
            ],
            "crdb" =>
            [
                "CREATE TABLE q_more (id int)", "ALTER TABLE q_more ADD COLUMN b int", "CREATE INDEX q_ix ON q_more (b)", "COMMENT ON TABLE q_more IS 'x'", "GRANT SELECT ON q_more TO public", "REVOKE SELECT ON q_more FROM public",
                "TRUNCATE q_more", "CREATE TABLE q_as AS SELECT 1 AS a", "CREATE VIEW q_view AS SELECT 1 AS a", "CREATE MATERIALIZED VIEW q_mat AS SELECT 1 AS a", "REFRESH MATERIALIZED VIEW q_mat", "ANALYZE q_commit",
                "CREATE STATISTICS q_stat FROM q_commit", "CREATE ROLE q_role", "DROP ROLE q_role", "DROP TABLE q_more", "EXPLAIN CREATE TABLE q_plan (id int)", "SELECT 1", "SET application_name = 'x'", "SAVEPOINT a",
                "EXPLAIN ANALYZE SELECT * FROM q_commit", "UPSERT INTO q_commit VALUES (7)", "SAVEPOINT cockroach_restart => RELEASE SAVEPOINT cockroach_restart", "SHOW COMMIT TIMESTAMP",
            ],
            _ =>
            [
                "CREATE TABLE q_more (id NUMBER)", "COMMENT ON TABLE q_more IS 'x'", "ALTER TABLE q_more ADD b NUMBER", "TRUNCATE TABLE q_more", "ANALYZE TABLE q_more COMPUTE STATISTICS", "RENAME q_more TO q_more2", "DROP TABLE q_more2 PURGE",
                "ALTER SESSION SET NLS_DATE_FORMAT = 'YYYY'", "SET ROLE ALL", "LOCK TABLE q_commit IN ROW SHARE MODE", "SELECT 1 FROM dual", "SAVEPOINT a", "BEGIN NULL; END;", "BEGIN COMMIT; END;",
                "CREATE PRIVATE TEMPORARY TABLE ora$ptt_q (id NUMBER)", "CREATE PRIVATE TEMPORARY TABLE ora$ptt_p (id NUMBER) ON COMMIT PRESERVE DEFINITION",
                "CREATE PRIVATE TEMPORARY TABLE ora$ptt_f (id NUMBER) => DROP TABLE ora$ptt_f", "CREATE PRIVATE TEMPORARY TABLE ora$ptt_g (id NUMBER) => TRUNCATE TABLE ora$ptt_g",
                "CREATE PRIVATE TEMPORARY TABLE ora$ptt_d (id NUMBER) ON COMMIT PRESERVE DEFINITION => DROP TABLE ora$ptt_d", "CREATE PRIVATE TEMPORARY TABLE ora$ptt_e (id NUMBER) ON COMMIT PRESERVE DEFINITION => TRUNCATE TABLE ora$ptt_e", "EXPLAIN PLAN FOR SELECT 1 FROM dual", "ALTER SYSTEM FLUSH SHARED_POOL",
            ],
        };
        var (provider, profile, secret) = Server(engine);
        var database = engine == "oracle" ? profile.DatabaseDefault! : $"q_commit_{engine}";
        async Task<System.Data.Common.DbConnection> Open(string? db) => await provider.OpenAsync(profile, secret, db, null, CancellationToken.None);
        static async Task<object?> Exec(System.Data.Common.DbConnection c, string sql)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }
        string[] objects = ["TABLE q_commit", "TABLE q_more", "TABLE q_more2"];
        async Task Clean()
        {
            await using var c = await Open(profile.DatabaseDefault);
            foreach (var sql in engine == "oracle" ? objects.Select(o => $"DROP {o} PURGE") : [$"DROP DATABASE IF EXISTS {database}{(engine == "crdb" ? " CASCADE" : "")}"])
                try { await Exec(c, sql); }
                catch (System.Data.Common.DbException) when (engine == "oracle") { /* not there */ }
        }
        await Clean();
        if (engine != "oracle")
        {
            await using var c = await Open(profile.DatabaseDefault);
            await Exec(c, $"CREATE DATABASE {database}");
        }
        var wrong = new List<string>();
        try
        {
            await using var outside = await Open(database);
            await Exec(outside, $"CREATE TABLE q_commit (id {(engine == "oracle" ? "NUMBER" : "int")} PRIMARY KEY)");
            for (var i = 0; i < statements.Length; i++)
            {
                await using var tab = await Open(database);
                await provider.Transactions.BeginAsync(tab, CancellationToken.None);
                var parts = statements[i].Split(" => ");
                foreach (var before in parts[..^1]) await Exec(tab, before);
                await Exec(tab, $"INSERT INTO q_commit VALUES ({100 + i})");
                // CockroachDB: a plain read would wait for the row the open transaction holds.
                var held = engine == "crdb" ? " FOR UPDATE SKIP LOCKED" : "";
                async Task<bool> Committed() => Convert.ToInt64(await Exec(outside, $"SELECT COUNT(*) FROM (SELECT id FROM q_commit WHERE id = {100 + i}{held}) x")) == 1;
                Assert.False(await Committed(), $"{engine}: committed before {parts[^1]} ran");
                string? error = null;
                try { await Exec(tab, parts[^1]); }
                catch (Exception ex) when (ex is System.Data.Common.DbException or NotSupportedException) { error = ex.Message; }
                var committed = await Committed();
                var effect = new BatchEffect(inTransaction: true);
                provider.Language.ReadEffect(parts[^1], effect);
                var read = effect.CommitsEarlierWork || effect.AlsoCommitsEarlierWork;
                var line = $"{engine}: {statements[i]}: committed {committed}, read as {read}{(error == null ? "" : $" ({error})")}";
                output.WriteLine(line);
                if (!committed && (error != null || !effect.Certain)) continue; // refused here; or some servers commit and others do not (CACHE INDEX), and the reader says "may"
                if (committed != read) wrong.Add(line);
            }
        }
        finally { await Clean(); }
        Assert.Empty(wrong);
    }

    /// <summary>
    /// Two rules of SQL Server that leave the reading uncertain: a trigger's ROLLBACK ends the transaction although a TRY takes
    /// its error, so what the CATCH writes stands on its own; and SET PARSEONLY acts while its batch is parsed, so the COMMIT
    /// before it does not run.
    /// </summary>
    [IntegrationFact]
    public async Task On_SQL_Server_a_trigger_in_a_TRY_ends_the_transaction_and_PARSEONLY_skips_its_whole_batch()
    {
        var (provider, profile, secret) = Server("mssql");
        await using var outside = await provider.OpenAsync(profile, secret, "tempdb", null, CancellationToken.None);
        async Task<object?> Exec(System.Data.Common.DbConnection c, string sql)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }
        async Task Clean() => await Exec(outside, "DROP TABLE IF EXISTS dbo.q_try, dbo.q_try_log");
        await Clean();
        await Exec(outside, "CREATE TABLE dbo.q_try (id int)");
        await Exec(outside, "CREATE TABLE dbo.q_try_log (id int)");
        await Exec(outside, "CREATE TRIGGER dbo.q_try_t ON dbo.q_try AFTER INSERT AS ROLLBACK");
        try
        {
            await using (var tab = await provider.OpenAsync(profile, secret, "tempdb", null, CancellationToken.None))
            {
                var open = await Exec(tab, "SET XACT_ABORT OFF; BEGIN TRAN; BEGIN TRY INSERT dbo.q_try VALUES (1) END TRY BEGIN CATCH INSERT dbo.q_try_log VALUES (1) END CATCH; SELECT @@TRANCOUNT");
                Assert.Equal((0, 1), (Convert.ToInt32(open), Convert.ToInt32(await Exec(outside, "SELECT COUNT(*) FROM dbo.q_try_log"))));
                await Exec(tab, "BEGIN TRAN; INSERT dbo.q_try_log VALUES (2)");
                foreach (var skipped in new[] { "COMMIT; SET PARSEONLY ON", "COMMIT; IF 1 = 1 BEGIN SET PARSEONLY ON END" })
                {
                    await Exec(tab, skipped);
                    await Exec(tab, "SET PARSEONLY OFF");
                    Assert.Equal((skipped, 1), (skipped, Convert.ToInt32(await Exec(tab, "SELECT @@TRANCOUNT"))));
                }
            }
        }
        finally { await Clean(); }
    }

    /// <summary>ODP.NET commits each statement unless Querithm began the transaction: a typed SET TRANSACTION does not change that.</summary>
    [IntegrationFact]
    public async Task On_Oracle_a_write_after_a_typed_SET_TRANSACTION_stands_on_its_own()
    {
        var (provider, profile, secret) = Server("oracle");
        await using var outside = await provider.OpenAsync(profile, secret, profile.DatabaseDefault, null, CancellationToken.None);
        async Task<object?> Exec(string sql)
        {
            await using var cmd = outside.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }
        try { await Exec("DROP TABLE q_settx PURGE"); } catch (System.Data.Common.DbException) { /* not there */ }
        await Exec("CREATE TABLE q_settx (id NUMBER)");
        try
        {
            await using var h = new TestHost(provider);
            var p = await h.Rpc.ProfileSave(profile);
            var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = secret })).SessionId;
            async Task<QueryDoneEvent> Run(string sql) => await h.Notifier.WaitDone((await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql })).ExecutionId!, 60_000);
            var run = await Run("SET TRANSACTION READ WRITE;\nINSERT INTO q_settx VALUES (1)");
            Assert.True(run.State == ExecState.Done, run.Error?.Message);
            output.WriteLine($"after SET TRANSACTION + INSERT: {await Exec("SELECT COUNT(*) FROM q_settx")} row(s) seen from outside");
            // Under the Tx button a typed COMMIT ends one transaction and the next statement begins another.
            await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
            var again = await Run("INSERT INTO q_settx VALUES (2);\nCOMMIT;\nINSERT INTO q_settx VALUES (3)");
            output.WriteLine($"after the typed COMMIT: {again.State} {again.Error?.Message}; {await Exec("SELECT COUNT(*) FROM q_settx WHERE id = 2")} and {await Exec("SELECT COUNT(*) FROM q_settx WHERE id = 3")} seen from outside");
            Assert.True(again.State == ExecState.Done, again.Error?.Message);
            Assert.Equal(1m, Convert.ToDecimal(await Exec("SELECT COUNT(*) FROM q_settx WHERE id = 1")));
            Assert.Equal(1m, Convert.ToDecimal(await Exec("SELECT COUNT(*) FROM q_settx WHERE id = 2")));
            Assert.Equal(0m, Convert.ToDecimal(await Exec("SELECT COUNT(*) FROM q_settx WHERE id = 3")));
        }
        finally { await Exec("DROP TABLE q_settx PURGE"); }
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
