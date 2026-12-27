using Apache.Arrow;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Compare;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D6: schema and data compare on the pinned CockroachDB node (QUERITHM_IT=1, fixture profile <c>cockroach</c>).
/// Two databases compare by their objects (definitions name database.schema.name there), the migration script runs on
/// the target statement by statement and a second compare finds nothing; column families are named as not compared.
/// Data compare merges by key, so every key type the dialect accepts is read back in the server's order and checked
/// against Querithm's comparer, and a sync script makes two tables equal.
/// </summary>
[Collection("cockroach")]
public class CockroachDbCompareTests
{
    static async Task Ok(TestHost h, string sid, string sql)
    {
        var r = await RunLongAsync(h, sid, sql);
        Assert.True(r.Done.State == ExecState.Done, $"{sql}\n{string.Join("\n", h.Messages(r.ExecutionId))}\n{r.Done.Error?.Message}");
    }

    /// <summary>
    /// DDL on CockroachDB waits for its schema-change jobs (a CREATE INDEX … USING HASH, a backfill): a setup or migration
    /// script of several takes longer than TestHost.RunAsync's 30 s on a busy machine.
    /// </summary>
    static async Task<(QueryDoneEvent Done, string ExecutionId)> RunLongAsync(TestHost h, string sid, string sql)
    {
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql });
        return (await h.Notifier.WaitDone(r.ExecutionId!, 300_000), r.ExecutionId!);
    }

    const string Source = """
        CREATE TYPE mood AS ENUM ('happy', 'sad');
        CREATE SEQUENCE seq START WITH 10 INCREMENT BY 5;
        CREATE TABLE customer (id INT8 PRIMARY KEY DEFAULT unique_rowid(), email STRING NOT NULL, score DECIMAL(5,2), m mood, CONSTRAINT customer_email_key UNIQUE (email), CONSTRAINT score_ok CHECK (score >= 0));
        CREATE TABLE orders (id INT8 PRIMARY KEY, customer_id INT8 NOT NULL REFERENCES customer (id), total DECIMAL(12,2), INDEX orders_total_idx (total) WHERE total > 100);
        CREATE INDEX orders_id_hash ON orders (id) USING HASH WITH (bucket_count = 8);
        CREATE TABLE fam (id INT8 PRIMARY KEY, a STRING, b STRING, FAMILY f1 (id, a), FAMILY f2 (b));
        CREATE VIEW v_big AS SELECT id, email FROM customer WHERE score > 10;
        CREATE VIEW v_big2 AS SELECT id FROM v_big;
        CREATE FUNCTION f_double(x INT8) RETURNS INT8 LANGUAGE SQL AS $$ SELECT x + x $$;
        CREATE TABLE nopk (v INT8);
        CREATE TABLE hpk (id INT8 PRIMARY KEY USING HASH WITH (bucket_count = 4), v INT8);
        """;

    const string Target = """
        CREATE TABLE customer (id INT8 PRIMARY KEY DEFAULT unique_rowid(), email STRING, score DECIMAL(5,2));
        CREATE TABLE legacy (id INT8 PRIMARY KEY);
        CREATE VIEW v_big AS SELECT id FROM customer;
        """;

    [IntegrationFact]
    public async Task Two_databases_compare_by_their_objects_and_the_script_makes_them_identical()
    {
        await using var h = TestCockroach.NewHost();
        var (_, admin) = await TestCockroach.OpenAsync(h);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        string src = $"q_cmp_src_{suffix}", tgt = $"q_cmp_tgt_{suffix}";
        await Ok(h, admin, $"CREATE DATABASE {src}; CREATE DATABASE {tgt}");
        try
        {
            var (_, s) = await TestCockroach.OpenAsync(h, database: src);
            var (_, t) = await TestCockroach.OpenAsync(h, database: tgt);
            await Ok(h, s, Source);
            await Ok(h, t, Target);
            Assert.True((await h.Rpc.SessionCapabilities(new SessionRef { SessionId = s })).SchemaCompare.Available);
            async Task<SchemaCompareResult> Compare() => await h.Rpc.SchemaCompareRun(new SchemaCompareParams
            {
                Source = new CompareSide { SessionId = s, Database = src, Schema = "public" }, Target = new CompareSide { SessionId = t, Database = tgt, Schema = "public" },
            });
            var cmp = await Compare();
            Assert.False(cmp.TransactionalDdl);
            CompareItem Item(string name) => cmp.Items.Single(i => i.Name == name);
            Assert.Equal(CompareClass.Different, Item("customer").Class);
            Assert.Equal(CompareClass.SourceOnly, Item("orders").Class);
            Assert.Equal(CompareClass.TargetOnly, Item("legacy").Class);
            Assert.Equal(CompareClass.Different, Item("v_big").Class);
            Assert.Equal(CompareClass.SourceOnly, Item("f_double").Class);
            Assert.Contains(cmp.Notes, n => n.Contains("column families") && n.Contains("fam"));
            // Review of D6: keys on hidden columns (the implicit rowid, a hash-sharded key's shard column) are not columns
            // the script could name.
            Assert.Contains(cmp.Notes, n => n.Contains("hash-sharded primary key") && n.Contains("hpk"));
            Assert.Equal(CompareClass.SourceOnly, Item("nopk").Class);

            var migration = await h.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams { CompareId = cmp.CompareId, Keys = cmp.Items.Select(i => i.Key).ToArray(), IncludeDataLoss = true });
            Assert.False(migration.Transactional);
            Assert.Contains("not one", migration.Sql);
            var code = string.Join("\n", migration.Sql.Split('\n').Where(l => !l.TrimStart().StartsWith("--")));
            Assert.DoesNotContain("BEGIN;", code);
            Assert.DoesNotContain(src, code); // statements name the target's objects, never the source database
            Assert.Contains("USING HASH", code);
            var run = await RunLongAsync(h, t, migration.Sql);
            Assert.True(run.Done.State == ExecState.Done, $"{run.Done.Error?.Message}\n{string.Join("\n", h.Messages(run.ExecutionId))}\n{migration.Sql}");

            var again = await Compare();
            var left = again.Items.Where(i => i.Class != CompareClass.Identical).ToList();
            // The table with column families is created again without them: listed, not compared.
            Assert.True(left.Count == 0, string.Join("\n", left.Select(i => $"{i.Class} {i.Name}: {string.Join("; ", i.Changes)}")) + "\n" + migration.Sql);
        }
        finally
        {
            await Ok(h, admin, $"DROP DATABASE IF EXISTS {src} CASCADE; DROP DATABASE IF EXISTS {tgt} CASCADE");
        }
    }

    /// <summary>OPEN-ITEMS 2026-12-09: a schema saved to a file (its text is checked as untrusted) against a database that has changed: the script brings the saved one back.</summary>
    [IntegrationFact]
    public async Task A_saved_schema_file_compares_with_a_changed_database_and_the_script_restores_it()
    {
        await using var h = TestCockroach.NewHost();
        var (_, admin) = await TestCockroach.OpenAsync(h);
        var db = $"q_cmp_file_{Guid.NewGuid().ToString("N")[..8]}";
        await Ok(h, admin, $"CREATE DATABASE {db}");
        try
        {
            var (_, s) = await TestCockroach.OpenAsync(h, database: db);
            // Without the table with column families: a script does not write them, so it would differ on.
            await Ok(h, s, string.Join('\n', Source.Split('\n').Where(l => !l.Contains("CREATE TABLE fam", StringComparison.Ordinal))));
            var file = await h.Rpc.SchemaCompareExportModel(new SchemaExportParams { SessionId = s, Database = db });
            var path = Path.Combine(h.DataDir, file.FileName);
            await using (var to = File.Create(path))
                for (long offset = 0; ;)
                {
                    var part = await h.Rpc.ExportReadChunk(new ExportChunkParams { Path = file.Path, Offset = offset });
                    await to.WriteAsync(Convert.FromBase64String(part.Data));
                    offset = part.Next;
                    if (part.Done) break;
                }
            async Task<SchemaCompareResult> Compare() => await h.Rpc.SchemaCompareRun(new SchemaCompareParams
            {
                Source = new CompareSide { FileToken = "t", FilePath = path }, Target = new CompareSide { SessionId = s, Database = db },
            });
            Assert.All((await Compare()).Items, i => Assert.True(i.Class == CompareClass.Identical, $"{i.Name}: {string.Join("; ", i.Changes)}"));
            await Ok(h, s, """
                DROP VIEW v_big2; DROP FUNCTION f_double; DROP INDEX orders@orders_total_idx;
                ALTER TABLE customer ADD COLUMN extra STRING; ALTER TABLE orders ALTER COLUMN customer_id DROP NOT NULL;
                CREATE TABLE added (id INT8 PRIMARY KEY);
                """);
            var cmp = await Compare();
            Assert.Null(cmp.MigrationRefusal);
            Assert.Equal(["added", "customer", "f_double", "orders", "v_big2"], cmp.Items.Where(i => i.Class != CompareClass.Identical).Select(i => i.Name).Order());
            var migration = await h.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams { CompareId = cmp.CompareId, Keys = cmp.Items.Select(i => i.Key).ToArray(), IncludeDataLoss = true });
            var run = await RunLongAsync(h, s, migration.Sql);
            Assert.True(run.Done.State == ExecState.Done, $"{run.Done.Error?.Message}\n{string.Join("\n", h.Messages(run.ExecutionId))}\n{migration.Sql}");
            Assert.All((await Compare()).Items, i => Assert.True(i.Class == CompareClass.Identical, $"{i.Name}: {string.Join("; ", i.Changes)}\n{migration.Sql}"));
        }
        finally { await Ok(h, admin, $"DROP DATABASE IF EXISTS {db} CASCADE"); }
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-15 (schema compare leftovers): a UNIQUE constraint over other columns, NOT NULL and NOT VISIBLE on a
    /// computed column, and the type of a column in a hash-sharded key, each as the script writes it.
    /// </summary>
    [IntegrationTheory]
    [InlineData("a INT8, b INT8, CONSTRAINT u UNIQUE (a, b)", "a INT8, b INT8, CONSTRAINT u UNIQUE (a)")]
    [InlineData("a INT8, k INT8 NOT NULL AS (a + 1) STORED", "a INT8, k INT8 AS (a + 1) STORED")]
    [InlineData("a INT8, k INT8 NOT VISIBLE AS (a + 1) STORED", "a INT8, k INT8 AS (a + 1) STORED")]
    [InlineData("h INT8 NOT NULL, INDEX h_idx (h) USING HASH", "h INT4 NOT NULL, INDEX h_idx (h) USING HASH")]
    [InlineData("h INT8 NOT NULL, PRIMARY KEY (h) USING HASH", "h INT4 NOT NULL, PRIMARY KEY (h) USING HASH", "it is part of a hash-sharded primary key")]
    public async Task Changes_CockroachDB_may_word_its_own_way_run(string source, string target, string? refused = null)
    {
        await using var h = TestCockroach.NewHost();
        var (_, admin) = await TestCockroach.OpenAsync(h);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        string src = $"q_cmp_own_src_{suffix}", tgt = $"q_cmp_own_tgt_{suffix}";
        await Ok(h, admin, $"CREATE DATABASE {src}; CREATE DATABASE {tgt}");
        try
        {
            var (_, s) = await TestCockroach.OpenAsync(h, database: src);
            var (_, t) = await TestCockroach.OpenAsync(h, database: tgt);
            string Table(string body) => body.Contains("PRIMARY KEY", StringComparison.Ordinal) ? $"CREATE TABLE t ({body})" : $"CREATE TABLE t (id INT8 PRIMARY KEY, {body})";
            await Ok(h, s, Table(source));
            await Ok(h, t, Table(target));
            async Task<CompareItem> Compare(bool migrate)
            {
                var cmp = await h.Rpc.SchemaCompareRun(new SchemaCompareParams
                {
                    Source = new CompareSide { SessionId = s, Database = src, Schema = "public" }, Target = new CompareSide { SessionId = t, Database = tgt, Schema = "public" },
                });
                var item = cmp.Items.Single(i => i.Name == "t");
                if (!migrate) return item;
                Assert.Equal(CompareClass.Different, item.Class);
                var m = await h.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams { CompareId = cmp.CompareId, Keys = [item.Key], IncludeDataLoss = true });
                if (refused != null)
                {
                    Assert.Contains(refused, Assert.Single(m.Warnings, w => w.Contains("cannot change", StringComparison.Ordinal)));
                    Assert.DoesNotContain("ALTER COLUMN", m.Sql);
                    // The server says the same, whatever the version: the refusal is no stricter than it has to be.
                    Assert.Contains("depends on it", (await RunLongAsync(h, t, "ALTER TABLE public.t ALTER COLUMN h TYPE bigint")).Done.Error?.Message);
                    return item;
                }
                var run = await RunLongAsync(h, t, m.Sql);
                Assert.True(run.Done.State == ExecState.Done, $"{run.Done.Error?.Message}\n{string.Join("\n", h.Messages(run.ExecutionId))}\n{m.Sql}");
                return item;
            }
            await Compare(migrate: true);
            var after = await Compare(migrate: false);
            Assert.True(after.Class == (refused == null ? CompareClass.Identical : CompareClass.Different), string.Join("; ", after.Changes));
        }
        finally
        {
            await Ok(h, admin, $"DROP DATABASE IF EXISTS {src} CASCADE; DROP DATABASE IF EXISTS {tgt} CASCADE");
        }
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: a user's NOT VISIBLE column is compared and created with its marker, and a table with only the
    /// implicit rowid key gets the source's explicit key through ALTER PRIMARY KEY (a lone ADD PRIMARY KEY was refused); the
    /// other direction (explicit key → rowid) leaves the key with the reason. Both ways, then compared again.
    /// </summary>
    [IntegrationFact]
    public async Task Not_visible_columns_and_a_key_from_rowid_compare_and_migrate_both_ways()
    {
        await using var h = TestCockroach.NewHost();
        var (_, admin) = await TestCockroach.OpenAsync(h);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        string keyed = $"q_cmp_key_{suffix}", rowid = $"q_cmp_rowid_{suffix}";
        await Ok(h, admin, $"CREATE DATABASE {keyed}; CREATE DATABASE {rowid}");
        try
        {
            var (_, k) = await TestCockroach.OpenAsync(h, database: keyed);
            var (_, r) = await TestCockroach.OpenAsync(h, database: rowid);
            await Ok(h, k, "CREATE TABLE t (id INT8 NOT NULL PRIMARY KEY, v STRING, secret STRING NOT VISIBLE)");
            await Ok(h, r, "CREATE TABLE t (id INT8 NOT NULL, v STRING)");
            async Task<SchemaCompareResult> Compare(string from, string fromDb, string to, string toDb) => await h.Rpc.SchemaCompareRun(new SchemaCompareParams
            {
                Source = new CompareSide { SessionId = from, Database = fromDb, Schema = "public" }, Target = new CompareSide { SessionId = to, Database = toDb, Schema = "public" },
            });

            // keyed → rowid: the target is rowid-only and lacks the hidden column.
            var cmp = await Compare(k, keyed, r, rowid);
            var t = cmp.Items.Single(i => i.Name == "t");
            Assert.Equal(CompareClass.Different, t.Class);
            Assert.Contains(t.Changes, c => c.Contains("secret") && c.Contains("NOT VISIBLE"));
            var migration = await h.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams { CompareId = cmp.CompareId, Keys = [t.Key], IncludeDataLoss = true });
            Assert.Contains("ALTER PRIMARY KEY USING COLUMNS (\"id\")", migration.Sql);
            Assert.Contains("NOT VISIBLE", migration.Sql);
            var run = await RunLongAsync(h, r, migration.Sql);
            Assert.True(run.Done.State == ExecState.Done, $"{run.Done.Error?.Message}\n{string.Join("\n", h.Messages(run.ExecutionId))}\n{migration.Sql}");
            var again = await Compare(k, keyed, r, rowid);
            Assert.Equal(CompareClass.Identical, again.Items.Single(i => i.Name == "t").Class);

            // rowid → keyed: CockroachDB cannot go back to rowid; the key stays and the script says why.
            await Ok(h, r, "DROP TABLE t; CREATE TABLE t (id INT8 NOT NULL, v STRING, secret STRING NOT VISIBLE)");
            var back = await Compare(r, rowid, k, keyed);
            var tb = back.Items.Single(i => i.Name == "t");
            var refused = await h.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams { CompareId = back.CompareId, Keys = [tb.Key], IncludeDataLoss = true });
            Assert.DoesNotContain("DROP CONSTRAINT", refused.Sql);
            Assert.Contains(refused.Warnings, w => w.Contains("implicit rowid key", StringComparison.Ordinal));
        }
        finally
        {
            await Ok(h, admin, $"DROP DATABASE IF EXISTS {keyed} CASCADE; DROP DATABASE IF EXISTS {rowid} CASCADE");
        }
    }

    /// <summary>
    /// A column a computed key column reads is renamed and made nullable under it (CockroachDB rewrites the expression), so the
    /// script runs and the two compare equal; its type change is held back with the reason, and that script runs too.
    /// </summary>
    [IntegrationFact]
    public async Task A_column_read_by_a_computed_key_is_renamed_and_its_type_change_is_held_back()
    {
        await using var h = TestCockroach.NewHost();
        var (_, admin) = await TestCockroach.OpenAsync(h);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        string src = $"q_cmp_ck_src_{suffix}", tgt = $"q_cmp_ck_tgt_{suffix}";
        await Ok(h, admin, $"CREATE DATABASE {src}; CREATE DATABASE {tgt}");
        try
        {
            var (_, s) = await TestCockroach.OpenAsync(h, database: src);
            var (_, t) = await TestCockroach.OpenAsync(h, database: tgt);
            await Ok(h, s, "CREATE TABLE t (a2 INT8, v STRING, k INT8 NOT NULL AS (a2 + 1) STORED, PRIMARY KEY (k), INDEX t_a_idx (a2), CONSTRAINT a_ok CHECK (a2 > 0))");
            await Ok(h, t, "CREATE TABLE t (a INT8 NOT NULL, v STRING, k INT8 NOT NULL AS (a + 1) STORED, PRIMARY KEY (k), INDEX t_a_idx (a), CONSTRAINT a_ok CHECK (a > 0)); INSERT INTO t (a, v) VALUES (1, 'x')");
            async Task<SchemaCompareResult> Compare() => await h.Rpc.SchemaCompareRun(new SchemaCompareParams
            {
                Source = new CompareSide { SessionId = s, Database = src, Schema = "public" }, Target = new CompareSide { SessionId = t, Database = tgt, Schema = "public" },
            });
            async Task<SchemaMigrationResult> Migrate(params PossibleRename[] renames)
            {
                var cmp = await Compare();
                var m = await h.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams
                {
                    CompareId = cmp.CompareId, Keys = [cmp.Items.Single(i => i.Name == "t").Key], IncludeDataLoss = true,
                    Renames = renames.Select(r => r with { TableKey = cmp.Items.Single(i => i.Name == "t").Key }).ToArray(),
                });
                Assert.DoesNotContain("DROP COLUMN", m.Sql);
                var run = await RunLongAsync(h, t, m.Sql);
                Assert.True(run.Done.State == ExecState.Done, $"{run.Done.Error?.Message}\n{string.Join("\n", h.Messages(run.ExecutionId))}\n{m.Sql}");
                return m;
            }
            var renamed = await Migrate(new PossibleRename { TableKey = "", From = "a", To = "a2", Type = "bigint" });
            Assert.Contains("RENAME COLUMN \"a\" TO \"a2\"", renamed.Sql);
            var after = (await Compare()).Items.Single(i => i.Name == "t");
            Assert.True(after.Class == CompareClass.Identical, string.Join("; ", after.Changes) + "\n" + renamed.Sql);

            await Ok(h, s, "DROP TABLE t; CREATE TABLE t (a2 INT4, v STRING(5), k INT8 NOT NULL AS (a2 + 1) STORED, PRIMARY KEY (k), INDEX t_a_idx (a2), CONSTRAINT a_ok CHECK (a2 > 0))");
            var held = await Migrate();
            Assert.Contains(held.Warnings, w => w.Contains("the primary key column k is computed from it", StringComparison.Ordinal));
            Assert.Contains("ALTER COLUMN \"v\" TYPE string(5)", held.Sql); // the rest of the table still changes
        }
        finally
        {
            await Ok(h, admin, $"DROP DATABASE IF EXISTS {src} CASCADE; DROP DATABASE IF EXISTS {tgt} CASCADE");
        }
    }

    /// <summary>Key values each type's comparer must see in the server's own order (ties and look-alikes included).</summary>
    public static TheoryData<string, string[]> KeyTypes => new()
    {
        { "INT8", ["-9223372036854775808", "-1", "0", "2", "10", "9223372036854775807"] },
        { "DECIMAL(20,4)", ["-10.5", "-1", "0", "0.0001", "1.5", "10", "100.25"] },
        { "STRING", ["", " ", "A", "B", "Z", "a", "a ", "b", "é", "ü", "日本"] },
        { "UUID", ["00000000-0000-0000-0000-000000000001", "6f9619ff-8b86-d011-b42d-00c04fc964ff", "A0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11", "ffffffff-ffff-ffff-ffff-ffffffffffff"] },
        { "DATE", ["0001-01-01", "1999-12-31", "2026-01-01", "2026-12-09"] },
        { "TIMESTAMP", ["1999-12-31 23:59:59", "2026-01-01 00:00:00", "2026-01-01 00:00:00.5", "2026-12-09 10:00:00"] },
        { "TIMESTAMPTZ", ["1999-12-31 23:59:59+00", "2026-01-01 00:00:00+02", "2026-01-01 00:00:00+00", "2026-12-09 10:00:00-05"] },
        { "BOOL", ["false", "true"] },
        { "BYTES", ["\\x00", "\\x01", "\\x7f", "\\x80", "\\xff"] },
        { "TIME", ["00:00:00", "09:30:00", "23:59:59.999"] },
        { "CHAR(4)", ["a", "ab", "b"] },
    };

    [IntegrationTheory]
    [MemberData(nameof(KeyTypes))]
    public async Task Each_accepted_key_type_sorts_on_the_server_as_the_comparer_orders_it(string type, string[] values)
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        var d = new CockroachDbDataCompare();
        var kind = d.KindOf(type.ToLowerInvariant() switch
        {
            "int8" => "bigint", "string" => "text", "bytes" => "bytea", "timestamptz" => "timestamp with time zone", "timestamp" => "timestamp without time zone",
            "bool" => "boolean", "char(4)" => "character(4)", "decimal(20,4)" => "numeric(20,4)", var x => x,
        });
        Assert.NotEqual(ValueKind.Unordered, kind);
        await Ok(h, sid, $"CREATE SCHEMA {s}; CREATE TABLE {s}.k (k {type} PRIMARY KEY)");
        // Inserted in reverse so the order read is the server's, not the insert's.
        foreach (var v in values.Reverse()) await Ok(h, sid, $"INSERT INTO {s}.k VALUES ('{v.Replace("'", "''")}'::{type})");
        var r = await h.RunAsync(sid, $"SELECT (t.k)::STRING AS v FROM {s}.k AS t ORDER BY {d.OrderExpression("t.k", kind)}");
        Assert.True(r.Done.State == ExecState.Done, r.Done.Error?.Message);
        var read = r.Batches.SelectMany(b => Enumerable.Range(0, b.Length).Select(i => ((StringArray)b.Column(0)).GetString(i))).ToList();
        Assert.Equal(values.Length, read.Count);
        var keys = read.Select(x => KeyComparers.Normalize(kind, x, kind == ValueKind.PaddedText, "k")).ToList();
        for (var i = 1; i < keys.Count; i++)
            Assert.True(KeyComparers.CompareKeys([keys[i - 1]], [keys[i]]) < 0, $"{type}: the server put {read[i - 1]} before {read[i]}, the comparer does not");
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [Theory]
    [InlineData("jsonb")]
    [InlineData("geometry")]
    [InlineData("bigint[]")]
    [InlineData("vector(3)")]
    public void Types_without_a_proven_order_are_refused_as_keys(string type) =>
        Assert.Equal(ValueKind.Unordered, new CockroachDbDataCompare().KindOf(type));

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: type changes as CockroachDB takes them (no USING where nothing is rewritten, so a key column can
    /// be widened; a rewrite of a plain column with USING), and a sync into a GENERATED ALWAYS identity refused by name,
    /// while a BY DEFAULT one is scripted.
    /// </summary>
    [IntegrationFact]
    public async Task Type_changes_run_and_a_sync_into_a_generated_always_identity_is_refused()
    {
        await using var h = TestCockroach.NewHost();
        var (p, admin) = await TestCockroach.OpenAsync(h);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        string src = $"q_cmp_ty_src_{suffix}", tgt = $"q_cmp_ty_tgt_{suffix}", schema = TestCockroach.NewSchema();
        await Ok(h, admin, $"CREATE DATABASE {src}; CREATE DATABASE {tgt}");
        try
        {
            var (_, s) = await TestCockroach.OpenAsync(h, database: src);
            var (_, t) = await TestCockroach.OpenAsync(h, database: tgt);
            await Ok(h, s, "CREATE TABLE t (id INT8 NOT NULL PRIMARY KEY, v STRING(40), d DECIMAL(12,1), n STRING)");
            await Ok(h, t, "CREATE TABLE t (id INT4 NOT NULL PRIMARY KEY, v STRING(10), d DECIMAL(10,2), n INT8); INSERT INTO t VALUES (1, 'a', 1.25, 7)");
            async Task<SchemaCompareResult> Compare() => await h.Rpc.SchemaCompareRun(new SchemaCompareParams
            {
                Source = new CompareSide { SessionId = s, Database = src, Schema = "public" }, Target = new CompareSide { SessionId = t, Database = tgt, Schema = "public" },
            });
            var cmp = await Compare();
            var migration = await h.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams { CompareId = cmp.CompareId, Keys = [cmp.Items.Single(i => i.Name == "t").Key], IncludeDataLoss = true });
            Assert.Empty(migration.Warnings);
            var run = await RunLongAsync(h, t, migration.Sql);
            Assert.True(run.Done.State == ExecState.Done, $"{run.Done.Error?.Message}\n{string.Join("\n", h.Messages(run.ExecutionId))}\n{migration.Sql}");
            Assert.Equal(CompareClass.Identical, (await Compare()).Items.Single(i => i.Name == "t").Class);

            await Ok(h, admin, $"""
                CREATE SCHEMA {schema};
                CREATE TABLE {schema}.src (id INT8 PRIMARY KEY, v STRING);
                CREATE TABLE {schema}.always (id INT8 GENERATED ALWAYS AS IDENTITY PRIMARY KEY, v STRING);
                CREATE TABLE {schema}.dflt (id INT8 GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, v STRING);
                INSERT INTO {schema}.src VALUES (1, 'one');
                """);
            h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
            await Task.Delay(100);
            await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);
            foreach (var target in new[] { "always", "dflt" })
            {
                DataCompareSide Side(string table) => new() { SessionId = admin, Database = TestCockroach.Database, Schema = schema, Table = table };
                var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Side("src"), Target = Side(target) });
                DataCompareProgressEvent? done = null;
                for (var i = 0; i < 600 && done == null; i++)
                {
                    done = h.Notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == start.CompareId && e.Done);
                    if (done == null) await Task.Delay(50);
                }
                Assert.True(done is { Error: null, SourceOnly: 1 }, done?.Error);
                var sync = new DataSyncSqlParams { CompareId = start.CompareId, Insert = true };
                if (target == "dflt") await Ok(h, admin, (await h.Rpc.DataCompareSyncSql(sync)).Sql);
                else Assert.Contains("id in", (await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => h.Rpc.DataCompareSyncSql(sync))).Message);
            }
        }
        finally
        {
            await Ok(h, admin, $"DROP DATABASE IF EXISTS {src} CASCADE; DROP DATABASE IF EXISTS {tgt} CASCADE; DROP SCHEMA IF EXISTS {schema} CASCADE");
        }
    }

    [IntegrationFact]
    public async Task Two_tables_compare_and_the_sync_script_makes_them_equal()
    {
        await using var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"""
            CREATE SCHEMA {s};
            CREATE TABLE {s}.src (id INT8 PRIMARY KEY, name STRING, price DECIMAL(10,2), ok BOOL, g UUID);
            CREATE TABLE {s}.tgt (id INT8 PRIMARY KEY, name STRING, price DECIMAL(10,2), ok BOOL, g UUID);
            INSERT INTO {s}.src VALUES (1, 'one', 1.50, true, '6f9619ff-8b86-d011-b42d-00c04fc964ff'), (2, 'two', 2.00, false, NULL), (3, 'three', 3, NULL, NULL);
            INSERT INTO {s}.tgt VALUES (1, 'one', 1.5, true, '6F9619FF-8B86-D011-B42D-00C04FC964FF'), (2, 'TWO', 2.00, false, NULL), (5, 'five', 5, false, NULL);
            """);
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);
        DataCompareSide Side(string table) => new() { SessionId = sid, Database = TestCockroach.Database, Schema = s, Table = table };
        async Task<DataCompareProgressEvent> Wait(string id)
        {
            for (var i = 0; i < 600; i++)
            {
                if (h.Notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == id && e.Done) is { } done) return done;
                await Task.Delay(50);
            }
            throw new TimeoutException("data compare did not finish");
        }
        var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Side("src"), Target = Side("tgt") });
        Assert.Equal(["id"], start.Key.Select(k => k.Source));
        var done = await Wait(start.CompareId);
        Assert.Null(done.Error);
        Assert.Equal((1L, 1L, 1L, 1L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));
        var sync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = true, Update = true, Delete = true });
        Assert.Equal(3, sync.Rows);
        await Ok(h, sid, sync.Sql);
        var again = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Side("src"), Target = Side("tgt") });
        var after = await Wait(again.CompareId);
        Assert.True(after.Different + after.SourceOnly + after.TargetOnly == 0, $"{after.Different}/{after.SourceOnly}/{after.TargetOnly}\n{sync.Sql}");
        Assert.Equal(3, after.Identical);
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }
}
