using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Apache.Arrow;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Providers.MySql;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D7 against the pinned TiDB 8.5.8 single server (QUERITHM_IT=1; <c>docker compose -p querithm-fixture -f
/// scripts/bench/docker/compose.yml --profile tidb up -d --wait tidb</c>), registered as the shipped build registers it
/// (exposed since 2026-12-14). Each test owns its tables (prefix per test), so the classes run in parallel.
/// </summary>
public sealed class TiDbIntegrationTests
{
    internal const int Port = 14000;
    internal const string Db = "q_d7_tidb";

    internal sealed class Host : IAsyncDisposable
    {
        public CapturingNotifier Notifier { get; } = new();
        public CapturingFrames Frames { get; } = new();
        public Services Services { get; }
        public RpcServer Rpc { get; }
        public string Dir { get; } = Directory.CreateTempSubdirectory("qtidb-").FullName;

        public Host()
        {
            Services = Services.Create(LocalStore.InMemory(), Frames, Notifier, NullLoggerFactory.Instance,
                new ProviderRegistry(EngineSetup.Providers(Dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "tidb")), Dir);
            Rpc = new RpcServer(Services, () => { });
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            try { Directory.Delete(Dir, true); } catch { /* best effort */ }
        }
    }

    internal static Profile ProfileFor(TlsMode tls = TlsMode.Require, string? database = Db, int port = Port, int commandTimeoutS = 0) => new()
    {
        Id = "", Name = "tidb", Engine = Engine.TiDb, Host = "127.0.0.1", Port = port, Auth = AuthKind.Password, Username = "root",
        TlsMode = tls, DatabaseDefault = database, CommandTimeoutS = commandTimeoutS,
    };

    internal static string Cs(int port = Port, string? database = Db) =>
        $"Server=127.0.0.1;Port={port};User ID=root;Password={TestHost.TiDbPassword};SslMode=Required;Pooling=False" + (database == null ? "" : $";Database={database}");

    internal static async Task ExecAsync(string sql, int port = Port, string? database = Db)
    {
        // The shared test database exists only once a test made it: a fresh container (CI, a restarted fixture) has none,
        // so a test whose first statement runs in it would depend on another class running before it.
        if (database == Db) await ExecAsync($"CREATE DATABASE IF NOT EXISTS {Db}", port, null);
        await using var c = new MySqlConnection(Cs(port, database));
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        // Setup statements, not cancelled: the driver's timeout path would break a TiDB connection (§16 "TiDB cancel").
        cmd.CommandTimeout = 300;
        await cmd.ExecuteNonQueryAsync();
    }

    internal static async Task<object?> ScalarAsync(string sql, int port = Port)
    {
        await ExecAsync($"CREATE DATABASE IF NOT EXISTS {Db}", port, null); // as in ExecAsync
        await using var c = new MySqlConnection(Cs(port));
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    internal static async Task<(Host H, Profile P, string Sid)> OpenAsync(Profile? profile = null, int port = Port)
    {
        // The test database goes on the server the profile names: a cluster profile (14001) must not reach the single
        // server's port (14000), which the CI cluster job does not start (run 48232879749).
        port = profile?.Port ?? port;
        await ExecAsync($"CREATE DATABASE IF NOT EXISTS {Db}", port, null);
        var h = new Host();
        var p = await h.Rpc.ProfileSave(profile ?? ProfileFor(port: port));
        var s = await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestHost.TiDbPassword });
        return (h, p, s.SessionId);
    }

    internal static async Task<(QueryDoneEvent Done, List<RecordBatch> Batches, string Id)> Run(Host h, string sid, string sql, ExecuteOptions? options = null)
    {
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql, Options = options });
        Assert.Null(r.Blocked);
        var done = await h.Notifier.WaitDone(r.ExecutionId!, 60_000);
        return (done, h.Frames.For(r.ExecutionId!).Where(f => f.Kind == 0x02).Select(f => TestHost.ReadBatch(f.Payload)).ToList(), r.ExecutionId!);
    }

    internal static string? Text(RecordBatch b, string col, int row = 0) => b.Column(col) switch
    {
        UInt8Array a => a.GetValue(row)?.ToString(CultureInfo.InvariantCulture),
        Int8Array a => a.GetValue(row)?.ToString(CultureInfo.InvariantCulture),
        UInt16Array a => a.GetValue(row)?.ToString(CultureInfo.InvariantCulture),
        Int16Array a => a.GetValue(row)?.ToString(CultureInfo.InvariantCulture),
        UInt32Array a => a.GetValue(row)?.ToString(CultureInfo.InvariantCulture),
        UInt64Array a => a.GetValue(row)?.ToString(CultureInfo.InvariantCulture),
        _ => MySqlIntegrationTests.Text(b, col, row),
    };

    static Task<TxState> TxOf(Host h, string sid) => h.Rpc.SessionStateGet(new SessionRef { SessionId = sid }).ContinueWith(t => t.Result.TxState);

    /// <summary>The fixture's throwaway certificate (tidb/start.sh mints one per start), read from a TLS handshake.</summary>
    static async Task<string> FixtureCaAsync(string dir)
    {
        X509Certificate2? seen = null;
        await using (var c = new MySqlConnection(Cs()))
        {
            c.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                if (cert != null) seen = new X509Certificate2(cert);
                return true;
            };
            await c.OpenAsync();
        }
        var path = Path.Combine(dir, "tidb-ca.pem");
        await File.WriteAllTextAsync(path, seen!.ExportCertificatePem());
        return path;
    }

    // ------------------------------------------------------------------ product, TLS, refusals

    [IntegrationFact]
    public async Task Connects_as_tidb_with_its_own_capabilities_and_the_reasons_for_what_it_lacks()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        var state = await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid });
        Assert.Equal(("TiDB", "8.5.8"), (state.Product?.Name, state.Product?.Version));
        var caps = await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid });
        Assert.Equal(NamespaceModel.Databases, caps.Namespaces);
        Assert.True(caps.DataEdit.Available && caps.Import.Available && caps.Transactions.Available && caps.ChangeDatabase.Available);
        Assert.True(caps.EstimatedPlan.Available && caps.ActualPlan.Available);
        Assert.True(caps.SchemaCompare.Available && caps.DataCompare.Available);
        Assert.True(caps.Monitor.Available);
        Assert.False(caps.Trace.Available || caps.Debugger.Available);
        Assert.Equal(8, caps.MajorVersion);
        // The system databases TiDB adds are listed as system ones.
        var dbs = await h.Rpc.MetaDatabases(new SessionRef { SessionId = sid });
        Assert.True(dbs.Single(d => d.Name.Equals("METRICS_SCHEMA", StringComparison.OrdinalIgnoreCase)).IsSystem);
        Assert.False(dbs.Single(d => d.Name == Db).IsSystem);
    }

    [IntegrationFact]
    public async Task Tls_is_verified_by_default_and_passes_with_the_servers_ca()
    {
        await using var h = new Host();
        // The fixture's certificate is its own CA: Verify full refuses it until the profile names it.
        var untrusted = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = ProfileFor(TlsMode.Default), Secret = TestHost.TiDbPassword });
        Assert.False(untrusted.Ok);
        var ca = await FixtureCaAsync(h.Dir);
        var verified = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = ProfileFor(TlsMode.Default) with { CaPath = ca }, Secret = TestHost.TiDbPassword });
        Assert.True(verified.Ok, verified.Error);
        // Issued for localhost and 127.0.0.1: a name it was not issued for fails Verify full, Verify CA still passes.
        var otherName = ProfileFor(TlsMode.Default) with { Host = "127.0.0.2", CaPath = ca };
        Assert.False((await h.Rpc.ProfileTest(new ProfileTestParams { Profile = otherName, Secret = TestHost.TiDbPassword })).Ok);
        var require = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = ProfileFor(TlsMode.Require), Secret = TestHost.TiDbPassword });
        Assert.True(require.Ok, require.Error);
        // The session really encrypts.
        var (h2, _, sid) = await OpenAsync(ProfileFor(TlsMode.Default) with { CaPath = ca });
        await using var _ = h2;
        var (done, b, _) = await Run(h2, sid, "SHOW STATUS LIKE 'Ssl_cipher'");
        Assert.Null(done.Error);
        Assert.False(string.IsNullOrEmpty(Text(b.Single(), "Value")));
    }

    [IntegrationFact]
    public async Task A_mysql_server_under_a_tidb_profile_is_refused_with_the_reason()
    {
        await using var h = new Host();
        var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = ProfileFor(database: null, port: MySqlIntegrationTests.Port("mysql")), Secret = TestHost.TiDbPassword });
        Assert.False(r.Ok);
        Assert.Contains("not TiDB", r.Error);
        Assert.Contains("MySQL / MariaDB connection", r.Error);
    }

    [IntegrationFact]
    public async Task A_tidb_server_under_a_mysql_profile_is_refused_with_the_reason()
    {
        await using var h = new Host();
        var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = ProfileFor(database: null) with { Engine = Engine.MySql }, Secret = TestHost.TiDbPassword });
        Assert.False(r.Ok);
        Assert.Equal(MySqlProvider.TiDbUnderMySqlRefusal, r.Error);
    }

    /// <summary>
    /// The refusal above is in the provider's OpenAsync, which every open goes through; Test connection was the only path
    /// tested. A tab's session on the same profile: its first query fails with the reason in the tab, and nothing ran.
    /// </summary>
    [IntegrationFact]
    public async Task A_tidb_server_under_a_mysql_profile_refuses_a_tab_s_query_with_the_reason()
    {
        await using var h = new Host();
        var p = await h.Rpc.ProfileSave(ProfileFor(database: null) with { Engine = Engine.MySql });
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestHost.TiDbPassword })).SessionId;
        string shown;
        try
        {
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT 1" });
            var done = await h.Notifier.WaitDone(r.ExecutionId!, TestTime.Ms(60_000));
            Assert.Equal(ExecState.Failed, done.State);
            Assert.Empty(h.Frames.For(r.ExecutionId!).Where(f => f.Kind == 0x02));
            shown = string.Join("\n", h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == r.ExecutionId).Select(m => m.Message).Append(done.Error?.Message ?? ""));
        }
        catch (QuerithmException ex) { shown = ex.Message; } // refused at the RPC: the tab shows this message as is
        Assert.Contains(MySqlProvider.TiDbUnderMySqlRefusal, shown);
    }

    /// <summary>As on MySQL (<see cref="MySqlDumpIntegrationTests.A_client_command_in_a_statement_stops_it"/>): the client's <c>\!</c> is no token, and nothing behind it runs.</summary>
    [IntegrationFact]
    public async Task A_client_command_in_a_statement_stops_it()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        await ExecAsync("DROP TABLE IF EXISTS zz_client");
        await ExecAsync("CREATE TABLE zz_client (id INT)");
        var (done, _, _) = await Run(h, sid, "SELECT 1 \\! SELECT 'x\n' ; DROP TABLE zz_client; -- '");
        Assert.Equal(ExecState.Failed, done.State);
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync($"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = '{Db}' AND table_name = 'zz_client'")));
        await ExecAsync("DROP TABLE zz_client");
    }

    [IntegrationFact]
    public async Task Stored_routines_triggers_and_events_are_refused_before_they_run_and_none_are_listed()
    {
        var (h, p, sid) = await OpenAsync();
        await using var _ = h;
        foreach (var (sql, why) in new[]
        {
            ("CREATE PROCEDURE r_p() BEGIN SELECT 1; END", "no stored procedures"),
            ("CREATE FUNCTION r_f() RETURNS INT RETURN 1", "no stored functions"),
            ("CREATE TRIGGER r_t BEFORE INSERT ON r_tab FOR EACH ROW SET NEW.id = 1", "no triggers"),
            ("CREATE EVENT r_e ON SCHEDULE EVERY 1 DAY DO SELECT 1", "no event scheduler"),
        })
        {
            var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql }));
            Assert.Equal("refused", ex.Code);
            Assert.Contains(why, ex.Message);
        }
        // What the server itself says without the refusal: it has none of them (8108 / 1064), so the refusal changes nothing.
        var server = await Assert.ThrowsAsync<MySqlException>(() => ExecAsync("CREATE TRIGGER r_t2 BEFORE INSERT ON r_tab FOR EACH ROW SET NEW.id = 1"));
        Assert.Equal(1064, server.Number);
        await Run(h, sid, "DROP TABLE IF EXISTS r_tab; CREATE TABLE r_tab (id INT PRIMARY KEY)");
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = Db, SessionId = sid, Full = true });
        var snap = await WaitSnapshotAsync(h, p, sid, s => s.Objects.Any(o => o.Name == "r_tab"));
        Assert.DoesNotContain(snap.Objects, o => o.Kind is ObjectKind.Proc or ObjectKind.Func or ObjectKind.Trigger);
    }

    internal static async Task<SchemaSnapshot> WaitSnapshotAsync(Host h, Profile p, string sid, Func<SchemaSnapshot, bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        SchemaSnapshot snap;
        do
        {
            await Task.Delay(50);
            snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = Db, SessionId = sid });
        } while (!ready(snap) && DateTime.UtcNow < deadline);
        Assert.True(ready(snap), $"snapshot not ready: {snap.Status} {snap.Error}");
        return snap;
    }

    // ------------------------------------------------------------------ types

    [IntegrationFact]
    public async Task Exact_decimals_unsigned_values_and_time_types_travel_losslessly()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        var (setup, _, _) = await Run(h, sid, """
            DROP TABLE IF EXISTS ty;
            CREATE TABLE ty (id BIGINT UNSIGNED PRIMARY KEY, d DECIMAL(65,30), d2 DECIMAL(10,2), u TINYINT UNSIGNED, s TINYINT, ts TIMESTAMP(6) NULL,
              dt DATETIME(6), da DATE, tm TIME(6), y YEAR, j JSON, b BIT(10), e ENUM('a','b'), st SET('x','y'), bl BLOB, v VARCHAR(10));
            INSERT INTO ty VALUES (18446744073709551615, '12345678901234567890123456789012345.123456789012345678901234567890', -12.34, 255, -128,
              '2026-10-31 12:34:56.123456', '9999-12-31 23:59:59.999999', '1000-01-01', '-838:59:59.000000', 2155, '{"a":[1,2]}', b'1010101010', 'b', 'x,y', 0x00FF, 'naïve');
            """);
        Assert.Null(setup.Error);
        var (done, b, _) = await Run(h, sid, "SELECT * FROM ty");
        Assert.Null(done.Error);
        var row = b.Single();
        Assert.Equal("18446744073709551615", Text(row, "id"));
        Assert.Equal("12345678901234567890123456789012345.123456789012345678901234567890", Text(row, "d"));
        Assert.Equal("-12.34", Text(row, "d2"));
        Assert.Equal(("255", "-128"), (Text(row, "u"), Text(row, "s")));
        Assert.Equal("2026-10-31 12:34:56.123456", Text(row, "ts"));
        Assert.Equal("9999-12-31 23:59:59.999999", Text(row, "dt"));
        Assert.Equal("1000-01-01", Text(row, "da"));
        // TIME travels as signed microseconds (Time64): MySQL's lowest TIME, -838:59:59, exactly.
        Assert.Equal(-((838L * 3600 + 59 * 60 + 59) * 1_000_000), ((Time64Array)row.Column("tm")).GetValue(0));
        Assert.Equal("2155", Text(row, "y"));
        Assert.Equal("naïve", Text(row, "v"));
        Assert.Equal(("b", "x,y"), (Text(row, "e"), Text(row, "st")));
        Assert.Contains("\"a\"", Text(row, "j"));
    }

    // ------------------------------------------------------------------ cancel, timeouts, row limit

    /// <summary>
    /// Item 4 of the D7 follow-ups (§16 "TiDB cancel"): outside a user batch the driver's own cancel would close the tab's
    /// connection and the transaction open on it; Core's DriverToken stops the statement through the provider's KILL first.
    /// </summary>
    [IntegrationFact]
    public async Task Cancelling_an_actual_plan_inside_a_transaction_keeps_the_connection_and_the_transaction()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        await Run(h, sid, "DROP TABLE IF EXISTS t_pc; CREATE TABLE t_pc (id INT PRIMARY KEY)");
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        Assert.Null((await Run(h, sid, "INSERT INTO t_pc VALUES (1)")).Done.Error);
        var spid = (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Spid;
        var r = await h.Rpc.PlanGet(new PlanParams { SessionId = sid, Sql = "SELECT SLEEP(20)", Mode = PlanMode.Actual, ConfirmedRun = true });
        await Task.Delay(800);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        Assert.Equal(ExecState.Cancelled, (await h.Notifier.WaitDone(r.ExecutionId!)).State);
        // The KILL ended it, not the driver's delayed cancel (4 s), which would have closed the connection.
        Assert.True(sw.ElapsedMilliseconds < 3000, $"cancel took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(TxState.Open, await TxOf(h, sid));
        Assert.Equal(spid, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Spid);
        var (inTx, b, _) = await Run(h, sid, "SELECT COUNT(*) AS n FROM t_pc");
        Assert.Null(inTx.Error);
        Assert.Equal("1", Text(b.Single(), "n")); // the transaction's own row is still there
        await h.Rpc.TxRollback(new SessionRef { SessionId = sid });
        Assert.Equal(0L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM t_pc")));
    }

    [IntegrationFact]
    public async Task A_read_on_the_tabs_pinned_connection_stopped_by_its_deadline_keeps_the_transaction()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        await Run(h, sid, "DROP TABLE IF EXISTS t_rc; CREATE TABLE t_rc (id INT PRIMARY KEY)");
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        Assert.Null((await Run(h, sid, "INSERT INTO t_rc VALUES (1)")).Done.Error);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // What a definition, script or row-count read does on the tab's connection, here a read that takes too long.
        await Assert.ThrowsAnyAsync<Exception>(() => h.Services.Objects.OnConnectionAsync(sid, null, async (c, dct) =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT SLEEP(20)";
            return await cmd.ExecuteScalarAsync(dct);
        }, deadline.Token));
        Assert.True(sw.ElapsedMilliseconds < 3500, $"the read ended after {sw.ElapsedMilliseconds} ms");
        Assert.Equal(TxState.Open, await TxOf(h, sid));
        var (inTx, b, _) = await Run(h, sid, "SELECT COUNT(*) AS n FROM t_rc");
        Assert.Null(inTx.Error);
        Assert.Equal("1", Text(b.Single(), "n"));
        await h.Rpc.TxRollback(new SessionRef { SessionId = sid });
    }

    [IntegrationFact]
    public async Task Cancel_kills_the_query_and_the_connection_and_its_transaction_stay()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        await Run(h, sid, "DROP TABLE IF EXISTS c_tx; CREATE TABLE c_tx (id INT PRIMARY KEY)");
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        Assert.Null((await Run(h, sid, "INSERT INTO c_tx VALUES (1)")).Done.Error);
        var spid = (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Spid;

        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT SLEEP(30)" });
        await Task.Delay(400);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"cancel took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(ExecState.Cancelled, done.State);
        // MySqlConnector's own cancel would have broken this connection (its SELECT SLEEP(0) INTO @var cleanup): the
        // transaction, and the same server connection, are still there.
        Assert.Equal(TxState.Open, await TxOf(h, sid));
        Assert.Equal(spid, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Spid);
        var (again, b, _) = await Run(h, sid, "SELECT COUNT(*) AS n FROM c_tx");
        Assert.Null(again.Error);
        Assert.Equal("1", Text(b.Single(), "n"));
        Assert.Equal(TxState.None, (await h.Rpc.TxRollback(new SessionRef { SessionId = sid })).TxState);
        Assert.Equal(0L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM c_tx")));
        Assert.DoesNotContain(h.Notifier.Of<ServerMessage>(), m => m.Message.Contains("__MySqlConnector"));
    }

    /// <summary>Fourth review: a Cancel in the first milliseconds met SHOW WARNINGS or the question about names, and the tab could not even ROLLBACK afterwards.</summary>
    [IntegrationFact]
    public async Task A_cancel_at_any_moment_of_a_short_run_leaves_the_open_transaction_usable()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        await Run(h, sid, "DROP TABLE IF EXISTS c_soon; CREATE TABLE c_soon (id INT PRIMARY KEY); CREATE TEMPORARY TABLE c_soon_t (a INT)");
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        Assert.Null((await Run(h, sid, "INSERT INTO c_soon VALUES (1)")).Done.Error);
        var states = new Dictionary<ExecState, int>();
        for (var i = 0; i < 40; i++)
        {
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = $"SELECT a.id, b.id AS b FROM c_soon a, c_soon b WHERE a.id = {i}" });
            await Task.Delay(i % 20);
            await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
            var done = await h.Notifier.WaitDone(r.ExecutionId!);
            Assert.True(done.State is ExecState.Done or ExecState.Cancelled, $"run {i}: {done.State} {done.Error?.Message}");
            states[done.State] = states.GetValueOrDefault(done.State) + 1;
        }
        Assert.True(states.GetValueOrDefault(ExecState.Cancelled) > 0, "no cancel came in time");
        var (again, b, _) = await Run(h, sid, "SELECT COUNT(*) AS n FROM c_soon");
        Assert.Null(again.Error);
        Assert.Equal("1", Text(b.Single(), "n"));
        Assert.Equal(TxState.None, (await h.Rpc.TxRollback(new SessionRef { SessionId = sid })).TxState);
        Assert.Equal(0L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM c_soon")));
    }

    [IntegrationFact]
    public async Task A_run_queued_behind_a_cancelled_one_is_not_killed_by_its_cancel()
    {
        // Review 2026-12-08: Core reaches the provider's Cancel twice for one Cancel; a second KILL, one handshake later,
        // stopped whatever ran next on the connection. One KILL per command: the queued run completes.
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        for (var i = 0; i < 5; i++)
        {
            var first = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT SLEEP(30)" });
            await Task.Delay(300);
            var queued = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT SLEEP(1) AS s, 42 AS x" });
            await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = first.ExecutionId! });
            Assert.Equal(ExecState.Cancelled, (await h.Notifier.WaitDone(first.ExecutionId!)).State);
            var done = await h.Notifier.WaitDone(queued.ExecutionId!);
            Assert.True(done.State == ExecState.Done, $"round {i}: {done.State} {done.Error?.Message}");
            var b = h.Frames.For(queued.ExecutionId!).Where(f => f.Kind == 0x02).Select(f => TestHost.ReadBatch(f.Payload)).Single();
            Assert.Equal(("0", "42"), (Text(b, "s"), Text(b, "x")));
        }
    }

    [IntegrationFact]
    public async Task Cancel_stops_a_statement_that_computes_and_the_next_run_is_not_hit_by_it()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        const string heavy = "SELECT COUNT(*) AS n FROM information_schema.COLUMNS a, information_schema.COLUMNS b, information_schema.COLUMNS c";
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = heavy });
        await Task.Delay(500);
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!);
        Assert.Equal(ExecState.Cancelled, done.State);
        // A KILL that arrives with nothing running leaves the next statement alone on TiDB (no pending kill).
        var spid = (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Spid!.Value;
        await ExecAsync($"KILL QUERY {spid}");
        var (next, b, _) = await Run(h, sid, "SELECT SLEEP(0.3) AS s, 42 AS x");
        Assert.Null(next.Error);
        Assert.Equal("42", Text(b.Single(), "x"));
    }

    [IntegrationFact]
    public async Task The_command_timeout_stops_a_read_with_tidbs_max_execution_time_and_the_session_stays()
    {
        var (h, _, sid) = await OpenAsync(ProfileFor(commandTimeoutS: 1));
        await using var _ = h;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // A computed read (not information_schema: a stop inside TiDB's memory tables says "context canceled", explained too).
        var (done, _, _) = await Run(h, sid, "SET SESSION cte_max_recursion_depth = 100000000; WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 100000000) SELECT COUNT(*) FROM c");
        Assert.True(sw.ElapsedMilliseconds < 10_000, $"took {sw.ElapsedMilliseconds} ms");
        Assert.NotNull(done.Error);
        Assert.Contains("max_execution_time", done.Error.Message);
        var spid = (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Spid;
        var (next, b, _) = await Run(h, sid, "SELECT @@max_execution_time AS t");
        Assert.Null(next.Error);
        Assert.Equal("1000", Text(b.Single(), "t"));
        Assert.Equal(spid, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Spid);
    }

    [IntegrationFact]
    public async Task A_read_cut_by_the_row_limit_is_stopped_on_the_server()
    {
        var (h, p, sid) = await OpenAsync();
        await using var _ = h;
        await Run(h, sid, "DROP TABLE IF EXISTS rl; CREATE TABLE rl (id INT PRIMARY KEY, pad VARCHAR(100))");
        await ExecAsync("SET SESSION cte_max_recursion_depth = 300000; INSERT INTO rl WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 100000) SELECT n, REPEAT('x', 100) FROM s",
            database: Db);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = Db, SessionId = sid, Full = true });
        await WaitSnapshotAsync(h, p, sid, s => s.Objects.Any(o => o.Name == "rl"));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (done, b, id) = await Run(h, sid, "SELECT * FROM rl", new ExecuteOptions { MaxRows = 1000 });
        Assert.Null(done.Error);
        Assert.Equal(1000, b.Sum(x => x.Length));
        Assert.Contains(h.Notifier.Of<ServerMessage>(), m => m.ExecutionId == id && m.Message.Contains("stopped on the server"));
        var (after, _, _) = await Run(h, sid, "SELECT 1 AS one");
        Assert.Null(after.Error);
    }

    [IntegrationFact]
    public async Task Server_warnings_reach_the_messages_tab_once()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        var (done, _, id) = await Run(h, sid, "SELECT CAST('abc' AS SIGNED) AS n");
        Assert.Null(done.Error);
        Assert.Single(h.Notifier.Of<ServerMessage>(), m => m.ExecutionId == id && m.Severity == Severity.Warning);
    }

    // ------------------------------------------------------------------ transactions and limits

    [IntegrationFact]
    public async Task Transactions_read_their_state_and_ddl_commits_an_open_one()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        await Run(h, sid, "DROP TABLE IF EXISTS t_tx; CREATE TABLE t_tx (id INT PRIMARY KEY)");
        Assert.Equal(TxState.None, await TxOf(h, sid));
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        await Run(h, sid, "INSERT INTO t_tx VALUES (1)");
        Assert.Equal(TxState.Open, await TxOf(h, sid));
        Assert.Equal(0L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM t_tx"))); // not visible outside yet
        await Run(h, sid, "CREATE TABLE t_tx_other (x INT)"); // implicit COMMIT
        Assert.Equal(TxState.None, await TxOf(h, sid));
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM t_tx")));
        await Run(h, sid, "DROP TABLE t_tx_other");
        // A savepoint inside a transaction: back to it keeps the rows before it.
        await Run(h, sid, "START TRANSACTION; INSERT INTO t_tx VALUES (2); SAVEPOINT s1; INSERT INTO t_tx VALUES (3); ROLLBACK TO SAVEPOINT s1; COMMIT;");
        Assert.Equal(2L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM t_tx")));
    }

    [IntegrationFact]
    public async Task A_row_past_the_entry_limit_and_a_transaction_past_the_memory_quota_fail_with_the_reason()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        await Run(h, sid, "DROP TABLE IF EXISTS lim; CREATE TABLE lim (id INT PRIMARY KEY, body LONGTEXT)");
        // One row over txn-entry-size-limit (6 MB): nothing of it is written.
        var (entry, _, _) = await Run(h, sid, "INSERT INTO lim VALUES (1, REPEAT('x', 7 * 1024 * 1024))");
        Assert.Contains("txn-entry-size-limit", entry.Error?.Message);
        Assert.Equal(0L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM lim")));
        // With the default configuration TiDB 8.5 bounds a transaction by the session's memory quota (txn-total-size-limit
        // applies only when set to other than its default): the statement past it fails, the transaction stays open with
        // its earlier rows — the partial outcome the message says — and a rollback leaves nothing.
        // The transaction pins the tab's connection first: a session variable set before it could land on another pooled one.
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        Assert.Null((await Run(h, sid, "SET SESSION tidb_mem_quota_query = 33554432")).Done.Error);
        string? error = null;
        var written = 0;
        for (var i = 0; i < 30 && error == null; i++)
        {
            error = (await Run(h, sid, $"INSERT INTO lim VALUES ({10 + i}, REPEAT('y', 5 * 1024 * 1024))")).Done.Error?.Message;
            if (error == null) written++;
        }
        Assert.NotNull(error);
        Assert.Contains("tidb_mem_quota_query", error);
        Assert.Contains("keeps its earlier changes", error);
        Assert.Equal(TxState.Open, await TxOf(h, sid));
        Assert.True(written > 0);
        Assert.Null((await Run(h, sid, "SET SESSION tidb_mem_quota_query = 1073741824")).Done.Error);
        Assert.Equal(TxState.None, (await h.Rpc.TxRollback(new SessionRef { SessionId = sid })).TxState);
        Assert.Equal(0L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM lim")));
    }

    [IntegrationFact]
    public async Task A_write_conflict_at_commit_rolls_back_and_says_to_run_it_again()
    {
        var (h, _, a) = await OpenAsync();
        await using var _ = h;
        var b = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = (await h.Rpc.ProfileList()).Single().Id, Secret = TestHost.TiDbPassword })).SessionId;
        await Run(h, a, "DROP TABLE IF EXISTS wc; CREATE TABLE wc (id INT PRIMARY KEY, v INT); INSERT INTO wc VALUES (1, 0)");
        // Optimistic transactions: both write the row, the second commit finds the first one's change.
        await Run(h, a, "SET SESSION tidb_txn_mode = 'optimistic'; START TRANSACTION; UPDATE wc SET v = 1 WHERE id = 1");
        await Run(h, b, "SET SESSION tidb_txn_mode = 'optimistic'; START TRANSACTION; UPDATE wc SET v = 2 WHERE id = 1; COMMIT");
        var (commit, _, _) = await Run(h, a, "COMMIT");
        Assert.NotNull(commit.Error);
        Assert.Contains("run it again", commit.Error.Message);
        Assert.Equal(TxState.None, await TxOf(h, a));
        Assert.Equal(2, Convert.ToInt32(await ScalarAsync("SELECT v FROM wc WHERE id = 1")));
    }

    [IntegrationFact]
    public async Task A_lock_wait_timeout_and_a_deadlock_say_what_happened_to_the_transaction()
    {
        var (h, _, a) = await OpenAsync();
        await using var _ = h;
        var b = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = (await h.Rpc.ProfileList()).Single().Id, Secret = TestHost.TiDbPassword })).SessionId;
        await Run(h, a, "DROP TABLE IF EXISTS lk; CREATE TABLE lk (id INT PRIMARY KEY, v INT); INSERT INTO lk VALUES (1, 0), (2, 0)");
        // Pessimistic (the default): b waits on a's row lock past innodb_lock_wait_timeout; b's statement fails, its
        // transaction stays open with its earlier row.
        await Run(h, a, "START TRANSACTION; UPDATE lk SET v = 1 WHERE id = 1");
        await Run(h, b, "SET SESSION innodb_lock_wait_timeout = 1; START TRANSACTION; UPDATE lk SET v = 2 WHERE id = 2");
        var (wait, _, waitId) = await Run(h, b, "UPDATE lk SET v = 2 WHERE id = 1");
        Assert.Contains("innodb_lock_wait_timeout", wait.Error?.Message);
        Assert.True(await TxOf(h, b) == TxState.Open, string.Join(" | ", h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == waitId).Select(m => m.Message)));
        // A deadlock: a now waits on b's row 2 while b waits on a's row 1.
        await Run(h, b, "SET SESSION innodb_lock_wait_timeout = 30");
        var aWaits = h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = a, Sql = "UPDATE lk SET v = 1 WHERE id = 2" });
        var aId = (await aWaits).ExecutionId!;
        await Task.Delay(500);
        var (bRun, _, _) = await Run(h, b, "UPDATE lk SET v = 2 WHERE id = 1");
        var aDone = await h.Notifier.WaitDone(aId, 60_000);
        var loser = bRun.Error != null ? (Sid: b, Error: bRun.Error.Message) : (Sid: a, Error: aDone.Error?.Message);
        Assert.NotNull(loser.Error);
        Assert.Contains("deadlock", loser.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TiDbDeadlockLeavesTransactionOpen ? TxState.Open : TxState.None, await TxOf(h, loser.Sid));
        await Run(h, a, "ROLLBACK");
        await Run(h, b, "ROLLBACK");
    }

    /// <summary>What a deadlock does to the losing transaction on TiDB 8.5 (measured with the test above).</summary>
    internal const bool TiDbDeadlockLeavesTransactionOpen = false;

    // ------------------------------------------------------------------ plans

    [IntegrationFact]
    public async Task Estimated_and_actual_plans_read_tidbs_table_format_and_writes_get_no_actual_plan()
    {
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        await Run(h, sid, """
            DROP TABLE IF EXISTS pa_child; DROP TABLE IF EXISTS pa;
            CREATE TABLE pa (id INT PRIMARY KEY, v INT, KEY ix_v (v)); INSERT INTO pa VALUES (1, 10), (2, 20), (3, 30);
            CREATE TABLE pa_child (id INT PRIMARY KEY, pa_id INT); INSERT INTO pa_child VALUES (1, 1), (2, 1), (3, 2);
            """);
        static IEnumerable<PlanNode> All(PlanNode n) => n.Children.SelectMany(All).Prepend(n);
        var est = await h.Rpc.PlanAsync(h.Notifier, new PlanParams { SessionId = sid, Sql = "SELECT * FROM pa WHERE v = 20", Mode = PlanMode.Estimated });
        Assert.StartsWith("[{\"text\":", est.Raw);
        Assert.Contains(All(est.Tree.Statements.Single().Root!), n => n.ObjectName == "pa");
        Assert.True(est.Tree.Statements.Single().Root!.SubtreeCost > 0);
        var reparsed = await h.Rpc.PlanParse(new PlanParseParams { Engine = Engine.TiDb, Raw = est.Raw! });
        Assert.Equal(All(est.Tree.Statements.Single().Root!).Count(), All(reparsed.Plan.Statements.Single().Root!).Count());

        var act = await h.Rpc.PlanAsync(h.Notifier, new PlanParams
        {
            SessionId = sid, Sql = "SELECT p.v FROM pa p JOIN pa_child c ON c.pa_id = p.id WHERE p.v > 5", Mode = PlanMode.Actual, ConfirmedRun = true,
        });
        var nodes = All(act.Tree.Statements.Single().Root!).ToList();
        Assert.Contains(nodes, n => n.ActualRows is > 0);
        Assert.Contains(nodes, n => n.ElapsedMs is > 0);
        Assert.Contains(nodes, n => n.ObjectName is "p" or "c" or "pa" or "pa_child");

        // A write would run for real (and DDL commits): refused before anything runs.
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Rpc.PlanGet(new PlanParams { SessionId = sid, Sql = "UPDATE pa SET v = 0", Mode = PlanMode.Actual, ConfirmedRun = true }));
        Assert.Contains("only SELECT and TABLE", ex.Message);
        var comment = await Assert.ThrowsAnyAsync<Exception>(() => h.Rpc.PlanGet(new PlanParams { SessionId = sid, Sql = "SELECT 1 /*T! ; DELETE FROM pa */", Mode = PlanMode.Estimated }));
        Assert.Contains("executable comment", comment.Message);
        Assert.Equal(60L, Convert.ToInt64(await ScalarAsync("SELECT SUM(v) FROM pa")));
    }

    // ------------------------------------------------------------------ production guard

    [IntegrationFact]
    public async Task On_production_tidbs_executable_comments_and_batch_dml_need_the_destructive_confirm()
    {
        var (h, _, sid) = await OpenAsync(ProfileFor() with { Environment = EnvironmentKind.Prod });
        await using var _ = h;
        await ExecAsync("DROP TABLE IF EXISTS g_t; CREATE TABLE g_t (id INT PRIMARY KEY); INSERT INTO g_t VALUES (1), (2), (3)");
        foreach (var sql in new[] { "/*T! DELETE FROM g_t */", "/*!99999 DELETE FROM g_t */", "BATCH ON id LIMIT 1 DELETE FROM g_t WHERE id > 0" })
        {
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql, Options = new ExecuteOptions { ConfirmedProd = true } });
            Assert.Equal(GuardReason.Destructive, r.Blocked?.Reason);
        }
        Assert.Equal(3L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM g_t")));
        // Confirmed, the BATCH runs (TiDB commits it in pieces) — what the guard said it would do.
        var ok = await h.Rpc.QueryExecute(new QueryExecuteParams
        {
            SessionId = sid, Sql = "BATCH ON id LIMIT 1 DELETE FROM g_t WHERE id > 1", Options = new ExecuteOptions { ConfirmedProd = true, ConfirmedDestructive = true },
        });
        Assert.Null((await h.Notifier.WaitDone(ok.ExecutionId!)).Error);
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM g_t")));
    }

    // ------------------------------------------------------------------ metadata, editing, import

    [IntegrationFact]
    public async Task The_catalog_lists_tables_views_keys_and_markers_follow_ddl()
    {
        var (h, p, sid) = await OpenAsync();
        await using var _ = h;
        await Run(h, sid, """
            DROP VIEW IF EXISTS m_view; DROP TABLE IF EXISTS m_child; DROP TABLE IF EXISTS m_parent; DROP TABLE IF EXISTS m_rand; DROP SEQUENCE IF EXISTS m_seq;
            CREATE TABLE m_parent (id INT PRIMARY KEY, name VARCHAR(20) NOT NULL COMMENT 'the name');
            CREATE TABLE m_child (id INT PRIMARY KEY, parent_id INT, CONSTRAINT fk_child FOREIGN KEY (parent_id) REFERENCES m_parent(id));
            CREATE TABLE m_rand (id BIGINT PRIMARY KEY AUTO_RANDOM, v INT);
            CREATE VIEW m_view AS SELECT id FROM m_parent;
            CREATE SEQUENCE m_seq;
            """);
        var meta = (MySqlMetadata)new TiDbProvider().Metadata;
        await using var c = (MySqlConnection)await new TiDbProvider().OpenAsync(ProfileFor(), TestHost.TiDbPassword, Db, null, default);
        var stamps = await meta.GetStampsAsync(c, default);
        var child = stamps.Single(s => s.Name == "m_child");
        Assert.Equal(ObjectKind.Table, child.Kind);
        Assert.Equal(ObjectKind.View, stamps.Single(s => s.Name == "m_view").Kind);
        Assert.DoesNotContain(stamps, s => s.Name == "m_seq"); // sequences are not listed yet (as on MariaDB)
        Assert.Null(child.NoRollbackEngine);
        var details = await meta.GetDetailsAsync(c, stamps.Select(s => s.Id).ToList(), default);
        Assert.Contains(details.Indexes, i => i.ObjectId == child.Id && i.Primary);
        // The stamp read taught the metadata each table's name, so the detail reads ask for the wanted tables only; a
        // metadata that never read stamps reads the whole database. Both give the same rows.
        var mine = stamps.Where(s => s.Name.StartsWith("m_")).Select(s => s.Id).ToList();
        var narrowed = await meta.GetDetailsAsync(c, mine, default);
        var whole = await ((MySqlMetadata)new TiDbProvider().Metadata).GetDetailsAsync(c, mine, default);
        static string Shape(Querithm.Contract.Providers.MetadataBundle b) => string.Join("|",
            b.Columns.OrderBy(x => x.ObjectId).ThenBy(x => x.Ordinal).Select(x => $"{x.ObjectId}.{x.Name}:{x.TypeName}:{x.Comment}")
                .Concat(b.Indexes.OrderBy(x => x.ObjectId).ThenBy(x => x.Name).Select(x => $"{x.ObjectId}.{x.Name}"))
                .Concat(b.Fks.OrderBy(x => x.Name).Select(x => $"{x.Parent}>{x.Referenced}")));
        Assert.Equal(Shape(whole), Shape(narrowed));
        Assert.Contains(narrowed.Columns, x => x.Comment == "the name");
        Assert.Contains(details.Fks, f => f.Parent == child.Id && f.Referenced == stamps.Single(s => s.Name == "m_parent").Id);
        static IEnumerable<(long, long)> Mine(IEnumerable<Querithm.Contract.Providers.ObjectStamp> all) => all.Where(s => s.Name.StartsWith("m_")).OrderBy(s => s.Id).Select(s => (s.Id, s.Marker));
        Assert.Equal(Mine(stamps), Mine(await meta.GetStampsAsync(c, default)));
        await Run(h, sid, "ALTER TABLE m_child ADD COLUMN note VARCHAR(10)");
        var after = await meta.GetStampsAsync(c, default);
        Assert.NotEqual(child.Marker, after.Single(s => s.Name == "m_child").Marker);
        Assert.Equal(stamps.Single(s => s.Name == "m_parent").Marker, after.Single(s => s.Name == "m_parent").Marker);
        // The explorer's snapshot and the scripter.
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = Db, SessionId = sid, Full = true });
        var snap = await WaitSnapshotAsync(h, p, sid, s => s.Objects.Any(o => o.Name == "m_rand" && o.Columns != null));
        Assert.Contains(snap.Objects.Single(o => o.Name == "m_parent").Columns!, col => col.Name == "name" && col.Comment == "the name");
        Assert.False(snap.NameRules!.TableNamesCaseSensitive); // lower_case_table_names = 2
        var script = await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = Db, Name = "m_rand", Kind = ObjectKind.Table }, Kind = ScriptKind.Create });
        Assert.Contains("AUTO_RANDOM", script.Sql);
    }

    [IntegrationFact]
    public async Task Grid_edits_round_trip_with_original_value_checks()
    {
        var (h, p, sid) = await OpenAsync();
        await using var _ = h;
        await ExecAsync("""
            DROP TABLE IF EXISTS e_orders;
            CREATE TABLE e_orders (id INT AUTO_INCREMENT PRIMARY KEY, name VARCHAR(40) NOT NULL, qty INT UNSIGNED, price DECIMAL(12,4), shipped DATETIME(3));
            INSERT INTO e_orders (name, qty, price, shipped) VALUES ('one', 1, 1.5, '2026-01-02 03:04:05.120'), ('two', 2, 2.0, NULL);
            """);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = Db, SessionId = sid, Full = true });
        await WaitSnapshotAsync(h, p, sid, s => s.Objects.Any(o => o.Name == "e_orders" && o.Columns != null));
        var (done, _, exec) = await Run(h, sid, "SELECT id, name, qty, price, shipped FROM e_orders ORDER BY id");
        Assert.Null(done.Error);
        var edit = h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == exec).Edit!;
        Assert.True(edit.Editable, edit.Reason);
        Assert.Equal(["id"], edit.KeyColumns);
        static GridValue V(string? t) => t == null ? new GridValue { IsNull = true } : new GridValue { Text = t };
        var r = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("1")], Original = new() { ["qty"] = V("1") }, Changes = new() { ["qty"] = V("7") } }],
            Inserts = [new GridRowInsert { TempIndex = 0, Values = new() { ["name"] = V("three"), ["qty"] = V("3"), ["price"] = V("3.25") } }],
            Deletes = [new GridRowDelete { RowIndex = 1, Key = [V("2")], Original = new() { ["name"] = V("two") } }],
        });
        Assert.True(r.Ok, r.Error);
        Assert.Equal(7, Convert.ToInt32(await ScalarAsync("SELECT qty FROM e_orders WHERE id = 1")));
        Assert.Equal(2L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM e_orders")));
        Assert.Equal("3.2500", Convert.ToString(await ScalarAsync("SELECT price FROM e_orders WHERE name = 'three'"), CultureInfo.InvariantCulture));
        // Someone else changed the row since it was read: the update matches nothing and is reported as a conflict.
        await ExecAsync("UPDATE e_orders SET qty = 9 WHERE id = 1");
        var conflict = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("1")], Original = new() { ["qty"] = V("7") }, Changes = new() { ["qty"] = V("8") } }],
        });
        Assert.False(conflict.Ok);
        Assert.Equal(9, Convert.ToInt32(await ScalarAsync("SELECT qty FROM e_orders WHERE id = 1")));
    }

    /// <summary>The grid's NULL on an existing row (audit 2026-12-21): IsNull writes SQL NULL in a DATE and an INT column; the text NULL stays text.</summary>
    [IntegrationFact]
    public async Task An_update_to_null_writes_null_in_a_date_and_a_number_column_and_the_text_null_stays_text()
    {
        var (h, p, sid) = await OpenAsync();
        await using var _ = h;
        await ExecAsync("DROP TABLE IF EXISTS e_null; CREATE TABLE e_null (id INT PRIMARY KEY, d DATE, n INT, s VARCHAR(10)); INSERT INTO e_null VALUES (1, '2026-01-02', 5, 'a');");
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = Db, SessionId = sid, Full = true });
        await WaitSnapshotAsync(h, p, sid, s => s.Objects.Any(o => o.Name == "e_null" && o.Columns != null));
        var (done, _, exec) = await Run(h, sid, "SELECT id, d, n, s FROM e_null");
        Assert.Null(done.Error);
        var edit = h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == exec).Edit!;
        Assert.True(edit.Editable, edit.Reason);
        static GridValue V(string? t) => t == null ? new GridValue { IsNull = true } : new GridValue { Text = t };
        var r = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("1")], Changes = new() { ["d"] = V(null), ["n"] = V(null), ["s"] = V("NULL") }, Original = new() { ["d"] = V("2026-01-02"), ["n"] = V("5"), ["s"] = V("a") } }],
        });
        Assert.True(r.Ok, r.Error);
        Assert.Equal(1, r.AppliedUpdates);
        Assert.Equal("11NULL", Convert.ToString(await ScalarAsync("SELECT CONCAT(d IS NULL, n IS NULL, s) FROM e_null WHERE id = 1"), CultureInfo.InvariantCulture));
    }

    [IntegrationFact]
    public async Task A_self_join_shown_by_one_alias_is_editable_and_a_view_over_one_is_not()
    {
        // Completion Phase 2 slice 1c, as MySqlEditImportTests has it.
        var (h, p, sid) = await OpenAsync();
        await using var _ = h;
        await ExecAsync("""
            DROP VIEW IF EXISTS e_next_names; DROP TABLE IF EXISTS e_self;
            CREATE TABLE e_self (id INT PRIMARY KEY, name VARCHAR(40) NOT NULL); INSERT INTO e_self VALUES (1, 'one'), (2, 'two'), (3, 'three');
            CREATE VIEW e_next_names AS SELECT a.id, b.name FROM e_self a JOIN e_self b ON b.id = a.id + 1;
            """);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = Db, SessionId = sid, Full = true });
        await WaitSnapshotAsync(h, p, sid, s => s.Objects.Any(o => o.Name == "e_self" && o.Columns != null) && s.Objects.Any(o => o.Name == "e_next_names"));
        static GridValue V(string t) => new() { Text = t };
        var (_, _, self) = await Run(h, sid, "SELECT b.id, b.name FROM e_self a JOIN e_self b ON b.id = a.id + 1 ORDER BY b.id");
        ResultEditInfo EditOf(string exec) => h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == exec).Edit!;
        Assert.True(EditOf(self).Editable, EditOf(self).Reason);
        var r = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = self,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("2")], Changes = new() { ["name"] = V("zwei") }, Original = new() { ["name"] = V("two") } }],
        });
        Assert.True(r.Ok, r.Error);
        Assert.Equal("one,zwei,three", Convert.ToString(await ScalarAsync("SELECT GROUP_CONCAT(name ORDER BY id) FROM e_self"), CultureInfo.InvariantCulture));
        var (_, _, view) = await Run(h, sid, "SELECT * FROM e_next_names");
        Assert.Equal($"Read-only: {Db}.e_next_names is a view", EditOf(view).Reason);
    }

    [IntegrationFact]
    public async Task A_csv_imports_and_a_failure_leaves_nothing_behind()
    {
        var (h, p, sid) = await OpenAsync();
        await using var _ = h;
        await ExecAsync("DROP TABLE IF EXISTS i_items");
        var dir = Directory.CreateTempSubdirectory("qtidb-import-").FullName;
        try
        {
            var csv = Path.Combine(dir, "items.csv");
            var sb = new StringBuilder("id,name,qty,price\n");
            for (var i = 1; i <= 3000; i++) sb.Append(CultureInfo.InvariantCulture, $"{i},item {i},{i % 50},{i}.25\n");
            await File.WriteAllTextAsync(csv, sb.ToString(), new UTF8Encoding(false));
            var ins = await h.Rpc.ImportInspect(new ImportInspectParams { FileToken = csv, FilePath = csv });
            var target = await h.Rpc.ImportCheckTarget(new ImportTargetParams { SessionId = sid, InspectionId = ins.InspectionId, Schema = Db, Table = "i_items", NewTable = true, PrimaryKey = ["id"] });
            Assert.Null((await Run(h, sid, target.CreateTableSql!)).Done.Error);
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = Db, SessionId = sid, Full = true });
            await WaitSnapshotAsync(h, p, sid, s => s.Objects.Any(o => o.Name == "i_items" && o.Columns != null));
            var run = await h.Rpc.ImportRun(new ImportRunParams { SessionId = sid, InspectionId = ins.InspectionId, FileToken = csv, FilePath = csv, Schema = Db, Table = "i_items" });
            var done = await WaitImportAsync(h, run.JobId!);
            Assert.Null(done.Error);
            Assert.Equal(3000L, done.RowsLoaded);
            Assert.Equal(3000L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM i_items")));
            // The same keys again: one transaction, so not one row of it stays, and the session's transaction is closed.
            var ins2 = await h.Rpc.ImportInspect(new ImportInspectParams { FileToken = csv, FilePath = csv });
            var again = await h.Rpc.ImportRun(new ImportRunParams { SessionId = sid, InspectionId = ins2.InspectionId, FileToken = csv, FilePath = csv, Schema = Db, Table = "i_items" });
            Assert.NotNull((await WaitImportAsync(h, again.JobId!)).Error);
            Assert.Equal(3000L, Convert.ToInt64(await ScalarAsync("SELECT COUNT(*) FROM i_items")));
            Assert.Equal(TxState.None, await TxOf(h, sid));
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
    }

    internal static async Task<ImportProgressEvent> WaitImportAsync(Host h, string jobId)
    {
        for (var i = 0; i < 2400; i++)
        {
            if (h.Notifier.Of<ImportProgressEvent>().FirstOrDefault(e => e.JobId == jobId && e.Done) is { } e) return e;
            await Task.Delay(25);
        }
        throw new TimeoutException("The import did not finish.");
    }
}

/// <summary>
/// Phase D7 through the fixture's SSH bastion (QUERITHM_IT=1): the bastion reaches the server as <c>tidb:4000</c>, TLS is
/// still verified against the real name (the certificate names <c>tidb</c>), and a Cancel's KILL goes through the tunnel too.
/// </summary>
[Collection("ssh")]
public sealed class TiDbSshTests
{
    static SshSettings Bastion()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var key = Path.Combine(d.FullName, "scripts", "bench", "docker", "ssh", "test_ed25519");
            if (File.Exists(key)) return new() { Host = "127.0.0.1", Port = 22220, Username = "querithm", Auth = SshAuthKind.PrivateKey, KeyPath = key };
        }
        throw new FileNotFoundException("test_ed25519");
    }

    [IntegrationFact]
    public async Task Connects_through_the_bastion_with_verified_tls_and_cancel_works_through_the_tunnel()
    {
        await TiDbIntegrationTests.ExecAsync($"CREATE DATABASE IF NOT EXISTS {TiDbIntegrationTests.Db}", database: null);
        await using var h = new TiDbIntegrationTests.Host();
        // The certificate, read directly; through the tunnel the driver dials 127.0.0.1 and still checks the name "tidb".
        X509Certificate2? seen = null;
        await using (var c = new MySqlConnection(TiDbIntegrationTests.Cs()))
        {
            c.RemoteCertificateValidationCallback = (_, cert, _, _) => { if (cert != null) seen = new X509Certificate2(cert); return true; };
            await c.OpenAsync();
        }
        var ca = Path.Combine(h.Dir, "tidb-ca.pem");
        await File.WriteAllTextAsync(ca, seen!.ExportCertificatePem());
        var profile = TiDbIntegrationTests.ProfileFor(TlsMode.Default) with { Name = "tidb via SSH", Host = "tidb", Port = 4000, CaPath = ca, Ssh = Bastion() };
        var p = await h.Rpc.ProfileSave(profile);
        var first = await h.Rpc.ProfileTest(new ProfileTestParams { ProfileId = p.Id, Secret = TestHost.TiDbPassword });
        if (first.UntrustedHostKey is { } key) await h.Rpc.SshTrustHostKey(key);
        var test = await h.Rpc.ProfileTest(new ProfileTestParams { ProfileId = p.Id, Secret = TestHost.TiDbPassword });
        Assert.True(test.Ok, test.Error);
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestHost.TiDbPassword })).SessionId;
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT SLEEP(30)" });
        await Task.Delay(400);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        Assert.Equal(ExecState.Cancelled, (await h.Notifier.WaitDone(r.ExecutionId!)).State);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"cancel took {sw.ElapsedMilliseconds} ms");
        var (done, b, _) = await TiDbIntegrationTests.Run(h, sid, "SELECT 1 AS one");
        Assert.Null(done.Error);
        Assert.Equal("1", TiDbIntegrationTests.Text(b.Single(), "one"));
    }
}
