using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Providers.Sqlite;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// Phase D1 schema compare between two granted SQLite files (temp-dir fixtures, no Docker, plain <c>pnpm test</c>): the
/// read-only diff of tables, indexes, views and triggers, and the migration script — table rebuilds that keep rows,
/// constraints and dependent objects, roll back as one, and leave foreign keys enforced.
/// </summary>
public sealed class SqliteSchemaCompareTests
{
    sealed class Pair : IAsyncDisposable
    {
        public required SqliteHost H { get; init; }
        public required string SourcePath { get; init; }
        public required string TargetPath { get; init; }
        public required string Source { get; init; }
        public required string Target { get; init; }
        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    static async Task<Pair> OpenAsync(string source, string target, FileAccessMode targetMode = FileAccessMode.ReadWrite)
    {
        var h = new SqliteHost();
        var sp = h.NewDatabase("source.db", source);
        var tp = h.NewDatabase("target.db", target);
        var (_, s) = await h.OpenFileAsync(sp, FileAccessMode.ReadOnly, grantId: "gs");
        var (_, t) = await h.OpenFileAsync(tp, targetMode, grantId: "gt");
        return new Pair { H = h, SourcePath = sp, TargetPath = tp, Source = s, Target = t };
    }

    static Task<SchemaCompareResult> CompareAsync(Pair p) => p.H.Rpc.SchemaCompareRun(new SchemaCompareParams
    {
        Source = new CompareSide { SessionId = p.Source, Database = "main" }, Target = new CompareSide { SessionId = p.Target, Database = "main" },
    });

    static Task<SchemaMigrationResult> MigrationAsync(Pair p, SchemaCompareResult r, bool dataLoss = false, PossibleRename[]? renames = null) =>
        p.H.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams
        {
            CompareId = r.CompareId, Keys = r.Items.Where(i => i.Class != CompareClass.Identical).Select(i => i.Key).ToArray(), IncludeDataLoss = dataLoss, Renames = renames,
        });

    static async Task<QueryDoneEvent> RunAsync(Pair p, string sql) => (await p.H.RunAsync(p.Target, sql)).Done;

    static object? Scalar(string path, string sql)
    {
        using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    static long Long(string path, string sql) => Convert.ToInt64(Scalar(path, sql));

    static CompareItem Item(SchemaCompareResult r, CompareObjectKind kind, string name) =>
        r.Items.Single(i => i.Kind == kind && string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));

    static async Task AssertIdenticalAsync(Pair p)
    {
        var again = await CompareAsync(p);
        var different = again.Items.Where(i => i.Class != CompareClass.Identical).Select(i => $"{i.Kind} {i.Name}: {i.Class} {string.Join("; ", i.Changes)}").ToList();
        Assert.True(different.Count == 0, string.Join("\n", different));
    }

    const string Shop = """
        CREATE TABLE customers (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL COLLATE NOCASE, email TEXT UNIQUE);
        CREATE TABLE orders (
            id INTEGER PRIMARY KEY,
            customer_id INTEGER NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
            qty INTEGER NOT NULL DEFAULT 1 CHECK (qty > 0),
            total REAL AS (qty * 2.5) STORED
        );
        CREATE INDEX ix_orders_customer ON orders (customer_id);
        CREATE VIEW big_orders AS SELECT o.id, c.name FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.qty > 10;
        CREATE TRIGGER orders_touch AFTER UPDATE ON orders BEGIN UPDATE customers SET email = email WHERE id = NEW.customer_id; END;
        """;

    [Fact]
    public async Task Two_files_compare_tables_indexes_views_and_triggers_and_the_read_changes_neither()
    {
        // Cosmetic differences (case, quoting, spacing, IF NOT EXISTS) are no difference; everything else is one.
        var target = """
            create table "customers" ( "id" integer primary key autoincrement , name text not null collate nocase, email text unique );
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
                qty INTEGER NOT NULL DEFAULT 1 CHECK (qty > 0),
                total REAL AS (qty * 2.5) STORED
            );
            CREATE INDEX IF NOT EXISTS ix_orders_customer ON orders (customer_id DESC);
            CREATE VIEW big_orders AS SELECT o.id FROM orders o WHERE o.qty > 10;
            CREATE TABLE legacy (x);
            CREATE VIEW only_target AS SELECT 1 AS one;
            """;
        await using var p = await OpenAsync(Shop + "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT);", target, FileAccessMode.ReadOnly);
        var before = File.GetLastWriteTimeUtc(p.TargetPath);
        var r = await CompareAsync(p);

        Assert.Equal(CompareClass.Identical, Item(r, CompareObjectKind.Table, "customers").Class);
        var orders = Item(r, CompareObjectKind.Table, "orders");
        Assert.Equal(CompareClass.Different, orders.Class);
        Assert.Equal([DiffTag.Indexes], orders.Tags); // only the index's DESC differs
        Assert.Equal(CompareClass.SourceOnly, Item(r, CompareObjectKind.Table, "notes").Class);
        var legacy = Item(r, CompareObjectKind.Table, "legacy");
        Assert.Equal(CompareClass.TargetOnly, legacy.Class);
        Assert.True(legacy.DataLoss);
        Assert.Equal(CompareClass.Different, Item(r, CompareObjectKind.View, "big_orders").Class);
        Assert.Equal(CompareClass.TargetOnly, Item(r, CompareObjectKind.View, "only_target").Class);
        Assert.Equal(CompareClass.SourceOnly, Item(r, CompareObjectKind.Trigger, "orders_touch").Class);
        Assert.True(r.TransactionalDdl);
        Assert.Null(r.MigrationRefusal);
        Assert.Equal(Engine.Sqlite, r.Source.Engine);

        // The diff view scripts each side from its model (constraints inside the CREATE TABLE).
        var sql = await p.H.Rpc.SchemaCompareObjectSql(new CompareObjectParams { CompareId = r.CompareId, Key = orders.Key });
        Assert.Contains("REFERENCES customers(id) ON DELETE CASCADE", sql.Source);
        Assert.Contains("\"ix_orders_customer\"", sql.Target);
        // Reading both files wrote neither (the target is open read-only, the source too).
        Assert.Equal(before, File.GetLastWriteTimeUtc(p.TargetPath));
    }

    [Fact]
    public async Task Options_order_and_constraints_only_the_create_table_holds_are_differences()
    {
        await using var p = await OpenAsync(
            "CREATE TABLE a (x INTEGER, y TEXT) STRICT; CREATE TABLE b (x INTEGER, y TEXT); CREATE TABLE c (k TEXT PRIMARY KEY, v) WITHOUT ROWID; CREATE TABLE d (x INTEGER CHECK (x > 0));",
            "CREATE TABLE a (x INTEGER, y TEXT); CREATE TABLE b (y TEXT, x INTEGER); CREATE TABLE c (k TEXT PRIMARY KEY, v); CREATE TABLE d (x INTEGER CHECK (x >= 0));");
        var r = await CompareAsync(p);
        // What only the CREATE TABLE shows is named: the options, the column order (target → source).
        Assert.Equal(["options: none → STRICT"], Item(r, CompareObjectKind.Table, "a").Changes);
        Assert.Equal(["column order: y, x → x, y"], Item(r, CompareObjectKind.Table, "b").Changes);
        Assert.Equal(CompareClass.Different, Item(r, CompareObjectKind.Table, "c").Class);
        Assert.Contains(DiffTag.Constraints, Item(r, CompareObjectKind.Table, "d").Tags);
    }

    [Fact]
    public async Task Double_quoted_literals_keep_their_case_while_quoted_names_fold_theirs()
    {
        // DEFAULT "abc" names nothing, so SQLite stores a string: 'abc' and 'ABC' are two defaults. "COL" names column col.
        // (The bundled SQLite refuses double-quoted strings in expressions; DEFAULT takes one by its grammar.)
        await using var p = await OpenAsync(
            "CREATE TABLE t (Col INTEGER, s TEXT DEFAULT \"abc\"); CREATE TABLE u (col INTEGER, CHECK (\"COL\" > 0));",
            "CREATE TABLE t (col INTEGER, s TEXT DEFAULT \"ABC\"); CREATE TABLE u (col INTEGER, CHECK (\"col\" > 0));");
        var r = await CompareAsync(p);
        var t = Item(r, CompareObjectKind.Table, "t");
        Assert.Equal(CompareClass.Different, t.Class);
        Assert.Contains("column s: default: 'ABC' → 'abc'", t.Changes);
        Assert.Equal(CompareClass.Identical, Item(r, CompareObjectKind.Table, "u").Class);
        var m = await MigrationAsync(p, r);
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        Assert.Equal("'abc'", Scalar(p.TargetPath, "SELECT dflt_value FROM pragma_table_info('t') WHERE name = 's'"));
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task Unique_check_and_foreign_key_changes_are_named_like_the_other_engines()
    {
        await using var p = await OpenAsync(
            "CREATE TABLE p (id INTEGER PRIMARY KEY);" +
            "CREATE TABLE t (a, b, c REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED, CONSTRAINT uq_ab UNIQUE (a, b), CONSTRAINT fk_b FOREIGN KEY (b) REFERENCES p(id));" +
            "CREATE TABLE v (c, UNIQUE (c) ON CONFLICT REPLACE);",
            "CREATE TABLE p (id INTEGER PRIMARY KEY);" +
            "CREATE TABLE t (a, b, c REFERENCES p(id), CONSTRAINT fk_b FOREIGN KEY (b) REFERENCES p(id) ON DELETE CASCADE);" +
            "CREATE TABLE v (c, UNIQUE (c));");
        var r = await CompareAsync(p);
        var t = Item(r, CompareObjectKind.Table, "t");
        Assert.Contains("+ unique key uq_ab", t.Changes);
        Assert.Contains("~ foreign key fk_b", t.Changes);         // ON DELETE CASCADE removed
        // An unnamed key is matched by its shape, so a change to it reads as one key out and one in (as on every engine).
        Assert.Contains("+ foreign key (c) → p", t.Changes);       // now DEFERRABLE INITIALLY DEFERRED
        Assert.Contains("− foreign key (c) → p", t.Changes);
        Assert.Equal(["− constraint UNIQUE (c)", "+ constraint UNIQUE (c) ON CONFLICT REPLACE"], Item(r, CompareObjectKind.Table, "v").Changes);
        var m = await MigrationAsync(p, r);
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task A_rebuild_keeps_rows_rowids_child_rows_indexes_triggers_and_views_and_compares_identical_after()
    {
        // The source adds a column, a check and a named key to customers, which orders references with ON DELETE CASCADE.
        var source = """
            CREATE TABLE customers (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL COLLATE NOCASE, email TEXT UNIQUE,
                tier TEXT NOT NULL DEFAULT 'basic' CHECK (tier IN ('basic', 'gold')));
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
                qty INTEGER NOT NULL DEFAULT 1 CHECK (qty > 0),
                total REAL AS (qty * 2.5) STORED
            );
            CREATE INDEX ix_orders_customer ON orders (customer_id);
            CREATE INDEX ix_customers_name ON customers (name);
            CREATE VIEW big_orders AS SELECT o.id, c.name FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.qty > 10;
            CREATE TRIGGER orders_touch AFTER UPDATE ON orders BEGIN UPDATE customers SET email = email WHERE id = NEW.customer_id; END;
            CREATE TRIGGER customers_audit AFTER DELETE ON customers BEGIN SELECT 1; END;
            CREATE TABLE plain (a, b);
            """;
        var target = Shop + """
            CREATE INDEX ix_customers_name ON customers (name);
            CREATE TRIGGER customers_audit AFTER DELETE ON customers BEGIN SELECT 1; END;
            CREATE TABLE plain (a, b);
            INSERT INTO customers (name, email) VALUES ('Ann', 'a@x'), ('Bob', 'b@x'), ('Cy', 'c@x');
            DELETE FROM customers WHERE id = 3;
            INSERT INTO orders (customer_id, qty) VALUES (1, 5), (1, 20), (2, 1);
            INSERT INTO plain VALUES (1, 'x'), (2, 'y');
            DELETE FROM plain WHERE a = 1;
            """;
        await using var p = await OpenAsync(source, target);
        var r = await CompareAsync(p);
        Assert.Equal(CompareClass.Different, Item(r, CompareObjectKind.Table, "customers").Class);
        var m = await MigrationAsync(p, r);
        Assert.Contains("PRAGMA foreign_keys = OFF;", m.Sql);
        Assert.Contains("BEGIN IMMEDIATE;", m.Sql);
        Assert.Contains("_querithm_new_customers", m.Sql);
        Assert.Contains("pragma_foreign_key_check('orders', 'main')", m.Sql);
        Assert.EndsWith("COMMIT;\n\nPRAGMA foreign_keys = ON;\nDROP TABLE IF EXISTS temp.\"_querithm_fk_guard\";\n", m.Sql);
        // Views and triggers that name customers go before the rebuild and come back after it.
        Assert.Contains("DROP TRIGGER IF EXISTS \"main\".\"orders_touch\";", m.Sql);
        Assert.Contains("DROP VIEW IF EXISTS \"main\".\"big_orders\";", m.Sql);
        var rowid = Long(p.TargetPath, "SELECT seq FROM sqlite_sequence WHERE name = 'customers'");

        var done = await RunAsync(p, m.Sql);
        Assert.Null(done.Error);
        Assert.Equal(ExecState.Done, done.State);
        // Rows, ids and the cascade children survive (foreign keys were off for the drop), the default fills the new column.
        Assert.Equal(2, Long(p.TargetPath, "SELECT count(*) FROM customers WHERE tier = 'basic'"));
        Assert.Equal(3, Long(p.TargetPath, "SELECT count(*) FROM orders"));
        Assert.Equal(rowid, Long(p.TargetPath, "SELECT seq FROM sqlite_sequence WHERE name = 'customers'"));
        Assert.Equal("y", Scalar(p.TargetPath, "SELECT b FROM plain WHERE rowid = 2"));
        Assert.Equal(0, Long(p.TargetPath, "SELECT count(*) FROM sqlite_schema WHERE name LIKE '_querithm%'"));
        // Foreign keys are on again on the tab's connection, and enforced.
        var bad = await RunAsync(p, "INSERT INTO orders (customer_id, qty) VALUES (99, 1)");
        Assert.NotNull(bad.Error);
        var check = await RunAsync(p, "UPDATE customers SET tier = 'none' WHERE id = 1");
        Assert.NotNull(check.Error);
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task A_confirmed_rename_copies_the_old_column_and_a_dropped_column_waits_for_data_loss()
    {
        await using var p = await OpenAsync(
            "CREATE TABLE t (id INTEGER PRIMARY KEY, full_name TEXT); CREATE TABLE u (id INTEGER PRIMARY KEY);",
            "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT); CREATE TABLE u (id INTEGER PRIMARY KEY, old TEXT); INSERT INTO t VALUES (1, 'Ann'); INSERT INTO u VALUES (1, 'x');");
        var r = await CompareAsync(p);
        var rename = Assert.Single(r.PossibleRenames);
        Assert.Equal(("name", "full_name"), (rename.From, rename.To));

        var safe = await MigrationAsync(p, r, renames: [rename]);
        Assert.Contains("rebuild table main.u (drops column old)", safe.Skipped);
        Assert.Null((await RunAsync(p, safe.Sql)).Error);
        Assert.Equal("Ann", Scalar(p.TargetPath, "SELECT full_name FROM t WHERE id = 1"));
        Assert.Equal("x", Scalar(p.TargetPath, "SELECT old FROM u WHERE id = 1"));

        var r2 = await CompareAsync(p);
        var lossy = await MigrationAsync(p, r2, dataLoss: true);
        Assert.Null((await RunAsync(p, lossy.Sql)).Error);
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task Generated_columns_without_rowid_and_strict_tables_survive_a_rebuild()
    {
        var source = """
            CREATE TABLE s (k TEXT PRIMARY KEY, v INTEGER NOT NULL, w INTEGER AS (v * 2) VIRTUAL, x TEXT) WITHOUT ROWID;
            CREATE TABLE st (a INTEGER, b TEXT, c ANY) STRICT;
            """;
        var target = """
            CREATE TABLE s (k TEXT PRIMARY KEY, v INTEGER NOT NULL, w INTEGER AS (v * 2) VIRTUAL) WITHOUT ROWID;
            CREATE TABLE st (a INTEGER, b TEXT) STRICT;
            INSERT INTO s (k, v) VALUES ('a', 1), ('b', 2);
            INSERT INTO st VALUES (1, 'one');
            """;
        await using var p = await OpenAsync(source, target);
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        Assert.Equal(4L, Long(p.TargetPath, "SELECT w FROM s WHERE k = 'b'"));
        Assert.Equal("one", Scalar(p.TargetPath, "SELECT b FROM st WHERE a = 1"));
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task An_index_only_change_drops_and_creates_the_index_without_a_rebuild()
    {
        await using var p = await OpenAsync(
            "CREATE TABLE t (a, b); CREATE INDEX ix ON t (a, b); CREATE UNIQUE INDEX ux ON t (b) WHERE b IS NOT NULL;",
            "CREATE TABLE t (a, b); CREATE INDEX ix ON t (a); INSERT INTO t VALUES (1, 2);");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.DoesNotContain("_querithm_new_", m.Sql);
        Assert.DoesNotContain("foreign_keys", m.Sql);
        Assert.Contains("DROP INDEX \"main\".\"ix\";", m.Sql);
        Assert.Contains("CREATE UNIQUE INDEX \"main\".\"ux\" ON \"t\" (b) WHERE b IS NOT NULL;", m.Sql);
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task A_failing_rebuild_changes_nothing_once_rolled_back_and_foreign_keys_are_on_again()
    {
        // NOT NULL on a column that holds NULLs: the copy fails half-way through the script.
        await using var p = await OpenAsync(
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT NOT NULL); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id) ON DELETE CASCADE); CREATE VIEW pv AS SELECT * FROM p;",
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id) ON DELETE CASCADE); CREATE VIEW pv AS SELECT * FROM p;" +
            "INSERT INTO p VALUES (1, NULL), (2, 'b'); INSERT INTO c VALUES (10, 1), (11, 2);");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.Contains("p.v becomes NOT NULL: the script fails if it holds NULLs.", string.Join("\n", m.Warnings));
        var done = await RunAsync(p, m.Sql);
        Assert.NotNull(done.Error);
        Assert.Contains("NOT NULL", done.Error!.Message);
        var state = await p.H.Rpc.TxRollback(new SessionRef { SessionId = p.Target });
        Assert.Equal(TxState.None, state.TxState);

        // Nothing changed: the old table, its rows, the child rows, the view; and foreign keys are enforced again.
        Assert.Equal(2, Long(p.TargetPath, "SELECT count(*) FROM c"));
        Assert.Equal(1, Long(p.TargetPath, "SELECT count(*) FROM sqlite_schema WHERE name = 'pv'"));
        Assert.Contains("v TEXT)", (string)Scalar(p.TargetPath, "SELECT sql FROM sqlite_schema WHERE name = 'p'")!);
        Assert.NotNull((await RunAsync(p, "INSERT INTO c VALUES (12, 99)")).Error);
    }

    [Fact]
    public async Task A_migration_that_leaves_a_foreign_key_dangling_fails_its_check_before_commit()
    {
        // The source has no parent table: dropping it would orphan the target's child rows.
        await using var p = await OpenAsync(
            "CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id));",
            "CREATE TABLE p (id INTEGER PRIMARY KEY); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id)); INSERT INTO p VALUES (1); INSERT INTO c VALUES (1, 1);");
        var m = await MigrationAsync(p, await CompareAsync(p), dataLoss: true);
        Assert.Contains("DROP TABLE \"main\".\"p\";", m.Sql);
        Assert.Contains(m.Warnings, w => w.StartsWith("Foreign key (pid) → p on main.c references main.p, which is dropped", StringComparison.Ordinal));
        var done = await RunAsync(p, m.Sql);
        Assert.NotNull(done.Error);
        Assert.Contains("this migration leaves a foreign key that no longer matches", done.Error!.Message);
        await p.H.Rpc.TxRollback(new SessionRef { SessionId = p.Target });
        Assert.Equal(1, Long(p.TargetPath, "SELECT count(*) FROM p"));
    }

    [Fact]
    public async Task A_typed_rollback_after_a_failed_migration_turns_foreign_keys_back_on_and_a_users_own_off_stays()
    {
        await using var p = await OpenAsync(
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT NOT NULL); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id));",
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id)); INSERT INTO p VALUES (1, NULL);");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.NotNull((await RunAsync(p, m.Sql)).Error);
        // Typed in the editor, not the toolbar: the state read after the run finds the migration's mark.
        Assert.Null((await RunAsync(p, "ROLLBACK;")).Error);
        Assert.NotNull((await RunAsync(p, "INSERT INTO c VALUES (1, 99)")).Error);
        // A user who turns foreign keys off on purpose (no migration's mark) keeps them off across runs and rollbacks.
        Assert.Null((await RunAsync(p, "PRAGMA foreign_keys = OFF;")).Error);
        Assert.Null((await RunAsync(p, "BEGIN; INSERT INTO p VALUES (2, 'b'); ROLLBACK;")).Error);
        Assert.Null((await RunAsync(p, "INSERT INTO c VALUES (2, 99)")).Error);
    }

    [Fact]
    public async Task A_migration_run_without_its_guard_lines_stops_before_a_drop_can_cascade()
    {
        // Run from BEGIN on (foreign keys still on), the rebuild's DROP TABLE p would delete c's rows through the cascade.
        await using var p = await OpenAsync(
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT, w TEXT CHECK (w <> '')); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id) ON DELETE CASCADE);",
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id) ON DELETE CASCADE);" +
            "INSERT INTO p VALUES (1, 'a'); INSERT INTO c VALUES (10, 1);");
        var m = await MigrationAsync(p, await CompareAsync(p));
        var fromBegin = m.Sql[m.Sql.IndexOf("BEGIN IMMEDIATE;", StringComparison.Ordinal)..];
        var done = await RunAsync(p, fromBegin);
        Assert.NotNull(done.Error);
        Assert.Contains("foreign keys are on: run the whole migration from its first line", done.Error!.Message);
        await p.H.Rpc.TxRollback(new SessionRef { SessionId = p.Target });
        Assert.Equal(1, Long(p.TargetPath, "SELECT count(*) FROM c"));
        // The whole script runs.
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        Assert.Equal(1, Long(p.TargetPath, "SELECT count(*) FROM c"));
    }

    [Fact]
    public async Task The_guard_run_line_by_line_still_ends_with_foreign_keys_on()
    {
        await using var p = await OpenAsync(
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT, w TEXT CHECK (w <> '')); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id) ON DELETE CASCADE);",
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id) ON DELETE CASCADE);" +
            "INSERT INTO p VALUES (1, 'a'); INSERT INTO c VALUES (10, 1);");
        var m = await MigrationAsync(p, await CompareAsync(p));
        // The two guard lines, each as a run of its own, then the rest.
        Assert.Null((await RunAsync(p, "CREATE TEMP TABLE IF NOT EXISTS \"_querithm_fk_guard\" (x);")).Error);
        Assert.Null((await RunAsync(p, "PRAGMA foreign_keys = OFF;")).Error);
        Assert.NotNull((await RunAsync(p, "INSERT INTO c VALUES (11, 99)")).Error); // on again: the run that turned them off had no transaction
        var rest = await RunAsync(p, m.Sql[m.Sql.IndexOf("BEGIN IMMEDIATE;", StringComparison.Ordinal)..]);
        Assert.Contains("foreign keys are on", rest.Error!.Message);
        await p.H.Rpc.TxRollback(new SessionRef { SessionId = p.Target });
        Assert.Equal(1, Long(p.TargetPath, "SELECT count(*) FROM c"));
    }

    [Fact]
    public async Task A_computed_column_that_becomes_stored_keeps_its_values()
    {
        await using var p = await OpenAsync("CREATE TABLE t (a INTEGER, c INTEGER);", "CREATE TABLE t (a INTEGER, c INTEGER AS (a * 2) STORED); INSERT INTO t (a) VALUES (1), (2);");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.Empty(m.Skipped);
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        Assert.Equal(6L, Long(p.TargetPath, "SELECT sum(c) FROM t"));
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task A_migration_run_inside_the_tabs_open_transaction_stops_before_its_guard_and_leaves_nothing()
    {
        await using var p = await OpenAsync(
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT, w TEXT CHECK (w <> '')); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id));",
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id)); INSERT INTO p VALUES (1, 'a');");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.Null((await RunAsync(p, "BEGIN; INSERT INTO p VALUES (2, 'b');")).Error);
        var done = await RunAsync(p, m.Sql);
        Assert.Contains("cannot start a transaction within a transaction", done.Error!.Message);
        // Nothing of the guard ran: no mark, foreign keys still on, the user's transaction still open with its row.
        Assert.Equal(TxState.Open, (await p.H.Rpc.SessionStateGet(new SessionRef { SessionId = p.Target })).TxState);
        Assert.NotNull((await RunAsync(p, "INSERT INTO c VALUES (1, 99)")).Error);
        await p.H.Rpc.TxCommit(new SessionRef { SessionId = p.Target });
        Assert.Equal(2, Long(p.TargetPath, "SELECT count(*) FROM p"));
        // Later the user turns foreign keys off on purpose: no leftover mark turns them back on.
        Assert.Null((await RunAsync(p, "PRAGMA foreign_keys = OFF;")).Error);
        Assert.Null((await RunAsync(p, "INSERT INTO c VALUES (2, 99)")).Error);
    }

    [Fact]
    public async Task A_child_whose_key_names_a_non_unique_parent_column_is_left_out_of_the_check_with_a_warning()
    {
        // SQLite cannot check c's key (p.code has no unique key): "foreign key mismatch" would fail the whole script.
        const string Parent = "CREATE TABLE c (id INTEGER PRIMARY KEY, pcode REFERENCES p(code));";
        await using var p = await OpenAsync("CREATE TABLE p (id INTEGER PRIMARY KEY, code TEXT, extra TEXT CHECK (extra <> ''));" + Parent,
            "CREATE TABLE p (id INTEGER PRIMARY KEY, code TEXT);" + Parent + "INSERT INTO p VALUES (1, 'a');");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.Contains(m.Warnings, w => w.StartsWith("Foreign key (pcode) → p on main.c references main.p (code), which has no unique key on those columns", StringComparison.Ordinal));
        Assert.DoesNotContain("pragma_foreign_key_check('c'", m.Sql);
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task Cancel_inside_a_rebuild_leaves_the_file_as_it_was_and_foreign_keys_on()
    {
        // A rebuild of 500,000 rows whose new CHECK costs tens of microseconds a row (it reads v, so SQLite cannot compute it
        // once): the copy runs for many seconds, so the
        // cancel lands in it, where SQLite rolls the transaction back by itself.
        await using var p = await OpenAsync(
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT CHECK (v <> '' AND length(replace(hex(zeroblob(4000 + length(v))), '0', 'ab')) > 0));" +
            "CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id) ON DELETE CASCADE);",
            "CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id) ON DELETE CASCADE);" +
            "WITH RECURSIVE k(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM k WHERE i < 500000) INSERT INTO p SELECT i, 'v' || i FROM k;" +
            "INSERT INTO c VALUES (1, 1), (2, 2);");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.Contains("_querithm_new_p", m.Sql);
        var run = await p.H.Rpc.QueryExecute(new QueryExecuteParams { SessionId = p.Target, Sql = m.Sql });
        await Task.Delay(600);
        await p.H.Rpc.QueryCancel(new ExecutionRef { ExecutionId = run.ExecutionId! });
        var done = await p.H.Notifier.WaitDone(run.ExecutionId!);
        Assert.NotEqual(ExecState.Done, done.State);
        // Whatever statement the cancel stopped, ending the transaction (if SQLite left one) restores everything.
        if ((await p.H.Rpc.SessionStateGet(new SessionRef { SessionId = p.Target })).TxState != TxState.None)
            await p.H.Rpc.TxRollback(new SessionRef { SessionId = p.Target });
        Assert.Equal(500000, Long(p.TargetPath, "SELECT count(*) FROM p"));
        Assert.Equal(2, Long(p.TargetPath, "SELECT count(*) FROM c"));
        Assert.Equal(0, Long(p.TargetPath, "SELECT count(*) FROM sqlite_schema WHERE name LIKE '_querithm%'"));
        Assert.DoesNotContain("CHECK", (string)Scalar(p.TargetPath, "SELECT sql FROM sqlite_schema WHERE name = 'p'")!);
        Assert.NotNull((await RunAsync(p, "INSERT INTO c VALUES (3, 9999999)")).Error); // foreign keys on again (no such parent)
    }

    [Fact]
    public async Task Appended_columns_sqlite_can_add_in_place_are_added_without_a_rebuild()
    {
        await using var p = await OpenAsync(
            "CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER, b TEXT DEFAULT 'x', c INTEGER NOT NULL DEFAULT 0, d AS (a * 2) VIRTUAL); CREATE VIEW tv AS SELECT * FROM t;",
            "CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER); CREATE VIEW tv AS SELECT * FROM t; INSERT INTO t VALUES (5, 1), (9, 2);");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.Contains("ALTER TABLE \"main\".\"t\" ADD COLUMN b TEXT DEFAULT 'x';", m.Sql);
        Assert.Contains("ALTER TABLE \"main\".\"t\" ADD COLUMN c INTEGER NOT NULL DEFAULT 0;", m.Sql);
        Assert.Contains("ALTER TABLE \"main\".\"t\" ADD COLUMN d AS (a * 2) VIRTUAL;", m.Sql);
        Assert.DoesNotContain("_querithm_new_", m.Sql);
        Assert.DoesNotContain("foreign_keys", m.Sql);
        Assert.DoesNotContain("DROP VIEW", m.Sql); // nothing that reads the table is touched
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        Assert.Equal(4L, Long(p.TargetPath, "SELECT d FROM t WHERE id = 9"));
        await AssertIdenticalAsync(p);
    }

    [Theory]
    [InlineData("CREATE TABLE t (a, n INTEGER NOT NULL)", "CREATE TABLE t (a)")]                    // NOT NULL without a default
    [InlineData("CREATE TABLE t (a, n DEFAULT (1 + 1))", "CREATE TABLE t (a)")]                     // a parenthesized default
    [InlineData("CREATE TABLE t (a, n TEXT DEFAULT CURRENT_TIMESTAMP)", "CREATE TABLE t (a)")]      // CURRENT_* default
    [InlineData("CREATE TABLE t (a, n AS (a) STORED)", "CREATE TABLE t (a)")]                       // a stored generated column
    [InlineData("CREATE TABLE t (n, a)", "CREATE TABLE t (a)")]                                     // not appended after the existing columns
    [InlineData("CREATE TABLE t (a ANY, n ANY) STRICT", "CREATE TABLE t (a ANY)")]                  // the table options change too
    public async Task Columns_sqlite_cannot_add_in_place_are_a_rebuild(string source, string target)
    {
        await using var p = await OpenAsync(source + ";", target + ";");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.Contains("_querithm_new_t", m.Sql);
        Assert.DoesNotContain("ADD COLUMN", m.Sql);
    }

    [Fact]
    public async Task Foreign_key_violations_the_file_already_had_do_not_fail_a_rebuild()
    {
        // Written with foreign keys off (SQLite's default elsewhere): c already holds a row whose parent is missing.
        await using var p = await OpenAsync(
            "CREATE TABLE p (id INTEGER PRIMARY KEY); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id), note TEXT);",
            "PRAGMA foreign_keys = OFF; CREATE TABLE p (id INTEGER PRIMARY KEY); CREATE TABLE c (id INTEGER PRIMARY KEY, pid REFERENCES p(id)); INSERT INTO p VALUES (1); INSERT INTO c VALUES (1, 1), (2, 42);");
        var m = await MigrationAsync(p, await CompareAsync(p));
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        Assert.Equal(2, Long(p.TargetPath, "SELECT count(*) FROM c"));
        await AssertIdenticalAsync(p);
    }

    [Fact]
    public async Task A_trigger_of_a_dropped_table_is_dropped_with_it_not_created_again()
    {
        await using var p = await OpenAsync("CREATE TABLE keep (a);",
            "CREATE TABLE keep (a); CREATE TABLE old (x); CREATE TRIGGER trg_old AFTER INSERT ON old BEGIN SELECT 1; END;");
        var r = await CompareAsync(p);
        var m = await p.H.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams { CompareId = r.CompareId, Keys = [Item(r, CompareObjectKind.Table, "old").Key], IncludeDataLoss = true });
        Assert.DoesNotContain("CREATE TRIGGER", m.Sql);
        Assert.Contains("main.trg_old uses a table that is dropped: it is dropped too.", m.Warnings);
        Assert.Null((await RunAsync(p, m.Sql)).Error);
        Assert.Equal(0, Long(p.TargetPath, "SELECT count(*) FROM sqlite_schema WHERE name IN ('old', 'trg_old')"));
    }

    [Fact]
    public async Task Names_fold_case_for_ascii_letters_only_as_sqlite_does()
    {
        await using var p = await OpenAsync("CREATE TABLE \"Été\" (a); CREATE TABLE \"été\" (b); CREATE TABLE Plain (c);", "CREATE TABLE \"Été\" (a); CREATE TABLE plain (c);");
        var r = await CompareAsync(p);
        Assert.Equal(CompareClass.Identical, r.Items.Single(i => i.Kind == CompareObjectKind.Table && i.Name == "Été").Class);
        Assert.Equal(CompareClass.SourceOnly, r.Items.Single(i => i.Kind == CompareObjectKind.Table && i.Name == "été").Class);
        Assert.Equal(CompareClass.Identical, Item(r, CompareObjectKind.Table, "plain").Class);
    }

    [Theory]
    [InlineData("VARCHAR (10)", "VARCHAR(10)")]
    [InlineData("decimal( 10 , 2 )", "DECIMAL(10,2)")]
    [InlineData("unsigned   big int", "UNSIGNED BIG INT")]
    [InlineData("", "")]
    public void Declared_types_are_written_one_way(string type, string canonical) => Assert.Equal(canonical, SqliteSchemaCompare.CanonicalType(type));

    [Fact]
    public void A_definition_from_a_saved_model_must_be_one_create_statement()
    {
        var d = new SqliteSchemaCompare();
        var crafted = new ModelTable { Schema = "main", Name = "x", Columns = [], Definition = "CREATE TABLE x (a); DROP TABLE users" };
        Assert.Contains("is not one CREATE TABLE statement", Assert.Throws<InvalidOperationException>(() => d.CreateTable(crafted)).Message);
        Assert.Equal("CREATE TABLE \"main\".\"x\" (a);", d.CreateTable(crafted with { Definition = "CREATE TABLE x (a);" }));
        // A table without its CREATE TABLE (a hand-made file) is refused, not written from unchecked parts.
        var parts = crafted with { Definition = null, Checks = [new ModelCheck { Name = "c", Expression = "CHECK (1)); DROP TABLE users; --" }] };
        Assert.Contains("has no CREATE TABLE", Assert.Throws<InvalidOperationException>(() => d.CreateTable(parts)).Message);
        // A saved file may keep IF NOT EXISTS or a schema on the index name: the script names the index once, in main.
        Assert.Equal("CREATE INDEX IF NOT EXISTS \"main\".\"ix\" ON x (a);", d.CreateIndex(crafted, new ModelIndex { Name = "ix", Columns = ["a"], Definition = "CREATE INDEX IF NOT EXISTS ix ON x (a)" }));
        Assert.Equal("CREATE INDEX \"main\".\"ix\" ON x (a);", d.CreateIndex(crafted, new ModelIndex { Name = "ix", Columns = ["a"], Definition = "CREATE INDEX main.ix ON x (a)" }));
        var index = new ModelIndex { Name = "ix", Columns = ["a"], Definition = "CREATE INDEX ix ON x (a); DELETE FROM x" };
        Assert.Throws<InvalidOperationException>(() => d.CreateIndex(crafted, index));
    }

    [Fact]
    public async Task A_read_only_grant_cannot_run_the_migration_and_the_file_is_unchanged()
    {
        await using var p = await OpenAsync("CREATE TABLE t (a, b);", "CREATE TABLE t (a); INSERT INTO t VALUES (1);", FileAccessMode.ReadOnly);
        var m = await MigrationAsync(p, await CompareAsync(p));
        var bytes = await File.ReadAllBytesAsync(p.TargetPath);
        var done = await RunAsync(p, m.Sql);
        Assert.NotNull(done.Error);
        Assert.Contains("read-only", done.Error!.Message);
        await p.H.Rpc.TxRollback(new SessionRef { SessionId = p.Target });
        Assert.Equal(bytes, await File.ReadAllBytesAsync(p.TargetPath));
    }

    [Fact]
    public async Task The_capability_is_on_and_a_saved_model_compares_against_a_live_file()
    {
        await using var p = await OpenAsync("CREATE TABLE t (a INTEGER PRIMARY KEY, b TEXT);", "CREATE TABLE t (a INTEGER PRIMARY KEY);");
        var caps = await p.H.Rpc.SessionCapabilities(new SessionRef { SessionId = p.Target });
        Assert.True(caps.SchemaCompare.Available);
        Assert.True(caps.DataCompare.Available);
        var file = await p.H.Rpc.SchemaCompareExportModel(new SchemaExportParams { SessionId = p.Source, Database = "main" });
        var model = await File.ReadAllTextAsync(file.Path);
        Assert.Contains("CREATE TABLE t (a INTEGER PRIMARY KEY, b TEXT)", model); // the definition travels with the model
        var picked = Path.Combine(p.H.Dir, "source.qschema.json");
        File.Copy(file.Path, picked);
        var r = await p.H.Rpc.SchemaCompareRun(new SchemaCompareParams
        {
            Source = new CompareSide { FileToken = "x", FilePath = picked }, Target = new CompareSide { SessionId = p.Target, Database = "main" },
        });
        Assert.Equal(CompareClass.Different, Item(r, CompareObjectKind.Table, "t").Class);

        // The same file with a second statement slipped into a definition is refused when it is read (untrusted input, §3).
        var tampered = Path.Combine(p.H.Dir, "tampered.qschema.json");
        File.WriteAllText(tampered, model.Replace("CREATE TABLE t (a INTEGER PRIMARY KEY, b TEXT)", "CREATE TABLE t (a INTEGER PRIMARY KEY, b TEXT); DROP TABLE t"));
        var refused = await Assert.ThrowsAsync<QuerithmException>(() => p.H.Rpc.SchemaCompareRun(new SchemaCompareParams
        {
            Source = new CompareSide { FileToken = "x", FilePath = tampered }, Target = new CompareSide { SessionId = p.Target, Database = "main" },
        }));
        Assert.Equal(("compareFile", "tampered.qschema.json cannot be used: the definition of table main.t is more than one statement."), (refused.Code, refused.Message));
    }

    // ------------------------------------------------------------------ dialect units

    [Theory]
    [InlineData("CREATE TABLE \"T\" ( a  INTEGER )", "create table t (A integer)", true)]
    [InlineData("CREATE TABLE t (a INTEGER) STRICT", "CREATE TABLE t (a INTEGER)", false)]
    [InlineData("CREATE TABLE t (a TEXT DEFAULT 'x')", "CREATE TABLE t (a TEXT DEFAULT 'X')", false)] // literals keep their case
    [InlineData("CREATE TABLE IF NOT EXISTS main.t (a) -- note", "CREATE TABLE t(a)", true)]
    [InlineData("CREATE TABLE t (\"été\" INT, \"Été\" INT, CHECK (\"été\" > 0))", "CREATE TABLE t (\"été\" INT, \"Été\" INT, CHECK (\"Été\" > 0))", false)] // ASCII folding only
    [InlineData("CREATE TABLE t (été INT)", "CREATE TABLE t (\"été\" INT)", true)] // a non-ASCII name reads bare
    public void Definitions_compare_on_tokens_without_their_header(string a, string b, bool same)
    {
        var d = new SqliteSchemaCompare();
        Assert.Equal(same, d.NormalizeBody(d.WithoutHeader(a)) == d.NormalizeBody(d.WithoutHeader(b)));
    }

    [Fact]
    public void The_create_table_shape_reads_collations_generated_columns_checks_and_options()
    {
        var shape = SqliteTableShapeAccess.Parse("""
            CREATE TABLE t (
              id INTEGER CONSTRAINT pk PRIMARY KEY AUTOINCREMENT,
              name TEXT COLLATE NOCASE CHECK (length(name) > 0),
              price DECIMAL(10, 2) DEFAULT (0.0),
              total AS (price * 2) STORED,
              "as" TEXT, -- a column named like a keyword
              CONSTRAINT positive CHECK (price >= 0)
            ) WITHOUT ROWID, STRICT
            """);
        Assert.Equal(["id", "name", "price", "total", "as"], shape.Columns);
        Assert.Equal("NOCASE", shape.Collation("name"));
        Assert.Equal(("price * 2", true), shape.Generated("total"));
        Assert.Equal([(null, "CHECK (length(name) > 0)"), ("positive", "CHECK (price >= 0)")], shape.Checks);
        Assert.Equal("pk", shape.PrimaryKeyName);
        Assert.True(shape.WithoutRowid && shape.Strict && shape.AutoIncrement);
    }

    [Fact]
    public void A_rebuild_copies_rowids_unless_the_new_rowid_alias_is_copied()
    {
        var d = new SqliteSchemaCompare();
        static ModelTable T(string def, params ModelColumn[] cols) => new() { Schema = "main", Name = "t", Columns = cols, Definition = def };
        static ModelColumn C(string name, string? identity = null) => new() { Name = name, Type = "", Identity = identity };
        var plain = d.RebuildTable(T("CREATE TABLE t (a)", C("a")), T("CREATE TABLE t (a, b)", C("a"), C("b")), [("a", "a")], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.Contains("INSERT INTO \"main\".\"_querithm_new_t\" (rowid, \"a\") SELECT rowid, \"a\" FROM \"main\".\"t\";", plain);
        var alias = d.RebuildTable(T("CREATE TABLE t (id INTEGER PRIMARY KEY)", C("id", "rowid alias")), T("CREATE TABLE t (id INTEGER PRIMARY KEY, b)", C("id", "rowid alias"), C("b")),
            [("id", "id")], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "_querithm_new_t" });
        Assert.Contains("INSERT INTO \"main\".\"_querithm_new_t_2\" (\"id\") SELECT \"id\" FROM \"main\".\"t\";", alias);
        var named = d.RebuildTable(T("CREATE TABLE t (rowid, b)", C("rowid"), C("b")), T("CREATE TABLE t (rowid, b, c)", C("rowid"), C("b"), C("c")), [("rowid", "rowid")], new HashSet<string>());
        Assert.Contains("(_rowid_, \"rowid\") SELECT _rowid_, \"rowid\"", named[1]);
        Assert.Equal("ALTER TABLE \"main\".\"_querithm_new_t\" RENAME TO \"t\";", named[^1]);
    }
}

/// <summary>Test view of the internal CREATE TABLE shape.</summary>
static class SqliteTableShapeAccess
{
    public sealed record View(string[] Columns, Func<string, string?> Collation, Func<string, (string?, bool)> Generated, (string?, string)[] Checks, string? PrimaryKeyName,
        bool WithoutRowid, bool Strict, bool AutoIncrement);

    public static View Parse(string sql)
    {
        var s = SqliteTableShape.Parse(sql)!;
        return new View(s.Columns.Select(c => c.Name).ToArray(), n => s.Find(n)?.Collation, n => (s.Find(n)?.Generated, s.Find(n)?.Stored == true),
            s.Checks.Select(c => (c.Name, c.Expression)).ToArray(), s.PrimaryKeyName, s.WithoutRowid, s.Strict, s.AutoIncrement);
    }
}
