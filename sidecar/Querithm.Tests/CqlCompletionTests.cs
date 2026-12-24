using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Tests;

/// <summary>
/// Phase D8, S2: basic CQL completion — words, keyspaces, tables, columns, functions and types where each can stand, and
/// never an alias or a join. '|' is the cursor. What a key column is good for is S6's.
/// </summary>
public class CqlCompletionTests
{
    internal static SchemaSnapshot Shop(string version = "5.0.9") => new()
    {
        ProfileId = "p1", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [], ServerVersion = version,
        Objects =
        [
            Table(1, "shop", "orders", ("customer_id", "uuid", true), ("placed_at", "timestamp", true), ("Total", "decimal", false), ("status", "text", false), ("order", "int", false)),
            Table(2, "shop", "LineItems", ("id", "int", true), ("qty", "int", false)),
            Table(3, "shop", "orders_by_status", ("status", "text", true)) with { Kind = ObjectKind.View },
            Table(4, "other", "hidden", ("x", "int", true)),
            new SnapObject { Id = 5, Schema = "shop", Name = "address", Kind = ObjectKind.Type },
            new SnapObject
            {
                Id = 6, Schema = "shop", Name = "discount", Kind = ObjectKind.Func, ReturnType = "decimal",
                Params = [new SnapParam { Name = "price", Type = "decimal", Ordinal = 1 }, new SnapParam { Name = "pct", Type = "int", Ordinal = 2 }],
            },
        ],
    };

    static SnapObject Table(int id, string keyspace, string name, params (string Name, string Type, bool Pk)[] columns) => new()
    {
        Id = id, Schema = keyspace, Name = name, Kind = ObjectKind.Table,
        Columns = columns.Select((c, i) => new SnapColumn { Name = c.Name, Type = c.Type, Pk = c.Pk, Nullable = !c.Pk, Ordinal = i + 1 }).ToArray(),
        Indexes = name == "orders" ? [new IndexInfo { Name = "orders_status_idx", Columns = ["status"] }] : null,
    };

    static CompletionItem[] At(string marked, string? database = "shop", SchemaSnapshot? schema = null)
    {
        var offset = marked.IndexOf('|');
        return CqlCompletion.Items(new CompleteParams { DocId = "d", ProfileId = "p1", Database = database, Text = marked.Remove(offset, 1), Offset = offset }, new FakeSchema(schema ?? Shop(), "shop", "other", "system"), default)
            .OrderBy(i => i.SortText, StringComparer.Ordinal).ToArray();
    }

    static string[] Labels(string marked, CompletionKind kind) => At(marked).Where(i => i.Kind == kind).Select(i => i.Label).ToArray();

    // ---- words ----

    [Theory]
    [InlineData("|", "SELECT, INSERT INTO, UPDATE, DELETE, USE, DESCRIBE, BEGIN BATCH, CREATE, ALTER, DROP, TRUNCATE, GRANT, REVOKE, LIST")]
    [InlineData("SELECT 1; sel|", "SELECT, INSERT INTO, UPDATE, DELETE, USE, DESCRIBE, BEGIN BATCH, CREATE, ALTER, DROP, TRUNCATE, GRANT, REVOKE, LIST")]
    [InlineData("SELECT |", "DISTINCT, JSON")]
    [InlineData("SELECT status |", "FROM, AS")]
    [InlineData("SELECT * |", "FROM, AS")]
    [InlineData("SELECT count(*) |", "FROM, AS")]
    [InlineData("SELECT * FROM orders |", "WHERE, GROUP BY, ORDER BY, PER PARTITION LIMIT, LIMIT, ALLOW FILTERING")]
    [InlineData("SELECT * FROM orders WHERE status |", "IN, CONTAINS, CONTAINS KEY, LIKE, IS NOT NULL")]
    [InlineData("SELECT * FROM orders WHERE status = 'x' |", "AND, GROUP BY, ORDER BY, PER PARTITION LIMIT, LIMIT, ALLOW FILTERING")]
    [InlineData("SELECT * FROM orders WHERE status IN ('x') |", "AND, GROUP BY, ORDER BY, PER PARTITION LIMIT, LIMIT, ALLOW FILTERING")]
    [InlineData("SELECT * FROM orders ORDER |", "BY")]
    [InlineData("SELECT * FROM orders ORDER BY placed_at |", "ASC, DESC, PER PARTITION LIMIT, LIMIT, ALLOW FILTERING")]
    [InlineData("SELECT * FROM orders PER PARTITION LIMIT 1 |", "LIMIT, ALLOW FILTERING")]
    [InlineData("SELECT * FROM orders LIMIT 1 |", "ALLOW FILTERING")]
    [InlineData("SELECT * FROM orders ALLOW |", "FILTERING")]
    [InlineData("INSERT |", "INTO")]
    [InlineData("INSERT INTO orders (status) |", "VALUES")]
    [InlineData("INSERT INTO orders (status) VALUES ('x') |", "IF NOT EXISTS, USING TTL, USING TIMESTAMP")]
    [InlineData("INSERT INTO orders (status) VALUES ('x') USING |", "TTL, TIMESTAMP")]
    [InlineData("UPDATE orders |", "SET, USING TTL, USING TIMESTAMP")]
    [InlineData("UPDATE orders SET status = 'x' |", "WHERE")]
    [InlineData("UPDATE orders SET status = 'x' WHERE customer_id = 1 |", "AND, IF, IF EXISTS")]
    [InlineData("DELETE FROM orders |", "WHERE, USING TIMESTAMP")]
    [InlineData("BEGIN |", "BATCH, UNLOGGED BATCH, COUNTER BATCH")]
    [InlineData("BEGIN BATCH |", "INSERT INTO, UPDATE, DELETE, USING TIMESTAMP, APPLY BATCH")]
    [InlineData("BEGIN BATCH INSERT INTO orders (status) VALUES ('x'); |", "INSERT INTO, UPDATE, DELETE, USING TIMESTAMP, APPLY BATCH")]
    [InlineData("BEGIN BATCH INSERT INTO orders (status) VALUES ('x'); APPLY |", "BATCH")]
    [InlineData("BEGIN BATCH\nDELETE FROM orders WHERE customer_id = 1\nAPPLY |", "BATCH")]
    [InlineData("BEGIN BATCH USING |", "TIMESTAMP")]
    [InlineData("BEGIN BATCH USING TIMESTAMP 1 |", "INSERT INTO, UPDATE, DELETE, USING TIMESTAMP, APPLY BATCH")]
    [InlineData("BEGIN BATCH DELETE FROM orders USING |", "TIMESTAMP")]
    [InlineData("ALTER TABLE orders |", "ADD, DROP, RENAME, WITH")]
    [InlineData("DROP TABLE |", "IF EXISTS")]
    [InlineData("CREATE TABLE |", "IF NOT EXISTS")]
    [InlineData("CREATE KEYSPACE x |", "WITH REPLICATION =")]
    [InlineData("GRANT SELECT |", "ON")]
    [InlineData("GRANT SELECT ON orders |", "TO")]
    [InlineData("LIST |", "ROLES, USERS, ALL PERMISSIONS")]
    public void The_words_that_can_follow_in_the_order_of_the_grammar(string cql, string words) =>
        Assert.Equal(words, string.Join(", ", Labels(cql, CompletionKind.Keyword)));

    /// <summary>It reads every row of the table: offered, explained, and behind everything else.</summary>
    [Theory]
    [InlineData("SELECT * FROM orders |")]
    [InlineData("SELECT * FROM orders WHERE status = 'x' |")]
    [InlineData("SELECT * FROM orders ORDER BY placed_at |")]
    public void Allow_filtering_is_last(string cql)
    {
        var items = At(cql);
        Assert.Equal("ALLOW FILTERING", items[^1].Label);
        Assert.True(items.Length > 1);
        Assert.Contains("every row", items[^1].Documentation, StringComparison.Ordinal);
    }

    // ---- names ----

    [Theory]
    [InlineData("SELECT * FROM |", "LineItems, orders", "orders_by_status")]
    [InlineData("SELECT * FROM shop.|", "LineItems, orders", "orders_by_status")]
    [InlineData("SELECT * FROM shop.or|", "LineItems, orders", "orders_by_status")]
    [InlineData("INSERT INTO |", "LineItems, orders", "")]
    [InlineData("UPDATE |", "LineItems, orders", "")]
    [InlineData("DELETE FROM |", "LineItems, orders", "")]
    [InlineData("TRUNCATE |", "LineItems, orders", "")]
    [InlineData("TRUNCATE TABLE |", "LineItems, orders", "")]
    [InlineData("DROP TABLE IF EXISTS |", "LineItems, orders", "")]
    [InlineData("DROP MATERIALIZED VIEW |", "", "orders_by_status")]
    [InlineData("DESCRIBE TABLE |", "LineItems, orders", "")]
    [InlineData("CREATE INDEX i ON |", "LineItems, orders", "")]
    [InlineData("GRANT SELECT ON TABLE |", "LineItems, orders", "")]
    [InlineData("CREATE MATERIALIZED VIEW v AS SELECT * FROM |", "LineItems, orders", "orders_by_status")]
    [InlineData("BEGIN BATCH UPDATE |", "LineItems, orders", "")]
    [InlineData("CREATE TABLE |", "", "")]
    [InlineData("SELECT * FROM other.|", "", "")] // the fake gives one snapshot: names of another keyspace never leak in
    public void Tables_and_views_where_they_can_stand(string cql, string tables, string views)
    {
        if (cql.Contains("other.", StringComparison.Ordinal)) { Assert.Equal(["hidden"], Labels(cql, CompletionKind.Table)); return; }
        Assert.Equal(tables, string.Join(", ", Labels(cql, CompletionKind.Table)));
        Assert.Equal(views, string.Join(", ", Labels(cql, CompletionKind.View)));
    }

    [Fact]
    public void A_name_is_written_with_quotes_only_where_it_needs_them()
    {
        var items = At("SELECT * FROM |");
        Assert.Equal("\"LineItems\"", items.Single(i => i.Label == "LineItems").InsertText);
        Assert.Null(items.Single(i => i.Label == "orders").InsertText);
        var columns = At("SELECT | FROM orders");
        Assert.Equal("\"Total\"", columns.Single(i => i.Label == "Total").InsertText);
        Assert.Equal("\"order\"", columns.Single(i => i.Label == "order").InsertText);
    }

    [Theory]
    [InlineData("USE |", "other, shop, system")]
    [InlineData("SELECT * FROM |", "other, shop, system")]
    [InlineData("DROP KEYSPACE |", "other, shop, system")]
    [InlineData("SELECT * FROM shop.|", "")]
    [InlineData("SELECT |", "")]
    public void Keyspaces(string cql, string expected) => Assert.Equal(expected, string.Join(", ", Labels(cql, CompletionKind.Schema)));

    /// <summary>A tab may have no keyspace, and a USE that did not run yet counts for what stands after it.</summary>
    [Fact]
    public void Use_in_the_text_gives_the_keyspace()
    {
        Assert.DoesNotContain(At("SELECT * FROM |", database: null), i => i.Kind == CompletionKind.Table);
        Assert.Contains(At("SELECT * FROM |", database: null), i => i.Label == "shop");
        Assert.Contains(At("USE shop; SELECT * FROM |", database: null), i => i.Label == "orders");
        Assert.Contains(At("USE other; SELECT * FROM |"), i => i.Label == "hidden");
        Assert.DoesNotContain(At("USE other; SELECT * FROM |"), i => i.Label == "orders");
        Assert.Contains(At("SELECT | FROM orders; USE other;"), i => i.Label == "status");
    }

    [Theory]
    [InlineData("SELECT | FROM orders", "customer_id, placed_at, Total, status, order")]
    [InlineData("SELECT status, | FROM shop.orders", "customer_id, placed_at, Total, status, order")]
    [InlineData("SELECT max(| FROM orders", "customer_id, placed_at, Total, status, order")]
    [InlineData("SELECT max(|) FROM orders", "customer_id, placed_at, Total, status, order")]
    [InlineData("SELECT * FROM orders WHERE |", "customer_id, placed_at, Total, status, order")]
    [InlineData("SELECT * FROM orders WHERE customer_id = 1 AND pl|", "customer_id, placed_at, Total, status, order")]
    [InlineData("SELECT * FROM orders WHERE (|", "customer_id, placed_at, Total, status, order")]
    [InlineData("SELECT * FROM orders ORDER BY |", "customer_id, placed_at, Total, status, order")]
    [InlineData("INSERT INTO orders (|", "customer_id, placed_at, Total, status, order")]
    [InlineData("INSERT INTO orders (customer_id, \"Total\", |) VALUES (1)", "placed_at, status, order")]
    [InlineData("UPDATE orders SET |", "customer_id, placed_at, Total, status, order")]
    [InlineData("UPDATE orders SET status = 'x', |", "customer_id, placed_at, Total, status, order")]
    [InlineData("UPDATE orders SET status = 'x' WHERE |", "customer_id, placed_at, Total, status, order")]
    [InlineData("DELETE | FROM orders", "customer_id, placed_at, Total, status, order")]
    [InlineData("DELETE FROM orders WHERE |", "customer_id, placed_at, Total, status, order")]
    [InlineData("DELETE FROM orders WHERE customer_id = 1 IF |", "customer_id, placed_at, Total, status, order")]
    [InlineData("CREATE INDEX ON orders (|", "customer_id, placed_at, Total, status, order")]
    [InlineData("ALTER TABLE orders DROP |", "customer_id, placed_at, Total, status, order")]
    [InlineData("CREATE MATERIALIZED VIEW v AS SELECT | FROM orders", "customer_id, placed_at, Total, status, order")]
    [InlineData("SELECT * FROM \"LineItems\" WHERE |", "id, qty")]
    [InlineData("SELECT * FROM lineitems WHERE |", "")] // folded: another table, and none
    [InlineData("SELECT * FROM orders |", "")]
    [InlineData("SELECT * FROM orders WHERE status |", "")]
    [InlineData("SELECT status AS |", "")]
    [InlineData("INSERT INTO orders (status) VALUES (|", "")]
    // A missing ';' above does not take the statement over.
    [InlineData("SELECT * FROM \"LineItems\"\nSELECT * FROM orders WHERE |", "customer_id, placed_at, Total, status, order")]
    [InlineData("SELECT | \nSELECT * FROM orders", "")]
    public void Columns_of_the_statements_one_table(string cql, string expected) => Assert.Equal(expected, string.Join(", ", Labels(cql, CompletionKind.Column)));

    [Fact]
    public void A_column_says_its_type_and_table_and_a_key_column_that_it_is_one()
    {
        var items = At("SELECT | FROM orders");
        Assert.Contains("uuid", items[0].Detail, StringComparison.Ordinal);
        Assert.Equal((true, null), (items.Single(i => i.Label == "customer_id").Pk, items.Single(i => i.Label == "status").Pk));
    }

    // ---- functions and types ----

    [Fact]
    public void Functions_where_a_value_or_a_selection_stands()
    {
        var selected = Labels("SELECT | FROM orders", CompletionKind.Func);
        Assert.Superset(new HashSet<string>(["count", "writetime", "ttl", "token", "now", "to_date", "discount"]), selected.ToHashSet());
        var value = Labels("SELECT * FROM orders WHERE customer_id = |", CompletionKind.Func);
        Assert.Superset(new HashSet<string>(["now", "uuid", "token", "discount"]), value.ToHashSet());
        Assert.DoesNotContain("count", value);
        Assert.DoesNotContain("writetime", value);
        Assert.Contains("NULL", Labels("INSERT INTO orders (status) VALUES (|", CompletionKind.Keyword));
        Assert.Equal(["discount"], Labels("SELECT shop.| FROM orders", CompletionKind.Func));
        Assert.Equal(["token"], Labels("SELECT * FROM orders WHERE |", CompletionKind.Func));
    }

    [Fact]
    public void Functions_are_the_servers_versions()
    {
        string[] Of(string version) => At("SELECT | FROM orders", schema: Shop(version)).Where(i => i.Kind == CompletionKind.Func).Select(i => i.Label).ToArray();
        foreach (var old in new[] { "4.0.21", "4.1.12", "Apache Cassandra 4.1.12" }) // the last as a snapshot has it: before, that read as the newest
        {
            Assert.Contains("toDate", Of(old));
            Assert.Contains("dateOf", Of(old));
            Assert.DoesNotContain("to_date", Of(old));
            Assert.DoesNotContain("similarity_cosine", Of(old));
        }
        foreach (var now in new[] { "5.0.9", "5.0", "6.0-alpha2", "Apache Cassandra 5.0.9", "Apache Cassandra", "unknown", "" })
        {
            Assert.Contains("to_date", Of(now));
            Assert.Contains("similarity_cosine", Of(now));
            Assert.DoesNotContain("toDate", Of(now)); // still works there, but has a newer name
            Assert.DoesNotContain("dateOf", Of(now)); // removed
        }
    }

    [Theory]
    [InlineData("CREATE TABLE x (id |")]
    [InlineData("CREATE TABLE x (id int, v |")]
    [InlineData("CREATE TABLE x (id int, v map<text, |")]
    [InlineData("CREATE TABLE x (id int, v frozen<|")]
    [InlineData("ALTER TABLE orders ADD note |")]
    [InlineData("CREATE TYPE x (street |")]
    [InlineData("CREATE FUNCTION f (a int) CALLED ON NULL INPUT RETURNS |")]
    [InlineData("SELECT CAST(status AS | FROM orders")]
    public void Types_where_a_type_stands(string cql)
    {
        var types = Labels(cql, CompletionKind.Type);
        Assert.Superset(new HashSet<string>(["int", "text", "uuid", "vector", "address"]), types.ToHashSet());
        Assert.DoesNotContain("vector", At(cql, schema: Shop("4.1.12")).Select(i => i.Label));
    }

    [Theory]
    [InlineData("CREATE TABLE x (|")]
    [InlineData("CREATE TABLE x (id int, |")]
    [InlineData("SELECT * FROM orders |")]
    public void No_types_elsewhere(string cql) => Assert.Empty(Labels(cql, CompletionKind.Type));

    [Fact]
    public void The_names_of_what_is_dropped()
    {
        Assert.Equal(["address"], Labels("DROP TYPE |", CompletionKind.Type));
        Assert.Equal(["discount"], Labels("DROP FUNCTION |", CompletionKind.Func));
        Assert.Equal(["orders_status_idx"], Labels("DROP INDEX |", CompletionKind.Index));
    }

    // ---- where nothing is offered ----

    [Theory]
    [InlineData("SELECT * FROM orders WHERE status = 'or|")]
    [InlineData("SELECT * FROM orders WHERE status = $$or|")]
    [InlineData("-- FROM |")]
    [InlineData("SELECT 1 // FROM |")]
    [InlineData("/* FROM |")]
    [InlineData("SELECT 12|")]
    [InlineData("SELECT * FROM orders WHERE customer_id = :na|")]
    [InlineData("SELECT * FROM orders WHERE customer_id = : |")]
    [InlineData("SELECT * FROM orders LIMIT |")]
    public void Nothing_in_a_string_a_comment_a_number_or_a_markers_name(string cql) => Assert.Empty(At(cql));

    [Fact]
    public void A_quoted_name_being_typed_is_completed()
    {
        Assert.Contains(At("SELECT * FROM \"Li|"), i => i.Label == "LineItems");
        Assert.Contains(At("SELECT * FROM \"Li|\""), i => i.Label == "LineItems");
        Assert.Contains(At("SELECT \"To|\" FROM orders"), i => i.Label == "Total");
    }

    [Fact]
    public void No_joins_aliases_or_subqueries()
    {
        foreach (var cql in new[] { "SELECT * FROM orders |", "SELECT * FROM orders WHERE status = 'x' |", "|", "SELECT * FROM orders WHERE status IN (|" })
            Assert.DoesNotContain(At(cql), i => i.Label.Contains("JOIN", StringComparison.Ordinal) || i.Label is "WITH" or "UNION" or "HAVING" or "OFFSET" || (i.Label == "SELECT" && cql != "|"));
    }

    [Fact]
    public void Without_a_schema_the_words_still_come()
    {
        var p = new CompleteParams { DocId = "d", Text = "SELECT ", Offset = 7 };
        Assert.Contains(CqlCompletion.Items(p, new FakeSchema(null), default), i => i.Label == "DISTINCT");
        Assert.Contains(CqlCompletion.Items(p, new FakeSchema(null), default), i => i.Label == "now");
    }

    sealed class BrokenSchema : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) => throw new InvalidOperationException("no snapshot");
        public IReadOnlyList<string> Databases(string? profileId) => throw new InvalidOperationException("no list");
    }

    [Fact]
    public void A_schema_that_fails_costs_the_names_only()
    {
        var p = new CompleteParams { DocId = "d", ProfileId = "p1", Database = "shop", Text = "SELECT * FROM orders ", Offset = 21 };
        Assert.Contains(new CassandraLanguageService().Complete(p, new BrokenSchema(), default), i => i.Label == "WHERE");
    }

    [Fact]
    public void A_cancelled_request_ends()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => new CassandraLanguageService().Complete(new CompleteParams { DocId = "d", Text = "SELECT ", Offset = 7 }, new FakeSchema(null), cts.Token));
    }

    // ---- signature help ----

    static SignatureHelp Signature(string marked, string version = "5.0.9")
    {
        var offset = marked.IndexOf('|');
        return CqlCompletion.Call(new SignatureParams { DocId = "d", ProfileId = "p1", Database = "shop", Text = marked.Remove(offset, 1), Offset = offset }, new FakeSchema(Shop(version), "shop"), default);
    }

    [Theory]
    [InlineData("SELECT discount(|", "discount(price decimal, pct int)", 0)]
    [InlineData("SELECT discount(max(x), |", "discount(price decimal, pct int)", 1)]
    [InlineData("SELECT shop.discount(1, | FROM orders", "discount(price decimal, pct int)", 1)]
    [InlineData("SELECT * FROM orders WHERE token(|", "token(partition key columns…)", 0)]
    [InlineData("SELECT TTL(|", "ttl(column)", 0)]
    [InlineData("SELECT discount(1|", "discount(price decimal, pct int)", 0)]
    [InlineData("SELECT discount(price, 10|)", "discount(price decimal, pct int)", 1)]
    [InlineData("SELECT discount(price, :pc|", "discount(price decimal, pct int)", 1)]
    [InlineData("INSERT INTO orders (status) VALUES (discount([1, 2], |", "discount(price decimal, pct int)", 1)]
    public void The_innermost_calls_signature(string cql, string label, int argument)
    {
        var s = Signature(cql);
        Assert.Equal((label, argument), (s.Signatures[0].Label, s.ActiveParameter));
    }

    [Theory]
    [InlineData("SELECT nothere(|")]
    [InlineData("INSERT INTO orders (|")]
    [InlineData("SELECT discount(1) |")]
    [InlineData("SELECT 'discount(|")]
    [InlineData("SELECT discount('1|")]
    [InlineData("SELECT discount( -- 1|")]
    public void No_signature_where_no_known_call_is_open(string cql) => Assert.Empty(Signature(cql).Signatures);

    [Fact]
    public void A_deprecated_function_says_what_to_use()
    {
        Assert.Contains("use to_date", Signature("SELECT toDate(|").Signatures[0].Documentation, StringComparison.Ordinal);
        Assert.DoesNotContain("use to_date", Signature("SELECT toDate(|", "4.1.12").Signatures[0].Documentation, StringComparison.Ordinal);
        Assert.Empty(Signature("SELECT dateOf(|").Signatures);
    }
}
