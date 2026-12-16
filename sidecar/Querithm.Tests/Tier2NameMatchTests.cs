using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// Completion Phase 2 slice C4, tier 2: names resolve as strictly as the server resolves them, on every engine (tier 1:
/// <c>nameMatch.test.ts</c>, the same rules). A name the server refuses for its case or its missing quotes offers no columns;
/// the object slot still offers the object as it is stored, quoted where it must be.
/// </summary>
public class Tier2NameMatchTests
{
    /// <summary>The engines; mysql-0 is MySQL / MariaDB with lower_case_table_names = 0, mysql a server whose rules were not read.</summary>
    public static TheoryData<string> Servers => ["tsql", "pg", "cockroach", "oracle", "clickhouse", "sqlite", "duckdb", "mysql", "mysql-0", "tidb"];

    static bool Folds(string s) => s is "pg" or "cockroach" or "oracle";
    /// <summary>Tables, schemas and aliases compare exactly as written, unfolded.</summary>
    static bool Exact(string s) => s is "clickhouse" or "mysql-0";

    static (IDialectService Service, Dialect Dialect, string Main) Of(string server) => server switch
    {
        "tsql" => (new TSqlLanguageService(), Dialect.Tsql, "dbo"),
        "pg" => (new PgLanguageService(), Dialect.Pg, "public"),
        "cockroach" => (new CockroachDbLanguageService(), Dialect.CockroachDb, "public"),
        "oracle" => (new OracleLanguageService(), Dialect.Oracle, "APP"),
        "clickhouse" => (new ClickHouseLanguageService(), Dialect.ClickHouse, "shop"),
        "sqlite" => (new SqliteLanguageService(), Dialect.Sqlite, "main"),
        "duckdb" => (new DuckDbLanguageService(), Dialect.DuckDb, "main"),
        "tidb" => (new TiDbLanguageService(), Dialect.MySql, "shop"),
        _ => (new MySqlLanguageService(), Dialect.MySql, "shop"),
    };

    static string Q(string server, string name) => server switch { "tsql" => $"[{name}]", "mysql" or "mysql-0" or "tidb" or "clickhouse" => $"`{name}`", _ => $"\"{name}\"" };

    static SnapObject Table(long id, string schema, string name, params string[] cols) =>
        new() { Id = id, Schema = schema, Name = name, Kind = ObjectKind.Table, Columns = [.. cols.Select(c => new SnapColumn { Name = c, Type = "int" })] };

    static SchemaSnapshot Snapshot(string server, params SnapObject[] objects)
    {
        var main = Of(server).Main;
        string N(string s) => server == "oracle" ? s.ToUpperInvariant() : s;
        return new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            NameRules = server switch
            {
                "mysql-0" => new NameRules { TableNamesCaseSensitive = true },
                "tidb" => new NameRules { TableNamesCaseSensitive = false },
                _ => null,
            },
            Objects = objects.Length > 0 ? objects
                : [Table(1, main, "empEmployeeBasicInfo", "EmpId", "DeptId"), Table(2, "Saas", "Region", "RegionId", "Title"), Table(3, main, N("orders"), N("id"), N("total"))],
        };
    }

    static CompletionItem[] Items(string server, string marked, params SnapObject[] objects)
    {
        var (service, dialect, main) = Of(server);
        var at = marked.IndexOf('|');
        return service.Complete(new CompleteParams
        {
            DocId = $"names-{server}-{Guid.NewGuid()}", Text = marked.Remove(at, 1), Offset = at, Dialect = dialect, ProfileId = "p", Database = "shop",
            Schema = server == "oracle" ? main : null,
        }, new FakeSchema(Snapshot(server, objects), "shop"), CancellationToken.None);
    }

    /// <summary>The columns offered, without their qualifier.</summary>
    static string[] Columns(string server, string marked, params SnapObject[] objects) =>
        [.. Items(server, marked, objects).Where(i => i.Kind == CompletionKind.Column).Select(i => i.Label[(i.Label.LastIndexOf('.') + 1)..].Trim('[', ']', '"', '`')).Order(StringComparer.Ordinal)];

    static void Expect(string server, string marked, bool found, params string[] columns)
    {
        var got = Columns(server, marked);
        Assert.True(got.SequenceEqual(found ? columns.Order(StringComparer.Ordinal) : []), $"{server} `{marked}`: expected {(found ? string.Join(", ", columns) : "no columns")}, got [{string.Join(", ", got.Take(20))}]");
    }

    [Theory, MemberData(nameof(Servers))]
    public void A_table_and_a_schema_stored_in_mixed_case(string s)
    {
        var any = !Folds(s) && !Exact(s);
        foreach (Func<string, string> slot in (Func<string, string>[])[t => $"SELECT e.| FROM {t} e", t => $"SELECT * FROM {t} e WHERE |", t => $"SELECT | FROM {t}", t => $"INSERT INTO {t} (|"])
        {
            Expect(s, slot("empEmployeeBasicInfo"), !Folds(s), "EmpId", "DeptId");
            Expect(s, slot("EMPEMPLOYEEBASICINFO"), any, "EmpId", "DeptId");
            Expect(s, slot(Q(s, "empEmployeeBasicInfo")), true, "EmpId", "DeptId");
            Expect(s, slot(Q(s, "EMPEMPLOYEEBASICINFO")), any, "EmpId", "DeptId");
        }
        Expect(s, "SELECT r.| FROM Saas.Region r", !Folds(s), "RegionId", "Title");
        Expect(s, "SELECT r.| FROM SAAS.Region r", any, "RegionId", "Title");
        Expect(s, $"SELECT r.| FROM {Q(s, "Saas")}.{Q(s, "Region")} r", true, "RegionId", "Title");
        Expect(s, $"SELECT r.| FROM {Q(s, "SAAS")}.{Q(s, "Region")} r", any, "RegionId", "Title");
    }

    [Theory, MemberData(nameof(Servers))]
    public void A_table_stored_as_an_unquoted_name_is_found_in_any_case_where_the_engine_folds(string s)
    {
        string[] cols = s == "oracle" ? ["ID", "TOTAL"] : ["id", "total"];
        var stored = s == "oracle" ? "ORDERS" : "orders";
        Expect(s, $"SELECT o.| FROM {stored} o", true, cols);
        Expect(s, "SELECT o.| FROM Orders o", !Exact(s), cols);
        Expect(s, $"SELECT o.| FROM {Q(s, stored)} o", true, cols);
        Expect(s, $"SELECT o.| FROM {Q(s, "Orders")} o", !Exact(s) && !Folds(s), cols);
    }

    [Theory, MemberData(nameof(Servers))]
    public void An_alias_and_a_ctes_name(string s)
    {
        string[] cols = s == "oracle" ? ["ID", "TOTAL"] : ["id", "total"];
        var t = s == "oracle" ? "ORDERS" : "orders";
        Expect(s, $"SELECT ebi.| FROM {t} Ebi", !Exact(s), cols);
        Expect(s, $"SELECT ebi.| FROM {t} {Q(s, "Ebi")}", !Exact(s) && !Folds(s), cols);
        Expect(s, $"SELECT {Q(s, "Ebi")}.| FROM {t} {Q(s, "Ebi")}", true, cols);
        var n = s == "oracle" ? "N" : "n";
        Expect(s, "WITH Recent AS (SELECT 1 AS n) SELECT r.| FROM Recent r", true, n);
        Expect(s, "WITH Recent AS (SELECT 1 AS n) SELECT r.| FROM recent r", !Exact(s), n);
        // A star and a column's type go through the label too (OPEN-ITEMS 2026-12-08: they ignored case on mysql-0).
        Expect(s, $"SELECT d.| FROM (SELECT Ebi.* FROM {t} Ebi) d", true, cols);
        Expect(s, $"SELECT d.| FROM (SELECT ebi.* FROM {t} Ebi) d", !Exact(s), cols);
    }

    [Theory, MemberData(nameof(Servers))]
    public void The_object_slot_offers_the_object_as_it_is_stored(string s)
    {
        foreach (var word in (string[])["empEmp", "empemp", "EMPEMP"])
        {
            var hit = Assert.Single(Items(s, $"SELECT * FROM {word}|"), i => i.Label.EndsWith("empEmployeeBasicInfo", StringComparison.Ordinal));
            Assert.EndsWith(Folds(s) ? "\"empEmployeeBasicInfo\"" : "empEmployeeBasicInfo", hit.InsertText ?? hit.Label, StringComparison.Ordinal);
        }
    }

    [Theory, InlineData("pg"), InlineData("cockroach"), InlineData("oracle"), InlineData("clickhouse"), InlineData("mysql-0")]
    public void Two_tables_whose_names_differ_only_in_case_are_two(string s)
    {
        var main = Of(s).Main;
        SnapObject[] twins = [Table(1, main, "Log", "a"), Table(2, main, "LOG", "b"), Table(3, main, "log", "c")];
        Assert.Equal(["a"], Columns(s, $"SELECT x.| FROM {Q(s, "Log")} x", twins));
        Assert.Equal(["b"], Columns(s, $"SELECT x.| FROM {Q(s, "LOG")} x", twins));
        Assert.Equal(["c"], Columns(s, $"SELECT x.| FROM {Q(s, main)}.{Q(s, "log")} x", twins));
        Assert.Equal([s == "oracle" ? "b" : Folds(s) ? "c" : "a"], Columns(s, "SELECT x.| FROM Log x", twins));
        var offered = Items(s, "SELECT * FROM |", twins).Where(i => i.Kind == CompletionKind.Table).Select(i => i.Label).ToArray();
        Assert.All(twins, t => Assert.Contains(t.Name, offered));
    }

    [Fact]
    public void Mysql_with_case_sensitive_names_reads_a_routines_database_exactly_and_its_name_in_any_case()
    {
        SnapObject[] objects = [new() { Id = 1, Schema = "shop", Name = "add_order", Kind = ObjectKind.Proc, Params = [new SnapParam { Name = "p_id", Type = "int", Ordinal = 1 }] }];
        int Signatures(string marked)
        {
            var at = marked.IndexOf('|');
            return new MySqlLanguageService().Signature(new SignatureParams
            {
                DocId = "names-sig-" + Guid.NewGuid(), Text = marked.Remove(at, 1), Offset = at, Dialect = Dialect.MySql, ProfileId = "p", Database = "shop",
            }, new FakeSchema(Snapshot("mysql-0", objects), "shop"), CancellationToken.None).Signatures.Length;
        }
        Assert.Equal(1, Signatures("CALL shop.ADD_ORDER(|"));
        Assert.Equal(0, Signatures("CALL SHOP.add_order(|")); // another database there
    }
}
