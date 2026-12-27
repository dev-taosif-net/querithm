using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql.Structure;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.SqlServer;
using Xunit.Abstractions;

namespace Querithm.Tests.Integration;

/// <summary>
/// <see cref="RightRow"/> on the server engines (QUERITHM_IT=1): the statements that once edited another row than the one
/// shown, and a few thousand random ones of a fixed seed (QUERITHM_RIGHTROW_SEED, QUERITHM_RIGHTROW_COUNT as on the file
/// engines). Each engine's tables are in a database of their own, dropped at the end (Oracle: in the app user's schema).
/// </summary>
[Collection("q_rightrow")] // LiveCheckIntegrationTests makes and drops the same database
public sealed class RightRowIntegrationTests(ITestOutputHelper output)
{
    const string Own = "q_rightrow";

    internal sealed class Opened(TestHost host, DbConnection connection, RightRow check, IDbProvider provider, SchemaSnapshot snapshot, string profileId, string session, Func<Task> drop) : IAsyncDisposable
    {
        public RightRow Check => check;
        public DbConnection Connection => connection;
        public IDbProvider Provider => provider;
        public SchemaSnapshot Snapshot => snapshot;
        public string Session => session;
        public async Task<(string Id, ResultEditInfo? Edit)> Run(string sql)
        {
            var all = await RunAll(sql);
            return all.Count == 0 ? ("", null) : (all[0].Id, all[0].Edit);
        }
        public Task<GridApplyResult> Apply(GridPatchParams p) => host.Rpc.DataApplyPatch(p);
        public Task Begin() => host.Rpc.TxBegin(new SessionRef { SessionId = session });
        /// <summary>The Commit button.</summary>
        public Task Commit() => host.Rpc.TxCommit(new SessionRef { SessionId = session });
        /// <summary>The Rollback button.</summary>
        public Task Rollback() => host.Rpc.TxRollback(new SessionRef { SessionId = session });
        /// <summary>What the server and Querithm said in a run.</summary>
        public async Task<List<ServerMessage>> Said(string sql)
        {
            var r = await host.RunAsync(session, sql);
            return [.. host.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == r.ExecutionId)];
        }
        public async Task<string> Log()
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT k, n FROM lg ORDER BY k";
            var log = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) log.Add($"{r.GetString(0)} {r.GetValue(1)}");
            return string.Join(", ", log);
        }
        public async Task<int> Scalar(string sql)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }
        public async Task Refresh()
        {
            var database = (await host.Rpc.SessionStateGet(new SessionRef { SessionId = session })).Database!;
            await host.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = database, SessionId = session });
            await host.Services.Metadata.WaitAsync(profileId, database, session);
        }
        /// <summary>The kinds the cached metadata has for a name.</summary>
        public async Task<string> Kinds(string name)
        {
            var state = await host.Rpc.SessionStateGet(new SessionRef { SessionId = session });
            var snap = await host.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = state.Database ?? "", SessionId = session });
            return string.Join(", ", snap.Objects.Where(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(x => x.Kind.ToString()).Order());
        }
        /// <summary>The last word on each data result set of a run: the verdict sent with it, or the one after the batch or a metadata read.</summary>
        public async Task<List<(string Id, int Index, ResultEditInfo Edit)>> RunAll(string sql)
        {
            var r = await host.RunAsync(session, sql);
            var all = new List<(string, int, ResultEditInfo)>();
            foreach (var set in host.Notifier.Of<QueryResultSetEvent>().Where(e => e.ExecutionId == r.ExecutionId).OrderBy(e => e.ResultIndex))
            {
                QueryResultEditEvent? Last() => host.Notifier.Of<QueryResultEditEvent>().LastOrDefault(e => e.ExecutionId == r.ExecutionId && e.ResultIndex == set.ResultIndex);
                if (set.Edit!.Rechecking) await host.Notifier.WaitEdit(r.ExecutionId, set.ResultIndex);
                all.Add((r.ExecutionId, set.ResultIndex, Last()?.Edit ?? set.Edit!));
            }
            return all;
        }
        /// <summary>Opens another tab of the profile; what it returns runs a script there.</summary>
        public required Func<Task<Func<string, Task>>> OpenAnother { get; init; }
        /// <summary>Called when the metadata is about to be read again for a run's edit verdicts.</summary>
        public void BeforeRecheck(Func<Task> act)
        {
            var refresh = host.Services.Executions.RefreshMetadata!;
            host.Services.Executions.RefreshMetadata = async (session, database, ended, ct) =>
            {
                await act();
                return await refresh(session, database, ended, ct);
            };
        }
        public Task<RowTokensResult> Tokens(RowTokensParams p) => host.Rpc.DataRowTokens(p);
        public Task<CellResult> Cell(CellParams p) => host.Rpc.QueryCell(p);
        public async ValueTask DisposeAsync()
        {
            await connection.DisposeAsync();
            await host.DisposeAsync();
            try { await drop(); }
            catch (DbException) { /* the server is gone: the test's own failure says on what */ }
        }
    }

    static async Task Exec(DbConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 60;
        await cmd.ExecuteNonQueryAsync();
    }

    internal static (IDbProvider Provider, Profile Profile, string Secret) Server(string engine) => engine switch
    {
        "pg" or "pg17" => (new PostgresProvider(), new Profile
        {
            Id = "", Name = engine, Engine = Engine.Pg, Host = TestHost.PgHost == "localhost" ? "127.0.0.1" : TestHost.PgHost, Port = engine == "pg" ? 54329 : 54330, Auth = AuthKind.Password,
            Username = "postgres", TlsMode = TlsMode.Prefer, DatabaseDefault = "postgres",
        }, TestHost.PgPassword),
        "crdb" => (new CockroachDbProvider(), TestCockroach.Profile(tls: TlsMode.Require), TestCockroach.Password),
        "mysql" or "mariadb" => (new MySqlProvider(), MySqlIntegrationTests.ProfileFor(engine, database: "mysql"), TestHost.MySqlPassword),
        "tidb" => (new TiDbProvider(), TiDbIntegrationTests.ProfileFor() with { DatabaseDefault = "mysql" }, TestHost.TiDbPassword),
        "oracle" => (TestOracle.Supported(Directory.CreateTempSubdirectory("qora-right-").FullName), new Profile
        {
            Id = "", Name = "oracle", Engine = Engine.Oracle, Host = "127.0.0.1", Port = OracleIntegrationTests.Port, Auth = AuthKind.Password, Username = OracleIntegrationTests.AppUser,
            DatabaseDefault = OracleIntegrationTests.Service, TlsMode = TlsMode.Disable, TimeoutS = 30,
        }, FixtureSecrets.Password("oracle")),
        _ => (new SqlServerProvider(), new Profile
        {
            Id = "", Name = "mssql", Engine = Engine.Mssql, Host = TestHost.MssqlHost, Port = TestHost.MssqlPort, Auth = AuthKind.Sql, Username = "sa", TlsMode = TlsMode.Mandatory, TrustCert = true,
            DatabaseDefault = "master",
        }, TestHost.MssqlPassword),
    };

    /// <param name="more">Statements run after the tables are made and before the metadata is read; a CREATE TABLE there is dropped with them (Oracle has no database to drop).</param>
    internal static Task<Opened> OpenAsync(string engine, params string[] more) => OpenAsAsync(engine, null, more);

    /// <param name="login">Who the tab signs in as (made by <paramref name="more"/>); null: the fixture's own user.</param>
    internal static async Task<Opened> OpenAsAsync(string engine, (string User, string Password)? login, params string[] more)
    {
        var (provider, profile, secret) = Server(engine);
        var oracle = engine == "oracle";
        async Task Admin(params string[] statements)
        {
            await using var c = await provider.OpenAsync(profile, secret, profile.DatabaseDefault, null, default);
            foreach (var sql in statements)
                try { await Exec(c, sql); }
                catch (DbException) when (sql.StartsWith("DROP", StringComparison.Ordinal)) { /* not there */ }
        }
        string[] drop = oracle ? [.. more.Where(m => m.StartsWith("CREATE TABLE ", StringComparison.Ordinal)).Select(m => $"DROP TABLE {m.Split(' ')[2]} PURGE").Reverse(), "DROP VIEW nv", "DROP VIEW dept", "DROP TABLE dept_old PURGE", "DROP TABLE kw PURGE", "DROP TABLE emp PURGE", "DROP TABLE dept PURGE", "DROP SYNONYM emp_syn"]
            : [engine is "pg" or "pg17" ? $"DROP DATABASE IF EXISTS {Own} WITH (FORCE)" : engine == "crdb" ? $"DROP DATABASE IF EXISTS {Own} CASCADE" : $"DROP DATABASE IF EXISTS {Own}"];
        await Admin(oracle ? drop : [.. drop, $"CREATE DATABASE {Own}"]);
        var database = oracle ? profile.DatabaseDefault! : Own;
        var connection = await provider.OpenAsync(profile, secret, database, null, default);
        foreach (var sql in RightRow.Setup(oracle ? "VARCHAR2(50)" : "VARCHAR(50)").Append("CREATE VIEW nv AS SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.id + 1").Concat(engine is "mssql" or "oracle" ? ["CREATE SYNONYM emp_syn FOR emp"] : []).Concat(RightRow.More(engine is "pg17" ? "pg" : engine)).Concat(more)) await Exec(connection, sql);

        var h = new TestHost(provider);
        // As in OracleEditImportTests: beside the parallel suite an Oracle catalog read took more than the product's 30 s.
        h.Services.Executions.RecheckLimit = TestTime.Of(TimeSpan.FromMinutes(3));
        var p = await h.Rpc.ProfileSave(profile with { DatabaseDefault = database, Username = login?.User ?? profile.Username });
        async Task<string> Tab() => (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = login?.Password ?? secret, Database = database })).SessionId;
        var sid = await Tab();
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = database, SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(p.Id, database, sid);
        var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = database, SessionId = sid });
        Assert.Contains(snap.Objects, o => o.Name.Equals("nv", StringComparison.OrdinalIgnoreCase) && o.Kind == ObjectKind.View);
        Assert.Contains(snap.Objects, o => o.Name.Equals("emp", StringComparison.OrdinalIgnoreCase) && o is { Kind: ObjectKind.Table, Columns: not null });
        return new Opened(h, connection, new RightRow(provider, connection, snap), provider, snap, p.Id, sid, () => Admin(engine is "mysql" or "mariadb" or "tidb" ? [.. drop, $"DROP DATABASE IF EXISTS {Own}_b"] : engine == "mssql" ? [$"ALTER DATABASE {Own} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", .. drop] : drop))
        {
            OpenAnother = async () =>
            {
                var other = await Tab();
                return async sql => Assert.Null((await h.RunAsync(other, sql)).Done.Error);
            },
        };
    }

    static int Seed => int.TryParse(Environment.GetEnvironmentVariable("QUERITHM_RIGHTROW_SEED"), out var s) ? s : 20261216;
    static int Count => int.TryParse(Environment.GetEnvironmentVariable("QUERITHM_RIGHTROW_COUNT"), out var n) ? n : 3000;

    [IntegrationTheory]
    [InlineData("pg")]
    [InlineData("pg17")]
    [InlineData("crdb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("oracle")]
    [InlineData("mssql")]
    public async Task Random_selects_edit_only_the_row_they_show(string engine)
    {
        await using var o = await OpenAsync(engine);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        o.Check.CheckRandom(engine == "pg17" ? "pg" : engine, Seed, Count, Count / 100, output.WriteLine);
        await o.Check.ApplyRandomAsync(engine == "pg17" ? "pg" : engine, Seed, 40, o.Run, o.Apply, o.Tokens, o.Session, output.WriteLine);
        output.WriteLine($"{watch.Elapsed.TotalSeconds:F1} s");
    }

    /// <summary>
    /// Open item of 2026-12-16: the text of the SELECT is a plain one, and the session or its transaction is set to an earlier time. The old row
    /// stands under the key of the row of now. Without the setting the same SELECT is edited.
    /// </summary>
    [IntegrationTheory]
    [InlineData("mariadb", "SET system_versioning_asof = TIMESTAMP'{0}'", "SET system_versioning_asof = DEFAULT")]
    [InlineData("tidb", "SET tidb_snapshot = '{0}'", "SET tidb_snapshot = ''")]
    [InlineData("tidb", "SET @@session.tidb_read_staleness = '-2'", "SET tidb_read_staleness = ''")]
    [InlineData("crdb", "BEGIN; SET TRANSACTION AS OF SYSTEM TIME {0}", "COMMIT")]
    [InlineData("crdb", "BEGIN AS OF SYSTEM TIME {0}", "ROLLBACK")]
    [InlineData("crdb", "SET default_transaction_use_follower_reads = on", "SET default_transaction_use_follower_reads = off")]
    public async Task Rows_of_a_session_set_to_another_time_are_never_editable(string engine, string set, string back)
    {
        var versioned = engine == "mariadb" ? " WITH SYSTEM VERSIONING" : "";
        await using var o = await OpenAsync(engine, $"CREATE TABLE old_emp (id INT PRIMARY KEY, name VARCHAR(50) NOT NULL){versioned}", "INSERT INTO old_emp (id, name) VALUES (1, 'before')");
        await Task.Delay(engine == "crdb" ? 5_500 : 2_500); // the table must have been there at the earlier time
        string at;
        await using (var cmd = o.Connection.CreateCommand())
        {
            cmd.CommandText = engine == "crdb" ? "SELECT cluster_logical_timestamp()::string" : "SELECT CAST(NOW(6) AS CHAR)";
            at = (string)(await cmd.ExecuteScalarAsync())!;
        }
        await Task.Delay(200);
        await Exec(o.Connection, "UPDATE old_emp SET name = 'after' WHERE id = 1");
        const string select = "SELECT id, name FROM old_emp";
        var (_, _, now) = (await o.RunAll(select)).Single();
        Assert.True(now.Editable, now.Reason);
        set = string.Format(System.Globalization.CultureInfo.InvariantCulture, set, at);
        // TiDB asks how far back it has collected garbage before it reads the past, and the fixture's single process never did: the row is what
        // TiDB's own tests write there.
        var safePoint = set.Contains("tidb_snapshot", StringComparison.Ordinal);
        const string mark = "20060102-15:04:05 -0700";
        if (safePoint) await Exec(o.Connection, $"INSERT IGNORE INTO mysql.tidb VALUES ('tikv_gc_safe_point', '{mark}', '')");
        try
        {
            // In the run that sets it, and in the next one.
            foreach (var sql in new[] { $"{set}; {select}", select })
            {
                var (_, _, old) = (await o.RunAll(sql)).Single();
                output.WriteLine($"{engine}: {old.Reason}");
                Assert.False(old.Editable, sql);
            }
            await o.RunAll(back);
            (_, _, now) = (await o.RunAll(select)).Single();
            Assert.True(now.Editable, now.Reason);
        }
        finally
        {
            if (safePoint) await Exec(o.Connection, $"DELETE FROM mysql.tidb WHERE variable_name = 'tikv_gc_safe_point' AND variable_value = '{mark}'");
        }
    }

    /// <summary>
    /// Old versions of a row stand under the current row's key: none is ever editable (review of b789da7). The version read is one
    /// from before an update, so that a cell taken for the current row's shows another value than the table has.
    /// </summary>
    [IntegrationTheory]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("crdb")]
    [InlineData("mssql")]
    public async Task Rows_of_another_time_are_never_editable(string engine)
    {
        string[] make = engine switch
        {
            "mariadb" => ["CREATE TABLE old_emp (id INT PRIMARY KEY, name VARCHAR(50) NOT NULL) WITH SYSTEM VERSIONING PARTITION BY SYSTEM_TIME (PARTITION p_hist HISTORY, PARTITION p_cur CURRENT)"],
            "mssql" => ["CREATE TABLE old_emp (id INT NOT NULL PRIMARY KEY, name VARCHAR(50) NOT NULL, f DATETIME2 GENERATED ALWAYS AS ROW START HIDDEN NOT NULL, t DATETIME2 GENERATED ALWAYS AS ROW END HIDDEN NOT NULL, PERIOD FOR SYSTEM_TIME (f, t)) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.old_emp_history))"],
            _ => ["CREATE TABLE old_emp (id INT PRIMARY KEY, name VARCHAR(50) NOT NULL)"],
        };
        await using var o = await OpenAsync(engine, [.. make, "INSERT INTO old_emp (id, name) VALUES (1, 'before')"]);
        await Task.Delay(1500);
        string at;
        await using (var cmd = o.Connection.CreateCommand())
        {
            cmd.CommandText = engine switch { "crdb" => "SELECT cluster_logical_timestamp()::string", "mssql" => "SELECT CONVERT(varchar(30), SYSUTCDATETIME(), 121)", _ => "SELECT CAST(NOW(6) AS CHAR)" };
            at = (string)(await cmd.ExecuteScalarAsync())!;
        }
        await Task.Delay(1500);
        await Exec(o.Connection, "UPDATE old_emp SET name = 'after' WHERE id = 1");
        string[] old = engine switch
        {
            "mariadb" => ["SELECT * FROM old_emp FOR SYSTEM_TIME ALL", $"SELECT id, name FROM old_emp FOR SYSTEM_TIME AS OF TIMESTAMP '{at}'", "SELECT e.id, e.name FROM emp x JOIN old_emp FOR SYSTEM_TIME ALL e ON x.id = 101", "SELECT * FROM old_emp PARTITION (p_hist)", "SELECT d.id, d.name FROM (SELECT * FROM old_emp FOR SYSTEM_TIME ALL) d"],
            "tidb" => [$"SELECT * FROM old_emp AS OF TIMESTAMP '{at}'", $"SELECT o.id, o.name FROM old_emp o AS OF TIMESTAMP '{at}'"],
            "crdb" => [$"SELECT * FROM old_emp AS OF SYSTEM TIME {at}", $"SELECT id, name FROM old_emp AS OF SYSTEM TIME {at} WHERE id = 1"],
            _ => ["SELECT id, name FROM old_emp FOR SYSTEM_TIME ALL", $"SELECT e.id, e.name FROM dbo.old_emp FOR SYSTEM_TIME AS OF '{at}' AS e", "SELECT id, name FROM old_emp GROUP BY ROLLUP (id, name)"],
        };
        var shown = 0;
        foreach (var sql in old)
        {
            var v = o.Check.Check(sql, now: true);
            Assert.True(v.Ran, $"{sql}: {v.Reason}");
            Assert.False(v.Editable, $"{sql}: {v.Wrong ?? "right by luck"}");
            shown++;
        }
        output.WriteLine($"{engine}: {shown} statements read another time, none editable");
        var now = o.Check.Check("SELECT id, name FROM old_emp", now: true);
        Assert.True(now is { Editable: true, Wrong: null }, now.Wrong ?? now.Reason);
    }

    /// <summary>
    /// Third review of the proof: a run that changes what a table's name means (USE, SET search_path, a temporary table, EXECUTE
    /// AS, a renamed table whose name a view takes), or whose result sets are not one a statement (a trigger's SELECT, a
    /// failed statement). Each was editable as the table of that name. <c>true</c>: an editable result beside them.
    /// </summary>
    [IntegrationTheory]
    [InlineData("pg17")]
    [InlineData("crdb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("mssql")]
    [InlineData("oracle")]
    public async Task What_a_run_makes_of_a_name_is_not_edited_as_the_table(string engine)
    {
        const string twice = "SELECT a.id, b.name, a.mgr FROM {0}emp a JOIN {0}emp b ON b.id = a.id + 1", temp = "(id INT PRIMARY KEY, title VARCHAR(50), head INT); INSERT INTO dept VALUES (101, 'temp', 1); SELECT * FROM dept; DROP TEMPORARY TABLE dept; SELECT * FROM dept";
        string[] more = engine switch
        {
            "pg17" => ["CREATE TABLE arch (id INT PRIMARY KEY, name VARCHAR(50), st VARCHAR(50))", "INSERT INTO arch VALUES (1, 'n', 's')",
                "CREATE TABLE part (id INT PRIMARY KEY, name VARCHAR(50)) PARTITION BY RANGE (id)", "CREATE TABLE part_1 PARTITION OF part FOR VALUES FROM (0) TO (100)", "INSERT INTO part VALUES (1, 'x')"],
            "mssql" => ["CREATE SCHEMA s2",
                
                "CREATE USER q_rr_u WITHOUT LOGIN WITH DEFAULT_SCHEMA = s2", "GRANT SELECT ON SCHEMA::dbo TO q_rr_u", "GRANT SELECT ON SCHEMA::s2 TO q_rr_u", "DENY SELECT ON dbo.aud TO q_rr_u"],
            "mariadb" => ["CREATE PROCEDURE mk() CREATE TEMPORARY TABLE dept (id INT PRIMARY KEY, title VARCHAR(50), head INT) SELECT 101 AS id, 'temp' AS title, 1 AS head"],
            _ => [],
        };
        (string Sql, bool[] Editable)[] runs = engine switch
        {
            "pg17" =>
            [
                ("SELECT * FROM par", [false]), ("SELECT * FROM ONLY par", [false]), ("SELECT * FROM part", [true]),
                ("SET standard_conforming_strings = off; SELECT e.id, '\\' , e.name /*' AS q, m.name FROM emp e JOIN emp m ON m.id = e.mgr -- */ FROM emp e JOIN emp m ON m.id = e.mgr\n; SET standard_conforming_strings = on; SELECT id, name FROM emp WHERE name <> '\\'", [false, true]),
            ],
            "crdb" => [($"SELECT * FROM {Own}.emp; SET application_name = 'x'; SELECT id, name FROM {Own}.emp; SELECT id, name FROM {Own}.public.emp", [true, true, true]), ($"CREATE SCHEMA early; CREATE VIEW early.emp AS {string.Format(twice, "public.")}; SET search_path = early, public; SELECT id, name FROM emp; SET search_path = public; SELECT id, name FROM emp; DROP SCHEMA early CASCADE", [false, false])],
            "mysql" or "mariadb" or "tidb" =>
            [
                // Under a DELIMITER the statement that makes the table stands behind another one of its batch. (First: on a connection not known to have changed yet.)
                ("DELIMITER //\nUPDATE emp SET name = name WHERE id = 101; CREATE TEMPORARY TABLE dept (id INT PRIMARY KEY, title VARCHAR(50), head INT); INSERT INTO dept VALUES (101, 'temp', 1)//\nDELIMITER ;\nSELECT * FROM dept; DROP TEMPORARY TABLE dept", [false]),
                // On a connection not known to have changed yet: MariaDB's two ways to run a routine without CALL or EXECUTE.
                .. engine == "mariadb" ? new[] { ("SET STATEMENT max_statement_time=5 FOR CALL mk(); SELECT * FROM dept; DROP TEMPORARY TABLE dept", new[] { false }), ("DELIMITER //\nBEGIN NOT ATOMIC CALL mk(); END//\nDELIMITER ;\nSELECT * FROM dept; DROP TEMPORARY TABLE dept", [false]) } : [],
                ("RENAME TABLE dept TO dept_old; CREATE VIEW dept AS SELECT a.id, b.title, a.head FROM dept_old a JOIN dept_old b ON b.id = a.id + 1; SELECT id, title FROM dept; DROP VIEW dept; RENAME TABLE dept_old TO dept", [false]),
                ($"CREATE DATABASE {Own}_b; CREATE VIEW {Own}_b.emp AS {string.Format(twice, Own + ".")}; USE {Own}_b; SELECT id, name FROM emp; USE {Own}; SELECT id, name FROM emp; DROP DATABASE {Own}_b", [false, false]),
                // Swapped, read and swapped back: the metadata read after the run is the one from before it.
                ("RENAME TABLE dept TO x, emp TO dept, x TO emp; SELECT id FROM dept; RENAME TABLE dept TO x, emp TO dept, x TO emp", [false]),
                // Replaced after it was read: the metadata's ids are names here, so nothing would tell Apply that the name is another table's.
                ("SELECT id, title FROM dept; SELECT id, name FROM emp; RENAME TABLE dept TO dept_old; CREATE TABLE dept (id INT PRIMARY KEY, title VARCHAR(50), head INT); DROP TABLE dept; RENAME TABLE dept_old TO dept", [false, true]),
                ("CREATE TEMPORARY TABLE dept " + temp, [false, false]),
                ($"CREATE TEMPORARY TABLE dept (id INT PRIMARY KEY, title VARCHAR(50), head INT); INSERT INTO dept VALUES (101, 'temp', 1); SELECT * FROM {Own}.dept; DROP TEMPORARY TABLE dept", [false]),
            ],
            "mssql" =>
            [
                // First, on a tab nothing is in doubt on: a new table is no change of names where the default schema is dbo.
                ($"CREATE DATABASE {Own}_b\nGO\nCREATE TABLE {Own}_b.dbo.emp (id INT PRIMARY KEY, name VARCHAR(50)); INSERT INTO {Own}_b.dbo.emp VALUES (101, 'b'); USE {Own}_b; SELECT id, name FROM emp; USE {Own}\nGO\nUSE {Own}_b\nGO\nSELECT id, name FROM emp\nGO\nUSE {Own}\nGO\nSELECT id, name FROM emp\nGO\nDROP DATABASE {Own}_b", [false, false, true]),
                ("UPDATE aud SET name = name + '-new'; SELECT id, name FROM aud", [false, false]), ("UPDATE aud SET name = 'x'; SELECT id, name FROM emp", [false, false]),
                ("SELECT id, name FROM emp; UPDATE dept SET title = title; SELECT id, title FROM dept", [true, true]),
                // Fourth review: a trigger's set beside a RETURN that runs, modes that skip statements, an alias that looks like a temporary table.
                ("UPDATE aud SET name = name; SELECT id, name FROM emp; IF 1 = 1 RETURN; SELECT id, title FROM dept", [false, false]), ("UPDATE aud SET name = name; IF 1 = 1 RETURN; SELECT id, name FROM emp", [false]),
                ("SET NOEXEC ON; SELECT id, name FROM aud; SET NOEXEC OFF; SELECT id, name FROM emp", [false]), ("UPDATE #a SET name = name FROM aud AS #a WHERE #a.id = 101; SELECT id, name FROM emp", [false, false]),
                // Last review: sets nothing in the text speaks of (a setting of an earlier batch), and triggers behind a temporary target and behind DDL.
                ("SET STATISTICS PROFILE ON\nGO\nSELECT id, name FROM emp WHERE id < 103; SELECT id, name FROM emp WHERE id = 103; SELECT id, name FROM emp\nGO\nSET STATISTICS PROFILE OFF", [true, false, false, false, false, false]),
                ("CREATE TABLE #t (id INT); INSERT INTO #t SELECT id FROM (UPDATE aud SET name = name OUTPUT inserted.id) AS d; SELECT id, name FROM emp", [false, false]),
                ("CREATE TRIGGER q_ddl ON DATABASE FOR DDL_DATABASE_LEVEL_EVENTS AS SELECT id, name FROM dbo.aud\nGO\nSELECT * INTO dbo.emp_copy FROM emp; SELECT id, name FROM emp\nGO\nUPDATE STATISTICS emp; SELECT id, name FROM emp\nGO\nDISABLE TRIGGER q_ddl ON DATABASE\nGO\nDROP TRIGGER q_ddl ON DATABASE\nGO\nDROP TABLE dbo.emp_copy", [false, false, false, false]),
                ("EXECUTE AS USER = 'q_rr_u'; SELECT id, name FROM aud; SELECT id, name FROM emp; REVERT", [false]),
                ("CREATE TABLE s2.emp (id INT PRIMARY KEY, name VARCHAR(50)); INSERT INTO s2.emp VALUES (101, 's2')\nGO\nEXECUTE AS USER = 'q_rr_u'\nGO\nSELECT id, name FROM emp; SELECT id, name FROM dbo.emp\nGO\nREVERT\nGO\nDROP TABLE s2.emp", [false, false]),
                ("EXEC sp_rename 'dept', 'dept_old'\nGO\nCREATE VIEW dept AS SELECT a.id, b.title, a.head FROM dept_old a JOIN dept_old b ON b.id = a.id + 1\nGO\nSELECT id, title FROM dept\nGO\nDROP VIEW dept\nGO\nEXEC sp_rename 'dept_old', 'dept'", [false]),
            ],
            _ => [("ALTER TABLE dept RENAME TO dept_old; CREATE VIEW dept AS SELECT a.id, b.title, a.head FROM dept_old a JOIN dept_old b ON b.id = a.id + 1; SELECT id, title FROM dept; DROP VIEW dept; ALTER TABLE dept_old RENAME TO dept", [false])],
        };
        await using var o = await OpenAsync(engine, more);
        foreach (var (sql, editable) in runs)
        {
            var sets = await o.RunAll(sql);
            output.WriteLine($"{sql.ReplaceLineEndings(" ")}\n    {string.Join("\n    ", sets.Select(s => $"{s.Edit.Editable} {s.Edit.Reason}"))}");
            Assert.True(editable.SequenceEqual(sets.Select(s => s.Edit.Editable)), $"{sql}\n{string.Join("\n", sets.Select(s => $"{s.Edit.Editable} {s.Edit.Schema}.{s.Edit.Table} {s.Edit.Reason}"))}");
            Assert.DoesNotContain(sets, s => s.Edit.Rechecking);
        }
        // A table the cached metadata does not have, read and then replaced in the same run: the metadata read again after the run has
        // the new table under that name. The rows are the old one's, whichever way the engine tells the two apart.
        var text = engine == "oracle" ? "VARCHAR2(50)" : "VARCHAR(50)";
        var move = engine switch { "mssql" => "EXEC sp_rename 'late', 'late_old'", "pg17" or "crdb" or "oracle" => "ALTER TABLE late RENAME TO late_old", _ => "RENAME TABLE late TO late_old" };
        try
        {
            await Exec(o.Connection, $"CREATE TABLE late (id INT PRIMARY KEY, name {text})");
            await Exec(o.Connection, "INSERT INTO late VALUES (101, 'old')");
            var gap = engine == "mssql" ? "\nGO\n" : "; ";
            var (_, _, late) = (await o.RunAll(string.Join(gap, "SELECT id, name FROM late", move, $"CREATE TABLE late (id INT PRIMARY KEY, name {text})", "INSERT INTO late VALUES (101, 'new')"))).Single();
            output.WriteLine($"replaced: {late.Editable} {late.Schema}.{late.Table} {late.Reason}");
            Assert.True(!late.Editable || "late_old".Equals(late.Table, StringComparison.OrdinalIgnoreCase), $"rows of the renamed table are editable as {late.Schema}.{late.Table}");
            // On its own the same SELECT is the new table's.
            await o.Refresh();
            var (_, _, alone) = (await o.RunAll("SELECT id, name FROM late")).Single();
            Assert.True(alone.Editable && "late".Equals(alone.Table, StringComparison.OrdinalIgnoreCase), alone.Reason);
        }
        finally
        {
            foreach (var name in new[] { "late", "late_old" })
                try { await Exec(o.Connection, "DROP TABLE " + name); }
                catch (DbException) { /* not made */ }
        }
        await o.Refresh();
        // Between two runs the server is asked what the names mean on the connection now.
        const string view = "CREATE VIEW dept AS SELECT a.id, b.title, a.head FROM dept_old a JOIN dept_old b ON b.id = a.id + 1";
        (string[] Before, string[] After, (string Sql, bool Editable)[] Then)[] asked = engine switch
        {
            "crdb" => [(["CREATE SCHEMA early", $"CREATE VIEW early.emp AS {string.Format(twice, "public.")}", "SET search_path = early, public"], ["SET search_path = public", "DROP SCHEMA early CASCADE"],
                [("SELECT id, name FROM emp", false), ("SELECT id, name FROM public.emp", true), ("SELECT * FROM dept", true)])],
            "mysql" or "mariadb" or "tidb" =>
            [
                (["CREATE TEMPORARY TABLE dept (id INT PRIMARY KEY, title VARCHAR(50), head INT)", "INSERT INTO dept VALUES (101, 'temp', 1)"], ["DROP TEMPORARY TABLE dept"],
                    [("SELECT * FROM dept", false), ($"SELECT * FROM {Own}.dept", false), ("SELECT id, name FROM emp", true)]),
                (["RENAME TABLE dept TO dept_old", view], ["DROP VIEW dept", "RENAME TABLE dept_old TO dept"], [("SELECT id, title FROM dept", false), ("SELECT id, name FROM emp", true)]),
            ],
            "oracle" => [(["ALTER TABLE dept RENAME TO dept_old", view], ["DROP VIEW dept", "ALTER TABLE dept_old RENAME TO dept"], [("SELECT id, title FROM dept", false), ("SELECT id, name FROM emp", true)])],
            "mssql" =>
            [
                (["CREATE TABLE s2.emp (id INT PRIMARY KEY, name VARCHAR(50))", "INSERT INTO s2.emp VALUES (101, 's2')", "EXECUTE AS USER = 'q_rr_u'"], ["REVERT", "DROP TABLE s2.emp"],
                    [("SELECT id, name FROM emp", false), ("SELECT id, name FROM dbo.emp", true)]),
                (["EXEC sp_rename 'dept', 'dept_old'", view], ["DROP VIEW dept", "EXEC sp_rename 'dept_old', 'dept'"], [("SELECT id, title FROM dept", false), ("SELECT id, name FROM emp", true)]),
            ],
            _ => [],
        };
        foreach (var (before, after, then) in asked)
            foreach (var (sql, can) in then)
            {
                var v = o.Check.Check(new RandomSelect.Statement(sql, before, after));
                output.WriteLine($"{string.Join("; ", before)} -> {sql}: {v.Editable} {v.Reason}");
                Assert.True(v.Ran && v.Editable == can && v.Wrong == null, $"{sql}: {v.Wrong ?? v.Reason}");
            }
        // A refresh after a rename alone knows the new name and drops the old one: Oracle's change marker did not hold the name.
        (string away, string home) = engine switch
        {
            "oracle" or "pg17" or "crdb" => ("ALTER TABLE dept RENAME TO dept_old", "ALTER TABLE dept_old RENAME TO dept"),
            "mssql" => ("EXEC sp_rename 'dept', 'dept_old'", "EXEC sp_rename 'dept_old', 'dept'"),
            _ => ("RENAME TABLE dept TO dept_old", "RENAME TABLE dept_old TO dept"),
        };
        await Exec(o.Connection, away);
        await o.Refresh();
        Assert.Equal(("", "Table"), (await o.Kinds("dept"), await o.Kinds("dept_old")));
        await Exec(o.Connection, home);
        await o.Refresh();
        Assert.Equal(("Table", ""), (await o.Kinds("dept"), await o.Kinds("dept_old")));
        if (engine is "oracle" or "mysql" or "mariadb" or "tidb")
        {
            // Left so after the run: the metadata read for it knows the view, and (Oracle, fourth review) kept the table under the old name too.
            var rename = engine == "oracle" ? "ALTER TABLE dept RENAME TO dept_old" : "RENAME TABLE dept TO dept_old";
            foreach (var sql in new[] { rename + "; CREATE VIEW dept AS SELECT a.id, b.title, a.head FROM dept_old a JOIN dept_old b ON b.id = a.id + 1; SELECT id, title FROM dept", "SELECT id, title FROM dept", "SELECT * FROM dept" })
            {
                var (_, _, edit) = (await o.RunAll(sql)).Single();
                output.WriteLine($"{sql}: {edit.Reason}; {await o.Kinds("dept")}; {await o.Kinds("dept_old")}");
                Assert.False(edit.Editable, $"{sql}: {edit.Schema}.{edit.Table}");
            }
            await o.RunAll("DROP VIEW dept; " + (engine == "oracle" ? "ALTER TABLE dept_old RENAME TO dept" : "RENAME TABLE dept_old TO dept"));
            // The app reads the metadata after a run with DDL; this host does not.
            await o.Refresh();
            var back = (await o.RunAll("SELECT id, title FROM dept")).Single();
            Assert.True(back.Edit.Editable, back.Edit.Reason);
        }
        if (engine == "pg17")
        {
            // Columns renamed in the run: the cached names belong to other columns now, so those columns are locked.
            var renamed = (await o.RunAll("ALTER TABLE arch RENAME COLUMN name TO x; ALTER TABLE arch RENAME COLUMN st TO name; ALTER TABLE arch RENAME COLUMN x TO st; SELECT id, name, st FROM arch; SELECT * FROM arch"));
            foreach (var (_, _, edit) in renamed) Assert.True(!edit.Editable || edit.Columns!.Where(c => !c.Key).All(c => c.Locked), edit.Reason);
        }
        if (engine is "mysql" or "mariadb" or "tidb")
        {
            // The rows are the table's; the connection Apply gets has a temporary table of its name since.
            var (id, _, edit) = (await o.RunAll("SELECT id, title FROM dept")).Single();
            Assert.True(edit.Editable, edit.Reason);
            GridPatchParams To(string run, string title) => new()
            {
                SessionId = o.Session, ExecutionId = run,
                Updates = [new GridRowUpdate { RowIndex = 0, Key = [new GridValue { Text = "101" }], Changes = new() { ["title"] = new GridValue { Text = title } }, Original = new() { ["title"] = new GridValue { Text = "dept.title.0" } } }],
            };
            await using var read = o.Connection.CreateCommand();
            read.CommandText = "SELECT title FROM dept WHERE id = 101";

            // The run's names were asked before its transaction began; Apply, inside it, asks nothing and refuses.
            await o.RunAll("CREATE TEMPORARY TABLE marks (a INT)");
            (id, _, edit) = (await o.RunAll("START TRANSACTION; SELECT id, title FROM dept")).Single();
            Assert.True(edit.Editable, edit.Reason);
            var e = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => o.Apply(To(id, "in tx")));
            Assert.Equal("tableHidden", e.Code);
            Assert.Contains("Commit or roll back, and apply again", e.Message);
            await o.RunAll("COMMIT");
            Assert.True((await o.Apply(To(id, "after"))).Ok);
            Assert.Equal("after", (string?)await read.ExecuteScalarAsync());

            // Where the write would go to a temporary table or a view of that name.
            var provider = Server(engine).Provider;
            Task<string?> Hidden() => provider.HiddenTableAsync(o.Connection, Own, "dept", inTransaction: false, default);
            Assert.Null(await Hidden());
            await Exec(o.Connection, "CREATE TEMPORARY TABLE dept (id INT PRIMARY KEY, title VARCHAR(50))");
            Assert.StartsWith($"a TEMPORARY table hides {Own}.dept", await Hidden());
            foreach (var sql in new[] { "DROP TEMPORARY TABLE dept", "RENAME TABLE dept TO dept_old", view }) await Exec(o.Connection, sql);
            Assert.StartsWith($"{Own}.dept is a view now", await Hidden());
            Assert.Null(await provider.HiddenTableAsync(o.Connection, Own, "dept", inTransaction: false, default, view: true)); // a data compare may read one
       }
    }

    /// <summary>
    /// First review of the names moved after a result: the metadata may be older than the replacement (another program's, or a refresh
    /// that waits for the end of the transaction), and it was all Apply compared the table's id with. The server is asked now.
    /// </summary>
    [IntegrationTheory]
    [InlineData("pg17")]
    [InlineData("crdb")]
    [InlineData("mssql")]
    [InlineData("oracle")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    public async Task Apply_never_writes_to_a_table_that_took_the_name_after_the_rows_were_read(string engine)
    {
        await using var o = await OpenAsync(engine);
        var mysql = engine is "mysql" or "mariadb" or "tidb";
        var (text, title, key) = engine == "oracle" ? ("VARCHAR2(50)", "TITLE", "ID") : ("VARCHAR(50)", "title", "id");
        string Rename(string from, string to) => engine == "mssql" ? $"EXEC sp_rename '{from}', '{to}'" : $"ALTER TABLE {from} RENAME TO {to}";
        string[] replace = [Rename("dept", "dept_old"), $"CREATE TABLE dept (id INT PRIMARY KEY, title {text}, head INT)", "INSERT INTO dept VALUES (101, 'dept.title.0', 1)"];
        string[] back = ["DROP TABLE dept", Rename("dept_old", "dept")];
        // As the grid does it: the row's token is read by the table's name when the edit begins, so a new table's row has one too.
        async Task<GridPatchParams> To(string run, string value) => new()
        {
            SessionId = o.Session, ExecutionId = run,
            Updates = [new GridRowUpdate { RowIndex = 0, Token = engine is "pg17" or "crdb" ? (await o.Tokens(new RowTokensParams { SessionId = o.Session, ExecutionId = run, Keys = [[new GridValue { Text = "101" }]] })).Tokens[0] : null,
                Key = [new GridValue { Text = "101" }], Changes = new() { [title] = new GridValue { Text = value } }, Original = new() { [title] = new GridValue { Text = "dept.title.0" } } }]
        };
        async Task<string?> Title()
        {
            await using var read = o.Connection.CreateCommand();
            read.CommandText = $"SELECT title FROM dept WHERE {key} = 101";
            return (string?)await read.ExecuteScalarAsync();
        }
        async Task Refused(string run, string? view = null)
        {
            var e = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(async () => await o.Apply(await To(run, "x")));
            output.WriteLine($"{engine}: {e.Code} {e.Message}");
            if (view == null) Assert.Equal("schemaChanged", e.Code);
            else Assert.Contains(view, e.Message); // on a connection that moved names itself the question asked first tells it (tableHidden)
        }

        // Another program replaced the table; this tab's metadata does not know.
        var (id, _, edit) = (await o.RunAll("SELECT id, title FROM dept")).Single();
        Assert.True(edit.Editable, edit.Reason);
        // The MySQL family has no ids: the table's own time tells, in whole seconds.
        if (mysql) await Task.Delay(1_100);
        foreach (var sql in replace) await Exec(o.Connection, sql);
        await Refused(id);
        Assert.Equal("dept.title.0", await Title());
        foreach (var sql in back) await Exec(o.Connection, sql);

        // What another tab renames is known, also where the older table keeps its time (MySQL, TiDB).
        if (mysql)
        {
            await Exec(o.Connection, $"CREATE TABLE dept_two (id INT PRIMARY KEY, title {text}, head INT)");
            await Exec(o.Connection, "INSERT INTO dept_two VALUES (101, 'dept.title.0', 1)");
            await Task.Delay(1_100);
            var other = await o.OpenAnother();
            await Exec(o.Connection, "CREATE TABLE dept_three LIKE dept_two");
            await Exec(o.Connection, "INSERT INTO dept_three SELECT * FROM dept_two");
            foreach (var (first, by) in new[] { ("", "dept_two"), ($"USE {Own}; ", "dept_three") })
            {
                (id, _, edit) = (await o.RunAll("SELECT id, title FROM dept")).Single();
                Assert.True(edit.Editable, edit.Reason);
                if (first.Length > 0) await other("USE information_schema"); // the run begins in another database
                await other($"{first}ALTER TABLE dept RENAME TO dept_old; ALTER TABLE {by} RENAME TO dept");
                await Refused(id);
                Assert.Equal("dept.title.0", await Title());
                foreach (var sql in back) await Exec(o.Connection, sql);
            }
            // A view took the name.
            (id, _, edit) = (await o.RunAll("SELECT id, title FROM dept")).Single();
            Assert.True(edit.Editable, edit.Reason);
            await Exec(o.Connection, "ALTER TABLE dept RENAME TO dept_old");
            await Exec(o.Connection, "CREATE VIEW dept AS SELECT * FROM dept_old");
            await Refused(id, view: $"{Own}.dept is a view now");
            foreach (var sql in new[] { "DROP VIEW dept", back[1] }) await Exec(o.Connection, sql);
        }

        // The tab's own run did, in a transaction still open: the metadata is read again only when it ends. (DDL commits on Oracle and in the MySQL family.)
        if (engine != "oracle" && !mysql)
        {
            await o.Begin();
            var gap = engine == "mssql" ? "\nGO\n" : "; ";
            (id, _, edit) = (await o.RunAll(string.Join(gap, ["SELECT id, title FROM dept", .. replace]))).Single();
            Assert.True(edit.Editable, edit.Reason);
            await Refused(id);
            await o.Rollback();
        }
        // The same table again, and the rows are its own.
        await o.Refresh();
        (id, _, edit) = (await o.RunAll("SELECT id, title FROM dept")).Single();
        Assert.True(edit.Editable, edit.Reason);
        Assert.True((await o.Apply(await To(id, "after"))).Ok);
        Assert.Equal("after", await Title());
    }

    /// <summary>
    /// The table is not in the cached metadata, which is read again after the run for the verdict, and another session replaces the table in
    /// between: the verdict names the new one, with its own id, for the rows of the old one. What the run itself made and read stays editable,
    /// where the metadata had no table of the name (SQL Server and Oracle refuse at Apply where it had one, OPEN-ITEMS 2026-12-26).
    /// </summary>
    [IntegrationTheory]
    [InlineData("mssql")]
    [InlineData("oracle")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    public async Task Apply_never_writes_to_a_table_that_took_the_name_before_the_metadata_was_read_again(string engine)
    {
        var columns = engine == "oracle" ? "(id INT PRIMARY KEY, name VARCHAR2(50))" : "(id INT PRIMARY KEY, name VARCHAR(50))";
        const string name = "q_rr_late";
        async Task Drop(DbConnection c)
        {
            try { await Exec(c, $"DROP TABLE {name}"); }
            catch (DbException) { /* not there */ }
        }
        await using var o = await OpenAsync(engine);
        await Drop(o.Connection);
        try
        {
            string[] make = [$"CREATE TABLE {name} {columns}", $"INSERT INTO {name} VALUES (1, 'n')"];
            GridPatchParams To(string run, int index, string value)
            {
                var column = engine == "oracle" ? "NAME" : "name";
                return new()
                {
                    SessionId = o.Session, ExecutionId = run, ResultIndex = index,
                    Updates = [new GridRowUpdate { RowIndex = 0, Key = [new GridValue { Text = "1" }], Changes = new() { [column] = new GridValue { Text = value } }, Original = new() { [column] = new GridValue { Text = "n" } } }]
                };
            }
            foreach (var sql in make) await Exec(o.Connection, sql);
            var replaced = 0;
            o.BeforeRecheck(async () =>
            {
                if (replaced++ > 0) return;
                await Task.Delay(1_100); // the MySQL family and Oracle keep whole seconds
                await Exec(o.Connection, $"DROP TABLE {name}");
                foreach (var sql in make) await Exec(o.Connection, sql);
            });
            var (id, index, edit) = (await o.RunAll($"SELECT id, name FROM {name}")).Single();
            Assert.Equal(1, replaced);
            Assert.True(edit.Editable, edit.Reason);
            var refused = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => o.Apply(To(id, index, "x")));
            output.WriteLine($"{engine}: {refused.Message}");
            Assert.Contains("was made, replaced or altered after these rows were read", refused.Message);
            Assert.Equal(1, await o.Scalar($"SELECT COUNT(*) FROM {name} WHERE name = 'n'"));

            await Drop(o.Connection);
            await o.Refresh();
            (id, index, edit) = (await o.RunAll(string.Join(engine == "mssql" ? "\nGO\n" : ";\n", [.. make, $"SELECT id, name FROM {name}"]))).Single();
            Assert.True(edit.Editable, edit.Reason);
            var applied = await o.Apply(To(id, index, "mine"));
            Assert.True(applied.Ok, applied.Error);
            Assert.Equal(1, await o.Scalar($"SELECT COUNT(*) FROM {name} WHERE name = 'mine'"));
        }
        finally { await Drop(o.Connection); }
    }

    /// <summary>
    /// The user's default schema is not dbo, and another session makes a table there: a name without a schema is that one's from then on, while
    /// the cached metadata has only dbo's, whose rows the grid then wrote to.
    /// </summary>
    [IntegrationFact]
    public async Task Sql_server_a_table_another_session_made_in_the_users_schema_is_never_edited_as_dbos()
    {
        (string User, string Password) login = ("it_rightrow", $"It_{Guid.NewGuid():N}"); // of this run only
        await using var o = await OpenAsAsync("mssql", login, "CREATE SCHEMA s2", $"IF SUSER_ID('{login.User}') IS NULL CREATE LOGIN {login.User} WITH PASSWORD = '{login.Password}', CHECK_POLICY = OFF ELSE ALTER LOGIN {login.User} WITH PASSWORD = '{login.Password}'",
            $"CREATE USER {login.User} FOR LOGIN {login.User} WITH DEFAULT_SCHEMA = s2", $"ALTER ROLE db_owner ADD MEMBER {login.User}");
        GridPatchParams To(string run, string value, string from = "dept.title.0") => new()
        {
            SessionId = o.Session, ExecutionId = run,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [new GridValue { Text = "101" }], Changes = new() { ["title"] = new GridValue { Text = value } }, Original = new() { ["title"] = new GridValue { Text = from } } }]
        };
        const string select = "SELECT id, title FROM dept";
        var (id, _, edit) = (await o.RunAll(select)).Single();
        Assert.True(edit.Editable, edit.Reason);
        Assert.True((await o.Apply(To(id, "first"))).Ok);

        // Made before the rows were read, and after: which it was the server does not say.
        await Exec(o.Connection, "CREATE TABLE s2.dept (id INT PRIMARY KEY, title VARCHAR(50), head INT); INSERT INTO s2.dept VALUES (101, 'first', 1)");
        foreach (var run in new[] { (await o.RunAll(select)).Single(), (id, 0, edit) })
        {
            Assert.True(run.Item3.Editable, run.Item3.Reason);
            var refused = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => o.Apply(To(run.Item1, "x", "first")));
            Assert.Equal("schemaChanged", refused.Code);
            Assert.Contains("s2.dept was made since the metadata was read, and these rows may be its and not dbo.dept's", refused.Message);
        }
        // Written with its schema there is no doubt.
        (id, _, edit) = (await o.RunAll("SELECT id, title FROM dbo.dept")).Single();
        Assert.True(edit.Editable, edit.Reason);
        Assert.True((await o.Apply(To(id, "second", "first"))).Ok);
        Assert.Equal((1, 1), (await o.Scalar("SELECT COUNT(*) FROM dbo.dept WHERE title = 'second'"), await o.Scalar("SELECT COUNT(*) FROM s2.dept WHERE title = 'first'")));
        await o.Refresh();
        // The metadata has both now, and not which of them the login's default schema is.
        (_, _, edit) = (await o.RunAll(select)).Single();
        Assert.False(edit.Editable);
        Assert.Contains("dept exists in more than one schema", edit.Reason);
        (id, _, edit) = (await o.RunAll("SELECT id, title FROM s2.dept")).Single();
        Assert.Equal((true, "s2"), (edit.Editable, edit.Schema));
        Assert.True((await o.Apply(To(id, "own", "first"))).Ok);
        Assert.Equal(1, await o.Scalar("SELECT COUNT(*) FROM s2.dept WHERE title = 'own'"));
    }

    /// <summary>
    /// Third review: SQL Server reports most errors as messages on the user's connection, so a question about the table that ran into a lock
    /// looked like a table that was gone. The server's own error is said, and another table's lock is not waited for.
    /// </summary>
    [IntegrationFact]
    public async Task Sql_server_an_apply_that_meets_a_lock_says_so_and_not_that_the_table_was_replaced()
    {
        await using var o = await OpenAsync("mssql");
        for (var i = 0; i < 4; i++) await o.RunAll("SET LOCK_TIMEOUT 500"); // the tab's runs take the pool's connections in turn
        var (id, _, edit) = (await o.RunAll("SELECT id, title FROM dept")).Single();
        Assert.True(edit.Editable, edit.Reason);
        GridPatchParams To(string value) => new()
        {
            SessionId = o.Session, ExecutionId = id,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [new GridValue { Text = "101" }], Changes = new() { ["title"] = new GridValue { Text = value } }, Original = new() { ["title"] = new GridValue { Text = "dept.title.0" } } }]
        };
        await Exec(o.Connection, "BEGIN TRAN; ALTER TABLE dept ADD held INT NULL");
        try
        {
            var refused = await o.Apply(To("x"));
            output.WriteLine($"{refused.Ok} {refused.Error}");
            Assert.False(refused.Ok);
            Assert.Contains("Lock request time out", refused.Error);
        }
        finally { await Exec(o.Connection, "ROLLBACK"); }
        await Exec(o.Connection, "BEGIN TRAN; ALTER TABLE emp ADD held INT NULL; CREATE TABLE held (id INT)");
        try { Assert.True((await o.Apply(To("free"))).Ok); }
        finally { await Exec(o.Connection, "ROLLBACK"); }
    }

    const string SwapDept = "DROP TABLE dept; CREATE TABLE dept (id INT PRIMARY KEY, title VARCHAR(50), head INT); INSERT INTO dept VALUES (101, 'dept.title.0', 1)";

    /// <summary>The rows <paramref name="sql"/> shows are of a table that is gone with its transaction: no edit of theirs reaches the one under its name.</summary>
    async Task TakenAsync(Opened o, string what, string sql, bool button = false, bool nested = false, bool open = false)
    {
        if (button) await o.Begin();
        var (id, _, edit) = (await o.RunAll(sql)).Single();
        if (button)
        {
            Assert.True(edit.Editable, $"{what}: {edit.Reason}"); // while it is open the rows are its table's
            if (nested) await o.Commit(); // counts from 2 to 1: the transaction stays open
            await o.Rollback();
        }
        else
        {
            if (open) await o.Rollback();
            output.WriteLine($"{what}: {edit.Editable} {edit.Reason}");
            Assert.False(edit.Editable, what);
        }
        await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => o.Apply(new GridPatchParams
        {
            SessionId = o.Session, ExecutionId = id,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [new GridValue { Text = "101" }], Changes = new() { ["title"] = new GridValue { Text = what } }, Original = new() { ["title"] = new GridValue { Text = "dept.title.0" } } }]
        }));
        await o.Refresh();
        Assert.Equal(1, await o.Scalar($"SELECT COUNT(*) FROM dept WHERE id = 101 AND title = 'dept.title.0'"));
        Assert.Equal(3, await o.Scalar("SELECT COUNT(*) FROM dept"));
    }

    /// <summary>
    /// Fifth review: the first ROLLBACK is passed over. A tab of its own: a connection that was told to pass statements over is not asked about its
    /// transaction any more (<c>SkipsStatements</c>), which costs later runs on it an edit where a procedure may have opened one.
    /// </summary>
    [IntegrationFact]
    public async Task Sql_server_a_rollback_under_set_noexec_ends_no_transaction()
    {
        await using var o = await OpenAsync("mssql");
        await TakenAsync(o, "a ROLLBACK under SET NOEXEC ON", $"BEGIN TRAN; {SwapDept}\nGO\nSET NOEXEC ON\nGO\nROLLBACK\nGO\nSET NOEXEC OFF\nGO\nSELECT id, title FROM dept\nGO\nROLLBACK");
    }

    /// <summary>
    /// First review: a table made in a transaction that did not last, on the engine whose batch is read as a whole. The cached metadata has the
    /// old table under the name (a new table is no change of names in dbo), so the verdict names it, and once the transaction is gone Apply would
    /// find it.
    /// </summary>
    [IntegrationFact]
    public async Task Sql_server_a_table_made_in_a_transaction_that_did_not_last_is_not_edited_as_the_one_before_it()
    {
        await using var o = await OpenAsync("mssql");
        const string swap = SwapDept, select = "SELECT id, title FROM dept";
        Task Taken(string what, string sql, bool button = false, bool nested = false, bool open = false) => TakenAsync(o, what, sql, button, nested, open);
        await Taken("a ROLLBACK in the text", $"BEGIN TRAN; {swap}\nGO\n{select}\nGO\nROLLBACK");
        await Taken("behind an EXEC", $"BEGIN TRAN; {swap}\nGO\n{select}\nGO\nEXEC sp_executesql N'PRINT 1'; ROLLBACK");
        await Taken("an error with XACT_ABORT", $"SET XACT_ABORT ON\nGO\nBEGIN TRAN; {swap}\nGO\n{select}\nGO\nSELECT id / 0 AS x INTO #q FROM dept");
        await o.RunAll("SET XACT_ABORT OFF");
        await Taken("the button, after a CATCH that did not run", $"BEGIN TRY {swap} END TRY BEGIN CATCH ROLLBACK END CATCH\nGO\n{select}", button: true);

        // Second review: the Commit button inside a nested BEGIN TRAN; an error that ends the transaction with another one after it.
        await Taken("the button, after a COMMIT that only counted down", $"BEGIN TRAN; {swap}\nGO\n{select}", button: true, nested: true);
        await Taken("an error, then another transaction", $"SET XACT_ABORT ON\nGO\nBEGIN TRAN; {swap}\nGO\n{select}\nGO\nSELECT id / 0 AS x INTO #q FROM dept\nGO\nBEGIN TRAN", open: true);
        await o.RunAll("SET XACT_ABORT OFF");

        // What was committed stays editable, and is not said to have been rolled back.
        var (_, _, kept) = (await o.RunAll("BEGIN TRAN; CREATE TABLE late (id INT PRIMARY KEY, name VARCHAR(50)); INSERT INTO late VALUES (1, 'n')\nGO\nSELECT id, name FROM late\nGO\nCOMMIT")).Single();
        Assert.True(kept.Editable, kept.Reason);
        // And what is read after a ROLLBACK is the old table's.
        var (_, _, again) = (await o.RunAll($"BEGIN TRAN; {swap}\nGO\nROLLBACK\nGO\n{select}")).Single();
        Assert.True(again.Editable, again.Reason);

        // Fourth review: a permission to make a procedure is no procedure's body. A procedure tried out in a transaction that the text rolls back
        // says nothing of the rows read outside it.
        await Taken("behind GRANT CREATE PROCEDURE", $"BEGIN TRAN; GRANT CREATE PROCEDURE TO public; {swap}\nGO\n{select}\nGO\nROLLBACK");
        await o.RunAll($"CREATE PROCEDURE try_out AS BEGIN {swap} END");
        foreach (var sql in new[] { $"BEGIN TRAN; EXEC try_out; ROLLBACK\nGO\n{select}", $"{select}\nGO\nBEGIN TRAN; EXEC try_out; ROLLBACK", $"SET IMPLICIT_TRANSACTIONS OFF\nGO\nEXEC sp_executesql N'PRINT 1'\nGO\n{select}" })
        {
            var (_, _, tried) = (await o.RunAll(sql)).Single();
            Assert.True(tried.Editable, $"{sql}: {tried.Reason}");
        }
        await Taken("inside the transaction the procedure was tried in", $"BEGIN TRAN; EXEC try_out\nGO\n{select}\nGO\nROLLBACK");

        // Open item of 2026-12-25: what a procedure does to the transaction is in no text, and the server is asked. The procedure opens it itself, and an
        // error or another procedure ends it; an earlier COMMIT is another transaction's, or a word of a comment in a batch too long to be read.
        await o.RunAll($"CREATE PROCEDURE open_swap AS BEGIN BEGIN TRAN; {swap} END");
        await o.RunAll("CREATE PROCEDURE undo AS IF @@TRANCOUNT > 0 ROLLBACK");
        await Taken("a procedure's transaction, ended by an error", $"SET XACT_ABORT ON\nGO\nEXEC open_swap\nGO\n{select}\nGO\nSELECT id / 0 AS x INTO #q FROM dept");
        await o.RunAll("SET XACT_ABORT OFF");
        await Taken("a procedure's transaction, ended by another one", $"EXEC open_swap\nGO\n{select}\nGO\nEXEC undo");
        await Taken("a procedure's transaction, then another one", $"EXEC open_swap\nGO\n{select}\nGO\nEXEC undo\nGO\nBEGIN TRAN", open: true);
        await Taken("a second transaction", $"BEGIN TRAN; COMMIT\nGO\nBEGIN TRAN; EXEC try_out\nGO\n{select}\nGO\nEXEC undo");
        await Taken("a COMMIT in a long comment", $"BEGIN TRAN; EXEC try_out /* COMMIT {new string('x', 500_001)} */\nGO\n{select}\nGO\nEXEC undo");
        // And where the transaction is known to be over, the rows read after it are the table's.
        await o.RunAll("CREATE PROCEDURE harmless AS PRINT 'h'");
        foreach (var sql in new[]
        {
            $"BEGIN TRAN; EXEC try_out; IF @@TRANCOUNT > 0 ROLLBACK\nGO\n{select}", $"BEGIN TRY BEGIN TRAN; EXEC try_out; ROLLBACK END TRY BEGIN CATCH ROLLBACK END CATCH\nGO\n{select}",
            $"BEGIN TRAN; EXEC harmless; COMMIT\nGO\n{select}\nGO\nBEGIN TRAN; PRINT 'x'; ROLLBACK", $"EXEC harmless\nGO\n{select}\nGO\nEXEC harmless",
        })
        {
            var (id, _, over) = (await o.RunAll(sql)).Single();
            Assert.True(over.Editable, $"{sql}: {over.Reason}");
            foreach (var (from, to) in new[] { ("dept.title.0", "written"), ("written", "dept.title.0") })
                Assert.True((await o.Apply(new GridPatchParams
                {
                    SessionId = o.Session, ExecutionId = id,
                    Updates = [new GridRowUpdate { RowIndex = 0, Key = [new GridValue { Text = "101" }], Changes = new() { ["title"] = new GridValue { Text = to } }, Original = new() { ["title"] = new GridValue { Text = from } } }]
                })).Ok);
        }

        // Transactions that open by themselves, since a run before this one said so. The tab's runs take the pool's connections in turn, so each gets the setting.
        for (var i = 0; i < 4; i++) await o.RunAll("SET XACT_ABORT, IMPLICIT_TRANSACTIONS ON");
        Assert.Contains(await o.Said("PRINT CONCAT('implicit ', @@OPTIONS & 2)"), m => m.Message == "implicit 2");
        await Taken("IMPLICIT_TRANSACTIONS of an earlier run", $"{swap}\nGO\n{select}\nGO\nSELECT id / 0 AS x INTO #q FROM dept");
    }

    /// <summary>
    /// Fourth review: what a script reads of the statement before it is that statement's, although Querithm asks the server between
    /// the two once the connection may read names its own way. (The row count of MySQL, MariaDB and TiDB was -1 before that too:
    /// Querithm reads the warnings of each statement.)
    /// </summary>
    [IntegrationTheory]
    [InlineData("mssql")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    public async Task A_script_reads_its_own_row_count_error_and_transaction(string engine)
    {
        var mssql = engine == "mssql";
        await using var o = await OpenAsync(engine, "CREATE TABLE lg (k VARCHAR(20) PRIMARY KEY, n INT)", mssql ? "CREATE TABLE idn (id INT IDENTITY(10, 1) PRIMARY KEY, a INT)" : "CREATE TABLE idn (id INT AUTO_INCREMENT PRIMARY KEY, a INT) AUTO_INCREMENT = 10");
        await o.RunAll(mssql
            ? """
              CREATE VIEW changes_names AS SELECT 1 AS a
              GO
              UPDATE emp SET name = name WHERE id IN (101, 102)
              GO
              INSERT INTO lg VALUES ('rows', @@ROWCOUNT)
              GO
              UPDATE emp SET name = name WHERE id IN (101, 102)
              GO
              IF @@ROWCOUNT <> 2 INSERT INTO lg VALUES ('wrong', 0)
              GO
              RAISERROR('x', 16, 1)
              GO
              INSERT INTO lg VALUES ('error', @@ERROR)
              GO
              INSERT INTO idn (a) VALUES (1)
              GO
              INSERT INTO lg SELECT 'identity', @@IDENTITY
              GO
              SET IMPLICIT_TRANSACTIONS ON
              GO
              DECLARE @n INT = @@TRANCOUNT; INSERT INTO lg VALUES ('tran', @n); COMMIT
              GO
              SET IMPLICIT_TRANSACTIONS OFF
              """
            : "CREATE TEMPORARY TABLE changes_names (a INT); UPDATE emp SET name = CONCAT(name, '.') WHERE id IN (101, 102); INSERT INTO lg VALUES ('rows', ROW_COUNT()); INSERT INTO idn (a) VALUES (1); INSERT INTO lg SELECT 'identity', LAST_INSERT_ID(); "
              + "UPDATE emp SET name = CONCAT(name, '.') WHERE id IN (101, 102); SET @n = ROW_COUNT(); INSERT INTO lg VALUES ('var', @n)");
        await using var cmd = o.Connection.CreateCommand();
        cmd.CommandText = "SELECT k, n FROM lg ORDER BY k";
        var log = new List<string>();
        await using (var r = await cmd.ExecuteReaderAsync()) while (await r.ReadAsync()) log.Add($"{r.GetString(0)} {r.GetValue(1)}");
        Assert.Equal(mssql ? "error 50000, identity 10, rows 2, tran 0" : "identity 10, rows 2, var 2", string.Join(", ", log));
    }

    /// <summary>
    /// Last review: a tab that had made a view asked what names mean inside the user's transaction. The question became the deadlock
    /// victim, or ran into its own time limit under XACT_ABORT; the server ended the transaction, nobody was told, and what the user
    /// ran next was saved for good.
    /// </summary>
    [IntegrationFact]
    public async Task Sql_server_querithm_asks_nothing_inside_the_users_transaction()
    {
        await using var o = await OpenAsync("mssql", "CREATE TABLE lg (k VARCHAR(20) PRIMARY KEY, n INT)", "INSERT INTO lg VALUES ('a', 0), ('b', 0)");
        await using var other = await new SqlServerProvider().OpenAsync(Server("mssql").Profile with { DatabaseDefault = Own }, TestHost.MssqlPassword, Own, null, default);
        await o.RunAll("CREATE VIEW changes_names AS SELECT 1 AS a");

        // Longer than the 10 s the question had.
        await o.RunAll("SET XACT_ABORT ON; BEGIN TRAN; INSERT INTO lg VALUES ('in tran', 1)");
        await Exec(other, "BEGIN TRAN; ALTER TABLE dept ADD zz INT");
        var held = Task.Run(async () => { await Task.Delay(11_500); await Exec(other, "ROLLBACK"); });
        var read = (await o.RunAll("SELECT id, title FROM dept WHERE id = 101")).Single();
        await held;
        Assert.Contains("commit or roll back", read.Edit.Reason);
        await o.RunAll("INSERT INTO lg VALUES ('after', 2)");
        await o.RunAll("IF @@TRANCOUNT > 0 ROLLBACK; SET XACT_ABORT OFF");
        Assert.Equal("a 0, b 0", await o.Log());

        // And what is committed is all of it (the row from before the question was lost).
        await o.RunAll("SET XACT_ABORT ON; BEGIN TRAN; INSERT INTO lg VALUES ('in tran', 1)");
        await Exec(other, "BEGIN TRAN; ALTER TABLE dept ADD zz INT");
        held = Task.Run(async () => { await Task.Delay(11_500); await Exec(other, "ROLLBACK"); });
        await o.RunAll("SELECT id, title FROM dept WHERE id = 101");
        await held;
        await o.RunAll("INSERT INTO lg VALUES ('after', 2)");
        await o.RunAll("COMMIT; SET XACT_ABORT OFF");
        Assert.Equal("a 0, after 2, b 0, in tran 1", await o.Log());
        await Exec(o.Connection, "DELETE FROM lg WHERE k NOT IN ('a', 'b')");

        // The deadlock is the user's own statement's, and said.
        await o.RunAll("BEGIN TRAN; UPDATE lg SET n = 1 WHERE k = 'a'");
        await Exec(other, "SET DEADLOCK_PRIORITY HIGH; BEGIN TRAN; ALTER TABLE dept ADD zz INT");
        var wait = Exec(other, "UPDATE lg SET n = 9 WHERE k = 'a'");
        await Task.Delay(500);
        var said = await o.Said("SELECT id, title FROM dept");
        await wait;
        await Exec(other, "ROLLBACK");
        Assert.Contains(said, m => m.Number == 1205);
        Assert.Contains(said, m => m.Message.Contains("has ended on the server", StringComparison.Ordinal));
        await o.RunAll("UPDATE lg SET n = 2 WHERE k = 'b'");
        await o.RunAll("IF @@TRANCOUNT > 0 ROLLBACK");
        Assert.Equal("a 0, b 2", await o.Log()); // as with the plain driver: the transaction was gone, and the user knew

        // An error of the question is raised, where the connection's own setting makes a message of it that nobody would hear.
        await Exec(o.Connection, "SET LOCK_TIMEOUT 300");
        await Exec(other, "BEGIN TRAN; ALTER TABLE dept ADD zz INT");
        var asked = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => new SqlServerProvider().ReadNamesAsync(o.Connection, ["SELECT * FROM dept"], default));
        Assert.Equal(1222, asked.Number);
        Assert.True(((Microsoft.Data.SqlClient.SqlConnection)o.Connection).FireInfoMessageEventOnUserErrors);
        await Exec(other, "ROLLBACK");
        await Exec(o.Connection, "SET LOCK_TIMEOUT -1");

        // Outside one it is asked again, and the table is the one the metadata has.
        var free = (await o.RunAll("SELECT id, title FROM dept")).Single();
        Assert.True(free.Edit.Editable, free.Edit.Reason);
    }

    /// <summary>
    /// Review of 2026-12-17: the question stands before the user's first statement, and on SQL Server it waited for another session's lock
    /// on a name of any later one. The statement that would end the lock (KILL) was never sent, and a lock timeout of the user's was not obeyed.
    /// </summary>
    [IntegrationFact]
    public async Task Sql_server_the_question_waits_a_second_at_most_for_a_lock_and_the_run_goes_on()
    {
        await using var o = await OpenAsync("mssql", "CREATE TABLE lg (k VARCHAR(20) PRIMARY KEY, n INT)", "INSERT INTO lg VALUES ('a', 0)",
            "CREATE SCHEMA s2", "CREATE TABLE s2.dept (id INT PRIMARY KEY, title VARCHAR(50))", "INSERT INTO s2.dept VALUES (101, 's2')");
        await using var other = await new SqlServerProvider().OpenAsync(Server("mssql").Profile with { DatabaseDefault = Own }, TestHost.MssqlPassword, Own, null, default);
        await o.RunAll("CREATE VIEW changes_names AS SELECT 1 AS a");

        await Exec(other, "BEGIN TRAN; ALTER TABLE dbo.dept ADD zz INT"); // held until the run is over
        var said = await o.Said("SET LOCK_TIMEOUT 300\nGO\nINSERT INTO lg VALUES ('first', 1)\nGO\nSELECT id, title FROM dbo.dept\nGO\nSET LOCK_TIMEOUT -1");
        Assert.Equal("a 0, first 1", await o.Log());
        Assert.Contains(said, m => m.Severity == Severity.Warning && m.Message.StartsWith("Before this run Querithm asked the server", StringComparison.Ordinal));
        Assert.Contains(said, m => m.Number == 1222);
        await Exec(other, "ROLLBACK");

        // The second was the question's alone.
        Assert.Equal("-1", (await o.RunAll("INSERT INTO lg VALUES ('timeout', @@LOCK_TIMEOUT); SELECT id, title FROM dbo.dept")) is [{ Edit.Editable: true }] ? (await o.Log()).Split("timeout ")[1] : "read-only");

        // Two tables of one name in a run, each written with its schema: each is itself.
        var both = await o.RunAll("SELECT id, title FROM s2.dept\nGO\nSELECT id, title FROM dbo.dept");
        Assert.All(both, r => Assert.True(r.Edit.Editable, r.Edit.Reason));
    }

    /// <summary>With autocommit off no transaction is open between two runs, and the question would open one: it is not asked.</summary>
    [IntegrationTheory]
    [InlineData("mssql", "SET IMPLICIT_TRANSACTIONS ON", "SET IMPLICIT_TRANSACTIONS OFF")]
    [InlineData("mysql", "SET autocommit = 0", "SET autocommit = 1")]
    [InlineData("mariadb", "SET autocommit = 0", "SET autocommit = 1")]
    [InlineData("tidb", "SET autocommit = 0", "SET autocommit = 1")]
    public async Task Where_a_question_would_open_a_transaction_none_is_asked(string engine, string off, string on)
    {
        await using var o = await OpenAsync(engine);
        var provider = Server(engine).Provider;
        Task<string?> Names() => provider.ReadNamesAsync(o.Connection, ["SELECT * FROM emp"], default);
        Assert.NotEqual(IDbProvider.NamesNotAsked, await Names());
        await Exec(o.Connection, off);
        Assert.Equal(IDbProvider.NamesNotAsked, await Names());
        Assert.Equal(TxState.None, await provider.Transactions.StateAsync(o.Connection, default));
        await Exec(o.Connection, on);
    }

    /// <summary>
    /// Last review: the row count was still another one after a statement that gave a warning (the driver reads the warnings itself as
    /// long as Querithm listens for them), and where a routine or a prepared statement reads it.
    /// </summary>
    [IntegrationTheory]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    public async Task A_row_count_is_the_statements_before_it_also_after_a_warning_and_in_a_routine(string engine)
    {
        var tidb = engine == "tidb"; // it has no routines
        await using var o = await OpenAsync(engine, [.. tidb ? [] : new[] { "CREATE PROCEDURE p_if() BEGIN IF ROW_COUNT() > 0 THEN INSERT INTO lg VALUES ('changed', 1); ELSE INSERT INTO lg VALUES ('nothing', 0); END IF; END" },
            "CREATE TABLE lg (k VARCHAR(20) PRIMARY KEY, n INT)", "CREATE TABLE u (id INT PRIMARY KEY, a INT)", "INSERT INTO u VALUES (1, 1)", "CREATE VIEW v_rc AS SELECT ROW_COUNT() AS n"]);
        const string update = "UPDATE emp SET name = CONCAT(name, '.') WHERE id IN (101, 102); ";
        async Task<string> Both(string sql, bool warns = false)
        {
            await Exec(o.Connection, "DELETE FROM lg");
            var said = await o.Said(sql);
            Assert.DoesNotContain(said, m => m.Severity == Severity.Error);
            var app = await o.Log();
            await Exec(o.Connection, "DELETE FROM lg; DELETE FROM u WHERE id > 1");
            foreach (var one in sql.Split("; ")) await Exec(o.Connection, one);
            Assert.Equal(await o.Log(), app);
            await Exec(o.Connection, "DELETE FROM u WHERE id > 1");
            return app;
        }
        Assert.Equal("ignored 2", await Both("INSERT IGNORE INTO u VALUES (1, 1), (3, 2), (4, 4); INSERT INTO lg VALUES ('ignored', ROW_COUNT())"));
        await Both("DROP TABLE IF EXISTS no_such; INSERT INTO lg VALUES ('dropped', ROW_COUNT())");
        await Both("PREPARE p FROM 'INSERT INTO lg SELECT ''prepared'', ROW_COUNT()'; " + update + "EXECUTE p");
        // A view that reads it is not known by the text: right as long as nothing of ours runs in between.
        await Both(update + "INSERT INTO lg SELECT 'view', n FROM v_rc");
        if (!tidb)
        {
            Assert.Equal("changed 1", await Both(update + "CALL p_if()"));
            Assert.Equal("changed 1", await Both("INSERT IGNORE INTO u VALUES (1, 1), (3, 2); CALL p_if()"));
            await Both("DROP TABLE IF EXISTS no_such; GET DIAGNOSTICS @r = ROW_COUNT; INSERT INTO lg VALUES ('got', @r)");
        }
        // The warnings are still shown, each once, where nothing reads the row count after them.
        Assert.Single(await o.Said("DROP TABLE IF EXISTS no_such"), m => m.Message.Contains("no_such", StringComparison.Ordinal));
        Assert.Single(await o.Said("INSERT IGNORE INTO u VALUES (1, 1); SELECT id FROM emp"), m => m.Message.Contains("Duplicate", StringComparison.Ordinal));
        Assert.Single(await o.Said("SELECT 1 / 0"), m => m.Message.Contains("ivision by", StringComparison.Ordinal));
        // MariaDB keeps the list over a statement without a table: it was told a second time.
        foreach (var kept in new[] { "INSERT IGNORE INTO u VALUES (1, 1); SELECT 1; SELECT 2", "INSERT IGNORE INTO u VALUES (1, 1); SET @a = 1; SELECT 1", "INSERT IGNORE INTO u VALUES (1, 1); INSERT INTO lg VALUES ('n', ROW_COUNT()); SELECT 1" })
        {
            var told = await o.Said(kept);
            Assert.True(told.Count(m => m.Message.Contains("Duplicate", StringComparison.Ordinal)) == (kept.Contains("ROW_COUNT") ? 0 : 1), $"{kept}: {string.Join(" | ", told.Select(m => m.Message))}");
            await Exec(o.Connection, "DELETE FROM lg");
        }
        Assert.Equal(2, (await o.Said("SELECT 1 / 0; SELECT 1 / 0")).Count(m => m.Message.Contains("ivision by", StringComparison.Ordinal)));
        // At the start of a run it is not the run before's, which is said.
        await o.RunAll(update);
        Assert.Single(await o.Said("SELECT ROW_COUNT()"), m => m.Message == Querithm.Core.Execution.ExecutionService.EarlierRunText("ROW_COUNT()"));
        if (!tidb)
        {
            await Exec(o.Connection, "CREATE PROCEDURE p_warn() BEGIN SELECT 1; DROP TABLE IF EXISTS no_such; END");
            Assert.Single(await o.Said("CALL p_warn()"), m => m.Message.Contains("no_such", StringComparison.Ordinal));
        }
    }

    const string Family = "pg17 crdb";

    /// <summary>Each was editable and showed another row's value under the key (review of slice 1c, 2026-12-16).</summary>
    public static TheoryData<string, string> Wrong
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var (engines, sql) in new[]
            {
                (Family, "SELECT e.id, d.name FROM emp e LEFT JOIN emp m ON m.id = e.mgr LEFT JOIN LATERAL (SELECT m.name) d ON true"),
                (Family, "SELECT e.id, d.boss FROM emp e JOIN emp m ON m.id = e.mgr CROSS JOIN LATERAL (SELECT m.name AS boss) d"),
                (Family, "SELECT e.id, d.name FROM emp e JOIN emp m ON m.id = e.mgr CROSS JOIN LATERAL (SELECT m.name FROM dept LIMIT 1) d"),
                (Family, "SELECT e.id, (last) FROM emp e JOIN (SELECT id AS k, name AS last FROM emp) m ON m.k = e.mgr"),
                (Family, "SELECT e.id, first::varchar(50) FROM emp e JOIN (SELECT id AS k, name AS first FROM emp) m ON m.k = e.mgr"),
                (Family, "SELECT a.id, b.name FROM emp a JOIN (TABLE emp) b ON b.id = a.mgr"),
                (Family, "WITH u AS (UPDATE emp SET mgr = mgr WHERE id > 0 RETURNING id AS k, name) SELECT e.id, u.name FROM emp e JOIN u ON u.k = e.mgr"),
                (Family, "SELECT m.name AS select, e.id FROM emp e JOIN emp m ON m.id = e.mgr"),
                (Family, "UPDATE emp SET mgr = emp.mgr FROM emp m WHERE m.id = emp.mgr RETURNING emp.id, m.name"),
                ("crdb", "SELECT v.id, v.name FROM emp e JOIN dept d ON d.id <> e.id, nv v"),
                ("crdb", "SELECT * FROM nv"),
                ("tidb", "SELECT d.id, d.name FROM (SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr) d"),
                ("tidb", "WITH d AS (SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr) SELECT d.id, d.name FROM d"),
                ("mysql", "SELECT d.id, d.name FROM nv v JOIN LATERAL (SELECT v.id, v.name) d"),
                ("mysql mariadb tidb", "SELECT * FROM nv"),
                ("mysql mariadb tidb", "SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr"),
                ("oracle", "SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr"),
                ("oracle", "SELECT e.id, d.name FROM emp e JOIN emp m ON m.id = e.mgr CROSS APPLY (SELECT m.name FROM dual) d"),
                ("oracle", "SELECT e.id, v.name FROM emp e, nv v WHERE v.id = e.id"),
                ("mssql", "SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr"),
                ("mssql", "SELECT e.id, d.name FROM emp e JOIN emp m ON m.id = e.mgr CROSS APPLY (SELECT m.name) d"),
                ("mssql", "SELECT e.id, name = m.name FROM emp e JOIN dbo.emp m WITH (NOLOCK) ON m.id = e.mgr"),
                ("mssql", "WITH d AS (SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr) SELECT d.id, d.name FROM d"),
                ("mssql", "SELECT * FROM nv"),
                ("mssql", "SELECT e.id, s.name FROM emp e JOIN emp_syn s ON s.id = e.mgr"),
                ("mssql", "SELECT TOP (5) e.id, x.name FROM emp e OUTER APPLY (SELECT TOP (1) z.name FROM emp z WHERE z.id = e.mgr) x"),
                ("mssql", "UPDATE emp SET mgr = mgr OUTPUT inserted.id, deleted.name"),
                ("mssql", "SELECT [a].[id], [b].[name] FROM [emp] [a], [dbo].[emp] [b] WHERE [b].[id] = [a].[mgr]"),
                ("oracle", "SELECT e.id, s.name FROM emp e JOIN emp_syn s ON s.id = e.mgr"),
                ("mysql mariadb tidb", "SELECT d.id, d.name FROM (SELECT id, mgr AS name FROM emp) d"),
                ("mysql mariadb tidb", "SELECT DISTINCT dept.id, dept.title FROM (SELECT id, name AS title FROM emp) dept"),
                (Family, "SELECT x.id, d.name FROM emp x LEFT JOIN LATERAL (SELECT x.name) d ON false"),
            })
                foreach (var engine in engines.Split(' ')) data.Add(engine, sql);
            return data;
        }
    }

    [IntegrationFact]
    public Task Postgres_statements_that_edited_another_row_are_not_editable() => NotWrong("pg17");
    [IntegrationFact]
    public Task Cockroach_statements_that_edited_another_row_are_not_editable() => NotWrong("crdb");
    [IntegrationFact]
    public Task Mysql_statements_that_edited_another_row_are_not_editable() => NotWrong("mysql");
    [IntegrationFact]
    public Task Mariadb_statements_that_edited_another_row_are_not_editable() => NotWrong("mariadb");
    [IntegrationFact]
    public Task Tidb_statements_that_edited_another_row_are_not_editable() => NotWrong("tidb");
    [IntegrationFact]
    public Task Oracle_statements_that_edited_another_row_are_not_editable() => NotWrong("oracle");
    [IntegrationFact]
    public Task Sql_server_statements_that_edited_another_row_are_not_editable() => NotWrong("mssql");

    /// <summary>The other engine facts the checks rest on, in the same open: a view in an earlier schema of the search path.</summary>
    static async Task NotWrong(string engine)
    {
        await using var o = await OpenAsync(engine);
        Assert.All(Wrong.Where(w => (string)w[0] == engine), w =>
        {
            var sql = (string)w[1];
            var v = o.Check.Check(sql);
            Assert.True(v.Ran, $"{sql}: {v.Reason}");
            // Refused, or the column that showed another row's value is locked.
            Assert.True(v.Wrong == null, $"{sql}: {v.Wrong}");
        });
        // What the allow-list is for.
        var one = o.Check.Check("SELECT m.* FROM emp e JOIN emp m ON m.id = e.mgr");
        Assert.True(one is { Editable: true, Wrong: null }, one.Wrong ?? one.Reason);
    }

    /// <summary>
    /// Completion Phase 2 slice 1d: the clauses that take a select-list alias are at least those the server takes it in
    /// (<c>StatementStructure.AliasesIn</c>; the wider answer only keeps a diagnostic silent). Beside it, ODP.NET's names.
    /// </summary>
    [IntegrationTheory]
    [InlineData("pg17", "pg")]
    [InlineData("crdb", "crdb")]
    [InlineData("mysql", "mysql")]
    [InlineData("mariadb", "mysql")]
    [InlineData("tidb", "tidb")]
    [InlineData("oracle", "oracle")]
    public async Task A_clause_never_takes_an_alias_the_structure_says_it_does_not(string engine, string rulesOf)
    {
        await using var o = await OpenAsync(engine);
        var rules = StatementStructureTests.Rules[rulesOf];
        var structure = StatementScope.Read(rules.Tokenize("SELECT 1").Where(t => !t.IsTrivia).ToList(), rules).Structure;
        bool Runs(string sql) => o.Check.Check(sql).Ran;
        foreach (var (clause, sql) in new[]
        {
            (ClauseKind.SelectList, "SELECT id AS q, {0} AS r FROM emp"), (ClauseKind.On, "SELECT a.id AS q FROM emp a JOIN emp b ON b.id = {0}"), (ClauseKind.Where, "SELECT id AS q FROM emp WHERE {0} > 0"),
            (ClauseKind.GroupBy, "SELECT id AS q FROM emp GROUP BY {0}"), (ClauseKind.Having, "SELECT id AS q FROM emp GROUP BY id HAVING {0} > 0"), (ClauseKind.OrderBy, "SELECT id AS q FROM emp ORDER BY {0}"),
        })
        {
            var measured = Runs(string.Format(sql, "q + 1")) ? SelectAliasUse.Anywhere : Runs(string.Format(sql, "q")) ? SelectAliasUse.WholeItem : SelectAliasUse.None;
            output.WriteLine($"{engine} {clause}: {measured}, stated {structure.AliasesIn(clause)}");
            Assert.True(measured <= structure.AliasesIn(clause), $"{engine} {clause}: the server takes {measured}");
        }
        if (engine != "oracle") return;
        // ODP.NET repeats equal names of a join unchanged; the server refuses t.* when USING merged one of t's columns.
        Assert.Equal("ID,ID", o.Check.Names("SELECT e.id, d.id FROM emp e JOIN dept d ON d.id = e.id"));
        Assert.Equal("ID,NAME,MGR,ID,TITLE,HEAD", o.Check.Names("SELECT * FROM emp e JOIN dept d ON d.id = e.id"));
        Assert.Contains("ORA-25154", o.Check.Names("SELECT e.* FROM emp e JOIN dept d USING (id)"));
    }

    [IntegrationFact]
    public async Task Cockroach_a_view_earlier_on_the_search_path_is_never_edited_as_the_table_of_its_name()
    {
        await using var o = await OpenAsync("crdb", "CREATE SCHEMA early", "CREATE VIEW early.dept AS SELECT a.id, b.title, a.head FROM public.dept a JOIN public.dept b ON b.id <> a.id", "SET search_path = early, public");
        Assert.False(o.Check.Check("SELECT id, title FROM dept").Editable);
        Assert.True(o.Check.Check("SELECT id, title FROM public.dept").Editable);
    }
}
