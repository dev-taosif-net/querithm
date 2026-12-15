using System.Diagnostics;
using Apache.Arrow;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D6: the CockroachDB provider against the pinned single node (TestCockroach). Enable with QUERITHM_IT=1 and the
/// fixture's <c>cockroach</c> profile up. Each test works in a schema of its own.
/// </summary>
[Collection("cockroach")]
public class CockroachDbIntegrationTests
{
    static async Task<(QueryDoneEvent Done, List<RecordBatch> Batches, string Id)> Ok(TestHost h, string sid, string sql)
    {
        var r = await h.RunAsync(sid, sql);
        Assert.True(r.Done.State == ExecState.Done, $"{sql}\n{string.Join("\n", h.Messages(r.ExecutionId))}\n{r.Done.Error?.Message}");
        return (r.Done, r.Batches, r.ExecutionId);
    }

    static async Task<long> Count(TestHost h, string sid, string sql)
    {
        var (_, b, _) = await Ok(h, sid, sql);
        return ((Int64Array)b[0].Column(0)).GetValue(0)!.Value;
    }

    [IntegrationFact]
    public async Task Connects_over_TLS_detects_CockroachDB_and_reports_its_capabilities()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        Assert.Equal(1, await Count(h, sid, "SELECT 1::INT8"));
        var state = await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid });
        Assert.Equal("CockroachDB", state.Product?.Name);
        Assert.StartsWith("26.2.", state.Product?.Version);
        // Read from the crdb_version sign-in parameter (no round trip): the same version version() reports.
        var (_, vb, _) = await Ok(h, sid, "SELECT version()");
        Assert.Equal(CockroachDbProvider.ParseVersion(((StringArray)vb[0].Column(0)).GetString(0)).Version, state.Product?.Version);
        var caps = await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid });
        Assert.Equal((26, "CockroachDB"), (caps.MajorVersion, caps.EngineEdition));
        Assert.True(caps.EstimatedPlan.Available && caps.ActualPlan.Available && caps.Transactions.Available);
        Assert.True(caps.References.Available && caps.DataEdit.Available && caps.Import.Available && caps.SchemaCompare.Available && caps.DataCompare.Available && caps.Monitor.Available);
        var dbs = await h.Rpc.MetaDatabases(new SessionRef { SessionId = sid });
        Assert.Contains(dbs, d => d.Name == "querithm" && !d.IsSystem);
        Assert.Contains(dbs, d => d.Name == "system" && d.IsSystem);
    }

    [IntegrationFact]
    public async Task Verify_full_checks_the_cluster_CA_and_host_name_and_plain_text_is_refused_by_a_secure_cluster()
    {
        await using var h = TestCockroach.NewHost();
        var verified = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = TestCockroach.Profile(tls: TlsMode.VerifyFull, ca: TestCockroach.CaPath), Secret = TestCockroach.Password });
        Assert.True(verified.Ok, verified.Error);
        Assert.StartsWith("CockroachDB 26.2.", verified.ServerVersion);
        // The system's trust store does not hold the fixture's CA: the failure says so, for CockroachDB.
        var untrusted = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = TestCockroach.Profile(tls: TlsMode.VerifyFull), Secret = TestCockroach.Password });
        Assert.False(untrusted.Ok);
        Assert.Equal(Engine.CockroachDb, untrusted.UntrustedCertificate?.Engine);
        Assert.Contains("CockroachDB", untrusted.UntrustedCertificate!.Message);
        // localhost is not in the node certificate (cockroach, 127.0.0.1): the name check refuses it.
        var wrongName = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = TestCockroach.Profile(tls: TlsMode.VerifyFull, ca: TestCockroach.CaPath, host: "localhost"), Secret = TestCockroach.Password });
        Assert.False(wrongName.Ok);
        var plain = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = TestCockroach.Profile(tls: TlsMode.Disable), Secret = TestCockroach.Password });
        Assert.False(plain.Ok);
        var badPassword = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = TestCockroach.Profile(), Secret = "not-the-password" });
        Assert.False(badPassword.Ok);
        Assert.Contains("password", badPassword.Error, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationFact]
    public async Task A_CockroachDB_profile_pointed_at_PostgreSQL_is_refused_with_the_reason()
    {
        await using var h = TestCockroach.NewHost();
        var r = await h.Rpc.ProfileTest(new ProfileTestParams
        {
            Profile = TestCockroach.Profile(host: TestHost.PgHost, port: 54329, user: "postgres", tls: TlsMode.Prefer, database: "postgres"), Secret = TestHost.PgPassword,
        });
        Assert.False(r.Ok);
        Assert.Contains("not CockroachDB", r.Error);
    }

    [IntegrationFact]
    public async Task A_PostgreSQL_profile_pointed_at_CockroachDB_is_refused_with_the_reason()
    {
        await using var h = TestCockroach.NewHost();
        var r = await h.Rpc.ProfileTest(new ProfileTestParams
        {
            Profile = TestCockroach.Profile(tls: TlsMode.VerifyFull, ca: TestCockroach.CaPath) with { Engine = Engine.Pg }, Secret = TestCockroach.Password,
        });
        Assert.False(r.Ok);
        Assert.Equal(PostgresProvider.CockroachDbUnderPostgresRefusal, r.Error);
        // The CockroachDB profile on the same server and the PostgreSQL profile on PostgreSQL still open.
        Assert.True((await h.Rpc.ProfileTest(new ProfileTestParams { Profile = TestCockroach.Profile(tls: TlsMode.VerifyFull, ca: TestCockroach.CaPath), Secret = TestCockroach.Password })).Ok);
        var pg = await h.Rpc.ProfileTest(new ProfileTestParams
        {
            Profile = TestCockroach.Profile(host: TestHost.PgHost, port: 54329, user: "postgres", tls: TlsMode.Prefer, database: "postgres") with { Engine = Engine.Pg }, Secret = TestHost.PgPassword,
        });
        Assert.True(pg.Ok, pg.Error);
    }

    /// <summary>
    /// The refusal above is in the provider's OpenAsync, which every open goes through; Test connection was the only path
    /// tested. A tab's session on the same profile: its first query fails with the reason in the tab, and nothing ran.
    /// </summary>
    [IntegrationFact]
    public async Task A_PostgreSQL_profile_pointed_at_CockroachDB_refuses_a_tab_s_query_with_the_reason()
    {
        await using var h = TestCockroach.NewHost();
        var p = await h.Rpc.ProfileSave(TestCockroach.Profile(tls: TlsMode.VerifyFull, ca: TestCockroach.CaPath) with { Engine = Engine.Pg });
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestCockroach.Password })).SessionId;
        string shown;
        try
        {
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT 1" });
            var done = await h.Notifier.WaitDone(r.ExecutionId!, TestTime.Ms(60_000));
            Assert.Equal(ExecState.Failed, done.State);
            Assert.Empty(h.Frames.For(r.ExecutionId!).Where(f => f.Kind == 0x02));
            shown = string.Join("\n", h.Messages(r.ExecutionId!).Append(done.Error?.Message ?? ""));
        }
        catch (QuerithmException ex) { shown = ex.Message; } // refused at the RPC: the tab shows this message as is
        Assert.Contains(PostgresProvider.CockroachDbUnderPostgresRefusal, shown);
    }

    [IntegrationFact]
    public async Task Values_reach_Arrow_without_loss_decimals_exact_and_INT_as_INT8()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var (_, b, _) = await Ok(h, sid, """
            SELECT 42::INT AS i, 1234567890123.0123456789::DECIMAL(38,10) AS d38, 12345678901234567890123456789012345678901.5::DECIMAL AS wide,
                   'NaN'::DECIMAL AS nan, 'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11'::UUID AS u, ARRAY[1, 2, 3]::INT8[] AS arr,
                   '{"k": [1, 2]}'::JSONB AS j, '1 day 02:03:04.5'::INTERVAL AS iv, '2026-12-08 10:11:12.123456+00'::TIMESTAMPTZ AS ts,
                   b'\x00\xff' AS bytes, true AS flag, 1.5::FLOAT8 AS f, 'Ünïcode ✓'::STRING AS s, NULL::INT8 AS n
            """);
        var row = b[0];
        Assert.Equal(42L, ((Int64Array)row.Column("i")).GetValue(0));
        Assert.Equal(1234567890123.0123456789m, ((Decimal128Array)row.Column("d38")).GetValue(0));
        Assert.Equal("12345678901234567890123456789012345678901.5", ((StringArray)row.Column("wide")).GetString(0));
        Assert.Equal("NaN", ((StringArray)row.Column("nan")).GetString(0));
        Assert.Equal("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11", row.Column("u") is StringArray us ? us.GetString(0) : ((IArrowArray)row.Column("u")).ToString());
        Assert.Equal("{1,2,3}", ((StringArray)row.Column("arr")).GetString(0));
        Assert.Contains("\"k\"", ((StringArray)row.Column("j")).GetString(0));
        Assert.Equal("1 day 02:03:04.5", ((StringArray)row.Column("iv")).GetString(0));
        Assert.Equal("Ünïcode ✓", ((StringArray)row.Column("s")).GetString(0));
        Assert.Null(((Int64Array)row.Column("n")).GetValue(0));
        Assert.True(((BooleanArray)row.Column("flag")).GetValue(0));
        Assert.Equal(1.5, ((DoubleArray)row.Column("f")).GetValue(0));
    }

    [IntegrationFact]
    public async Task Cancel_stops_a_running_statement_on_the_server_and_the_session_runs_the_next_one()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT pg_sleep(60)" });
        await Task.Delay(500);
        var sw = Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        Assert.Equal(ExecState.Cancelled, (await h.Notifier.WaitDone(r.ExecutionId!, 20_000)).State);
        Assert.True(sw.ElapsedMilliseconds < 5_000, $"cancel took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(7, await Count(h, sid, "SELECT 7::INT8"));
    }

    [IntegrationFact]
    public async Task Transactions_roll_back_and_DDL_commits_the_open_one_as_CockroachDB_does()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}");
        await Ok(h, sid, $"CREATE TABLE {s}.t (id INT8 PRIMARY KEY)");
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        await Ok(h, sid, $"INSERT INTO {s}.t VALUES (1)");
        Assert.Equal(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        await h.Rpc.TxRollback(new SessionRef { SessionId = sid });
        Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        Assert.Equal(0, await Count(h, sid, $"SELECT count(*) FROM {s}.t"));

        // autocommit_before_ddl: the open transaction is committed before the DDL, and the session says it is closed.
        await Ok(h, sid, $"BEGIN; INSERT INTO {s}.t VALUES (2)");
        Assert.Equal(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        var (_, _, ddl) = await Ok(h, sid, $"CREATE TABLE {s}.t2 (id INT8 PRIMARY KEY)");
        Assert.Contains(h.Messages(ddl), m => m.Contains("auto-committing", StringComparison.Ordinal));
        Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        Assert.Equal(1, await Count(h, sid, $"SELECT count(*) FROM {s}.t WHERE id = 2"));
        // TRUNCATE commits it too (a schema change on CockroachDB).
        await Ok(h, sid, $"BEGIN; INSERT INTO {s}.t VALUES (3)");
        await Ok(h, sid, $"TRUNCATE {s}.t2");
        Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        Assert.Equal(1, await Count(h, sid, $"SELECT count(*) FROM {s}.t WHERE id = 3"));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task A_serialization_conflict_fails_with_40001_explained_and_nothing_is_run_again()
    {
        await using var h = TestCockroach.NewHost();
        var (_, a) = await TestCockroach.OpenAsync(h);
        var (_, b) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, a, $"CREATE SCHEMA {s}");
        await Ok(h, a, $"CREATE TABLE {s}.acct (id INT8 PRIMARY KEY, v INT8 NOT NULL)");
        await Ok(h, a, $"INSERT INTO {s}.acct VALUES (1, 0), (2, 0)");
        // a reads row 1 in its transaction; b changes it and commits; a then writes row 2 and row 1 from what it read: its
        // write of row 1 lands above b's, its read no longer holds there, and CockroachDB refuses the transaction (the
        // write itself or the COMMIT fails with 40001, by timing).
        await Ok(h, a, $"BEGIN; SELECT v FROM {s}.acct WHERE id = 1");
        await Ok(h, b, $"UPDATE {s}.acct SET v = v + 1 WHERE id = 1");
        var write = await h.RunAsync(a, $"UPDATE {s}.acct SET v = 10 WHERE id = 2; UPDATE {s}.acct SET v = 10 WHERE id = 1");
        var failed = write.Done.State == ExecState.Failed ? write : await h.RunAsync(a, "COMMIT");
        Assert.Equal(ExecState.Failed, failed.Done.State);
        Assert.StartsWith(CockroachDbErrors.RetryExplanation, failed.Done.Error!.Message);
        Assert.Contains("40001", failed.Done.Error.Message);
        if (failed != write) Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = a })).TxState);
        else
        {
            // The failed transaction stays open (aborted) until the user rolls it back, as the explanation says.
            Assert.Equal(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = a })).TxState);
            await h.Rpc.TxRollback(new SessionRef { SessionId = a });
        }
        // Nothing a wrote was kept, and nothing ran it again.
        Assert.Equal(0, await Count(h, b, $"SELECT v FROM {s}.acct WHERE id = 2"));
        Assert.Equal(1, await Count(h, b, $"SELECT v FROM {s}.acct WHERE id = 1"));
        await Ok(h, b, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task A_retry_error_inside_an_open_transaction_leaves_it_open_until_rolled_back_and_is_never_replayed()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}; CREATE TABLE {s}.t (id INT8 PRIMARY KEY)");
        // inject_retry_errors_enabled: every statement in an explicit transaction fails with a retry error (CockroachDB's
        // own switch for testing retry handling).
        await Ok(h, sid, "SET inject_retry_errors_enabled = true");
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        var r = await h.RunAsync(sid, $"INSERT INTO {s}.t VALUES (1)");
        Assert.Equal(ExecState.Failed, r.Done.State);
        Assert.StartsWith(CockroachDbErrors.RetryExplanation, r.Done.Error!.Message);
        Assert.Equal(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        await h.Rpc.TxRollback(new SessionRef { SessionId = sid });
        Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        await Ok(h, sid, "SET inject_retry_errors_enabled = false");
        Assert.Equal(0, await Count(h, sid, $"SELECT count(*) FROM {s}.t"));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task An_ambiguous_result_is_explained_and_the_statements_before_it_ran_once()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}");
        await Ok(h, sid, $"CREATE TABLE {s}.t (id INT8 PRIMARY KEY DEFAULT unique_rowid(), v INT8)");
        // crdb_internal.force_error is CockroachDB's own way to raise a given SQLSTATE (the fixture's admin may unlock it).
        var r = await h.RunAsync(sid, $"SET allow_unsafe_internals = true; INSERT INTO {s}.t (v) VALUES (1); SELECT crdb_internal.force_error('40003', 'result is ambiguous (forced by the test)')");
        Assert.Equal(ExecState.Failed, r.Done.State);
        Assert.StartsWith(CockroachDbErrors.AmbiguousExplanation, r.Done.Error!.Message);
        Assert.Contains("40003", r.Done.Error.Message);
        Assert.Equal(1, await Count(h, sid, $"SELECT count(*) FROM {s}.t"));
        await Ok(h, sid, $"RESET allow_unsafe_internals; DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task The_snapshot_lists_CockroachDB_objects_and_a_change_invalidates_only_the_changed_one()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"""
            CREATE SCHEMA {s};
            CREATE TABLE {s}.parent (id INT8 PRIMARY KEY, name STRING NOT NULL DEFAULT 'x', amt DECIMAL(12,2), UNIQUE (name));
            CREATE TABLE {s}.child (id UUID PRIMARY KEY DEFAULT gen_random_uuid(), pid INT8 REFERENCES {s}.parent (id), INDEX (pid));
            CREATE TABLE {s}.nokey (v INT8);
            CREATE TABLE {s}."MixedCase" ("Id" INT8 PRIMARY KEY, "user" STRING);
            CREATE VIEW {s}.v AS SELECT id, name FROM {s}.parent;
            CREATE SEQUENCE {s}.seq;
            CREATE TYPE {s}.mood AS ENUM ('happy', 'sad');
            CREATE FUNCTION {s}.add_one(x INT8) RETURNS INT8 LANGUAGE SQL AS 'SELECT x + 1';
            CREATE PROCEDURE {s}.noop(x INT8) LANGUAGE SQL AS 'SELECT 1';
            CREATE FUNCTION {s}.tf() RETURNS TRIGGER LANGUAGE PLpgSQL AS $$ BEGIN RETURN NEW; END $$;
            CREATE TRIGGER trg BEFORE INSERT ON {s}.parent FOR EACH ROW EXECUTE FUNCTION {s}.tf();
            COMMENT ON TABLE {s}.parent IS 'the parent';
            COMMENT ON COLUMN {s}.parent.name IS 'its name';
            """);
        async Task<SchemaSnapshot> Refreshed()
        {
            h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = "querithm", Full = true });
            await Task.Delay(100);
            await h.Services.Metadata.WaitAsync(p.Id, "querithm");
            return await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "querithm" });
        }
        var snap = await Refreshed();
        SnapObject Obj(SchemaSnapshot sn, string name) => Assert.Single(sn.Objects, o => o.Schema == s && o.Name == name);
        var parent = Obj(snap, "parent");
        Assert.Equal(ObjectKind.Table, parent.Kind);
        Assert.Equal(["id", "name", "amt"], parent.Columns!.Select(c => c.Name));
        Assert.True(parent.Columns![0].Pk);
        Assert.Equal("numeric(12,2)", parent.Columns[2].Type);
        Assert.Equal("its name", parent.Columns[1].Comment);
        Assert.Equal("the parent", parent.Comment);
        // The implicit rowid key of a table without one is hidden, as SELECT * hides it.
        Assert.Equal(["v"], Obj(snap, "nokey").Columns!.Select(c => c.Name));
        Assert.Equal(["Id", "user"], Obj(snap, "MixedCase").Columns!.Select(c => c.Name));
        Assert.Equal(ObjectKind.View, Obj(snap, "v").Kind);
        Assert.Equal(ObjectKind.Sequence, Obj(snap, "seq").Kind);
        Assert.Equal(["happy", "sad"], Obj(snap, "mood").Members);
        var fn = Obj(snap, "add_one");
        Assert.Equal((ObjectKind.Func, "x"), (fn.Kind, Assert.Single(fn.Params!).Name));
        Assert.Equal(ObjectKind.Proc, Obj(snap, "noop").Kind);
        Assert.Equal(parent.Id, Obj(snap, "trg").ParentObjectId);
        Assert.Contains(snap.Fks, fk => fk.Parent == Obj(snap, "child").Id && fk.Referenced == parent.Id);

        // One query of markers: a column added to parent changes parent's, nothing else's.
        var provider = h.Services.Sessions.Providers.Get(Engine.CockroachDb);
        async Task<Dictionary<long, long>> Stamps()
        {
            await using var c = await provider.OpenAsync(TestCockroach.Profile(), TestCockroach.Password, "querithm", null, CancellationToken.None);
            return (await provider.Metadata.GetStampsAsync(c, CancellationToken.None)).Where(x => x.Schema == s).ToDictionary(x => x.Id, x => x.Marker);
        }
        var before = await Stamps();
        Assert.Equal(before, await Stamps());
        await Ok(h, sid, $"ALTER TABLE {s}.parent ADD COLUMN note STRING");
        var after = await Stamps();
        Assert.NotEqual(before[parent.Id], after[parent.Id]);
        Assert.All(before.Keys.Where(k => k != parent.Id && after.ContainsKey(k)), k => Assert.Equal(before[k], after[k]));
        await Ok(h, sid, $"CREATE OR REPLACE FUNCTION {s}.add_one(x INT8) RETURNS INT8 LANGUAGE SQL AS 'SELECT x + 2'");
        Assert.NotEqual(after[fn.Id], (await Stamps())[fn.Id]);
        Assert.Contains("note", Obj(await Refreshed(), "parent").Columns!.Select(c => c.Name));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task Row_counts_are_the_statistics_estimates_SHOW_TABLES_gives()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"""
            CREATE SCHEMA {s};
            CREATE TABLE {s}."Big T" (id INT8 PRIMARY KEY);
            INSERT INTO {s}."Big T" SELECT generate_series(1, 300);
            CREATE STATISTICS q FROM {s}."Big T";
            CREATE TABLE {s}.fresh (id INT8 PRIMARY KEY);
            CREATE VIEW {s}.v AS SELECT id FROM {s}.fresh;
            """);
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = "querithm", Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, "querithm");
        var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "querithm" });
        long Id(string name) => Assert.Single(snap.Objects, o => o.Schema == s && o.Name == name).Id;
        // The statistics reach SHOW TABLES through the node's statistics cache a moment after CREATE STATISTICS (measured
        // about 1–3 s): wait for them, bounded.
        RowCount[] counts;
        var until = Stopwatch.StartNew();
        do
        {
            counts = await h.Rpc.MetaRowCounts(new RowCountsParams { SessionId = sid, ObjectIds = [Id("Big T"), Id("fresh"), Id("v"), 999_999_999] });
            if (counts.Any(c => c.ObjectId == Id("Big T") && c.Rows == 300)) break;
            await Task.Delay(250);
        } while (until.Elapsed < TimeSpan.FromSeconds(30));
        var big = Assert.Single(counts, c => c.ObjectId == Id("Big T"));
        Assert.Equal((300L, true), (big.Rows, big.Estimated));
        Assert.True(Assert.Single(counts, c => c.ObjectId == Id("fresh")).Estimated);
        Assert.Null(counts.SingleOrDefault(c => c.ObjectId == Id("v"))?.Rows);
        Assert.DoesNotContain(counts, c => c.ObjectId == 999_999_999);
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task Scripts_come_from_SHOW_CREATE_and_routines_from_the_catalog_with_names_quoted()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"""
            CREATE SCHEMA {s};
            CREATE TABLE {s}."User" (id INT8 PRIMARY KEY, email STRING UNIQUE);
            CREATE VIEW {s}.v AS SELECT id FROM {s}."User";
            CREATE FUNCTION {s}.add_one(x INT8) RETURNS INT8 LANGUAGE SQL AS 'SELECT x + 1';
            """);
        async Task<string> Script(string name, ObjectKind kind, ScriptKind sk) =>
            (await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = s, Name = name, Kind = kind }, Kind = sk })).Sql;
        var table = await Script("User", ObjectKind.Table, ScriptKind.Create);
        Assert.Contains("CREATE TABLE", table);
        Assert.Contains("PRIMARY KEY (id ASC)", table);
        Assert.Contains("UNIQUE INDEX", table);
        var drop = await Script("User", ObjectKind.Table, ScriptKind.DropCreate);
        Assert.StartsWith($"DROP TABLE IF EXISTS {s}.\"User\";", drop);
        Assert.Contains("CREATE VIEW", await Script("v", ObjectKind.View, ScriptKind.Create));
        Assert.StartsWith("CREATE OR REPLACE VIEW", (await Script("v", ObjectKind.View, ScriptKind.Alter)).TrimStart());
        var fn = await Script("add_one", ObjectKind.Func, ScriptKind.Alter);
        Assert.Contains("CREATE OR REPLACE FUNCTION", fn);
        Assert.Contains($"SELECT * FROM {s}.\"User\" LIMIT 1000", await Script("User", ObjectKind.Table, ScriptKind.SelectTop));
        // A script runs as it is (the round trip the editor's Modify does).
        await Ok(h, sid, fn);
        // Script as SELECT / CALL (review of D6): every argument, named or not, without PostgreSQL's array_fill (CockroachDB
        // has none) and with an unnamed argument still listed (its unnest yields no rows when one array is NULL).
        await Ok(h, sid, $"CREATE FUNCTION {s}.unnamed(INT8, STRING) RETURNS INT8 LANGUAGE SQL AS 'SELECT $1'; CREATE PROCEDURE {s}.p(a INT8) LANGUAGE SQL AS 'SELECT 1'");
        var call = await Script("unnamed", ObjectKind.Func, ScriptKind.Execute);
        Assert.Contains($"{s}.unnamed(", call);
        Assert.Equal(2, call.Split('\n').Count(l => l.Contains("NULL", StringComparison.Ordinal)));
        Assert.Contains("CALL", await Script("p", ObjectKind.Proc, ScriptKind.Execute));
        // format_type calls STRING(40) "text(44)", which the server does not parse: the script has the type it takes.
        await Ok(h, sid, $"CREATE TYPE {s}.ct AS (a STRING(40), b INT8)");
        var type = await Script("ct", ObjectKind.Type, ScriptKind.Create);
        Assert.Contains("string(40)", type);
        await Ok(h, sid, $"DROP TYPE {s}.ct; {type}");
        // Script as ALTER of a trigger uses CockroachDB's CREATE OR REPLACE TRIGGER.
        await Ok(h, sid, $"CREATE FUNCTION {s}.tf() RETURNS TRIGGER LANGUAGE PLpgSQL AS $$ BEGIN RETURN NEW; END $$; CREATE TRIGGER trg BEFORE INSERT ON {s}.\"User\" FOR EACH ROW EXECUTE FUNCTION {s}.tf()");
        Assert.Contains("CREATE OR REPLACE TRIGGER", await Script("trg", ObjectKind.Trigger, ScriptKind.Alter));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task Text_plans_estimated_and_actual_and_an_actual_plan_s_write_is_rolled_back()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"CREATE SCHEMA {s}; CREATE TABLE {s}.t (id INT8 PRIMARY KEY, v STRING); INSERT INTO {s}.t SELECT g, 'v' || g::STRING FROM generate_series(1, 50) g");
        var est = await h.Rpc.PlanAsync(h.Notifier, new PlanParams { SessionId = sid, Sql = $"SELECT * FROM {s}.t WHERE v = 'v7'", Mode = PlanMode.Estimated });
        var root = Assert.Single(est.Tree.Statements).Root!;
        Assert.Contains(Flatten(root), n => n.Operator == "scan" && n.ObjectName == "t@t_pkey");
        Assert.Null(root.ActualRows);
        Assert.Equal(est.Tree.Statements.Length, PlanParse(h, est.Raw!).Statements.Length);

        var act = await h.Rpc.PlanAsync(h.Notifier, new PlanParams { SessionId = sid, Sql = $"DELETE FROM {s}.t WHERE id > 10", Mode = PlanMode.Actual, ConfirmedRun = true });
        var aroot = Assert.Single(act.Tree.Statements).Root!;
        Assert.NotNull(act.Tree.Statements[0].ElapsedMs);
        Assert.Contains(Flatten(aroot), n => n.ActualRows != null);
        Assert.Equal(50, await Count(h, sid, $"SELECT count(*) FROM {s}.t"));
        Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);

        // Inside the user's open transaction: back to a savepoint, the user's own change and transaction stay.
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        await Ok(h, sid, $"INSERT INTO {s}.t VALUES (100, 'mine')");
        var inTx = await h.Rpc.PlanAsync(h.Notifier, new PlanParams { SessionId = sid, Sql = $"DELETE FROM {s}.t", Mode = PlanMode.Actual, ConfirmedRun = true, ConfirmedDestructive = true });
        Assert.NotNull(inTx.Plan);
        Assert.Equal(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        Assert.Equal(51, await Count(h, sid, $"SELECT count(*) FROM {s}.t"));
        await h.Rpc.TxRollback(new SessionRef { SessionId = sid });
        Assert.Equal(50, await Count(h, sid, $"SELECT count(*) FROM {s}.t"));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    static PlanTree PlanParse(TestHost h, string raw) => h.Rpc.PlanParse(new PlanParseParams { Engine = Engine.CockroachDb, Raw = raw }).GetAwaiter().GetResult().Plan;

    static IEnumerable<PlanNode> Flatten(PlanNode n) => new[] { n }.Concat(n.Children.SelectMany(Flatten));

    [IntegrationFact]
    public async Task A_least_privileged_user_reads_what_it_may_and_a_refused_write_says_why()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h, user: "querithm_ro");
        Assert.Equal(2, await Count(h, sid, "SELECT count(*) FROM public.ro_t"));
        var insert = await h.RunAsync(sid, "INSERT INTO public.ro_t VALUES (3, 'three')");
        Assert.Equal(ExecState.Failed, insert.Done.State);
        Assert.Contains("42501", insert.Done.Error!.Message);
        // CREATE on the database is not granted (the public schema's CREATE is, as on PostgreSQL before 15).
        var ddl = await h.RunAsync(sid, "CREATE SCHEMA q_ro_denied");
        Assert.Equal(ExecState.Failed, ddl.Done.State);
        Assert.Contains("42501", ddl.Done.Error!.Message);
        // The catalog read works for it, and lists what it may see.
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = "querithm", Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, "querithm");
        var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "querithm" });
        Assert.Equal(SnapshotStatus.Fresh, snap.Status);
        Assert.Contains(snap.Objects, o => o.Schema == "public" && o.Name == "ro_t");
    }

    [IntegrationFact]
    public async Task Switching_the_database_in_a_script_is_refused_and_the_tab_s_database_list_switches_it()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "USE defaultdb" }));
        Assert.Equal(("refused", CockroachDbLanguageService()), (ex.Code, ex.Message));
        var changed = await h.Rpc.SessionChangeDatabase(new ChangeDatabaseParams { SessionId = sid, Database = "defaultdb" });
        Assert.Equal("defaultdb", changed.Database);
        var (_, b, _) = await Ok(h, sid, "SELECT current_database()");
        Assert.Equal("defaultdb", ((StringArray)b[0].Column(0)).GetString(0));
    }

    static string CockroachDbLanguageService() => Querithm.Intelligence.PgSql.CockroachDbLanguageService.DatabaseSwitchRefusal;

    [IntegrationFact]
    public async Task A_connection_the_server_ends_is_reported_with_its_lost_transaction_and_the_tab_reconnects()
    {
        await using var h = TestCockroach.NewHost();
        var (_, victim) = await TestCockroach.OpenAsync(h);
        var (_, admin) = await TestCockroach.OpenAsync(h);
        await Ok(h, victim, "BEGIN; SELECT 1");
        var (_, b, _) = await Ok(h, victim, "SHOW session_id");
        var id = ((StringArray)b[0].Column(0)).GetString(0);
        await Ok(h, admin, $"CANCEL SESSION '{id}'");
        var lost = await h.RunAsync(victim, "SELECT 2");
        Assert.Equal(ExecState.Failed, lost.Done.State);
        var state = await h.Rpc.SessionStateGet(new SessionRef { SessionId = victim });
        Assert.NotEqual(TxState.Open, state.TxState);
        Assert.Equal(3, await Count(h, victim, "SELECT 3::INT8"));
    }

    [IntegrationFact]
    public async Task Through_the_SSH_bastion_Verify_full_still_checks_the_cluster_s_own_host_name()
    {
        await using var h = TestCockroach.NewHost();
        var ssh = new SshSettings { Host = "127.0.0.1", Port = 22220, Username = "querithm", Auth = SshAuthKind.Password };
        var profile = TestCockroach.Profile(tls: TlsMode.VerifyFull, ca: TestCockroach.CaPath, host: "cockroach", port: 26257) with { Ssh = ssh };
        var first = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = profile, Secret = TestCockroach.Password, SshSecret = FixtureSecrets.Password("ssh") });
        if (first.UntrustedHostKey is { } key) await h.Rpc.SshTrustHostKey(key);
        var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = profile, Secret = TestCockroach.Password, SshSecret = FixtureSecrets.Password("ssh") });
        Assert.True(r.Ok, r.Error);
        var saved = await h.Rpc.ProfileSave(profile);
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = saved.Id, Secret = TestCockroach.Password, SshSecret = FixtureSecrets.Password("ssh") })).SessionId;
        Assert.Equal(5, await Count(h, sid, "SELECT 5::INT8"));
    }
}
