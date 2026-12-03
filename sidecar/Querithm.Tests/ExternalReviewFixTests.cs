using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.TSql;
using Querithm.Intelligence.TSql.Completion;

namespace Querithm.Tests;

/// <summary>
/// External review 2026-12-03 of the Phase 1 completion work: each case failed before its fix.
/// </summary>
public class ExternalReviewFixTests
{
    sealed class Catalogs(Dictionary<string, SchemaSnapshot> byName) : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) =>
            profileId != null && database != null && byName.TryGetValue(database, out var s) ? s : null;
        public IReadOnlyList<string> Databases(string? profileId) => [.. byName.Keys];
    }

    static SnapObject Table(long id, string schema, string name, params string[] cols) => new()
    {
        Id = id, Schema = schema, Name = name, Kind = ObjectKind.Table,
        Columns = cols.Select((c, i) => new SnapColumn { Name = c, Type = "int", Ordinal = i + 1 }).ToArray(),
    };

    static ISchemaSource Sales(params SnapObject[] objects) => new Catalogs(new()
    {
        ["Sales"] = new SchemaSnapshot { ProfileId = "p", Database = "Sales", Status = SnapshotStatus.Fresh, Fks = [], Objects = objects, SearchPath = ["app"] },
    });

    static string[] TSql(ISchemaSource schema, string marked)
    {
        var at = marked.IndexOf('|');
        return new TSqlLanguageService().Complete(new CompleteParams { DocId = Guid.NewGuid().ToString(), Text = marked.Remove(at, 1), Offset = at, Dialect = Dialect.Tsql, ProfileId = "p", Database = "Sales" },
            schema, CancellationToken.None).Select(c => c.Label).ToArray();
    }

    // C1: an unclosed [ or " right after INTO at the end of the text read past the text.
    [Theory]
    [InlineData("INSERT INTO [")]
    [InlineData("SELECT * INTO [")]
    [InlineData("SELECT * INTO \"")]
    [InlineData("SELECT 1 AS a INTO [")]
    public void TSql_an_unclosed_quote_after_INTO_at_the_end_builds(string text)
    {
        var doc = DocModel.Build(text);
        Assert.NotNull(doc);
    }

    // H7: a login whose default schema is app: the script's DDL without a schema means app's table, as on the server.
    static readonly SnapObject[] AppAndDbo = [Table(1, "app", "Orders", "Id"), Table(2, "dbo", "Orders", "Id", "Legacy"), Table(3, "sales", "Regions", "RegionId")];

    [Fact]
    public void TSql_ALTER_of_a_qualified_table_shows_on_a_bare_reference_to_it()
    {
        var labels = TSql(Sales(AppAndDbo), "ALTER TABLE app.Orders ADD Note int;\nSELECT o.| FROM Orders o");
        Assert.Contains("Note", labels);
    }

    [Fact]
    public void TSql_DROP_of_a_bare_name_drops_the_default_schemas_table()
    {
        var schema = Sales(AppAndDbo);
        Assert.Contains("Legacy", TSql(schema, "DROP TABLE Orders;\nSELECT d.| FROM dbo.Orders d"));
        var tables = TSql(schema, "DROP TABLE Orders;\nSELECT * FROM |");
        Assert.Contains("dbo.Orders", tables);
        // app.Orders is gone: the bare name now reaches dbo's, offered by its schema.
        Assert.DoesNotContain("Orders", tables);
        Assert.Contains("Legacy", TSql(schema, "DROP TABLE Orders;\nSELECT o.| FROM Orders o"));
    }

    [Fact]
    public void TSql_DROP_of_dbos_only_table_leaves_no_columns_for_a_bare_name()
    {
        // Default schema app, only dbo has t: after DROP TABLE t a bare t is the dropped table (review-fix round 1).
        var schema = Sales(Table(5, "dbo", "t", "OnlyInDbo"));
        Assert.DoesNotContain("OnlyInDbo", TSql(schema, "DROP TABLE t;\nSELECT x.| FROM t x"));
        Assert.Contains("OnlyInDbo", TSql(schema, "SELECT x.| FROM t x"));
    }

    [Fact]
    public void TSql_a_bare_CREATE_lands_in_the_default_schema()
    {
        var schema = Sales(AppAndDbo);
        Assert.Contains("Extra", TSql(schema, "CREATE TABLE Audit (Extra int);\nSELECT a.| FROM app.Audit a"));
        Assert.Contains("Audit", TSql(schema, "CREATE TABLE Audit (Extra int);\nSELECT * FROM |"));
    }

    [Fact]
    public void TSql_a_schema_qualifier_lists_the_scripts_tables_there_and_not_dropped_ones()
    {
        var schema = Sales(AppAndDbo);
        Assert.Contains("AuditLog", TSql(schema, "CREATE TABLE sales.AuditLog (Id int);\nSELECT * FROM sales.|"));
        Assert.Contains("Log", TSql(schema, "CREATE TABLE newschema.Log (Id int);\nSELECT * FROM newschema.|"));
        Assert.DoesNotContain("Regions", TSql(schema, "DROP TABLE sales.Regions;\nSELECT * FROM sales.|"));
    }

    // M7: the defaults the refresh read from the module (SnapParam.Default) reach signature help and EXEC completion.
    [Fact]
    public void TSql_a_parameters_default_from_the_snapshot_is_shown()
    {
        var schema = Sales(
            new SnapObject { Id = 10, Schema = "dbo", Name = "usp_Top", Kind = ObjectKind.Proc, Params = [new SnapParam { Name = "@top", Type = "int", Ordinal = 1, HasDefault = true, Default = "10" }] },
            new SnapObject { Id = 11, Schema = "dbo", Name = "fn_x", Kind = ObjectKind.Func, ReturnType = "int", Params = [new SnapParam { Name = "@a", Type = "int", Ordinal = 1, HasDefault = true, Default = "5" }] });
        var svc = new TSqlLanguageService();
        SignatureHelp Sig(string text) => svc.Signature(new SignatureParams { DocId = Guid.NewGuid().ToString(), Text = text, Offset = text.Length, Dialect = Dialect.Tsql, ProfileId = "p", Database = "Sales" }, schema, CancellationToken.None);
        Assert.Contains("@top int = 10", Sig("EXEC dbo.usp_Top ").Signatures.Single().Label);
        Assert.Contains("@a int = 5", Sig("SELECT dbo.fn_x(").Signatures.Single().Label);
    }
}
