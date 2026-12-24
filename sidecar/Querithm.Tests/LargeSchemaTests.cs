using System.Diagnostics;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Metadata;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;
using Xunit.Abstractions;

namespace Querithm.Tests;

/// <summary>
/// Completion Phase 2 slice 7, large-schema mode: a schema of 100,000 objects on every engine, as fake snapshots (the mode
/// is above the providers).
/// </summary>
[Collection("timing")]
public class LargeSchemaTests(ITestOutputHelper output)
{
    public static readonly string[] Engines = ["tsql", "pg", "cockroach", "mysql", "tidb", "oracle", "sqlite", "duckdb", "clickhouse", "cassandra"];
    public static TheoryData<string> EveryEngine => new(Engines);

    static IDialectService Service(string engine) => engine switch
    {
        "tsql" => new TSqlLanguageService(), "pg" => new PgLanguageService(), "cockroach" => new CockroachDbLanguageService(), "mysql" => new MySqlLanguageService(),
        "tidb" => new TiDbLanguageService(), "oracle" => new OracleLanguageService(), "sqlite" => new SqliteLanguageService(), "duckdb" => new DuckDbLanguageService(),
        "clickhouse" => new ClickHouseLanguageService(), "cassandra" => new CassandraLanguageService(), _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "tsql" => Dialect.Tsql, "pg" => Dialect.Pg, "cockroach" => Dialect.CockroachDb, "mysql" or "tidb" => Dialect.MySql, "oracle" => Dialect.Oracle,
        "sqlite" => Dialect.Sqlite, "duckdb" => Dialect.DuckDb, "clickhouse" => Dialect.ClickHouse, "cassandra" => Dialect.Cql,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    internal static string DefaultSchema(string engine) => engine switch
    {
        "tsql" => "dbo", "pg" or "cockroach" => "public", "mysql" or "tidb" or "clickhouse" or "cassandra" => "shop", "oracle" => "APP", _ => "main",
    };

    /// <summary>What comes after one table is named, for a list of the others and for its columns: CQL has neither a join nor an alias.</summary>
    static string Another(string engine, string table) => engine == "cassandra" ? "DESCRIBE TABLE " : $"SELECT * FROM {table} a JOIN ";
    static string Where(string engine, string table) => engine == "cassandra" ? $"SELECT * FROM {table} WHERE " : $"SELECT * FROM {table} a WHERE ";

    static readonly string[] First = ["customer", "Order", "invoice", "payment", "shipment", "product", "supplier", "employee", "account", "ledger", "asset", "region", "store", "campaign", "ticket", "contract", "vendor", "stock", "budget", "audit"];
    static readonly string[] Second = ["_header", "Line", "_detail", "_history", "Status", "_type", "_address", "_contact", "_note", "_log", "_map", "_summary", "_archive", "_staging", "_snapshot"];

    /// <summary>Nine tenths tables of <paramref name="columns"/> columns, the rest views, procedures and functions, in eight schemas; three foreign keys per ten objects.</summary>
    internal static SchemaSnapshot Schema(string engine, int objects, int columns, int triggers = 0)
    {
        string N(string s) => engine == "oracle" ? s.ToUpperInvariant() : engine is "pg" or "cockroach" or "cassandra" ? s.ToLowerInvariant() : s;
        // A snapshot of Cassandra is one keyspace's.
        string[] schemas = engine == "cassandra" ? [.. Enumerable.Repeat(DefaultSchema(engine), 8)] : [DefaultSchema(engine), N("sales"), N("hr"), N("finance"), N("ops"), N("archive"), N("staging"), N("ref")];
        var tables = objects * 9 / 10;
        string[] names = ["id", "customer_id", "status", "total", "created_at", "updated_at", "note", "region", "channel", "priority"];
        string[] types = ["bigint", "int", "varchar(50)", "numeric(18,2)", "timestamp"];
        var list = new SnapObject[objects + triggers];
        for (var i = 0; i < list.Length; i++)
        {
            var table = i < tables;
            var kind = i >= objects ? ObjectKind.Trigger : table ? ObjectKind.Table : (i % 10) switch { < 3 => ObjectKind.View, < 8 => ObjectKind.Proc, _ => ObjectKind.Func };
            list[i] = new SnapObject
            {
                Id = i + 1, Schema = schemas[i % 10 < 3 ? 0 : i % 8], Kind = kind,
                Name = N($"{(kind switch { ObjectKind.View => "v_", ObjectKind.Proc => "usp_", ObjectKind.Func => "fn_", ObjectKind.Trigger => "tr_", _ => "" })}{First[i % 20]}{Second[i / 20 % 15]}_{i:D5}"),
                ReturnType = kind == ObjectKind.Func ? "int" : null, ParentObjectId = kind == ObjectKind.Trigger ? 1 : null,
                Columns = kind is not (ObjectKind.Table or ObjectKind.View) ? null
                    : Enumerable.Range(0, columns).Select(c => new SnapColumn { Name = N(c < names.Length ? names[c] : $"col_{c}"), Type = types[(i + c) % types.Length], Pk = c == 0, Nullable = c > 0, Ordinal = c + 1 }).ToArray(),
                Params = kind is ObjectKind.Proc or ObjectKind.Func ? [new SnapParam { Name = N("p_id"), Type = "int", Ordinal = 1 }] : null,
            };
        }
        var fks = Enumerable.Range(0, objects * 3 / 10).Select(i => new SnapFk
        {
            Name = N($"fk_{i:D5}"), Parent = i * 3L % tables + 1, Referenced = (i * 7L + 5) % tables + 1, Columns = [new FkColumnPair { Parent = N("customer_id"), Referenced = N("id") }],
        }).ToArray();
        return new SchemaSnapshot { ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Objects = list, Fks = fks };
    }

    static CompletionItem[] Ask(IDialectService service, string engine, ISchemaSource schema, string text, string docId) =>
        CompletionFilter.Apply(service.Complete(new CompleteParams
        {
            DocId = docId, Text = text, Offset = text.Length, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop", Schema = engine == "oracle" ? "APP" : null,
        }, schema, CancellationToken.None), text, text.Length, CancellationToken.None);

    /// <summary>
    /// A large schema's slots make items of their best names only (CompletionNames). The answer is the one every object gives:
    /// the same objects in a schema just under the limit, where each is made an item, and just over it (triggers, which no
    /// slot lists).
    /// </summary>
    [Theory, MemberData(nameof(EveryEngine))]
    public void A_large_schemas_answer_is_the_one_every_object_gives(string engine)
    {
        var service = Service(engine);
        var all = new FakeSchema(Schema(engine, CompletionNames.MinObjects - 500, 2), "shop");
        var best = new FakeSchema(Schema(engine, CompletionNames.MinObjects - 500, 2, triggers: 1_000), "shop");
        string N(string s) => engine == "oracle" ? s.ToUpperInvariant() : s;
        var table = all.Get("p", null)!.Objects[0].Name;
        foreach (var start in new[] { "SELECT * FROM ", Another(engine, table), $"SELECT * FROM {N(engine == "cassandra" ? "shop" : "sales")}.", "INSERT INTO ", "EXEC ", Where(engine, table), $"DROP TABLE {table};\nSELECT * FROM " })
            foreach (var word in new[] { "", "c", "cust", "cuh", "line", "sales", "x", "00042", "zzz", "Order" })
            {
                var text = start + word;
                string[] Rows(FakeSchema s) => Ask(service, engine, s, text, "same-" + engine).Select(i => $"{i.Label}|{i.Kind}|{i.SortText}|{i.InsertText}|{i.Detail}|{i.Documentation}").ToArray();
                var want = Rows(all);
                var got = Rows(best);
                Assert.True(want.SequenceEqual(got), $"{engine}: {text}: {want.Length} and {got.Length} rows; first apart: {want.Zip(got).FirstOrDefault(p => p.First != p.Second)}");
            }
        service.Forget("same-" + engine);
    }

    /// <summary>
    /// Two objects one label names (a table and a view; names that differ in case, which SQL Server's collations may keep
    /// apart) make one item, of the first of them in the snapshot, whatever the size of the schema.
    /// </summary>
    [Theory, MemberData(nameof(EveryEngine))]
    public void Objects_of_one_label_are_the_same_item_in_a_large_schema(string engine)
    {
        var service = Service(engine);
        FakeSchema With(int triggers)
        {
            var schema = Schema(engine, CompletionNames.MinObjects - 1_500, 2, triggers);
            SnapObject Twin(SnapObject o, int id, bool flip) => o with
            {
                Id = id, Kind = ObjectKind.View, Columns = [.. o.Columns!, o.Columns![0] with { Name = "extra", Ordinal = 3 }],
                Name = flip && engine is not ("pg" or "cockroach" or "oracle" or "cassandra") ? o.Name.ToUpperInvariant() : o.Name,
            };
            // Half of the twins stand before the table in the snapshot (the view is the item), half after it.
            var tables = schema.Objects.Take(1_000).ToArray();
            return new FakeSchema(schema with
            {
                Objects = [.. tables.Take(500).Select((o, i) => Twin(o, 900_000 + i, i % 2 == 0)), .. schema.Objects, .. tables.Skip(500).Select((o, i) => Twin(o, 950_000 + i, i % 2 == 0))],
            }, "shop");
        }
        var all = With(0);
        var best = With(2_000);
        foreach (var start in new[] { "SELECT * FROM ", $"SELECT * FROM {(engine == "oracle" ? "SALES" : engine == "cassandra" ? "shop" : "sales")}." })
            foreach (var word in new[] { "", "c", "cust", "order", "cuh", "000" })
            {
                string[] Rows(FakeSchema s) => Ask(service, engine, s, start + word, "twin-" + engine).Select(i => $"{i.Label}|{i.Kind}|{i.SortText}|{i.Detail}").ToArray();
                var want = Rows(all);
                var got = Rows(best);
                Assert.True(want.SequenceEqual(got), $"{engine}: {start}{word}: {want.Length} and {got.Length} rows; first apart: {want.Zip(got).FirstOrDefault(p => p.First != p.Second)}");
            }
        service.Forget("twin-" + engine);
    }

    /// <summary>T-SQL's reserved words are read from a large schema's names in one pass; each name reads as it does on its own.</summary>
    [Fact]
    public void T_sql_names_read_together_are_quoted_as_each_alone()
    {
        string[] words = ["order", "User", "name", "count", "file", "Table", "customers", "_x", "Überweisung", "within", "try_convert", "current_timestamp", "a#b", "merge", "plan", "current_user"];
        // Letters around them, so no other test has asked for these names.
        var names = words.SelectMany(w => new[] { w, w + "_Together" }).ToArray();
        Intelligence.TSql.Completion.ItemBuilder.ReadReserved(names);
        foreach (var n in names)
        {
            var parser = TSqlParsing.NewParser();
            var tokens = parser.GetTokenStream(new StringReader(n), out _);
            var plain = tokens[0].TokenType == Microsoft.SqlServer.TransactSql.ScriptDom.TSqlTokenType.Identifier;
            Assert.Equal(plain ? n : $"[{n}]", Intelligence.TSql.Completion.ItemBuilder.Quote(n));
        }
        Assert.Equal("[order]", Intelligence.TSql.Completion.ItemBuilder.Quote("order"));
        Assert.Equal("order2", Intelligence.TSql.Completion.ItemBuilder.Quote("order2"));
    }

    /// <summary>
    /// §14 #5h: tier 2 with 100,000 objects, the 150 ms of #5 (asserted on a quiet machine). Before: `FROM |` median 150–450 ms,
    /// p95 480–1,120 ms, an item made of every object. Everywhere: a request after the first allocates no more on four times the schema.
    /// </summary>
    [Theory, MemberData(nameof(EveryEngine))]
    public void Tier_2_answers_a_schema_of_100_000_objects_within_the_budget(string engine)
    {
        var service = Service(engine);
        var snapshot = Schema(engine, 100_000, 2);
        var schema = new FakeSchema(snapshot, "shop");
        var quarter = new FakeSchema(Schema(engine, 25_000, 2), "shop");
        var table = snapshot.Objects[0].Name;
        var worst = 0.0;
        foreach (var text in new[] { "SELECT * FROM ", "SELECT * FROM cust", "SELECT * FROM cuh", Another(engine, table), $"SELECT a.", Where(engine, table), $"SELECT * FROM {(engine == "oracle" ? "SALES" : engine == "cassandra" ? "shop" : "sales")}." })
        {
            var first = Stopwatch.StartNew();
            Ask(service, engine, schema, text, "large-" + engine); // sorts the slot's names, once per snapshot
            first.Stop();
            var times = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                var sw = Stopwatch.StartNew();
                Ask(service, engine, schema, text, "large-" + engine);
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            worst = Math.Max(worst, times[18]);
            output.WriteLine($"{engine}: {text}|: first {first.Elapsed.TotalMilliseconds:F0} ms, median {times[10]:F1} ms, p95 {times[18]:F1} ms");
            if (text.EndsWith("cuh")) continue; // the one word that looks at every name: its humps are in no sorted list
            var large = Work.Least(() => Ask(service, engine, schema, text, "large-" + engine));
            Ask(service, engine, quarter, text, "quarter-" + engine);
            var small = Work.Least(() => Ask(service, engine, quarter, text, "quarter-" + engine));
            output.WriteLine($"{large:N0} bytes with 100,000 objects, {small:N0} with 25,000: {(double)large / small:F2}");
            Assert.True(large < 2 * small, $"{engine}: {text}|: {large:N0} bytes with 100,000 objects, {small:N0} with 25,000");
        }
        service.Forget("large-" + engine);
        service.Forget("quarter-" + engine);
        if (Work.Strict) Assert.True(worst <= 150, $"{engine}: p95 {worst:F1} ms");
    }
}
