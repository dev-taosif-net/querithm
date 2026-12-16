using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using static Querithm.Tests.MetadataRefreshTests;

namespace Querithm.Tests;

/// <summary>
/// External review 2026-12-03 of the Phase 1 completion work, the PostgreSQL-family engines (PostgreSQL, MySQL / MariaDB,
/// Oracle, SQLite, DuckDB) and the metadata store: each case failed before its fix.
/// </summary>
public class ExternalReviewPgFamilyTests
{
    static IDialectService Service(string engine) => engine switch
    {
        "pg" => new PgLanguageService(), "mysql" => new MySqlLanguageService(), "oracle" => new OracleLanguageService(),
        "sqlite" => new SqliteLanguageService(), _ => new DuckDbLanguageService(),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "pg" => Dialect.Pg, "mysql" => Dialect.MySql, "oracle" => Dialect.Oracle, "sqlite" => Dialect.Sqlite, _ => Dialect.DuckDb,
    };

    static string Main(string engine) => engine switch { "pg" => "public", "mysql" => "shop", "oracle" => "APP", _ => "main" };

    static SnapObject Table(long id, string schema, string name, params string[] cols) => new()
    {
        Id = id, Schema = schema, Name = name, Kind = ObjectKind.Table,
        Columns = cols.Select((c, i) => new SnapColumn { Name = c, Type = "int", Ordinal = i + 1 }).ToArray(),
    };

    static SchemaSnapshot Shop(string engine, params SnapObject[] extra)
    {
        string N(string s) => engine == "oracle" ? s.ToUpperInvariant() : s;
        var main = Main(engine);
        return new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [Table(1, main, N("orders"), N("id"), N("status")), Table(2, main, N("customers"), N("customer_id"), N("full_name")), .. extra],
        };
    }

    static CompletionItem[] Complete(string engine, string marked, SchemaSnapshot? snap = null)
    {
        var at = marked.IndexOf('|');
        return Service(engine).Complete(new CompleteParams
        {
            DocId = $"review-{engine}-{Guid.NewGuid()}", Text = marked.Remove(at, 1), Offset = at, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop",
            Schema = engine == "oracle" ? "APP" : null,
        }, new FakeSchema(snap ?? Shop(engine), "shop"), CancellationToken.None).ToArray();
    }

    static HashSet<string> Labels(string engine, string marked, SchemaSnapshot? snap = null) =>
        Complete(engine, marked, snap).Select(i => i.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);

    static SignatureHelp Signature(string engine, string text) =>
        Service(engine).Signature(new SignatureParams { DocId = Guid.NewGuid().ToString(), Text = text, Offset = text.Length, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop" },
            new FakeSchema(Shop(engine), "shop"), CancellationToken.None);

    // C3: a built-in's parameter display text ("STR1 VARCHAR2", "text") was offered as a named argument.
    [Theory]
    [InlineData("pg", "SELECT substring(|")]
    [InlineData("oracle", "SELECT SUBSTR(|")]
    [InlineData("duckdb", "SELECT list_transform(|")]
    public void A_builtins_parameters_are_no_named_arguments(string engine, string sql)
    {
        Assert.DoesNotContain(Complete(engine, sql), i => i.Kind == CompletionKind.Parameter && i.Label.EndsWith(" =>", StringComparison.Ordinal));
    }

    [Fact]
    public void A_user_functions_parameters_are_still_named_arguments()
    {
        var f = new SnapObject { Id = 9, Schema = "public", Name = "f", Kind = ObjectKind.Func, ReturnType = "int", Params = [new SnapParam { Name = "p_a", Type = "int", Ordinal = 1 }] };
        Assert.Contains("p_a =>", Labels("pg", "SELECT f(|", Shop("pg", f)));
    }

    // H8: a built-in's description became a CTE column's type; the type switch only knew lower-case names.
    [Theory]
    [InlineData("mysql", "WITH c AS (SELECT COUNT(*) AS n FROM orders) SELECT c.| FROM c", "bigint")]
    [InlineData("oracle", "WITH c AS (SELECT COUNT(*) AS n FROM orders) SELECT c.| FROM c", "bigint")]
    [InlineData("duckdb", "WITH c AS (SELECT list_transform([1], x -> x) AS n FROM orders) SELECT c.| FROM c", null)]
    [InlineData("mysql", "WITH c AS (SELECT DATE_FORMAT(NOW(), '%Y') AS n FROM orders) SELECT c.| FROM c", null)]
    public void A_builtins_description_is_never_a_columns_type(string engine, string sql, string? type)
    {
        var n = Complete(engine, sql).Single(i => string.Equals(i.Label, "n", StringComparison.OrdinalIgnoreCase));
        if (type != null) Assert.Equal(type, n.TypeText());
        Assert.False(n.TypeText() is { Length: > 12 } d && (d.StartsWith("returns", StringComparison.Ordinal) || d.Contains(' ')), n.Detail);
    }

    // H9: DROP COLUMN a, ADD COLUMN a … applied every ADD before every DROP, so a was gone.
    [Theory]
    [InlineData("pg")]
    [InlineData("mysql")]
    [InlineData("duckdb")]
    public void DROP_then_ADD_of_one_column_keeps_it(string engine)
    {
        var labels = Labels(engine, "CREATE TABLE t (a int, b int);\nALTER TABLE t DROP COLUMN a, ADD COLUMN a text;\nSELECT x.| FROM t x");
        Assert.Contains("a", labels);
        Assert.Contains("b", labels);
        Assert.DoesNotContain("a", Labels(engine, "CREATE TABLE t (a int, b int);\nALTER TABLE t ADD COLUMN c int, DROP COLUMN a;\nSELECT x.| FROM t x"));
    }

    // M12 (a): a system view is never a written table.
    [Fact]
    public void A_system_view_is_no_DML_target()
    {
        Assert.Contains("tables", Labels("pg", "SELECT * FROM information_schema.|"));
        Assert.DoesNotContain("tables", Labels("pg", "INSERT INTO information_schema.|"));
        Assert.DoesNotContain("tables", Labels("pg", "UPDATE information_schema.|"));
        Assert.Contains("V$SESSION", Labels("oracle", "SELECT * FROM V$SES|"));
        Assert.DoesNotContain("V$SESSION", Labels("oracle", "INSERT INTO V$SES|"));
        Assert.DoesNotContain("V$SESSION", Labels("oracle", "DELETE FROM V$SES|"));
        Assert.Contains("orders", Labels("pg", "INSERT INTO |"));
    }

    // M12 (b): SQLite's pragma functions have no parameter list in the catalog: no "pragma_table_info()" signature.
    [Fact]
    public void SQLite_a_pragma_function_shows_no_empty_signature()
    {
        Assert.DoesNotContain(Signature("sqlite", "SELECT * FROM pragma_table_info(").Signatures, s => s.Label.EndsWith("()", StringComparison.Ordinal));
    }

    // M12 (c): MySQL USE information_schema; its views by their bare names.
    [Fact]
    public void MySQL_after_USE_information_schema_its_views_resolve_bare()
    {
        Assert.Contains("TABLE_NAME", Labels("mysql", "USE information_schema;\nSELECT t.| FROM TABLES t"));
    }

    // M12 (d): DuckDB reaches pg_catalog's views unqualified.
    [Fact]
    public void DuckDB_pg_catalog_views_resolve_bare()
    {
        Assert.Contains("pg_class", Labels("duckdb", "SELECT * FROM pg_cl|"));
    }

    // M13 (a): a column named trigger is no trigger header.
    [Fact]
    public void A_column_named_trigger_makes_no_trigger_rows()
    {
        // Half typed: the ON names a table, which the trigger reading took for the trigger's table.
        Assert.DoesNotContain("status", Labels("pg", "SELECT t.trigger, new.| FROM customers t JOIN customers c ON orders"));
        Assert.Contains("status", Labels("pg", "CREATE TRIGGER trg BEFORE INSERT ON orders FOR EACH ROW EXECUTE FUNCTION f();\nCREATE FUNCTION f() RETURNS trigger AS $$ BEGIN NEW.| END $$ LANGUAGE plpgsql")
            .Union(Labels("mysql", "CREATE TRIGGER trg BEFORE INSERT ON orders FOR EACH ROW SET NEW.|")));
    }

    // M13 (b): JOIN (derived) c USING (|: the derived table's own FROM items are not the join's right side.
    [Fact]
    public void JOIN_USING_reads_the_derived_table_not_its_inside()
    {
        var labels = Labels("pg", "SELECT * FROM orders o JOIN (SELECT customer_id AS id, full_name FROM customers) c USING (|");
        Assert.Contains("id", labels);
        Assert.DoesNotContain("customer_id", labels);
        Assert.DoesNotContain("full_name", labels);
    }

    // M13 (c): a column named value is no VALUES clause.
    [Fact]
    public void MySQL_row_alias_after_a_column_named_value()
    {
        var snap = Shop("mysql", Table(5, "shop", "kv", "k", "value"));
        var labels = Labels("mysql", "INSERT INTO kv (k, value) VALUES (1, 2) AS new ON DUPLICATE KEY UPDATE value = new.|", snap);
        Assert.Contains("k", labels);
        Assert.Contains("value", labels);
    }

    // M13 (d): the default schema spelled out is the bare name.
    [Fact]
    public void A_table_created_with_its_default_schema_is_dropped_by_its_bare_name()
    {
        Assert.Contains("t", Labels("pg", "CREATE TABLE public.t (a int);\nSELECT * FROM |"));
        Assert.DoesNotContain("t", Labels("pg", "CREATE TABLE public.t (a int);\nDROP TABLE t;\nSELECT * FROM |"));
    }

    // M13 (e): SET search_path entries as the server reads them.
    [Fact]
    public void SET_search_path_folds_words_and_keeps_quoted_names()
    {
        var snap = Shop("pg", Table(5, "sales", "x", "x1"), Table(6, "Hr", "y", "y1"), Table(7, "a,b", "z", "z1"));
        var labels = Labels("pg", "SET search_path = 'Sales, \"Hr\"';\nSELECT * FROM |", snap);
        Assert.Contains("x", labels);
        Assert.Contains("y", labels);
        Assert.Contains("public.orders", labels);
        Assert.Contains("z", Labels("pg", "SET search_path TO \"a,b\";\nSELECT * FROM |", snap));
        Assert.Contains("z", Labels("pg", "SET search_path TO \"a,b\", DEFAULT;\nSET search_path TO \"a,b\";\nSELECT * FROM |", snap));
    }

    // L-d: a table named pg_temp is no temp table; "pg_temp".t is one.
    [Fact]
    public void Only_the_pg_temp_schema_makes_a_temp_table()
    {
        Assert.Equal(CompletionKind.Table, Complete("pg", "CREATE TABLE pg_temp (a int);\nSELECT * FROM |").Single(i => i.Label == "pg_temp").Kind);
        Assert.Equal(CompletionKind.TempTable, Complete("pg", "CREATE TABLE \"pg_temp\".t (a int);\nSELECT * FROM |").Single(i => i.Label == "t").Kind);
    }

    // H10: the PostgreSQL catalog keeps VARIADIC and parameter names of functions with OUT / VARIADIC / TABLE arguments.
    [Fact]
    public void The_PostgreSQL_catalog_keeps_VARIADIC_and_argument_names()
    {
        var routines = Querithm.Intelligence.Catalog.SystemCatalog.For("pg")!.Routines;
        Assert.Contains(routines, o => o.Name == "concat" && o.Params!.Any(p => p.Name.StartsWith("VARIADIC", StringComparison.Ordinal)));
        Assert.Contains(routines, o => o.Name == "json_each" && o.Params!.Any(p => p.Name == "from_json json"));
    }

    // M10: a cancelled Oracle SchemaAt before the request took the thread leaves no document on it.
    [Fact]
    public void Oracle_a_cancelled_SchemaAt_releases_the_threads_document()
    {
        var text = string.Concat(Enumerable.Repeat("SELECT 1 FROM dual;\n", 2000));
        // A first read keeps the document on the thread for the request that follows it (it is lexed once).
        OracleCompletion.SchemaAt("doc-" + Guid.NewGuid(), text, text.Length, "APP");
        Assert.True(OracleCompletion.HoldsDocument);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        // Cancelled after the lexing (the thread's copy is reused), before Use(…) took the request: nothing else releases it.
        using (Tier2Cancellation.Use(cts.Token))
            Assert.ThrowsAny<OperationCanceledException>(() => OracleCompletion.SchemaAt("doc-" + Guid.NewGuid(), text, text.Length, "APP"));
        Assert.False(OracleCompletion.HoldsDocument);
    }

    // H1: meta.updated carries the login's search path, and Snapshot() serves it.
    sealed class PathMetadata : IMetadataProvider
    {
        public Task<string[]?> SearchPathAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<string[]?>(["sales", "public"]);
        public Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection connection, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ObjectStamp>>([new ObjectStamp(1, "sales", "t", ObjectKind.Table, 1, null)]);
        public Task<MetadataBundle> GetDetailsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct) => Task.FromResult(new MetadataBundle([], [], [], []));
        public Task<string?> GetDefinitionAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dependency[]> GetDependenciesAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) => throw new NotSupportedException();
        public string ToEditableScript(string definition, Capabilities caps) => definition;
        public Task<RowCount[]> GetRowCountsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_refresh_sends_the_search_path_with_meta_updated()
    {
        var store = LocalStore.InMemory();
        var profiles = new ProfileStore(store);
        var profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Pg, Host = "h" });
        var notifier = new CapturingNotifier();
        var sessions = new SessionManager(profiles, new ProviderRegistry([new FakeProvider(new PathMetadata())]), notifier, Log.Null);
        sessions.RememberSecret(profile.Id, "x");
        var metaStore = new MetadataStore(store);
        var metadata = new MetadataService(sessions, metaStore, new SchemaCache(metaStore), notifier, Log.Null);
        metadata.Refresh(new RefreshParams { ProfileId = profile.Id, Database = "db", Full = true });
        await metadata.WaitAsync(profile.Id, "db").WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        var fresh = notifier.All.Select(e => e.Payload).OfType<MetaUpdatedEvent>().Last(e => e.Status == SnapshotStatus.Fresh);
        Assert.Equal(["sales", "public"], fresh.SearchPath!);
        Assert.Equal(["sales", "public"], metadata.Snapshot(new SnapshotParams { ProfileId = profile.Id, Database = "db" }).SearchPath!);
    }

    // M5: a damaged index or foreign-key cell loses its columns, never the snapshot.
    [Fact]
    public void A_damaged_index_cell_loses_its_columns_not_the_snapshot()
    {
        var local = LocalStore.InMemory();
        var store = new MetadataStore(local);
        store.ApplyRefresh("p", "db", true, [new ObjectStamp(1, "dbo", "T", ObjectKind.Table, 1, null)], [],
            new MetadataBundle([], [], [new IndexRow(1, "ix", false, false, ["a"])], []), "16");
        using (var c = local.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "UPDATE idx SET columns_json = '[not json'";
            cmd.ExecuteNonQuery();
        }
        var t = Assert.Single(store.Load("p", "db").Objects);
        Assert.Empty(Assert.Single(t.Indexes!).Columns);
        Assert.Empty(Assert.Single(store.Details("p", "db", 1).Indexes).Columns);
    }
}
