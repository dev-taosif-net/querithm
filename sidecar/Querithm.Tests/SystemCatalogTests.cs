using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Catalog;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// Completion audit Phase 1 item 6: every engine's bundled offline catalog loads and holds what it is for, and tier 2
/// resolves, lists and explains its system relations and built-in functions — with their schema where the server needs
/// one, never ahead of the user's own objects, and never filling an unqualified list.
/// </summary>
public class SystemCatalogTests
{
    public static TheoryData<string, int, int> Engines => new()
    {
        // engine, at least this many relations, at least this many routine overloads
        { "mssql", 500, 0 }, { "pg", 150, 1000 }, { "mysql", 200, 0 }, { "oracle", 1500, 300 }, { "duckdb", 40, 800 }, { "sqlite", 30, 0 }, { "cassandra", 0, 134 },
    };

    [Theory]
    [MemberData(nameof(Engines))]
    public void Each_engines_catalog_loads_with_columns_and_unique_names(string engine, int relations, int overloads)
    {
        var c = SystemCatalog.For(engine);
        Assert.NotNull(c);
        Assert.True(c.Relations.Count >= relations, $"{engine}: {c.Relations.Count} relations");
        Assert.True(c.Routines.Count >= overloads, $"{engine}: {c.Routines.Count} routine overloads");
        Assert.All(c.Relations, r => Assert.True(r.Columns is { Length: > 0 } && r.Id < 0 && r.Note == SystemCatalog.SystemNote, $"{r.Schema}.{r.Name}"));
        Assert.Equal(c.Relations.Count, c.Relations.Select(r => (r.Schema.ToUpperInvariant(), r.Name.ToUpperInvariant())).Distinct().Count());
        Assert.Equal(c.Relations.Count, c.Relations.Select(r => r.Id).Distinct().Count());
        Assert.All(c.Routines, r => Assert.True(r.Schema == "" && r.Name.Length > 0));
        Assert.Same(c, SystemCatalog.For(engine)); // read once
    }

    [Fact]
    public void An_engine_without_a_bundled_catalog_has_none_and_its_lists_are_empty()
    {
        Assert.Null(SystemCatalog.For("nosuchengine"));
        Assert.Empty(CatalogList.Relations("nosuchengine"));
        Assert.Empty(CatalogList.Routines("nosuchengine"));
    }

    [Fact]
    public void Known_entries_are_there()
    {
        SnapObject Rel(string e, string s, string n) => SystemCatalog.For(e)!.Relations.Single(r => r.Schema == s && r.Name == n);
        Assert.Contains(Rel("mssql", "sys", "objects").Columns!, c => c.Name == "object_id" && c.Type == "int");
        Assert.Equal("@handle", Rel("mssql", "sys", "dm_exec_sql_text").Params!.Single().Name);
        Assert.Contains(Rel("mssql", "INFORMATION_SCHEMA", "COLUMNS").Columns!, c => c.Name == "COLUMN_NAME");
        Assert.Contains(Rel("pg", "pg_catalog", "pg_class").Columns!, c => c.Name == "relname");
        Assert.Contains(Rel("pg", "information_schema", "tables").Columns!, c => c.Name == "table_name");
        Assert.Contains(Rel("mysql", "information_schema", "TABLES").Columns!, c => c.Name == "TABLE_NAME");
        Assert.Contains(Rel("oracle", "PUBLIC", "V$SESSION").Columns!, c => c.Name == "SID");
        Assert.Contains(Rel("oracle", "PUBLIC", "ALL_TABLES").Columns!, c => c.Name == "TABLE_NAME");
        Assert.Contains(Rel("duckdb", "main", "duckdb_tables").Columns!, c => c.Name == "table_name");
        Assert.Contains(Rel("sqlite", "main", "pragma_table_info").Columns!, c => c.Name == "cid");
        Assert.True(SystemCatalog.For("pg")!.Routines.Count(r => r.Name == "substring") >= 2);
        Assert.Contains(SystemCatalog.For("oracle")!.Routines, r => r.Name == "SUBSTR");
        Assert.Contains("SYSDATE", SystemCatalog.For("oracle")!.Niladic);
        Assert.Contains("CURRENT_DATE", SystemCatalog.For("pg")!.Niladic);
        Assert.Contains(SystemCatalog.For("duckdb")!.Routines, r => r.Name == "list_transform");
    }

    /// <summary>Phase D8: only Cassandra's functions carry the versions that have them; every other list is the fixture server's.</summary>
    [Fact]
    public void Versions_stand_beside_cassandras_functions_only()
    {
        Assert.All(new[] { "mssql", "pg", "mysql", "oracle", "duckdb", "sqlite" }, e => Assert.Null(SystemCatalog.For(e)!.Versions));
        var c = SystemCatalog.For("cassandra")!;
        Assert.Equal(c.Routines.Count, c.Versions!.Count);
        Assert.All(c.Versions, v => Assert.Contains(v.Since, new[] { "4.0", "4.1", "5.0" }));
        RoutineVersions Of(string name) => c.Versions[c.Routines.Select((r, i) => (r, i)).First(x => x.r.Name == name).i];
        Assert.Equal(new RoutineVersions("4.0", "5.0", null, "toTimestamp"), Of("dateOf"));
        Assert.Equal(new RoutineVersions("4.0", null, "5.0", "to_date"), Of("toDate"));
        Assert.Equal(new RoutineVersions("5.0", null, null, null), Of("to_date"));
    }

    // ------------------------------------------------------------------------------------------ tier 2

    sealed class One(SchemaSnapshot snap) : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) => profileId == null ? null : snap;
        public IReadOnlyList<string> Databases(string? profileId) => [snap.Database];
    }

    static SchemaSnapshot Snap(string schema, params string[] tables) => new()
    {
        ProfileId = "p", Database = "db", Status = SnapshotStatus.Fresh, Fks = [],
        Objects = tables.Select((t, i) => new SnapObject { Id = i + 1, Schema = schema, Name = t, Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = "user_col", Type = "int", Ordinal = 1 }] }).ToArray(),
    };

    static IDialectService Service(Dialect d) => d switch
    {
        Dialect.Tsql => new TSqlLanguageService(), Dialect.Pg => new PgLanguageService(), Dialect.MySql => new MySqlLanguageService(),
        Dialect.Oracle => new OracleLanguageService(), Dialect.Sqlite => new SqliteLanguageService(), _ => new DuckDbLanguageService(),
    };

    static string[] Labels(Dialect d, SchemaSnapshot snap, string marked)
    {
        var at = marked.IndexOf('|');
        return Service(d).Complete(new CompleteParams
        {
            DocId = Guid.NewGuid().ToString(), Text = marked.Remove(at, 1), Offset = at, Dialect = d, ProfileId = "p", Database = "db",
            Schema = d == Dialect.Oracle ? "APP" : null,
        }, new One(snap), CancellationToken.None).Select(i => i.Label).ToArray();
    }

    static SignatureHelp Signature(Dialect d, SchemaSnapshot snap, string marked)
    {
        var at = marked.IndexOf('|');
        return Service(d).Signature(new SignatureParams { DocId = Guid.NewGuid().ToString(), Text = marked.Remove(at, 1), Offset = at, Dialect = d, ProfileId = "p", Database = "db" },
            new One(snap), CancellationToken.None);
    }

    [Fact]
    public void TSql_system_views_come_with_their_schema_only()
    {
        var snap = Snap("dbo", "Orders");
        var qualified = Labels(Dialect.Tsql, snap, "SELECT * FROM sys.|");
        Assert.Contains("objects", qualified);
        Assert.Contains("dm_exec_sessions", qualified);
        Assert.Contains("TABLES", Labels(Dialect.Tsql, snap, "SELECT * FROM INFORMATION_SCHEMA.|"));
        var plain = Labels(Dialect.Tsql, snap, "SELECT * FROM |");
        Assert.Contains("Orders", plain);
        Assert.Contains("sys", plain); // the schema, to qualify with
        Assert.DoesNotContain("objects", plain);
        Assert.DoesNotContain("sys.objects", plain);
        Assert.Contains("object_id", Labels(Dialect.Tsql, snap, "SELECT o.| FROM sys.objects o"));
        Assert.Contains("text", Labels(Dialect.Tsql, snap, "SELECT t.| FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t"));
        Assert.DoesNotContain("objects", Labels(Dialect.Tsql, snap, "INSERT INTO sys.|")); // never a DML target
        Assert.Contains("@handle", Signature(Dialect.Tsql, snap, "SELECT * FROM sys.dm_exec_sql_text(|").Signatures.Single().Label);
    }

    [Fact]
    public void PostgreSQL_system_relations_and_built_in_signatures()
    {
        var snap = Snap("public", "orders", "tables");
        Assert.Contains("tables", Labels(Dialect.Pg, snap, "SELECT * FROM information_schema.|"));
        Assert.Contains("table_name", Labels(Dialect.Pg, snap, "SELECT t.| FROM information_schema.tables t"));
        // The user's own "tables" wins over information_schema.tables, which is not on the search path anyway.
        var own = Labels(Dialect.Pg, snap, "SELECT t.| FROM tables t");
        Assert.Contains("user_col", own);
        Assert.DoesNotContain("table_name", own);
        // pg_catalog is on every search path: pg_class resolves unqualified, and is offered once its letters are typed.
        Assert.Contains("relname", Labels(Dialect.Pg, snap, "SELECT c.| FROM pg_class c"));
        Assert.Contains("pg_class", Labels(Dialect.Pg, snap, "SELECT * FROM pg_cl|"));
        Assert.DoesNotContain("pg_class", Labels(Dialect.Pg, snap, "SELECT * FROM |"));
        var help = Signature(Dialect.Pg, snap, "SELECT substring(|");
        Assert.True(help.Signatures.Length >= 2);
        Assert.All(help.Signatures, s => Assert.StartsWith("substring(", s.Label));
        Assert.Contains("extract portion of string", help.Signatures[0].Documentation);
    }

    [Fact]
    public void MySQL_information_schema_and_positional_hints()
    {
        var snap = Snap("db", "orders");
        Assert.Contains("TABLES", Labels(Dialect.MySql, snap, "SELECT * FROM information_schema.|"));
        Assert.Contains("TABLE_NAME", Labels(Dialect.MySql, snap, "SELECT t.| FROM information_schema.TABLES t"));
        var help = Signature(Dialect.MySql, snap, "SELECT DATE_FORMAT(created, |");
        Assert.Equal("DATE_FORMAT(date, format)", help.Signatures.Single().Label);
        Assert.Equal(1, help.ActiveParameter);
    }

    [Fact]
    public void Oracle_dictionary_views_and_STANDARD_functions()
    {
        var snap = new SchemaSnapshot
        {
            ProfileId = "p", Database = "db", Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [new SnapObject { Id = 1, Schema = "APP", Name = "ORDERS", Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = "ID", Type = "NUMBER", Ordinal = 1 }] }],
        };
        Assert.Contains("SID", Labels(Dialect.Oracle, snap, "SELECT s.| FROM v$session s"));
        Assert.Contains("V$SESSION", Labels(Dialect.Oracle, snap, "SELECT * FROM V$SES|"));
        Assert.DoesNotContain("V$SESSION", Labels(Dialect.Oracle, snap, "SELECT * FROM |"));
        var help = Signature(Dialect.Oracle, snap, "SELECT SUBSTR(name, |");
        Assert.Contains(help.Signatures, s => s.Label.StartsWith("SUBSTR(", StringComparison.Ordinal));
        Assert.Equal(1, help.ActiveParameter);
    }

    [Fact]
    public void DuckDB_system_functions_and_built_in_signatures()
    {
        var snap = Snap("main", "orders");
        Assert.Contains("table_name", Labels(Dialect.DuckDb, snap, "SELECT t.| FROM duckdb_tables() t"));
        Assert.Contains("duckdb_tables", Labels(Dialect.DuckDb, snap, "SELECT * FROM duckdb_t|"));
        Assert.Contains("tables", Labels(Dialect.DuckDb, snap, "SELECT * FROM information_schema.|"));
        Assert.Contains(Signature(Dialect.DuckDb, snap, "SELECT list_transform(|").Signatures, s => s.Label.StartsWith("list_transform(", StringComparison.Ordinal));
        // External review 2026-12-03 item 4: one signature per list of parameter names, not 92 (one per type pair).
        var argMax = Signature(Dialect.DuckDb, snap, "SELECT arg_max(|").Signatures;
        Assert.InRange(argMax.Length, 1, 3);
        Assert.Contains(argMax, s => s.Label.StartsWith("arg_max(arg, val", StringComparison.Ordinal));
    }

    [Fact]
    public void DuckDB_niladic_built_ins_are_in_its_catalog()
    {
        // External review 2026-12-03 item 3 (M12 d): duckdb_functions() lists current_date only.
        var c = SystemCatalog.For("duckdb")!;
        foreach (var n in new[] { "CURRENT_DATE", "CURRENT_TIMESTAMP", "CURRENT_TIME", "LOCALTIME", "LOCALTIMESTAMP" })
        {
            Assert.Contains(n, c.Niladic);
            Assert.Contains(c.Routines, r => r.Name.Equals(n, StringComparison.OrdinalIgnoreCase) && r.Params is { Length: 0 } && r.ReturnType!.Length > 0);
        }
    }

    [Fact]
    public void Overloads_that_differ_only_in_types_merge_keeping_what_they_agree_on()
    {
        CatalogOverload O(string r, params string[] p) => new() { Params = p, Returns = r };
        var merged = Querithm.Tests.Integration.SystemCatalogGenerator.MergeSameNames(
        [
            O("INTEGER", "arg INTEGER", "val INTEGER"), O("BIGINT", "arg BIGINT", "val INTEGER"),
            O("ANY[]", "arg", "val", "n BIGINT"),
            O("DOUBLE", "x DOUBLE"), O("DOUBLE", "x DOUBLE"),
        ]);
        // arg's type differs (name alone), val's agrees (kept); the results differ (none); one overload is kept as it was.
        Assert.Equal(["arg, val INTEGER → ", "arg, val, n BIGINT → ANY[]", "x DOUBLE → DOUBLE"],
            merged.Select(o => string.Join(", ", o.Params) + " → " + o.Returns));
    }

    [Fact]
    public void PostgreSQL_functions_described_as_an_operators_implementation_that_are_documented_are_kept()
    {
        // External review 2026-12-03 item 4: the generator's description filter dropped them.
        var pg = SystemCatalog.For("pg")!;
        Assert.Contains(pg.Routines, r => r.Name == "array_cat" && r.Params!.Length == 2);
        Assert.Contains(pg.Routines, r => r.Name == "starts_with" && r.Params!.Select(p => p.Name).SequenceEqual(["text", "text"]));
    }

    [Fact]
    public void A_system_relations_id_is_the_hash_of_its_schema_and_name_joined()
    {
        // The ids are fed in parts now (no string per object on load); they must stay the ones the joined string gave.
        static long Joined(string schema, string name)
        {
            var h = 14695981039346656037UL;
            foreach (var ch in schema + "\u0001" + name) { h ^= ch; h *= 1099511628211UL; }
            return -2 - (long)(h & 0x3FFF_FFFF_FFFF_FFFFUL);
        }
        foreach (var (s, n) in new[] { ("sys", "objects"), ("", "x"), ("pg_catalog", ""), ("PUBLIC", "V$SESSION"), ("é", "名") })
            Assert.Equal(Joined(s, n), SystemCatalog.IdOf(s, n));
    }

    [Fact]
    public void SQLite_schema_table_and_pragma_functions()
    {
        var snap = Snap("main", "orders");
        Assert.Contains("cid", Labels(Dialect.Sqlite, snap, "SELECT p.| FROM pragma_table_info('orders') p"));
        Assert.Contains("sqlite_schema", Labels(Dialect.Sqlite, snap, "SELECT * FROM sqlite_s|"));
        Assert.Contains("tbl_name", Labels(Dialect.Sqlite, snap, "SELECT s.| FROM sqlite_schema s"));
    }
}

/// <summary>
/// Item 6, first-use cost: each catalog is read when completion first needs it (never at start). The median of five
/// uncached reads per engine, against a bound well above what this machine measures (see ARCHITECTURE §16).
/// </summary>
[Collection("timing")]
public class SystemCatalogTimingTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData("mssql")]
    [InlineData("pg")]
    [InlineData("mysql")]
    [InlineData("oracle")]
    [InlineData("duckdb")]
    [InlineData("sqlite")]
    [InlineData("cassandra")]
    public void A_catalog_loads_within_its_first_use_budget(string engine)
    {
        SystemCatalog.Load(engine); // JIT
        var ms = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.NotNull(SystemCatalog.Load(engine));
            ms.Add(sw.Elapsed.TotalMilliseconds);
        }
        ms.Sort();
        output.WriteLine($"{engine}: median {ms[2]:F1} ms, max {ms[4]:F1} ms");
        Assert.True(ms[2] < 250, $"{engine}: median {ms[2]:F1} ms");
    }
}
