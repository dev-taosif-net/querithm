using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// Completion audit M6 (the rest of Phase 1 item 4): names resolve where the server resolves them — a SQL Server login's
/// default schema (then dbo), a PostgreSQL login's search path (SchemaSnapshot.SearchPath, read with each refresh) — and
/// a T-SQL <c>USE db</c> above the cursor switches to that database's snapshot.
/// </summary>
public class SearchPathCompletionTests
{
    static SnapObject Table(long id, string schema, string name, params string[] cols) => new()
    {
        Id = id, Schema = schema, Name = name, Kind = ObjectKind.Table,
        Columns = cols.Select((c, i) => new SnapColumn { Name = c, Type = "int", Ordinal = i + 1 }).ToArray(),
    };

    sealed class Catalogs(Dictionary<string, SchemaSnapshot> byName) : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) =>
            profileId != null && database != null && byName.TryGetValue(database, out var s) ? s : null;
        public IReadOnlyList<string> Databases(string? profileId) => [.. byName.Keys];
    }

    static SchemaSnapshot Snap(string db, string[]? searchPath, params SnapObject[] objects) =>
        new() { ProfileId = "p", Database = db, Status = SnapshotStatus.Fresh, Fks = [], Objects = objects, SearchPath = searchPath };

    static CompletionItem[] Complete(IDialectService service, Dialect dialect, ISchemaSource schema, string marked, string database = "Sales")
    {
        var at = marked.IndexOf('|');
        return service.Complete(new CompleteParams { DocId = Guid.NewGuid().ToString(), Text = marked.Remove(at, 1), Offset = at, Dialect = dialect, ProfileId = "p", Database = database },
            schema, CancellationToken.None);
    }

    static readonly SchemaSnapshot Sales = Snap("Sales", ["app"],
        Table(1, "app", "Orders", "AppOrderId"), Table(2, "dbo", "Orders", "DboOrderId"), Table(3, "dbo", "Customers", "CustomerId"), Table(4, "hr", "Staff", "StaffId"));

    static readonly SchemaSnapshot Archive = Snap("Archive", null, Table(10, "dbo", "OldOrders", "OldOrderId"));

    [Fact]
    public void TSql_a_logins_default_schema_comes_first_then_dbo()
    {
        var schema = new Catalogs(new() { ["Sales"] = Sales, ["Archive"] = Archive });
        var t = new TSqlLanguageService();
        var labels = Complete(t, Dialect.Tsql, schema, "SELECT * FROM |").Select(c => c.Label).ToHashSet();
        Assert.Contains("Orders", labels);       // app.Orders: the login's own schema
        Assert.Contains("dbo.Orders", labels);   // hidden by app.Orders when unqualified
        Assert.Contains("Customers", labels);    // dbo, nothing of that name in app
        Assert.Contains("hr.Staff", labels);
        Assert.DoesNotContain("app.Orders", labels);
        // An unqualified name is the default schema's object.
        var cols = Complete(t, Dialect.Tsql, schema, "SELECT o.| FROM Orders o").Select(c => c.Label).ToList();
        Assert.Contains("AppOrderId", cols);
        Assert.DoesNotContain("DboOrderId", cols);
        Assert.Contains("CustomerId", Complete(t, Dialect.Tsql, schema, "SELECT c.| FROM Customers c").Select(c => c.Label));
    }

    [Fact]
    public void TSql_without_a_search_path_keeps_dbo_as_the_default()
    {
        var plain = Snap("Sales", null, Table(1, "app", "Orders", "AppOrderId"), Table(2, "dbo", "Orders", "DboOrderId"));
        var schema = new Catalogs(new() { ["Sales"] = plain });
        var t = new TSqlLanguageService();
        var labels = Complete(t, Dialect.Tsql, schema, "SELECT * FROM |").Select(c => c.Label).ToHashSet();
        Assert.Contains("Orders", labels);
        Assert.Contains("app.Orders", labels);
        Assert.Contains("DboOrderId", Complete(t, Dialect.Tsql, schema, "SELECT o.| FROM Orders o").Select(c => c.Label));
    }

    [Theory]
    [InlineData("USE Archive;\nSELECT * FROM |")]
    [InlineData("USE [Archive]\nGO\nSELECT * FROM |")]
    [InlineData("USE Sales;\nUSE Archive\nSELECT * FROM |")]
    public void TSql_USE_above_the_cursor_switches_the_database(string marked)
    {
        var schema = new Catalogs(new() { ["Sales"] = Sales, ["Archive"] = Archive });
        var labels = Complete(new TSqlLanguageService(), Dialect.Tsql, schema, marked).Select(c => c.Label).ToHashSet();
        Assert.Contains("OldOrders", labels);
        Assert.DoesNotContain("Customers", labels);
    }

    [Theory]
    [InlineData("USE archive;\nSELECT * FROM |")]   // as the server's list spells it
    [InlineData("USE ARCHIVE\nSELECT * FROM |")]
    public void TSql_USE_matches_the_database_list_whatever_its_case(string marked)
    {
        var schema = new Catalogs(new() { ["Sales"] = Sales, ["Archive"] = Archive });
        Assert.Contains("OldOrders", Complete(new TSqlLanguageService(), Dialect.Tsql, schema, marked).Select(c => c.Label));
    }

    [Fact]
    public void TSql_USE_of_a_database_never_read_lists_no_objects_of_the_tabs()
    {
        // As tier 1 does until the editor has loaded it: the tab's objects (Sales) would be wrong under USE Nowhere.
        var schema = new Catalogs(new() { ["Sales"] = Sales, ["Archive"] = Archive });
        var labels = Complete(new TSqlLanguageService(), Dialect.Tsql, schema, "USE Nowhere;\nSELECT * FROM |").Select(c => c.Label).ToHashSet();
        Assert.DoesNotContain("Customers", labels);
        Assert.DoesNotContain("OldOrders", labels);
        // The server's other databases stay reachable (review 2026-12-02: a scope without a profile lost them).
        Assert.Contains("Archive", Complete(new TSqlLanguageService(), Dialect.Tsql, schema, "USE Nowhere;\nUSE |").Select(c => c.Label));
        Assert.Contains("OldOrders", Complete(new TSqlLanguageService(), Dialect.Tsql, schema, "USE Nowhere;\nSELECT * FROM Archive.dbo.|").Select(c => c.Label));
        // And the bundled system views (review 2026-12-02: they came only with a snapshot).
        Assert.Contains("objects", Complete(new TSqlLanguageService(), Dialect.Tsql, schema, "USE Nowhere;\nSELECT * FROM sys.|").Select(c => c.Label));
        Assert.Contains("object_id", Complete(new TSqlLanguageService(), Dialect.Tsql, schema, "USE Nowhere;\nSELECT o.| FROM sys.objects o").Select(c => c.Label));
    }

    [Theory]
    [InlineData("SELECT * FROM |\nUSE Archive")]                                 // below the cursor
    [InlineData("SELECT * FROM t OPTION (USE PLAN N'x');\nSELECT * FROM |")]      // a query hint, not USE db
    [InlineData("USE Archive; USE Sales;\nSELECT * FROM |")]                       // switched back
    public void TSql_USE_below_the_cursor_or_inside_a_hint_switches_nothing(string marked)
    {
        var schema = new Catalogs(new() { ["Sales"] = Sales, ["Archive"] = Archive });
        var labels = Complete(new TSqlLanguageService(), Dialect.Tsql, schema, marked).Select(c => c.Label).ToHashSet();
        Assert.Contains("Customers", labels);
        Assert.DoesNotContain("OldOrders", labels);
    }

    [Fact]
    public void TSql_another_databases_objects_on_its_qualifier_and_never_a_linked_servers()
    {
        var schema = new Catalogs(new() { ["Sales"] = Sales, ["Archive"] = Archive });
        var t = new TSqlLanguageService();
        var other = Complete(t, Dialect.Tsql, schema, "SELECT * FROM Archive.dbo.|").Select(c => c.Label).ToHashSet();
        Assert.Contains("OldOrders", other);
        Assert.DoesNotContain("Customers", other);
        // Srv.Archive.dbo.| is a linked server's Archive: nothing of this server's (it resolved locally before).
        var linked = Complete(t, Dialect.Tsql, schema, "SELECT * FROM Srv.Archive.dbo.|").Select(c => c.Label).ToHashSet();
        Assert.DoesNotContain("OldOrders", linked);
    }

    [Fact]
    public void TSql_signature_help_follows_USE()
    {
        var proc = new SnapObject { Id = 20, Schema = "dbo", Name = "Purge", Kind = ObjectKind.Proc, Params = [new SnapParam { Name = "@days", Type = "int", Ordinal = 1 }] };
        var schema = new Catalogs(new() { ["Sales"] = Sales, ["Archive"] = Snap("Archive", null, proc) });
        const string marked = "USE Archive\nEXEC dbo.Purge |";
        var at = marked.IndexOf('|');
        var help = new TSqlLanguageService().Signature(new SignatureParams { DocId = "use-sig", Text = marked.Remove(at, 1), Offset = at, Dialect = Dialect.Tsql, ProfileId = "p", Database = "Sales" },
            schema, CancellationToken.None);
        Assert.Contains("@days", help.Signatures.Single().Label);
    }

    [Fact]
    public void PostgreSQL_a_logins_search_path_decides_what_is_unqualified()
    {
        var withPath = Snap("shop", ["app", "public"], Table(1, "app", "orders", "app_id"), Table(2, "public", "customers", "customer_id"), Table(3, "hr", "staff", "staff_id"));
        var pg = new PgLanguageService();
        var labels = Complete(pg, Dialect.Pg, new Catalogs(new() { ["shop"] = withPath }), "SELECT * FROM |", "shop").Select(c => c.Label).ToHashSet();
        Assert.Contains("orders", labels);
        Assert.Contains("customers", labels);
        Assert.Contains("hr.staff", labels);
        Assert.DoesNotContain("app.orders", labels);
        // A SET search_path in the script still wins over the login's.
        var set = Complete(pg, Dialect.Pg, new Catalogs(new() { ["shop"] = withPath }), "SET search_path = hr;\nSELECT * FROM |", "shop").Select(c => c.Label).ToHashSet();
        Assert.Contains("staff", set);
        Assert.Contains("app.orders", set);
        // Without one read, public.
        var noPath = Snap("shop", null, Table(1, "app", "orders", "app_id"), Table(2, "public", "customers", "customer_id"));
        var plain = Complete(pg, Dialect.Pg, new Catalogs(new() { ["shop"] = noPath }), "SELECT * FROM |", "shop").Select(c => c.Label).ToHashSet();
        Assert.Contains("app.orders", plain);
        Assert.Contains("customers", plain);
    }
}
