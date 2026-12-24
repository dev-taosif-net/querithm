using Querithm.Contract;
using Querithm.Intelligence.Cassandra;
using Querithm.Providers.Cassandra;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D8 S5 on the fixture's two servers: what the explorer lists of a keyspace, that the server's own text makes each
/// object again, and what a role without grants still sees. The same rules over a fake node: CassandraMetadataTests.
/// </summary>
public sealed class CassandraMetadataIntegrationTests
{
    public static TheoryData<string> Servers => TestCassandra.Servers;

    /// <summary>A keyspace of the test's own, dropped afterwards.</summary>
    static async Task WithKeyspaceAsync(string version, Func<TestCassandra.Host, string, string, Task> test)
    {
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(await TestCassandra.ProfileAsync(version, null));
        var keyspace = "qcas_it_" + Guid.NewGuid().ToString("N")[..12];
        await h.OkAsync(sid, $"CREATE KEYSPACE {keyspace} WITH replication = {{'class': 'SimpleStrategy', 'replication_factor': 1}}");
        try
        {
            await h.OkAsync(sid, $"USE {keyspace}");
            await test(h, sid, keyspace);
        }
        finally { await h.RunAsync(sid, $"DROP KEYSPACE {keyspace}"); }
    }

    static async Task<SnapObject[]> SnapshotAsync(TestCassandra.Host h, string sid, string keyspace, bool full = true)
    {
        var profile = h.Services.Sessions.All.Single(s => s.Id == sid).Profile.Id;
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profile, Database = keyspace, Full = full });
        await h.Services.Metadata.WaitAsync(profile, keyspace);
        var snapshot = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profile, Database = keyspace });
        Assert.Null(snapshot.Error);
        return snapshot.Objects;
    }

    static ObjectRef Ref(SnapObject o) => new() { Schema = o.Schema, Name = o.Name, Kind = o.Kind, ObjectId = o.Id };

    static async Task<string> ScriptAsync(TestCassandra.Host h, string sid, SnapObject o, ScriptKind kind) =>
        (await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = Ref(o), Kind = kind })).Sql;

    static Task<ObjectDetails> DetailsAsync(TestCassandra.Host h, string sid, SnapObject o) =>
        h.Rpc.MetaObjectDetails(new ObjectDetailsParams { ProfileId = h.Services.Sessions.All.Single(s => s.Id == sid).Profile.Id, Database = o.Schema, ObjectId = o.Id });

    static string Shown(SnapObject o) => $"{o.Kind} {o.Name}({string.Join(", ", (o.Params ?? []).Select(p => $"{p.Name} {p.Type}".Trim()))})"
        + $" {o.ReturnType} | {o.Note} | {string.Join(", ", (o.Columns ?? []).OrderBy(c => c.Ordinal).Select(c => $"{c.Name} {c.Type} {c.KeyRole}{c.KeyPosition}{(c.KeyDescending == true ? " desc" : "")}".Trim()))}";

    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task The_explorer_lists_every_kind_with_its_key_its_indexes_and_its_note(string version)
    {
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(await TestCassandra.ProfileAsync(version));
        var objects = await SnapshotAsync(h, sid, TestCassandra.Keyspace);
        string[] Of(ObjectKind kind) => [.. objects.Where(o => o.Kind == kind).Select(Shown).Order(StringComparer.Ordinal)];

        Assert.Equal(["Func add_to(total bigint, value int) bigint |  | ", "Func add_to(total double, value double) double |  | ", "Func total_of(int) bigint | aggregate | "], Of(ObjectKind.Func));
        Assert.Equal(["addr", "person"], objects.Where(o => o.Kind == ObjectKind.Type).Select(o => o.Name).Order(StringComparer.Ordinal));
        Assert.All(objects.Where(o => o.Kind == ObjectKind.Type), o => Assert.NotEmpty(o.Columns!));
        var view = Assert.Single(objects, o => o.Kind == ObjectKind.View);
        Assert.Equal(("customers_by_city", "materialized view of customers"), (view.Name, view.Note));
        Assert.Equal([("city", KeyRole.Partition, 1, null), ("id", KeyRole.Clustering, 1, true)],
            view.Columns!.Where(c => c.KeyRole != null).OrderBy(c => c.Ordinal).Select(c => (c.Name, c.KeyRole, c.KeyPosition, c.KeyDescending)));

        var readings = objects.Single(o => o.Name == "sensor_readings");
        Assert.Equal(
            [("site", KeyRole.Partition, 1, null), ("day", KeyRole.Partition, 2, null), ("at", KeyRole.Clustering, 1, true), ("sensor", KeyRole.Clustering, 2, false),
             ("opened", KeyRole.Static, null, null), ("site_name", KeyRole.Static, null, null), ("note", null, null, null), ("value", null, null, null)],
            readings.Columns!.OrderBy(c => c.Ordinal).Select(c => (c.Name, c.KeyRole, c.KeyPosition, c.KeyDescending)));

        // The primary key is the only key; an index says what of the column it holds.
        var customers = await DetailsAsync(h, sid, objects.Single(o => o.Name == "customers"));
        Assert.Equal("PRIMARY KEY", Assert.Single(customers.Indexes, i => i.IsPrimary).Name);
        Assert.Equal(4, customers.Indexes.Count(i => !i.IsPrimary));
        Assert.All(customers.Indexes.Where(i => !i.IsPrimary), i => Assert.False(i.IsUnique));
        Assert.Equal(version == "5.0", objects.Any(o => o.Name == "documents"));
        if (version == "5.0") Assert.Equal(3, (await DetailsAsync(h, sid, objects.Single(o => o.Name == "documents"))).Indexes.Count(i => !i.IsPrimary));

        var used = await h.Rpc.MetaDependencies(new DefinitionParams { SessionId = sid, Object = Ref(objects.Single(o => o.Name == "customers")) });
        Assert.Contains(used, d => d.Object.Name == "customers_by_city" && d.Direction == DependencyDirection.UsedBy);
    }

    /// <summary>One of everything, dropped and made again from the scripts: the catalog then says what it said before.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task The_servers_text_makes_every_object_again(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        await h.OkAsync(sid, """
            CREATE TYPE "My Type" ("Zip code" int, street text);
            CREATE TYPE place (at frozen<"My Type">, tags set<text>);
            CREATE TABLE "Orders" (customer uuid, day date, "At" timestamp, seq int, region text STATIC, home frozen<place>, tags set<text>, props map<text, int>, note text,
              PRIMARY KEY ((customer, day), "At", seq)) WITH CLUSTERING ORDER BY ("At" DESC, seq ASC) AND comment = 'one row per order; it''s "quoted"';
            CREATE INDEX note_idx ON "Orders" (note);
            CREATE INDEX tag_idx ON "Orders" (values(tags));
            CREATE INDEX prop_idx ON "Orders" (entries(props));
            CREATE TABLE hits (page text PRIMARY KEY, n counter);
            CREATE MATERIALIZED VIEW by_note AS SELECT customer, day, "At", seq, note FROM "Orders" WHERE note IS NOT NULL AND customer IS NOT NULL AND day IS NOT NULL AND "At" IS NOT NULL AND seq IS NOT NULL
              PRIMARY KEY (note, customer, day, "At", seq) WITH CLUSTERING ORDER BY (customer DESC, day ASC, "At" ASC, seq ASC);
            CREATE FUNCTION "Add"(total bigint, value int) CALLED ON NULL INPUT RETURNS bigint LANGUAGE java AS 'return total + (value == null ? 0 : value); // it''s; CREATE';
            CREATE FUNCTION "Add"(total double, value double) CALLED ON NULL INPUT RETURNS double LANGUAGE java AS $$return total;$$;
            CREATE AGGREGATE total_of(int) SFUNC "Add" STYPE bigint INITCOND 0;
            CREATE FUNCTION avg_state(state tuple<int, bigint>, value int) CALLED ON NULL INPUT RETURNS tuple<int, bigint> LANGUAGE java AS 'return state;';
            CREATE FUNCTION avg_final(state tuple<int, bigint>) CALLED ON NULL INPUT RETURNS double LANGUAGE java AS 'return 0.0;';
            CREATE FUNCTION mixed(tags set<text>, home place, parts map<text, frozen<list<int>>>, zip frozen<tuple<"My Type", int>>) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS 'return 0;';
            CREATE AGGREGATE avg_of(int) SFUNC avg_state STYPE tuple<int, bigint> FINALFUNC avg_final INITCOND (0, 0);
            """);
        var before = await SnapshotAsync(h, sid, keyspace);
        Assert.Equal(12, before.Length); // two types, two tables, a view, five functions, two aggregates
        string[] All(SnapObject[] objects) => [.. objects.Select(Shown).Order(StringComparer.Ordinal)];
        async Task<string[]> Indexes(SnapObject[] objects) =>
            [.. (await DetailsAsync(h, sid, objects.Single(o => o.Name == "Orders"))).Indexes.Select(i => $"{i.Name}({string.Join(",", i.Columns)}) {i.IsPrimary}").Order(StringComparer.Ordinal)];
        var indexes = await Indexes(before);
        Assert.Equal(["PRIMARY KEY(customer,day,At,seq) True", "note_idx(note) False", "prop_idx(entries(props)) False", "tag_idx(values(tags)) False"], indexes);

        // What another object needs is dropped after it, and made before it.
        SnapObject[] order =
        [
            .. before.Where(o => o.Note == "aggregate"), .. before.Where(o => o.Kind == ObjectKind.Func && o.Note == null), before.Single(o => o.Name == "by_note"), before.Single(o => o.Name == "hits"),
            before.Single(o => o.Name == "Orders"), before.Single(o => o.Name == "place"), before.Single(o => o.Name == "My Type"),
        ];
        Assert.Equal(before.Length, order.Length);
        var create = new List<string>();
        foreach (var o in order) create.Add(await ScriptAsync(h, sid, o, ScriptKind.Create));
        foreach (var o in order) await h.OkAsync(sid, await ScriptAsync(h, sid, o, ScriptKind.Drop));
        Assert.Empty(await SnapshotAsync(h, sid, keyspace));
        foreach (var script in Enumerable.Reverse(create)) await h.OkAsync(sid, script);
        var after = await SnapshotAsync(h, sid, keyspace);
        Assert.Equal(All(before), All(after));
        Assert.Equal(indexes, await Indexes(after));

        // DROP and CREATE of the ones nothing else needs, and ALTER, which replaces a function where it is.
        foreach (var o in after.Where(o => o.Name is "total_of" or "avg_of" or "by_note" or "hits")) await h.OkAsync(sid, await ScriptAsync(h, sid, o, ScriptKind.DropCreate));
        foreach (var o in after.Where(o => o.Kind == ObjectKind.Func)) await h.OkAsync(sid, await ScriptAsync(h, sid, o, ScriptKind.Alter));
        Assert.Equal(All(before), All(await SnapshotAsync(h, sid, keyspace, full: false)));
        foreach (var o in after.Where(o => o.Kind is ObjectKind.Table or ObjectKind.View)) Assert.Single((await h.OkAsync(sid, await ScriptAsync(h, sid, o, ScriptKind.SelectTop))).Sets);
        foreach (var o in after.Where(o => o.Kind is ObjectKind.Table or ObjectKind.View or ObjectKind.Type)) await Assert.ThrowsAnyAsync<Exception>(() => ScriptAsync(h, sid, o, ScriptKind.Alter));
    });

    /// <summary>
    /// S10: DESCRIBE writes a function's body between $$ and $$ whatever it holds. Behind a $$ of its own the rest of the body ran as
    /// statements of the user who took "Modify": here a DROP of their table. The script is now one statement, and makes the same function.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_function_whose_body_holds_dollars_is_scripted_as_one_statement(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        string[] bodies = [$"/* $$; DROP TABLE {keyspace}.keep; SELECT $$ it''s */ return v;", "return v; // a$$b", "return v; // ends in $", "/* $$ */ return v;"];
        await h.OkAsync(sid, "CREATE TABLE keep (id int PRIMARY KEY)");
        for (var i = 0; i < bodies.Length; i++)
            await h.OkAsync(sid, $"CREATE FUNCTION f{i}(v int) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS '{bodies[i]}'");
        async Task<string?[]> Bodies() => (await h.OkAsync(sid, $"SELECT body FROM system_schema.functions WHERE keyspace_name = '{keyspace}'")).First(); // in the order of the names
        var before = await Bodies();
        Assert.Equal(bodies.Select(b => b.Replace("''", "'", StringComparison.Ordinal)), before);
        var functions = (await SnapshotAsync(h, sid, keyspace)).Where(o => o.Kind == ObjectKind.Func).ToList();
        Assert.Equal(bodies.Length, functions.Count);
        foreach (var f in functions)
            foreach (var kind in new[] { ScriptKind.Alter, ScriptKind.DropCreate })
            {
                var script = await ScriptAsync(h, sid, f, kind);
                Assert.Equal(kind == ScriptKind.Alter ? 1 : 2, CassandraLanguageService.CountStatements(script));
                await h.OkAsync(sid, script);
            }
        Assert.Equal(before, await Bodies());
        Assert.Contains(await SnapshotAsync(h, sid, keyspace, full: false), o => o.Name == "keep");
    });

    /// <summary>
    /// Every word a name could stumble over, tried on the server: written as Querithm writes it, a type, a function and an aggregate of
    /// that name are always read, and where Querithm quotes a word, a bare one is refused but for the exceptions named below. Nothing
    /// exists, so nothing is dropped.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_type_or_a_function_can_have_any_word_for_a_name(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        string[] words =
        [
            .. ("access aggregate aggregates all ann as ascii between bigint bitstring blob boolean byte called cast cidrs clustering compact complex contains count counter custom datacenters date decimal " +
                "default distinct double duration enum exists filtering finalfunc float frozen function functions group hashed inet initcond input int internals interval json key keys keyspaces language like list " +
                "login macaddr map masked maxwritetime mbean mbeans nologin nosuperuser offset options partition password per permission permissions replace resource returns role roles select_masked sfunc " +
                "smallint static storage stype superuser tables text time timestamp timeuuid tinyint trigger ttl tuple type types unmask unset user users uuid values varchar varint vector writetime").Split(' '),
            "add", "select", "table", "token", "true",
        ];
        async Task<bool> Reads(string cql) => (await h.RunAsync(sid, cql)).Done.State == ExecState.Done;
        List<string> unread = [], quotedForNothing = [];
        foreach (var word in words)
        {
            foreach (var (drop, written) in new[] { ("DROP TYPE IF EXISTS {0}", CqlKeywords.TypeName(word)), ("DROP FUNCTION IF EXISTS {0}(int)", CqlKeywords.RoutineName(word)), ("DROP AGGREGATE IF EXISTS {0}(int)", CqlKeywords.RoutineName(word)) })
            {
                if (!await Reads(string.Format(null, drop, $"{keyspace}.{written}"))) unread.Add(string.Format(null, drop, written));
                if (written != word && await Reads(string.Format(null, drop, $"{keyspace}.{word}"))) quotedForNothing.Add(string.Format(null, drop, word));
            }
        }
        Assert.Empty(unread);
        // TOKEN is reserved everywhere but before a function's arguments. MAXWRITETIME is from 5.0; to 4.1 it is a name like any other.
        string[] token = ["DROP FUNCTION IF EXISTS token(int)", "DROP AGGREGATE IF EXISTS token(int)"];
        Assert.Equal(version == "5.0" ? token : ["DROP TYPE IF EXISTS maxwritetime", "DROP FUNCTION IF EXISTS maxwritetime(int)", "DROP AGGREGATE IF EXISTS maxwritetime(int)", .. token], quotedForNothing);
    });

    /// <summary>An ordinary refresh reads again only what changed: a new index, a comment and a function's body are changes.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_refresh_sees_a_new_index_a_comment_and_a_type_s_new_field(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        await h.OkAsync(sid, "CREATE TYPE addr (street text); CREATE TABLE t (id int PRIMARY KEY, v text); CREATE TABLE other (id int PRIMARY KEY);");
        await SnapshotAsync(h, sid, keyspace);
        await h.OkAsync(sid, "CREATE INDEX v_idx ON t (v); ALTER TABLE other WITH comment = 'said since'; ALTER TYPE addr ADD zip int;");
        var objects = await SnapshotAsync(h, sid, keyspace, full: false);
        Assert.Equal(["PRIMARY KEY", "v_idx"], (await DetailsAsync(h, sid, objects.Single(o => o.Name == "t"))).Indexes.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal("said since", objects.Single(o => o.Name == "other").Comment);
        Assert.Equal(["street", "zip"], objects.Single(o => o.Name == "addr").Columns!.OrderBy(c => c.Ordinal).Select(c => c.Name));
        await h.OkAsync(sid, "DROP INDEX v_idx");
        objects = await SnapshotAsync(h, sid, keyspace, full: false);
        Assert.Equal(["PRIMARY KEY"], (await DetailsAsync(h, sid, objects.Single(o => o.Name == "t"))).Indexes.Select(i => i.Name));
    });

    /// <summary>What the explorer's templates and their reasons say (src/explorer/objectActions.ts) is what the server does.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task The_templates_say_what_the_server_does(string version) => WithKeyspaceAsync(version, async (h, sid, _) =>
    {
        await h.OkAsync(sid, "CREATE TABLE hits (page text PRIMARY KEY, n counter); CREATE TABLE r (site text, at int, name text STATIC, PRIMARY KEY (site, at)); CREATE TABLE t (id int PRIMARY KEY, v text);");
        await h.OkAsync(sid, "UPDATE hits\nSET\n    n = n + 1\nWHERE page = /* text */ 'a';");
        Assert.Equal(["1"], (await h.OkAsync(sid, "SELECT n FROM hits WHERE page = 'a'")).First());
        Assert.Equal(ExecState.Failed, (await h.RunAsync(sid, "INSERT INTO hits (page, n) VALUES ('a', 1)")).Done.State);
        await h.OkAsync(sid, "UPDATE r SET name = 'x' WHERE site = 'a'");
        Assert.Equal(ExecState.Failed, (await h.RunAsync(sid, "UPDATE r SET name = 'x' WHERE site = 'a' AND at = 1")).Done.State);
        await h.OkAsync(sid, "INSERT INTO t (id, v) VALUES (1, 'first'); INSERT INTO t (id, v)\nVALUES (/* id (int) */ 1, /* v (text) */ 'second');\n-- INSERT replaces an existing row with the same primary key.\n");
        Assert.Equal(["second"], (await h.OkAsync(sid, "SELECT v FROM t")).First());
    });

    /// <summary>A role without grants reads the catalog but none of the node's own tables: the explorer works all the same.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task A_read_only_role_sees_the_same_objects_and_their_scripts(string version)
    {
        await using var h = new TestCassandra.Host();
        var admin = await h.OpenAsync(await TestCassandra.ProfileAsync(version));
        var sid = await h.OpenAsync(await TestCassandra.ProfileAsync(version, user: TestCassandra.ReadOnly));
        var objects = await SnapshotAsync(h, sid, TestCassandra.Keyspace);
        Assert.Equal((await SnapshotAsync(h, admin, TestCassandra.Keyspace)).Select(Shown).Order(StringComparer.Ordinal), objects.Select(Shown).Order(StringComparer.Ordinal));
        Assert.Contains((await h.Rpc.MetaDatabases(new SessionRef { SessionId = sid })), d => d.Name == TestCassandra.Keyspace);
        foreach (var o in objects)
        {
            Assert.StartsWith("CREATE ", await ScriptAsync(h, sid, o, ScriptKind.Create));
            Assert.StartsWith("DROP ", await ScriptAsync(h, sid, o, ScriptKind.Drop));
        }
        // The node's own tables are listed too; only their rows are refused, by the server.
        var clients = (await SnapshotAsync(h, sid, "system_views")).Single(o => o.Name == "clients");
        Assert.Equal((ObjectKind.Table, CassandraMetadata.VirtualNote), (clients.Kind, clients.Note));
        Assert.Contains(CassandraScripter.VirtualTable, (await Assert.ThrowsAnyAsync<Exception>(() => ScriptAsync(h, sid, clients, ScriptKind.Drop))).Message);
        var refused = await h.RunAsync(sid, "SELECT * FROM system_views.clients LIMIT 1");
        Assert.Equal(ExecState.Failed, refused.Done.State);
    }
}
