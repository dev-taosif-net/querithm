using System.Collections.Concurrent;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Tests;

/// <summary>
/// Completion audit 2026-11-25, the low items carried from Phase 1 and fixed on 2026-12-08, in tier 2 of the engines
/// that share the PostgreSQL completion engine. Each case failed before its fix.
/// </summary>
[Collection("lang-caches")] // sets the static PgTier2Completion.OnError: nothing else may run meanwhile
public class Tier2LowItemsTests
{
    static SnapColumn C(string name, string type = "integer") => new() { Name = name, Type = type };

    static SchemaSnapshot Shop(string engine, params SnapObject[] extra)
    {
        var upper = engine == "oracle";
        string N(string s) => upper ? s.ToUpperInvariant() : s;
        var schema = engine switch { "pg" => "public", "mysql" => "shop", "oracle" => "APP", _ => "main" };
        return new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects =
            [
                new SnapObject { Id = 1, Schema = schema, Name = N("orders"), Kind = ObjectKind.Table, Columns = [C(N("id")), C(N("customer_id")), C(N("status"), "text"), C(N("total"), "numeric")] },
                new SnapObject { Id = 2, Schema = schema, Name = N("emp"), Kind = ObjectKind.Table, Columns = [C(N("empno")), C(N("ename"), "text")] },
                .. extra,
            ],
        };
    }

    static IDialectService Service(string engine) => engine switch
    {
        "pg" => new PgLanguageService(), "mysql" => new MySqlLanguageService(), "oracle" => new OracleLanguageService(),
        "sqlite" => new SqliteLanguageService(), _ => new DuckDbLanguageService(),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "pg" => Dialect.Pg, "mysql" => Dialect.MySql, "oracle" => Dialect.Oracle, "sqlite" => Dialect.Sqlite, _ => Dialect.DuckDb,
    };

    static CompletionItem[] Items(string engine, string marked, ISchemaSource? source = null)
    {
        var at = marked.IndexOf('|');
        return Service(engine).Complete(new CompleteParams
        {
            DocId = "low-" + Guid.NewGuid(), Text = marked.Remove(at, 1), Offset = at, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop",
            Schema = engine == "oracle" ? "APP" : null,
        }, source ?? new FakeSchema(Shop(engine), "shop"), CancellationToken.None);
    }

    static void Offers(string engine, string marked, string[] must, string[] mustNot, ISchemaSource? source = null)
    {
        var labels = Items(engine, marked, source).Select(i => i.Label).ToArray();
        foreach (var m in must) Assert.True(labels.Contains(m), $"{engine}: `{marked}` should offer {m}; got [{string.Join(", ", labels.Take(60))}]");
        foreach (var m in mustNot) Assert.False(labels.Contains(m), $"{engine}: `{marked}` should not offer {m}; got [{string.Join(", ", labels.Take(60))}]");
    }

    // ------------------------------------------------------------------------------------------- SQLite json_each

    static readonly string[] JsonColumns = ["key", "value", "type", "atom", "id", "parent", "fullkey", "path"];

    [Theory]
    [InlineData("SELECT j.| FROM json_each('[1,2]') j")]
    [InlineData("SELECT t.| FROM json_tree('{\"a\":1}') AS t")]
    [InlineData("WITH x AS (SELECT * FROM json_each('[1]')) SELECT x.| FROM x")]
    public void Sqlite_json_each_and_json_tree_have_their_columns(string marked)
    {
        // Before: one made-up column named after the alias (`j`), as for a scalar function in FROM.
        Offers("sqlite", marked, must: JsonColumns, mustNot: ["j", "t", "json_each", "json_tree"]);
    }

    // ------------------------------------------------------------------------------------------- DuckDB star modifiers

    [Theory]
    [InlineData("WITH x AS (SELECT * EXCLUDE (status) FROM orders) SELECT x.| FROM x", new[] { "id", "customer_id", "total" }, new[] { "status" })]
    [InlineData("WITH x AS (SELECT * EXCLUDE status FROM orders) SELECT x.| FROM x", new[] { "id", "total" }, new[] { "status" })]
    [InlineData("WITH x AS (SELECT o.* EXCLUDE (o.status, total) FROM orders o) SELECT x.| FROM x", new[] { "id", "customer_id" }, new[] { "status", "total" })]
    [InlineData("WITH x AS (SELECT * REPLACE (upper(status) AS status) FROM orders) SELECT x.| FROM x", new[] { "id", "status", "total" }, new string[0])]
    [InlineData("WITH x AS (SELECT * RENAME (status AS state) FROM orders) SELECT x.| FROM x", new[] { "id", "state", "total" }, new[] { "status" })]
    [InlineData("SELECT d.| FROM (SELECT * EXCLUDE (id) REPLACE (total * 2 AS total) FROM orders) d", new[] { "customer_id", "status", "total" }, new[] { "id" })]
    [InlineData("WITH x AS (SELECT COLUMNS('_id$') FROM orders) SELECT x.| FROM x", new[] { "customer_id" }, new[] { "id", "status", "total", "COLUMNS", "columns" })]
    [InlineData("WITH x AS (SELECT COLUMNS(*) FROM orders) SELECT x.| FROM x", new[] { "id", "customer_id", "status", "total" }, new[] { "columns" })]
    [InlineData("WITH x AS (SELECT COLUMNS(* EXCLUDE (total)) FROM orders) SELECT x.| FROM x", new[] { "id", "status" }, new[] { "total" })]
    [InlineData("WITH x AS (SELECT COLUMNS(c -> c LIKE '%id') FROM orders) SELECT x.| FROM x", new string[0], new[] { "status", "columns" })]
    [InlineData("WITH x AS (SELECT COLUMNS('(?<=a)b') FROM orders) SELECT x.| FROM x", new string[0], new[] { "id", "status", "columns" })]
    // Gemini review 2026-12-08: a spaced `t . *` in COLUMNS, a qualified RENAME, an empty EXCLUDE ().
    [InlineData("WITH x AS (SELECT COLUMNS(o . *) FROM orders o) SELECT x.| FROM x", new[] { "id", "status" }, new string[0])]
    [InlineData("WITH x AS (SELECT o.* RENAME (o.status AS state) FROM orders o) SELECT x.| FROM x", new[] { "id", "state" }, new[] { "status" })]
    [InlineData("WITH x AS (SELECT * EXCLUDE () FROM orders) SELECT x.| FROM x", new string[0], new[] { "id", "status" })]
    // A pattern the engine refuses as too large to build gives none, quickly (it is rejected, never built).
    [InlineData("WITH x AS (SELECT COLUMNS('(a{1000}){1000}') FROM orders) SELECT x.| FROM x", new string[0], new[] { "id", "status" })]
    public void Duckdb_star_modifiers_and_columns_give_the_right_columns(string marked, string[] must, string[] mustNot)
    {
        // Before: `* EXCLUDE …` / `* REPLACE …` gave no columns, COLUMNS(…) one made-up column named after it.
        Offers("duckdb", marked, must, mustNot);
    }

    [Fact]
    public void Deeply_nested_columns_gives_no_columns_and_never_overflows_the_stack()
    {
        // Review 2026-12-08: each COLUMNS( level recursed once; about 1,000 levels ended the sidecar with a stack overflow.
        var inner = "t.*";
        for (var i = 0; i < 10_000; i++) inner = "COLUMNS(" + inner + ")";
        Offers("duckdb", "SELECT x.| FROM (SELECT " + inner + " FROM orders t) x", must: [], mustNot: ["id", "status"]);
        // A few levels still read.
        Offers("duckdb", "SELECT x.| FROM (SELECT COLUMNS(COLUMNS(t.*)) FROM orders t) x", must: ["id", "status"], mustNot: []);
    }

    [Fact]
    public void A_composite_expansion_holds_its_place_in_an_alias_list()
    {
        // `(o).*` cannot be listed: its unnamed placeholder takes the alias `a` (never offered under its own name), so `n`
        // keeps its name. Before (HEAD) the item was skipped and `a` renamed `n` away.
        Offers("pg", "SELECT d.| FROM (SELECT (o).*, 1 AS n FROM orders o) AS d(a)", must: ["a", "n"], mustNot: ["?column?"]);
    }

    [Fact]
    public void Columns_is_duckdbs_alone_elsewhere_it_is_a_function_call()
    {
        // A user function named columns on PostgreSQL still gives its one output column (review 2026-12-08).
        Offers("pg", "WITH x AS (SELECT columns(id) FROM orders) SELECT x.| FROM x", must: ["columns"], mustNot: ["id", "status"]);
    }

    // ------------------------------------------------------------------------------------------- Oracle database links

    [Theory]
    [InlineData("SELECT e.| FROM emp@remote e")]
    [InlineData("SELECT e.| FROM app.emp@remote.example.com e")]
    [InlineData("SELECT | FROM emp@remote")]
    public void Oracle_a_table_over_a_database_link_is_not_the_local_table(string marked)
    {
        // Before: the link was dropped as a comment and `emp@remote` resolved to the local APP.EMP.
        Offers("oracle", marked, must: [], mustNot: ["EMPNO", "ENAME", "E.EMPNO", "EMP.EMPNO"]);
    }

    [Fact]
    public void Oracle_a_schema_qualified_reference_to_a_remote_table_offers_no_local_columns()
    {
        // Gemini review 2026-12-08: `app.emp.|` read the local APP.EMP although the FROM item is over the link.
        Offers("oracle", "SELECT app.emp.| FROM app.emp@remote", must: [], mustNot: ["EMPNO", "ENAME"]);
        Offers("oracle", "SELECT app.emp.| FROM app.emp", must: ["EMPNO"], mustNot: []);
    }

    [Fact]
    public void Oracle_the_rest_of_the_from_clause_still_reads_after_a_database_link()
    {
        Offers("oracle", "SELECT * FROM emp@remote e JOIN orders o ON o.|", must: ["ID", "STATUS"], mustNot: ["EMPNO"]);
        Offers("oracle", "SELECT | FROM emp@remote e, orders o", must: ["O.ID", "O.STATUS"], mustNot: ["E.EMPNO", "EMPNO"]);
        // The local table still resolves.
        Offers("oracle", "SELECT e.| FROM emp e", must: ["EMPNO", "ENAME"], mustNot: []);
    }

    [Fact]
    public void Postgresql_find_usages_reads_a_sequence_name_in_nextval_as_the_server_does()
    {
        // Gemini review 2026-12-08: the schema was always folded (`"Sales"` became sales), the name never (`My_Seq`).
        var ctx = new RefContext { DefaultSchema = "public", Columns = (_, _) => null, SchemasOf = _ => ["public", "Sales"] };
        var finder = new PgReferenceFinder();
        int Hits(string text, string schema, string name) =>
            finder.Find(text, new RefTarget(RefKind.Sequence, schema, name), ctx).Hits.Count(h => h.Confidence == RefConfidence.Exact);
        Assert.Equal(1, Hits("SELECT nextval('\"Sales\".my_seq')", "Sales", "my_seq"));
        Assert.Equal(0, Hits("SELECT nextval('Sales.my_seq')", "Sales", "my_seq")); // unquoted: the schema sales
        Assert.Equal(1, Hits("SELECT nextval('My_Seq')", "public", "my_seq"));
        Assert.Equal(1, Hits("SELECT nextval('\"My_Seq\"')", "public", "My_Seq"));
        // OPEN-ITEMS 2026-12-08: a dot inside a quoted part is the name's own (the split was at it).
        Assert.Equal(1, Hits("SELECT nextval('\"a.b\"')", "public", "a.b"));
        Assert.Equal(1, Hits("SELECT nextval('\"Sales\".\"x.y\"')", "Sales", "x.y"));
        Assert.Equal(0, Hits("SELECT nextval('\"a.b\"')", "a", "b"));
    }

    // ------------------------------------------------------------------------------------------- PostgreSQL folding

    [Fact]
    public void Postgresql_folds_an_unquoted_name_on_A_to_Z_only()
    {
        // The catalog holds `Äpfel` (created unquoted: the server lowered nothing but ASCII letters).
        var snap = Shop("pg", new SnapObject { Id = 9, Schema = "public", Name = "Äpfel", Kind = ObjectKind.Table, Columns = [C("sorte", "text"), C("menge")] });
        // Before: the unquoted name folded to `äpfel` and resolved to nothing.
        Offers("pg", "SELECT a.| FROM Äpfel a", must: ["sorte", "menge"], mustNot: [], source: new FakeSchema(snap, "shop"));
        Offers("pg", "SELECT | FROM ÄPFEL", must: ["sorte", "menge"], mustNot: [], source: new FakeSchema(snap, "shop") );
        Assert.Equal("Äpfel_kiste", PgCompletionRules.FoldAsciiLower("ÄPFEL_Kiste"));
        Assert.Equal("orders", PgCompletionRules.FoldAsciiLower("Orders"));
        var same = "already_lower";
        Assert.Same(same, PgCompletionRules.FoldAsciiLower(same));
    }

    [Fact]
    public void Postgresql_find_usages_folds_an_unquoted_name_on_A_to_Z_only()
    {
        var ctx = new RefContext { DefaultSchema = "public", Columns = (_, _) => null, SchemasOf = _ => ["public"] };
        var nl = Environment.NewLine;
        var text = "SELECT sorte FROM Äpfel;" + nl + "SELECT * FROM äpfel;" + nl + "SELECT * FROM ÄPFEL;";
        var hits = new PgReferenceFinder().Find(text, new RefTarget(RefKind.Table, "public", "Äpfel"), ctx).Hits;
        // Before: every spelling folded to `äpfel`, so Rename of `Äpfel` changed none of them and Rename of `äpfel` all
        // three. Now `Äpfel` and `ÄPFEL` (which folds to it) name the table, `äpfel` is another one.
        Assert.Equal([text.IndexOf("Äpfel", StringComparison.Ordinal), text.IndexOf("ÄPFEL", StringComparison.Ordinal)],
            hits.Where(h => h.Confidence == RefConfidence.Exact).Select(h => h.Offset).OrderBy(o => o).ToArray());
    }

    // ------------------------------------------------------------------------------------------- MySQL name rules

    static FakeSchema MySqlWith(NameRules? rules, params SnapObject[] extra)
    {
        var snap = Shop("mysql", extra) with { NameRules = rules };
        return new FakeSchema(snap, "shop");
    }

    [Fact]
    public void Mysql_ansi_quotes_reads_double_quoted_names()
    {
        var ansi = MySqlWith(new NameRules { AnsiQuotes = true });
        // Before: "o" and "orders" were strings whatever the server's sql_mode, so nothing completed.
        Offers("mysql", "SELECT \"o\".| FROM \"orders\" \"o\"", must: ["id", "status"], mustNot: [], source: ansi);
        Offers("mysql", "SELECT * FROM \"orders\" WHERE |", must: ["status", "total"], mustNot: [], source: ansi);
        // Without ANSI_QUOTES "orders" stays a string: no table, no columns.
        Offers("mysql", "SELECT * FROM \"orders\" WHERE |", must: [], mustNot: ["status", "total"], source: MySqlWith(new NameRules { AnsiQuotes = false }));
    }

    [Fact]
    public void Mysql_case_sensitive_table_names_keep_Sales_and_sales_apart()
    {
        SnapObject T(long id, string name, string column) => new() { Id = id, Schema = "shop", Name = name, Kind = ObjectKind.Table, Columns = [C(column)] };
        var sensitive = MySqlWith(new NameRules { TableNamesCaseSensitive = true }, T(10, "Sales", "upper_col"), T(11, "sales", "lower_col"));
        // Before: names compared ignoring case, so either table's columns could answer for the other.
        Offers("mysql", "SELECT s.| FROM Sales s", must: ["upper_col"], mustNot: ["lower_col"], source: sensitive);
        Offers("mysql", "SELECT s.| FROM sales s", must: ["lower_col"], mustNot: ["upper_col"], source: sensitive);
        // A case the server does not hold: nothing (the server would refuse the name).
        Offers("mysql", "SELECT o.| FROM ORDERS o", must: [], mustNot: ["status"], source: sensitive);
        // A qualified list names only the database spelled so (review 2026-12-08).
        SnapObject InDb(long id, string db, string name) => new() { Id = id, Schema = db, Name = name, Kind = ObjectKind.Table, Columns = [C("x")] };
        var twoDbs = MySqlWith(new NameRules { TableNamesCaseSensitive = true }, InDb(20, "Shop", "upper_t"), InDb(21, "shop", "lower_t"));
        Offers("mysql", "SELECT * FROM Shop.|", must: ["upper_t"], mustNot: ["lower_t"], source: twoDbs);
        // Gemini review 2026-12-08: the rest of lower_case_table_names = 0. A FROM item's label compares exactly too:
        // `ORDERS.` is not `orders` (the server rejects ORDERS.id).
        Offers("mysql", "SELECT ORDERS.| FROM orders", must: [], mustNot: ["status"], source: sensitive);
        Offers("mysql", "SELECT orders.| FROM orders", must: ["status"], mustNot: [], source: sensitive);
        // `Shop` is another database than the default `shop`: its tables are listed qualified, never bare.
        var otherDb = MySqlWith(new NameRules { TableNamesCaseSensitive = true }, InDb(30, "Shop", "upper_only"));
        Offers("mysql", "SELECT * FROM |", must: ["Shop"], mustNot: ["upper_only"], source: otherDb);
        // Review 2026-12-08, measured on MySQL 8.4 with lower_case_table_names = 0: INFORMATION_SCHEMA reads in any case,
        // PERFORMANCE_SCHEMA and SYS do not (error 1049), nor do sys's views in another case (error 1146).
        Offers("mysql", "SELECT * FROM INFORMATION_SCHEMA.|", must: ["TABLES"], mustNot: [], source: sensitive);
        Offers("mysql", "SELECT t.| FROM INFORMATION_SCHEMA.TABLES t", must: ["TABLE_NAME"], mustNot: [], source: sensitive);
        Offers("mysql", "USE INFORMATION_SCHEMA; SELECT t.| FROM TABLES t", must: ["TABLE_NAME"], mustNot: [], source: sensitive);
        Offers("mysql", "USE INFORMATION_SCHEMA; SELECT * FROM TA|", must: ["TABLES"], mustNot: [], source: sensitive);
        Offers("mysql", "SELECT * FROM SYS.|", must: [], mustNot: ["version"], source: sensitive);
        Offers("mysql", "SELECT * FROM sys.|", must: ["version"], mustNot: [], source: sensitive);
        Offers("mysql", "SELECT * FROM PERFORMANCE_SCHEMA.|", must: [], mustNot: ["threads"], source: sensitive);
        // A table the script created and one it dropped differ only by case: two tables.
        Offers("mysql", "CREATE TABLE Sales (a int); DROP TABLE sales; SELECT * FROM |", must: ["Sales"], mustNot: [], source: sensitive);
        // Columns still ignore case, and a server that folds names (lower_case_table_names 1 or 2) still finds ORDERS.
        Offers("mysql", "SELECT o.| FROM ORDERS o", must: ["status"], mustNot: [], source: MySqlWith(new NameRules { TableNamesCaseSensitive = false }));
    }

    // ------------------------------------------------------------------------------------------- swallowed exceptions

    sealed class ThrowingSchema : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) => throw new InvalidOperationException("snapshot store failed");
        public IReadOnlyList<string> Databases(string? profileId) => [];
    }

    [Theory]
    [InlineData("pg")]
    [InlineData("mysql")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public void A_snapshot_read_that_throws_is_reported_and_completion_still_answers(string engine)
    {
        var seen = new ConcurrentQueue<Exception>();
        var before = PgTier2Completion.OnError;
        PgTier2Completion.OnError = seen.Enqueue;
        try
        {
            // Before: the snapshot read's exception was swallowed without a word (the resolver's were reported already).
            _ = Items(engine, "SELECT * FROM |", new ThrowingSchema());
            Assert.Contains(seen, e => e is InvalidOperationException { Message: "snapshot store failed" });
        }
        finally { PgTier2Completion.OnError = before; }
    }
}
