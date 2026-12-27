using Apache.Arrow;
using Querithm.Contract;
using Querithm.Providers.DuckDb;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// Review of completion Phase 2 slice 1b: Script as CREATE for a DuckDB macro writes every overload with its parameter
/// types (duckdb_functions() gives one row per overload and <c>parameter_types</c>), and the script creates the same macro
/// again. Parameter defaults are not in DuckDB 1.5.6's catalog: they are read from the binder's error, which names every
/// overload, and a text whose defaults could not be read says so. Typed parameters need a database stored as v1.4.0 or later: a new file is stored for older
/// readers, so the typed cases are TEMP macros (the in-memory temp catalog).
/// </summary>
public sealed class DuckDbMacroScriptTests
{
    const string Setup = """
        CREATE TABLE item (id INTEGER, qty INTEGER); INSERT INTO item VALUES (1, 1), (2, 2), (3, 3);
        CREATE MACRO pick(a) AS a + 1, (a, b) AS concat(a, b), (a, b, c) AS a + b + c;
        CREATE MACRO rows_over(n) AS TABLE (SELECT * FROM item WHERE qty > n), (n, m) AS TABLE (SELECT * FROM item WHERE qty BETWEEN n AND m);
        CREATE MACRO single(n) AS TABLE SELECT * FROM item WHERE qty > n;
        CREATE MACRO kw("order", "Big") AS "order" + "Big";
        """;

    static string Text(RecordBatch b, int column) => b.Column("c" + column) switch
    {
        StringArray s => s.GetString(0),
        var a => throw new InvalidOperationException(a.GetType().Name),
    };

    static async Task<(DuckDbHost H, string Sid)> OpenAsync()
    {
        var h = new DuckDbHost();
        var path = h.NewDatabase("macros.duckdb", Setup);
        var (_, sid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
        return (h, sid);
    }

    static async Task<string> CreateScript(DuckDbHost h, string sid, string schema, string name, ObjectKind kind) =>
        (await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = schema, Name = name, Kind = kind }, Kind = ScriptKind.Create })).Sql;

    static async Task<string[]> Values(DuckDbHost h, string sid, string sql, int count)
    {
        var (check, batches, _) = await h.RunAsync(sid, sql);
        Assert.True(check.Error == null, check.Error?.Message);
        return Enumerable.Range(0, count).Select(i => Text(batches[0], i)).ToArray();
    }

    [Fact]
    public async Task Script_as_create_writes_every_overload_and_creates_the_same_macros_again()
    {
        var (h, sid) = await OpenAsync();
        await using var _ = h;
        var pick = await CreateScript(h, sid, "main", "pick", ObjectKind.Func);
        Assert.Equal("CREATE MACRO \"main\".\"pick\"(a) AS ((a + 1)), (a, b) AS (concat(a, b)), (a, b, c) AS (((a + b) + c));", pick);
        var rows = await CreateScript(h, sid, "main", "rows_over", ObjectKind.Tvf);
        Assert.Contains("(n) AS TABLE (SELECT", rows);
        Assert.Contains("(n, m) AS TABLE (SELECT", rows);
        // One overload: written as before, without the extra parentheses.
        Assert.StartsWith("CREATE MACRO \"main\".\"single\"(n) AS TABLE SELECT", await CreateScript(h, sid, "main", "single", ObjectKind.Tvf));
        // A reserved word or a capital in a parameter name is quoted, or the script would not parse (review of 2026-12-07).
        var kw = await CreateScript(h, sid, "main", "kw", ObjectKind.Func);
        Assert.StartsWith("CREATE MACRO \"main\".\"kw\"(\"order\", \"Big\") AS", kw);
        Assert.Null((await h.RunAsync(sid, "DROP MACRO kw")).Done.Error);
        Assert.Null((await h.RunAsync(sid, kw)).Done.Error);
        Assert.Equal(["5"], await Values(h, sid, "SELECT kw(2, 3)::VARCHAR AS c0", 1));
        // The definition the editor opens (Modify) holds every overload too.
        var definition = await h.Rpc.MetaDefinition(new DefinitionParams { SessionId = sid, Object = new ObjectRef { Schema = "main", Name = "pick", Kind = ObjectKind.Func } });
        Assert.Contains("(a, b, c) AS", definition.Sql);

        Assert.Null((await h.RunAsync(sid, "DROP MACRO pick; DROP MACRO TABLE rows_over")).Done.Error);
        var (done, _, _) = await h.RunAsync(sid, pick + "\n" + rows);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{pick}\n{rows}");
        Assert.Equal(["2", "1x", "6", "2", "2"], await Values(h, sid,
            "SELECT pick(1)::VARCHAR AS c0, pick(1, 'x') AS c1, pick(1, 2, 3)::VARCHAR AS c2, (SELECT count(*) FROM rows_over(1))::VARCHAR AS c3, (SELECT count(*) FROM rows_over(1, 2))::VARCHAR AS c4", 5));
    }

    [Fact]
    public async Task Script_as_create_writes_each_overloads_parameter_types()
    {
        var (h, sid) = await OpenAsync();
        await using var _ = h;
        Assert.Null((await h.RunAsync(sid, "CREATE TEMP MACRO typed(a INTEGER) AS a + 1, (a INTEGER, b VARCHAR, c) AS concat(a, b, c)")).Done.Error);
        var typed = await CreateScript(h, sid, "temp", "typed", ObjectKind.Func);
        Assert.StartsWith("CREATE TEMP MACRO \"typed\"(a INTEGER) AS", typed);
        Assert.Contains("(a INTEGER, b VARCHAR, c) AS", typed); // c has no type: none is written
        Assert.Null((await h.RunAsync(sid, "DROP MACRO temp.typed")).Done.Error);
        var (done, _, _) = await h.RunAsync(sid, typed);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{typed}");
        Assert.Equal(["2", "1xy"], await Values(h, sid, "SELECT typed(1)::VARCHAR AS c0, typed(1, 'x', 'y') AS c1", 2));
        // With types and a default: both come back, and the parameter without a type has none.
        Assert.Null((await h.RunAsync(sid, "CREATE OR REPLACE TEMP MACRO typed(a INTEGER, b VARCHAR := 'v', c := 2) AS concat(a, b, c)")).Done.Error);
        Assert.StartsWith("CREATE TEMP MACRO \"typed\"(a INTEGER, b VARCHAR := 'v', c := 2) AS", await CreateScript(h, sid, "temp", "typed", ObjectKind.Func));
        Assert.Null((await h.RunAsync(sid, typed.Replace("CREATE TEMP", "CREATE OR REPLACE TEMP", StringComparison.Ordinal))).Done.Error);
        // The types are what DuckDB checks: a VARCHAR for INTEGER a is refused, as with the macro it came from.
        Assert.NotNull((await h.RunAsync(sid, "SELECT typed('nope')")).Done.Error);
    }

    /// <summary>
    /// Every kind of default DuckDB takes comes back with its value, inside an open transaction too, which the refused bind does
    /// not end. A new DuckDB that words the error in another way fails here.
    /// </summary>
    [Theory]
    [InlineData("5")]
    [InlineData("-1.5")]
    [InlineData("'it''s (a, b := 1), \\ \n\tdone'")]
    [InlineData("NULL")]
    [InlineData("true")]
    [InlineData("[1, 2]", "[1, 2]")]
    [InlineData("{'a': 1, 'b c': 'x)'}")]
    [InlineData("MAP {'k': 1}", "MAP {'k': 1}::MAP(VARCHAR, INTEGER)")]
    [InlineData("INTERVAL 3 DAY", "'3 days'::INTERVAL")]
    [InlineData("'x'::BLOB")]
    [InlineData("1 + 2", "3")]
    public async Task Script_as_create_writes_the_defaults(string value, string? written = null)
    {
        var (h, sid) = await OpenAsync();
        await using var _ = h;
        Assert.Null((await h.RunAsync(sid, $"BEGIN; CREATE MACRO d(a, \"Odd one\" := {value}, z := 'end') AS concat(a, \"Odd one\"::VARCHAR, z), (a) AS a; CREATE MACRO t(n := {value}) AS TABLE SELECT n AS n")).Done.Error);
        const string ask = "SELECT d(1, 2, 3) AS c0, (SELECT concat(typeof(n), n::VARCHAR) FROM t()) AS c1";
        var before = await Values(h, sid, ask, 2);
        var d = await CreateScript(h, sid, "main", "d", ObjectKind.Func);
        Assert.StartsWith($"CREATE MACRO \"main\".\"d\"(a, \"Odd one\" := {written ?? value}, z := 'end') AS (concat(", d);
        Assert.Contains(", (a) AS (a)", d);
        var t = await CreateScript(h, sid, "main", "t", ObjectKind.Tvf);
        Assert.StartsWith($"CREATE MACRO \"main\".\"t\"(n := {written ?? value}) AS TABLE", t);
        Assert.Null((await h.RunAsync(sid, "DROP MACRO d; DROP MACRO TABLE t")).Done.Error);
        var (done, _, _) = await h.RunAsync(sid, d + "\n" + t);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{d}\n{t}");
        Assert.Equal(before, await Values(h, sid, ask, 2));
        Assert.Null((await h.RunAsync(sid, "COMMIT")).Done.Error); // still the same transaction
    }

    static DuckDbMetadata.Entry Overload(string name, params string[] parameters) => new("main", "macro", name, null, "a", string.Join(", ", parameters), null, ParamNames: parameters);

    [Theory]
    [InlineData("Binder Error: something else")]
    [InlineData("Binder Error: Macro m() does not support the supplied arguments.\nCandidate macros:\n\tm(a, c := 5)")] // another name
    [InlineData("Binder Error: Macro m() does not support the supplied arguments.\nCandidate macros:\n\tm(a, b := )")]
    [InlineData("Binder Error: Macro m() does not support the supplied arguments.\nCandidate macros:\n\tm(a, b := 5")] // cut off
    [InlineData("Binder Error: Macro m() does not support the supplied arguments.\nCandidate macros:\n\tm(a, b := 5) and more")]
    [InlineData("Binder Error: Macro m() does not support the supplied arguments.\nCandidate macros:\n\tm(a, b INTEGER := 5)")] // a type the catalog does not have
    public void An_error_worded_in_another_way_says_nothing_about_the_defaults(string message) =>
        Assert.Null(DuckDbMetadata.Defaults(message, [Overload("m", "a", "b")]));

    [Fact]
    public void A_macro_whose_defaults_are_not_known_is_not_whole_and_one_with_defaults_names_them()
    {
        var d = new DuckDbRenameScripts();
        Assert.False(d.IsWhole(DuckDbMetadata.DefaultsUnknown + "\nCREATE MACRO \"main\".\"m\"(a, b) AS a;"));
        Assert.True(d.IsWhole("CREATE MACRO \"main\".\"m\"(a, b) AS a;"));
        Assert.Null(d.CreateAgainNote("CREATE MACRO \"main\".\"m\"(a, b) AS (f(a, x := 1));"));
        Assert.Null(d.CreateAgainNote("CREATE VIEW v AS SELECT f(x := 1);"));
        Assert.Contains("(b := [1, 2], c := 'x')", d.CreateAgainNote("CREATE TEMP MACRO \"m\"(a, b := [1, 2]) AS (f(y := 1)), (c := 'x') AS (2);"));
    }
}
