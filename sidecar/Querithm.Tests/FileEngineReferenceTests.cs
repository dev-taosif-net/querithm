using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Tests;

/// <summary>
/// Completion Phase 2 slice 1b: Find usages and Rename on SQLite and DuckDB, the parts that are theirs alone (the shared
/// query-level cases run in <see cref="ScopedReferenceTests"/>): SQLite triggers, quoting and case, DuckDB macros and
/// sequences, and which definitions the engine updates by itself.
/// </summary>
public class FileEngineReferenceTests
{
    static RefContext Ctx(string schema = "main") => new()
    {
        DefaultSchema = schema,
        Columns = (s, t) => (s.ToLowerInvariant(), t.ToLowerInvariant()) switch
        {
            ("main", "orders") => ["id", "customer_id", "order_date"],
            ("main", "customers") => ["id", "name"],
            _ => null,
        },
        SchemasOf = n => n.ToLowerInvariant() is "orders" or "customers" or "seq" or "m" or "v" ? ["main"] : [],
    };

    static readonly IReferenceFinder Sqlite = SqliteCompletion.References;
    static readonly IReferenceFinder DuckDb = DuckDbLanguageService.References;

    static RefTarget Column(string table, string column) => new(RefKind.Column, "main", table, column);
    static RefTarget Table(string table) => new(RefKind.Table, "main", table);

    static List<(int Offset, RefConfidence Confidence)> Hits(IReferenceFinder f, string sql, RefTarget target) =>
        f.Find(sql, target, Ctx()).Hits.Select(h => (h.Offset, h.Confidence)).ToList();

    static int At(string sql, string part, int nth = 0, int add = 0)
    {
        var at = -1;
        for (var k = 0; k <= nth; k++) at = sql.IndexOf(part, at + 1, StringComparison.Ordinal);
        Assert.True(at >= 0, $"'{part}' #{nth} not in the text");
        return at + add;
    }

    const string Trigger =
        "CREATE TRIGGER tr AFTER UPDATE OF order_date ON orders WHEN NEW.order_date IS NOT NULL BEGIN " +
        "UPDATE customers SET name = 'x' WHERE id = NEW.customer_id; INSERT INTO orders (id) VALUES (OLD.id); END";

    [Fact]
    public void A_sqlite_trigger_references_its_table_the_update_of_list_and_new_and_old()
    {
        Assert.Equal([(At(Trigger, "ON orders", 0, 3), RefConfidence.Exact), (At(Trigger, "INTO orders", 0, 5), RefConfidence.Exact)],
            Hits(Sqlite, Trigger, Table("orders")));
        Assert.Equal([(At(Trigger, "UPDATE customers", 0, 7), RefConfidence.Exact)], Hits(Sqlite, Trigger, Table("customers")));
        Assert.Equal([(At(Trigger, "OF order_date", 0, 3), RefConfidence.Exact), (At(Trigger, "NEW.order_date", 0, 4), RefConfidence.Exact)],
            Hits(Sqlite, Trigger, Column("orders", "order_date")));
        Assert.Equal([(At(Trigger, "NEW.customer_id", 0, 4), RefConfidence.Exact)], Hits(Sqlite, Trigger, Column("orders", "customer_id")));
        // orders.id: the INSERT's column list and OLD.id; the UPDATE's bare id is customers'.
        Assert.Equal([(At(Trigger, "(id)", 0, 1), RefConfidence.Exact), (At(Trigger, "OLD.id", 0, 4), RefConfidence.Exact)],
            Hits(Sqlite, Trigger, Column("orders", "id")));
        Assert.Equal([(At(Trigger, "WHERE id", 0, 6), RefConfidence.Exact)], Hits(Sqlite, Trigger, Column("customers", "id")));
    }

    /// <summary>OPEN-ITEMS 2026-12-09 (written down for ClickHouse, the same in DuckDB): a lambda's parameter hides a column of its name.</summary>
    [Fact]
    public void A_duckdb_lambdas_parameter_is_not_a_column_and_a_json_arrow_reads_one()
    {
        const string sql = "SELECT list_transform(l, id -> id + customer_id), list_filter(l, lambda id, i: id > i), coalesce(id -> '$.x', id ->> 'y'), [list_reduce(l, (id, y) -> id + y), id] FROM orders";
        Assert.Equal([(At(sql, "id -> '"), RefConfidence.Exact), (At(sql, "id ->>"), RefConfidence.Exact), (At(sql, ", id]", 0, 2), RefConfidence.Exact)],
            Hits(DuckDb, sql, Column("orders", "id")));
        Assert.Equal([(At(sql, "customer_id"), RefConfidence.Exact)], Hits(DuckDb, sql, Column("orders", "customer_id")));
        Assert.Null(DuckDb.TargetAt(sql, At(sql, "id + customer_id"), Ctx()));
        // SQLite has no lambdas: its arrow always reads JSON.
        const string json = "SELECT coalesce(id -> customer_id, id) FROM orders";
        Assert.Equal(2, Hits(Sqlite, json, Column("orders", "id")).Count);
        // Anywhere else the arrow is JSON's, whatever is right of it: hidden, the view that reads the column was not created again.
        foreach (var text in new[]
        {
            "SELECT (id -> k)::VARCHAR AS x FROM orders", "SELECT CAST(id -> k AS VARCHAR) FROM orders", "SELECT coalesce(id -> k, '') FROM orders", "SELECT (id -> $1) FROM orders",
            "SELECT (coalesce(id, k) -> k) FROM orders", "SELECT id -> k FROM orders", "SELECT list_transform(l, x -> (id -> k)) FROM orders", "SELECT list_transform(l, (x -> (id -> k))) FROM orders",
            "SELECT list_transform(CAST((id -> k) AS VARCHAR[]), (x -> x)) FROM orders", "SELECT list_transform((id -> k), (x -> x)) FROM orders", "SELECT list_filter(l, ((id -> k) = x)) FROM orders",
        })
            Assert.Equal([(At(text, "id"), RefConfidence.Exact)], Hits(DuckDb, text, Column("orders", "id")));
        // As the catalog writes a lambda: in brackets of its own. Taken for JSON, a rename wrote `y -> list_transform(l, y -> y * 10 + y)`.
        foreach (var text in new[]
        {
            "SELECT list_transform(l, (id -> (id + 1))) FROM orders", "SELECT list_reduce(l, (main.\"row\"(id, y) -> (id + y))) FROM orders", "SELECT list_reduce(l, ((id, y) -> (id + y)), 0) FROM orders",
            "SELECT list_transform(l, (id -> list_transform(l, (y -> ((id * 10) + y))))) FROM orders", "SELECT l.list_transform(id -> id + 1) FROM orders", "SELECT list_transform(l, ((id -> (id)))) FROM orders",
            "SELECT COLUMNS(id -> id LIKE 'n%') FROM orders", // its first argument, over the names of the columns
        })
            Assert.Empty(Hits(DuckDb, text, Column("orders", "id")));
        // Text still being typed.
        foreach (var part in new[] { "SELECT f(-> id FROM orders", "SELECT list_transform(l, ) -> id", "SELECT list_filter(l, lambda", "SELECT list_filter(l, lambda id", "-> id" })
            Assert.All(Hits(DuckDb, part, Column("orders", "id")), h => Assert.InRange(h.Offset, 0, part.Length));
    }

    /// <summary>A macro may hand its argument to a function that takes a lambda, or read JSON with it: nothing in the text says which.</summary>
    [Fact]
    public void An_arrow_in_a_macros_argument_is_only_possibly_a_columns()
    {
        const string sql = "SELECT m(l, (id -> (id + 1))), m(id -> '$.a'), id FROM orders";
        var hits = Hits(DuckDb, sql, Column("orders", "id"));
        Assert.Equal([RefConfidence.Possible, RefConfidence.Possible, RefConfidence.Exact, RefConfidence.Exact], hits.Select(h => h.Confidence));
    }

    /// <summary>Only the first overload's parameters were known: in a later one the parameter was taken for the column, and the macro then counted something else.</summary>
    [Theory]
    [InlineData("CREATE MACRO m(x) AS (SELECT count(*) FROM orders WHERE id > x), (lim, id) AS (SELECT count(*) FROM orders WHERE customer_id > id + lim)")]
    [InlineData("CREATE MACRO m(x) AS TABLE (SELECT id FROM orders WHERE id > x), (lim, id) AS TABLE (SELECT customer_id FROM orders WHERE customer_id > id)")]
    [InlineData("CREATE MACRO m(x, y := (1 + 2)) AS (SELECT id + 1 FROM orders), (id INTEGER, y := [1, 2]) AS (SELECT id FROM orders)")]
    public void A_name_that_is_a_parameter_of_its_own_overload_is_only_possibly_the_column(string sql)
    {
        var second = sql.IndexOf("), (", StringComparison.Ordinal);
        var hits = Hits(DuckDb, sql, Column("orders", "id"));
        Assert.Contains(hits, h => h.Offset < second);
        Assert.Contains(hits, h => h.Offset > second);
        Assert.All(hits, h => Assert.Equal(h.Offset < second ? RefConfidence.Exact : RefConfidence.Possible, h.Confidence));
        Assert.Null(DuckDb.TargetAt(sql, sql.LastIndexOf("id", StringComparison.Ordinal), Ctx()));
        // Renamed as a name of the script's own, it stays within its overload.
        Assert.Equal(hits.Where(h => h.Offset > second).Select(h => h.Offset), DuckDb.LocalOccurrences(sql, sql.LastIndexOf("id", StringComparison.Ordinal))!.Select(o => o.Offset).Where(o => o > sql.IndexOf(") AS", second + 4, StringComparison.Ordinal)));
        Assert.All(DuckDb.LocalOccurrences(sql, sql.LastIndexOf("id", StringComparison.Ordinal))!, o => Assert.True(o.Offset > second));
    }

    /// <summary>A table macro's select list may hold "(a) AS b" after a comma: no overload begins there.</summary>
    [Fact]
    public void A_bracketed_column_in_a_table_macro_is_no_parameter_list()
    {
        const string sql = "CREATE MACRO m(x) AS TABLE SELECT customer_id, (id) AS n FROM orders WHERE id > x";
        Assert.Equal([RefConfidence.Exact, RefConfidence.Exact], Hits(DuckDb, sql, Column("orders", "id")).Select(h => h.Confidence));
    }

    [Theory]
    [InlineData("SELECT m(id := 3, y => id) FROM orders", "id) FROM")]
    [InlineData("SELECT {'a': id}, struct_pack(id := customer_id) FROM orders", "id}")]
    public void The_name_of_a_named_argument_is_no_column(string sql, string only)
    {
        Assert.Equal([(At(sql, only), RefConfidence.Exact)], Hits(DuckDb, sql, Column("orders", "id")));
        Assert.Null(DuckDb.TargetAt(sql, At(sql, "id :="), Ctx()));
    }

    [Fact]
    public void A_sqlite_trigger_header_and_new_old_resolve_under_the_cursor()
    {
        Assert.Equal(Table("orders"), Sqlite.TargetAt(Trigger, At(Trigger, "ON orders", 0, 4), Ctx()));
        Assert.Equal(Column("orders", "order_date"), Sqlite.TargetAt(Trigger, At(Trigger, "OF order_date", 0, 4), Ctx()));
        Assert.Equal(Column("orders", "customer_id"), Sqlite.TargetAt(Trigger, At(Trigger, "NEW.customer_id", 0, 5), Ctx()));
        Assert.Equal(Column("customers", "name"), Sqlite.TargetAt(Trigger, At(Trigger, "SET name", 0, 5), Ctx()));
        Assert.Null(Sqlite.TargetAt(Trigger, At(Trigger, "tr ", 0, 1), Ctx())); // the trigger's own name
    }

    [Theory]
    [InlineData("BEGIN")]
    [InlineData("END")]
    public void A_trigger_begin_or_end_under_the_cursor_is_no_symbol(string word)
    {
        // Review 1b round 1: these tokens are in no unit; F2 there threw on an empty scope.
        var at = At(Trigger, word, 0, 1);
        Assert.Null(Sqlite.TargetAt(Trigger, at, Ctx()));
        Assert.Null(Sqlite.LocalOccurrences(Trigger, at));
    }

    [Fact]
    public void A_duckdb_table_macro_named_like_a_table_is_no_reference_to_it()
    {
        // Review 1b round 1: macros and tables are separate namespaces; the macro's header is no hit for table orders.
        const string sql = "CREATE MACRO orders() AS TABLE SELECT 1 AS x";
        Assert.Empty(Hits(DuckDb, sql, Table("orders")));
        Assert.Equal(new RefTarget(RefKind.Function, "main", "orders"), DuckDb.TargetAt(sql, At(sql, "orders"), Ctx()));
    }

    [Fact]
    public void A_statement_after_a_trigger_is_no_longer_in_it()
    {
        // NEW.id after the trigger's END is no trigger row: no hit for orders.id (NEW is no alias there).
        var sql = Trigger + "; SELECT n.id FROM customers n";
        Assert.DoesNotContain(Hits(Sqlite, sql, Column("orders", "id")), h => h.Offset > Trigger.Length);
        Assert.Equal([(At(sql, "n.id", 0, 2), RefConfidence.Exact)], Hits(Sqlite, sql, Column("customers", "id")).Where(h => h.Offset > Trigger.Length));
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public void Names_match_whatever_their_case_and_quotes(string engine)
    {
        var f = engine == "sqlite" ? Sqlite : DuckDb;
        const string sql = "SELECT ORDERS.\"ID\", o.Order_Date FROM \"Orders\" o, orders WHERE \"orders\".id > 0";
        var hits = Hits(f, sql, Column("orders", "id"));
        Assert.Equal([At(sql, "\"ID\""), At(sql, ".id", 0, 1)], hits.Select(h => h.Offset));
        Assert.Contains((At(sql, "Order_Date"), RefConfidence.Exact), Hits(f, sql, Column("orders", "order_date")));
        Assert.Equal(3, Hits(f, sql, Table("orders")).Count(h => h.Offset < At(sql, "WHERE")));
    }

    [Fact]
    public void Sqlite_brackets_and_backticks_quote_names_and_a_rename_keeps_a_name_quoted()
    {
        const string sql = "SELECT [order_date], `id` FROM [orders]";
        Assert.Equal([At(sql, "[order_date]")], Hits(Sqlite, sql, Column("orders", "order_date")).Select(h => h.Offset));
        Assert.Equal([At(sql, "`id`")], Hits(Sqlite, sql, Column("orders", "id")).Select(h => h.Offset));
        Assert.Equal([At(sql, "[orders]")], Hits(Sqlite, sql, Table("orders")).Select(h => h.Offset));
        Assert.Equal("\"placed_on\"", Sqlite.Rename("[order_date]", "placed_on"));
        Assert.Equal("placed_on", Sqlite.Rename("order_date", "placed_on"));
        Assert.Equal("\"order\"", Sqlite.Rename("order_date", "order")); // a keyword
        Assert.Equal("\"two words\"", Sqlite.Rename("x", "two words"));
        Assert.Equal("\"a\"\"b\"", DuckDb.Rename("x", "a\"b"));
        Assert.Equal("\"select\"", DuckDb.Rename("x", "select"));
    }

    [Fact]
    public void Sqlite_follows_a_rename_in_views_and_triggers_and_duckdb_does_not()
    {
        Assert.True(Sqlite.ServerTracked("CREATE VIEW v AS SELECT 1", ObjectKind.View));
        Assert.True(Sqlite.ServerTracked(Trigger, ObjectKind.Trigger));
        Assert.False(DuckDb.ServerTracked("CREATE VIEW v AS SELECT 1", ObjectKind.View));
        Assert.False(DuckDb.ServerTracked("CREATE MACRO m(x) AS x", ObjectKind.Func));
    }

    const string Macro = "CREATE MACRO m(id, d := 1) AS (SELECT max(order_date) FROM orders WHERE orders.id = id AND customer_id > d)";

    [Fact]
    public void A_duckdb_macro_parameter_named_like_a_column_is_only_possible()
    {
        var hits = Hits(DuckDb, Macro, Column("orders", "id"));
        Assert.Equal([(At(Macro, "orders.id", 0, 7), RefConfidence.Exact), (At(Macro, "= id", 0, 2), RefConfidence.Possible)], hits);
        Assert.Equal("macro: an unqualified name may also be one of its parameters",
            DuckDb.Find(Macro, Column("orders", "id"), Ctx()).Hits.Single(h => h.Confidence == RefConfidence.Possible).Reason);
        Assert.Equal([(At(Macro, "customer_id"), RefConfidence.Exact)], Hits(DuckDb, Macro, Column("orders", "customer_id")));
        // The parameter highlights with its uses; it is no column under the cursor.
        Assert.Equal([(At(Macro, "id,"), 2), (At(Macro, "= id", 0, 2), 2)], DuckDb.LocalOccurrences(Macro, At(Macro, "= id", 0, 2))!);
        Assert.Null(DuckDb.TargetAt(Macro, At(Macro, "= id", 0, 3), Ctx()));
    }

    [Fact]
    public void A_duckdb_macro_is_found_by_its_header_and_its_calls()
    {
        var sql = Macro + "; SELECT m(1), main.m(2), x.m FROM orders x";
        var scan = DuckDb.Find(sql, new RefTarget(RefKind.Function, "main", "m"), Ctx());
        Assert.Equal([At(sql, "m("), At(sql, "SELECT m(", 0, 7), At(sql, "main.m(", 0, 5)], scan.Hits.Select(h => h.Offset));
        Assert.True(scan.Hits[0].Definition);
        Assert.Equal(new RefTarget(RefKind.Function, "main", "m"), DuckDb.TargetAt(sql, At(sql, "m("), Ctx()));
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public void A_references_list_belongs_to_the_referenced_table_alone(string engine)
    {
        // Review 1b round 4: the table after REFERENCES owns only its own column list; the created table keeps its columns.
        var f = engine == "sqlite" ? Sqlite : DuckDb;
        const string sql = "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INT REFERENCES customers(id))";
        Assert.Equal([(At(sql, "id"), RefConfidence.Exact)], Hits(f, sql, Column("orders", "id")));
        Assert.Equal([(At(sql, "(id)", 0, 1), RefConfidence.Exact)], Hits(f, sql, Column("customers", "id")));
        Assert.Equal(Column("customers", "id"), f.TargetAt(sql, At(sql, "(id)", 0, 1), Ctx()));
        // A key that references its own table.
        const string self = "CREATE TABLE orders (id INTEGER, customer_id INT REFERENCES orders(id))";
        Assert.Equal([(At(self, "id"), RefConfidence.Exact), (At(self, "(id)", 0, 1), RefConfidence.Exact)], Hits(f, self, Column("orders", "id")));
    }

    [Fact]
    public void A_table_named_like_a_macro_is_no_call_of_it()
    {
        // Review 1b round 2: CREATE TABLE t (…), INSERT INTO t (a) and CREATE VIEW t(a) are no calls of macro t; a table
        // macro read in FROM is.
        const string sql = "CREATE TABLE t (a INTEGER); INSERT INTO t (a) VALUES (1); CREATE VIEW t(a) AS SELECT 1; SELECT * FROM t(1); SELECT t(2)";
        var hits = DuckDb.Find(sql, new RefTarget(RefKind.Function, "main", "t"), Ctx()).Hits;
        Assert.Equal([At(sql, "t(1)"), At(sql, "t(2)")], hits.Select(h => h.Offset));
        Assert.All(hits, h => Assert.False(h.Definition));
    }

    [Theory]
    [InlineData("CREATE TABLE c (x INTEGER REFERENCES orders(id))", "orders(id)")]
    [InlineData("CREATE UNIQUE INDEX ix ON orders(customer_id)", "orders(customer_id)")]
    [InlineData("CREATE INDEX ix ON main.orders (order_date)", "orders (order_date)")]
    public void References_and_index_targets_name_the_table_and_are_no_macro_call(string sql, string part)
    {
        // Review 1b round 3: the table after REFERENCES and after CREATE INDEX … ON.
        foreach (var f in new[] { Sqlite, DuckDb })
        {
            Assert.Contains((At(sql, part), RefConfidence.Exact), Hits(f, sql, Table("orders")));
            Assert.Empty(f.Find(sql, new RefTarget(RefKind.Function, "main", "orders"), Ctx()).Hits);
        }
    }

    [Fact]
    public void A_duckdb_sequence_is_found_inside_nextval()
    {
        const string sql = "CREATE TABLE t (id INTEGER DEFAULT nextval('seq'), k INTEGER DEFAULT nextval('main.seq')); SELECT 'seq'";
        var hits = DuckDb.Find(sql, new RefTarget(RefKind.Sequence, "main", "seq"), Ctx()).Hits;
        Assert.Equal([(At(sql, "'seq'", 0, 1), 3), (At(sql, "main.seq", 0, 5), 3)], hits.Select(h => (h.Offset, h.Length)));
    }

    [Fact]
    public void Duckdb_view_ddl_names_its_view()
    {
        const string sql = "ALTER VIEW v RENAME TO w; DROP VIEW IF EXISTS main.v; CREATE OR REPLACE VIEW v AS SELECT 1";
        var hits = DuckDb.Find(sql, new RefTarget(RefKind.View, "main", "v"), Ctx()).Hits;
        Assert.Equal([At(sql, "v RENAME"), At(sql, "main.v", 0, 5), At(sql, "VIEW v AS", 0, 5)], hits.Select(h => h.Offset));
        Assert.True(hits[2].Definition);
        Assert.Equal(new RefTarget(RefKind.View, "main", "v"), DuckDb.TargetAt(sql, At(sql, "VIEW v AS", 0, 5), Ctx()));
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public void Strings_and_comments_are_never_references(string engine)
    {
        var f = engine == "sqlite" ? Sqlite : DuckDb;
        const string sql = "SELECT 'orders', /* orders */ id -- orders\nFROM customers";
        Assert.Empty(Hits(f, sql, Table("orders")));
        Assert.Empty(Hits(f, sql, Column("orders", "id")));
    }

    // ------------------------------------------------------------- OPEN-ITEMS 2026-12-06: two review nits (slice 1b round 5)

    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public void A_create_table_of_thousands_of_columns_with_references_stays_linear(string engine)
    {
        var f = engine == "sqlite" ? Sqlite : DuckDb;
        // Before: every bare name of the target column walked back to the table's '(' to look for a REFERENCES list
        // (quadratic when the name repeats: 5,000 generated columns that each read id).
        var sql = "CREATE TABLE orders (id INTEGER, " + string.Join(", ", Enumerable.Range(0, 5000).Select(k => $"x{k} INTEGER AS (id + {k})"))
                  + ", customer_id INTEGER REFERENCES customers(id))";
        var target = Column("orders", "id");
        Assert.Equal(5001, Hits(f, sql, target).Count); // also the warm-up
        var best = double.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            f.Find(sql, target, Ctx());
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
        }
        // A/B 2026-12-07 (Release, minimum of 5 passes, two alternating rounds, i5-1335U under other builds): SQLite
        // 86–132 ms at HEAD, 59–104 ms now: at 5,000 columns the old walk was a small part of Find. The bound only catches a
        // gross regression (HEAD passes it too); the numbers are the record.
        Assert.True(best < 2000, $"{engine}: Find on 5,000 columns took {best:F1} ms");
    }

    static RefContext TwoSchemas() => new()
    {
        DefaultSchema = "main",
        Columns = (s, t) => t.Equals("orders", StringComparison.OrdinalIgnoreCase) ? ["id", "order_date"] : null,
        SchemasOf = n => n.Equals("orders", StringComparison.OrdinalIgnoreCase) ? ["main", "aux"] : [],
    };

    [Theory]
    [InlineData("CREATE TABLE aux.c (x INTEGER REFERENCES orders(id))", "orders(id)")]
    [InlineData("CREATE INDEX aux.ix ON orders (order_date)", "orders (order_date)")]
    [InlineData("CREATE UNIQUE INDEX IF NOT EXISTS aux.ix ON orders (order_date)", "orders (order_date)")]
    [InlineData("ALTER TABLE aux.c ADD COLUMN x INTEGER REFERENCES orders(id)", "orders(id)")]
    public void Sqlite_reads_an_unqualified_related_table_in_the_created_objects_schema(string sql, string part)
    {
        // SQLite: the table after REFERENCES or CREATE INDEX s.ix ON is in schema s. Before: main.orders (the search order).
        var aux = new RefTarget(RefKind.Table, "aux", "orders");
        Assert.Equal([(At(sql, part), RefConfidence.Exact)], Sqlite.Find(sql, aux, TwoSchemas()).Hits.Select(h => (h.Offset, h.Confidence)));
        Assert.Empty(Sqlite.Find(sql, Table("orders"), TwoSchemas()).Hits);
        Assert.Equal(aux, Sqlite.TargetAt(sql, At(sql, part, 0, 1), TwoSchemas()));
        if (sql.Contains("(id)"))
            Assert.Equal([At(sql, "(id", 0, 1)], Sqlite.Find(sql, new RefTarget(RefKind.Column, "aux", "orders", "id"), TwoSchemas()).Hits.Select(h => h.Offset));
        // DuckDB resolves it on its search path, as before (main first, the other schema makes it possible).
        Assert.Equal([(At(sql, part), RefConfidence.Possible)], DuckDb.Find(sql, Table("orders"), TwoSchemas()).Hits.Select(h => (h.Offset, h.Confidence)));
    }
}
