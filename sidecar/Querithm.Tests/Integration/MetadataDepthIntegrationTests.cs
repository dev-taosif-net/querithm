using Querithm.Contract;

namespace Querithm.Tests.Integration;

/// <summary>
/// Completion audit Phase 1 item 7 (metadata depth) against the PostgreSQL fixture (QUERITHM_IT=1): descriptions of
/// objects and columns, indexes in the snapshot, enums / domains / composite types, extension functions marked as such,
/// and COMMENT ON seen by an incremental refresh.
/// </summary>
[Collection("pg")]
public class PgMetadataDepthIntegrationTests
{
    const string Db = "querithm_depth";

    static async Task Ok(TestHost h, string sid, string sql)
    {
        var (done, _, id) = await h.RunAsync(sid, sql);
        Assert.True(done.State == ExecState.Done, string.Join("\n", h.Messages(id)) + done.Error?.Message + "\n" + sql);
    }

    static async Task<SchemaSnapshot> RefreshAsync(TestHost h, Profile p, bool full)
    {
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = Db, Full = full });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, Db);
        return h.Services.Metadata.Store.Load(p.Id, Db);
    }

    [IntegrationFact]
    public async Task Comments_indexes_types_and_extension_functions_reach_the_snapshot()
    {
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Pg, Db);
        var (p, sid) = await h.OpenPgAsync(Db);
        await Ok(h, sid, """
            DROP TABLE IF EXISTS q_d_orders; DROP TYPE IF EXISTS q_d_status; DROP DOMAIN IF EXISTS q_d_money; DROP TYPE IF EXISTS q_d_pair;
            DROP FUNCTION IF EXISTS q_d_total(int);
            CREATE TYPE q_d_status AS ENUM ('new', 'paid', 'shipped');
            CREATE DOMAIN q_d_money AS numeric(12,2) CHECK (VALUE >= 0);
            CREATE TYPE q_d_pair AS (a int, b text);
            CREATE TABLE q_d_orders (id int PRIMARY KEY, status q_d_status NOT NULL, amount q_d_money);
            CREATE INDEX q_d_orders_status ON q_d_orders (status);
            COMMENT ON TABLE q_d_orders IS 'One row per order';
            COMMENT ON COLUMN q_d_orders.amount IS 'Gross, in the order currency';
            CREATE FUNCTION q_d_total(n int) RETURNS int LANGUAGE sql AS 'SELECT n';
            COMMENT ON FUNCTION q_d_total(int) IS 'Adds nothing';
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            """);
        var snap = await RefreshAsync(h, p, full: true);

        var orders = snap.Objects.Single(o => o.Name == "q_d_orders" && o.Kind == ObjectKind.Table);
        Assert.Equal("One row per order", orders.Comment);
        Assert.Equal("Gross, in the order currency", orders.Columns!.Single(c => c.Name == "amount").Comment);
        Assert.Null(orders.Columns!.Single(c => c.Name == "id").Comment);
        Assert.NotNull(orders.Indexes);
        Assert.True(orders.Indexes![0].IsPrimary, "the primary key comes first");
        Assert.Contains(orders.Indexes, i => i.Name == "q_d_orders_status" && i.Columns.SequenceEqual(["status"]) && !i.IsUnique);

        Assert.Equal("Adds nothing", snap.Objects.Single(o => o.Name == "q_d_total").Comment);

        var status = snap.Objects.Single(o => o.Name == "q_d_status");
        Assert.Equal(ObjectKind.Type, status.Kind);
        Assert.Equal("enum", status.Note);
        Assert.Equal(["new", "paid", "shipped"], status.Members);
        var money = snap.Objects.Single(o => o.Name == "q_d_money");
        Assert.Equal(("domain", "numeric(12,2)"), (money.Note, money.ReturnType));
        var pair = snap.Objects.Single(o => o.Name == "q_d_pair");
        Assert.Equal("composite type", pair.Note);
        Assert.Equal(["a", "b"], pair.Columns!.Select(c => c.Name));
        // A table's own row type is not listed as a type.
        Assert.DoesNotContain(snap.Objects, o => o.Kind == ObjectKind.Type && o.Name == "q_d_orders");

        var similarity = snap.Objects.Where(o => o.Name == "similarity" && o.Kind == ObjectKind.Func).ToList();
        Assert.NotEmpty(similarity);
        Assert.All(similarity, f => Assert.Equal("extension · pg_trgm", f.Note));
    }

    [IntegrationFact]
    public async Task Types_script_as_CREATE_and_DROP_and_a_composite_types_own_comment_is_read()
    {
        // External review 2026-12-03: scripting a type threw "No definition", and COMMENT ON TYPE of a composite was never read.
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Pg, Db);
        var (p, sid) = await h.OpenPgAsync(Db);
        await Ok(h, sid, """
            DROP TABLE IF EXISTS q_d_orders; DROP TYPE IF EXISTS q_r_status; DROP DOMAIN IF EXISTS q_r_money; DROP TYPE IF EXISTS q_r_pair;
            CREATE TYPE q_r_status AS ENUM ('new', 'it''s paid');
            CREATE DOMAIN q_r_money AS numeric(12,2) DEFAULT 0 NOT NULL CONSTRAINT q_r_money_pos CHECK (VALUE >= 0);
            CREATE TYPE q_r_pair AS (a int, "B c" text);
            COMMENT ON TYPE q_r_pair IS 'Two values';
            """);
        var snap = await RefreshAsync(h, p, full: true);
        Assert.Equal("Two values", snap.Objects.Single(o => o.Name == "q_r_pair").Comment);

        async Task<string> Script(string name, ScriptKind kind) =>
            (await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = "public", Name = name, Kind = ObjectKind.Type }, Kind = kind })).Sql;
        var status = await Script("q_r_status", ScriptKind.Create);
        var money = await Script("q_r_money", ScriptKind.Create);
        var pair = await Script("q_r_pair", ScriptKind.Create);
        Assert.Contains("'it''s paid'", status);
        Assert.StartsWith("CREATE DOMAIN public.q_r_money AS numeric(12,2) DEFAULT 0 NOT NULL", money);
        Assert.Contains("CONSTRAINT q_r_money_pos CHECK", money);
        Assert.Contains("\"B c\" text", pair);
        Assert.StartsWith("DROP DOMAIN IF EXISTS public.q_r_money;", await Script("q_r_money", ScriptKind.DropCreate));
        Assert.Equal("DROP TYPE IF EXISTS public.q_r_status;\n", await Script("q_r_status", ScriptKind.Drop));
        await Assert.ThrowsAnyAsync<Exception>(() => Script("q_r_status", ScriptKind.Alter));

        // Each CREATE runs: dropped first, created again from its script.
        await Ok(h, sid, "DROP TYPE q_r_status; DROP DOMAIN q_r_money; DROP TYPE q_r_pair;\n" + status + money + pair);
    }

    [IntegrationFact]
    public async Task A_domain_with_a_NOT_VALID_check_and_a_named_NOT_NULL_scripts_as_it_was()
    {
        // External review 2026-12-03 item 5: the NOT VALID CHECK was copied into CREATE DOMAIN, and a named NOT NULL
        // (PostgreSQL 17+, a pg_constraint row) lost its name.
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Pg, Db);
        var (_, sid) = await h.OpenPgAsync(Db);
        await Ok(h, sid, """
            DROP TABLE IF EXISTS q_v_items; DROP DOMAIN IF EXISTS q_v_qty;
            CREATE DOMAIN q_v_qty AS int CONSTRAINT q_v_qty_required NOT NULL CONSTRAINT q_v_qty_max CHECK (VALUE < 1000);
            CREATE TABLE q_v_items (q q_v_qty);
            INSERT INTO q_v_items VALUES (-5);
            ALTER DOMAIN q_v_qty ADD CONSTRAINT q_v_qty_pos CHECK (VALUE > 0) NOT VALID;
            """);
        async Task<string> One(string query)
        {
            var (done, batches, _) = await h.RunAsync(sid, query);
            Assert.Equal(ExecState.Done, done.State);
            return ((Apache.Arrow.StringArray)batches[0].Column(0)).GetString(0);
        }
        var major = int.Parse(await One("SHOW server_version_num"), System.Globalization.CultureInfo.InvariantCulture) / 10000;

        var sql = (await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = "public", Name = "q_v_qty", Kind = ObjectKind.Type }, Kind = ScriptKind.Create })).Sql;
        var create = sql[..(sql.IndexOf(';') + 1)];
        Assert.StartsWith("CREATE DOMAIN public.q_v_qty AS integer", create);
        Assert.Contains("CONSTRAINT q_v_qty_max CHECK", create);
        Assert.DoesNotContain("NOT VALID", create);
        Assert.DoesNotContain("q_v_qty_pos", create);
        Assert.Contains("ALTER DOMAIN public.q_v_qty ADD CONSTRAINT q_v_qty_pos CHECK ((VALUE > 0)) NOT VALID;", sql);
        if (major >= 17) Assert.Contains("CONSTRAINT q_v_qty_required NOT NULL", create);
        else Assert.Contains(" NOT NULL", create);

        // The script runs (CREATE DOMAIN refuses NOT VALID) and gives the domain back with the same validated flags.
        await Ok(h, sid, "DROP TABLE q_v_items; DROP DOMAIN q_v_qty;\n" + sql);
        Assert.Equal("q_v_qty_max:true,q_v_qty_pos:false",
            await One("SELECT string_agg(conname || ':' || convalidated, ',' ORDER BY conname) FROM pg_constraint WHERE contypid = 'q_v_qty'::regtype AND contype = 'c'"));
        await Ok(h, sid, "DROP DOMAIN q_v_qty;");
    }

    [IntegrationFact]
    public async Task COMMENT_ON_is_seen_by_an_incremental_refresh()
    {
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Pg, Db);
        var (p, sid) = await h.OpenPgAsync(Db);
        await Ok(h, sid, """
            DROP TABLE IF EXISTS q_d_note; CREATE TABLE q_d_note (id int, v text);
            DROP FUNCTION IF EXISTS q_d_note_f(); CREATE FUNCTION q_d_note_f() RETURNS int LANGUAGE sql AS 'SELECT 1';
            """);
        await RefreshAsync(h, p, full: true);

        await Ok(h, sid, "COMMENT ON TABLE q_d_note IS 'first'");
        var snap = await RefreshAsync(h, p, full: false);
        Assert.Equal("first", snap.Objects.Single(o => o.Name == "q_d_note").Comment);

        await Ok(h, sid, "COMMENT ON COLUMN q_d_note.v IS 'the value'");
        snap = await RefreshAsync(h, p, full: false);
        Assert.Equal("the value", snap.Objects.Single(o => o.Name == "q_d_note").Columns!.Single(c => c.Name == "v").Comment);

        await Ok(h, sid, "COMMENT ON FUNCTION q_d_note_f() IS 'one'");
        snap = await RefreshAsync(h, p, full: false);
        Assert.Equal("one", snap.Objects.Single(o => o.Name == "q_d_note_f").Comment);

        await Ok(h, sid, "COMMENT ON TABLE q_d_note IS NULL");
        snap = await RefreshAsync(h, p, full: false);
        Assert.Null(snap.Objects.Single(o => o.Name == "q_d_note").Comment);
    }

    /// <summary>
    /// Completion audit M6: the login's effective search path reaches the snapshot (a database's
    /// <c>ALTER DATABASE … SET search_path</c> here, which a role's setting works like), its own database so no other test
    /// sees it.
    /// </summary>
    [IntegrationFact]
    public async Task The_logins_search_path_reaches_the_snapshot()
    {
        const string db = "querithm_depth_path";
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Pg, db);
        var (_, server) = await h.OpenPgAsync("postgres");
        await Ok(h, server, $"ALTER DATABASE {db} SET search_path = depth_app, public");
        var (_, sid) = await h.OpenPgAsync(db);
        await Ok(h, sid, "CREATE SCHEMA IF NOT EXISTS depth_app; CREATE TABLE IF NOT EXISTS depth_app.t (id int)");
        // A new host: its pool opens connections after the setting and the schema exist. Its tab sets another path for
        // its own session: the profile's stays the login's (review 2026-12-02).
        await using var h2 = new TestHost();
        var (p2, sid2) = await h2.OpenPgAsync(db);
        var (setDone, _, _) = await h2.RunAsync(sid2, "SET search_path = pg_catalog");
        Assert.Equal(ExecState.Done, setDone.State);
        h2.Services.Metadata.Refresh(new RefreshParams { ProfileId = p2.Id, Database = db, Full = true });
        await Task.Delay(100);
        await h2.Services.Metadata.WaitAsync(p2.Id, db);
        Assert.Equal(["depth_app", "public"], h2.Services.Metadata.Store.Load(p2.Id, db).SearchPath);
    }
}
