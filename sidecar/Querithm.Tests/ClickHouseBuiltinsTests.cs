using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Providers.ClickHouse;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// Phase D5: ClickHouse's built-in functions come from the server's <c>system.functions</c>, read once per server version
/// (no bundled list): the rows become signature-help routines, the cache keys them by the snapshot's version, a failed or
/// refused read leaves completion without them (never an error), and the read is bounded.
/// </summary>
public class ClickHouseBuiltinsTests
{
    static ClickHouseFunctionRow Row(string name, string syntax = "", bool aggregate = false, bool ci = false, string alias = "", string description = "", string returns = "", string args = "") =>
        new(name, aggregate, ci, alias, syntax, args, returns, description);

    static string Version() => "ClickHouse test-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void Each_overload_of_the_syntax_becomes_a_routine_with_optional_parameters_in_brackets()
    {
        var r = Row("toStartOfInterval", "toStartOfInterval(value, INTERVAL x unit[, time_zone])\ntoStartOfInterval(value, INTERVAL x unit[, origin[, time_zone]])");
        var overloads = ClickHouseBuiltins.Overloads(r);
        Assert.Equal(2, overloads.Count);
        Assert.Equal(["value", "INTERVAL x unit", "[time_zone]"], overloads[0]);
        Assert.Equal(["value", "INTERVAL x unit", "[origin]", "[time_zone]"], overloads[1]);
        Assert.Equal(["[s1]", "[s2]", "[...]"], ClickHouseBuiltins.Overloads(Row("concat", "concat([s1, s2, ...])"))[0]);
        Assert.Equal(["[expr]"], ClickHouseBuiltins.Overloads(Row("count", "count([expr])"))[0]);
        Assert.Equal(["func", "arr"], ClickHouseBuiltins.Overloads(Row("arrayMap", "arrayMap(func, arr)"))[0]);
        Assert.Equal(["'dict_name'", "attr_names", "id_expr"], ClickHouseBuiltins.Overloads(Row("dictGet", "dictGet('dict_name', attr_names, id_expr)"))[0]);
        // Parametric aggregate: the parameters' parentheses come first.
        Assert.Equal(["level"], ClickHouseBuiltins.Overloads(Row("quantile", "quantile(level)(expr)"))[0]);
        Assert.Equal(["f(x, y)", "z"], ClickHouseBuiltins.Overloads(Row("g", "g(f(x, y), z)"))[0]);
        // No syntax, or none that calls it: the server says nothing about its parameters.
        Assert.Equal(["…"], ClickHouseBuiltins.Overloads(Row("now"))[0]);
        Assert.Equal(["…"], ClickHouseBuiltins.Overloads(Row("f", "f(a, b"))[0]);
        Assert.Empty(ClickHouseBuiltins.Overloads(Row("pi", "pi()"))[0]);
    }

    [Fact]
    public void Rows_become_signature_routines_aliases_take_their_target_and_case_insensitive_names_every_case()
    {
        var routines = ClickHouseBuiltins.Parse(
        [
            Row("lower", "lower(s)", ci: true, description: "\nConverts an ASCII string to lowercase.\n\nMore text.", returns: "Returns a lowercase string. [`String`](/reference/data-types/string)"),
            Row("lcase", alias: "lower", ci: true),
            Row("sum", "sum(num)", aggregate: true, ci: true),
            Row("dateDiff", "dateDiff('unit', startdate, enddate[, timezone])", ci: true),
        ]);
        var lower = Assert.Single(routines, o => o.Name == "lower");
        Assert.Equal("", lower.Schema);
        Assert.Equal(ObjectKind.Func, lower.Kind);
        Assert.Equal(["s"], lower.Params!.Select(p => p.Name));
        Assert.Equal("Converts an ASCII string to lowercase. Returns: Returns a lowercase string. String", lower.ReturnType);
        Assert.Contains(routines, o => o.Name == "LOWER");
        var lcase = Assert.Single(routines, o => o.Name == "lcase");
        Assert.Equal(["s"], lcase.Params!.Select(p => p.Name));
        Assert.StartsWith("Alias of lower.", lcase.ReturnType);
        Assert.StartsWith("Aggregate function.", Assert.Single(routines, o => o.Name == "SUM").ReturnType);
        Assert.Contains(routines, o => o.Name == "datediff");
        Assert.Contains(routines, o => o.Name == "DATEDIFF");
        Assert.DoesNotContain(routines, o => o.Name == "LCASE" && o.Params!.Length == 0);
    }

    [Fact]
    public void The_cache_is_by_server_version_and_a_failed_read_is_not_tried_again_for_a_while()
    {
        var v = Version();
        var now = DateTime.UtcNow;
        Assert.Null(ClickHouseBuiltins.For(v));
        Assert.True(ClickHouseBuiltins.Wanted(v, now));
        ClickHouseBuiltins.Failed(v, now);
        Assert.False(ClickHouseBuiltins.Wanted(v, now.AddMinutes(1)));
        Assert.True(ClickHouseBuiltins.Wanted(v, now + ClickHouseBuiltins.RetryAfter + TimeSpan.FromSeconds(1)));
        ClickHouseBuiltins.Store(v, ClickHouseBuiltins.Parse([Row("f", "f(a)")]));
        Assert.False(ClickHouseBuiltins.Wanted(v, now.AddDays(1)));
        Assert.Equal("f", Assert.Single(ClickHouseBuiltins.For(v)!).Name);
        Assert.Null(ClickHouseBuiltins.For(Version()));
        Assert.Null(ClickHouseBuiltins.For(null));
    }

    sealed class Source(SchemaSnapshot? snap) : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) => snap;
        public IReadOnlyList<string> Databases(string? profileId) => [];
    }

    sealed class Failing : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) => throw new InvalidOperationException("store gone");
        public IReadOnlyList<string> Databases(string? profileId) => [];
    }

    static SchemaSnapshot Snap(string version) => new() { ProfileId = "p", Database = "db", Objects = [], Fks = [], ServerVersion = version };

    [Fact]
    public void Signature_help_shows_the_servers_functions_once_they_are_read_for_the_snapshots_version()
    {
        var language = new ClickHouseLanguageService();
        var v = Version();
        const string text = "SELECT toStartOfInterval(ts, ";
        SignatureHelp Help(ISchemaSource s) => language.Signature(new SignatureParams { DocId = "b-" + v, Text = text, Offset = text.Length, Dialect = Dialect.ClickHouse, ProfileId = "p", Database = "db" }, s, CancellationToken.None);
        // Not read yet: no built-ins (and rules made now must not keep that once they are).
        Assert.Empty(Help(new Source(Snap(v))).Signatures);
        ClickHouseBuiltins.Store(v, ClickHouseBuiltins.Parse([Row("toStartOfInterval", "toStartOfInterval(value, INTERVAL x unit[, time_zone])", description: "Rounds down.")]));
        var help = Help(new Source(Snap(v)));
        var sig = Assert.Single(help.Signatures);
        Assert.Equal("toStartOfInterval(value, INTERVAL x unit, [time_zone])", sig.Label);
        Assert.Equal(1, help.ActiveParameter);
        Assert.Equal("Rounds down.", sig.Documentation);
        // Another server version, a snapshot source that fails: no built-ins, no error.
        Assert.Empty(Help(new Source(Snap(Version()))).Signatures);
        Assert.Empty(Help(new Failing()).Signatures);
        // Names compare exactly: the case-insensitive spelling is listed, another is not.
        ClickHouseBuiltins.Store(v + "b", ClickHouseBuiltins.Parse([Row("count", "count([expr])", aggregate: true, ci: true)]));
        const string upper = "SELECT COUNT(";
        Assert.Single(language.Signature(new SignatureParams { DocId = "c-" + v, Text = upper, Offset = upper.Length, Dialect = Dialect.ClickHouse, ProfileId = "p", Database = "db" },
            new Source(Snap(v + "b")), CancellationToken.None).Signatures);
    }

    // ---------------------------------------------------------------------------------------------- the read

    static Profile ProfileOf(FakeClickHouseServer server) => new()
    {
        Id = "", Name = "ch-fake", Engine = Engine.ClickHouse, Host = "127.0.0.1", Port = server.Port, Auth = AuthKind.Password, Username = "u",
        DatabaseDefault = "db", TlsMode = TlsMode.Disable, TimeoutS = 5,
    };

    static async Task ErrorAsync(Stream s, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes("Code: 497. DB::Exception: u: Not enough privileges. (ACCESS_DENIED) (version 26.8.58.3 (official build))");
        await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 500 Internal Server Error\r\nX-ClickHouse-Exception-Code: 497\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), ct);
        await s.WriteAsync(body, ct);
        await s.FlushAsync(ct);
    }

    [Fact]
    public async Task An_old_server_gives_names_alone_and_only_the_columns_it_has_are_asked_for()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.Contains("system.columns", StringComparison.Ordinal))
                await FakeClickHouseServer.WriteRowsAsync(s, [("name", "String")], [[FakeClickHouseServer.Str("name")], [FakeClickHouseServer.Str("is_aggregate")], [FakeClickHouseServer.Str("alias_to")]], ct: ct);
            else
                await FakeClickHouseServer.WriteRowsAsync(s, [("name", "String"), ("a", "UInt8"), ("c", "UInt8"), ("al", "String"), ("s", "String"), ("ar", "String"), ("r", "String"), ("d", "String")],
                    [[FakeClickHouseServer.Str("plus"), [0], [0], FakeClickHouseServer.Str(""), FakeClickHouseServer.Str(""), FakeClickHouseServer.Str(""), FakeClickHouseServer.Str(""), FakeClickHouseServer.Str("")]], ct: ct);
        };
        await using var c = await new ClickHouseProvider().OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        var v = Version();
        await ClickHouseFunctions.EnsureAsync(c, v, CancellationToken.None);
        var plus = Assert.Single(ClickHouseBuiltins.For(v)!);
        Assert.Equal(["…"], plus.Params!.Select(p => p.Name));
        var read = server.Requests.Single(r => r.Sql.Contains("system.functions", StringComparison.Ordinal)).Sql;
        Assert.DoesNotContain("syntax", read);
        Assert.DoesNotContain("case_insensitive", read);
        Assert.DoesNotContain("origin", read);
        Assert.Contains("LIMIT", read);
    }

    /// <summary>
    /// CI (2026-12-09): a fake server's refresh read no functions, and that empty list stood for its server version for the
    /// rest of the process (the first read wins), so the real server of that version had no built-ins. Every server lists
    /// hundreds: an empty answer is a failed read, asked again after <see cref="ClickHouseBuiltins.RetryAfter"/>.
    /// </summary>
    [Theory]
    [InlineData(true, "listed no functions")]                                // system.functions answers with no rows
    [InlineData(false, "cannot see the columns of system.functions")]        // the column probe sees no name column (as the CI fake answered)
    public async Task A_read_that_lists_no_functions_is_not_kept_for_the_version(bool columnsVisible, string why)
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = (req, s, ct) => req.Sql.Contains("system.columns", StringComparison.Ordinal) && columnsVisible
            ? FakeClickHouseServer.WriteRowsAsync(s, [("name", "String")], [[FakeClickHouseServer.Str("name")]], ct: ct)
            : FakeClickHouseServer.WriteRowsAsync(s, [("name", "String"), ("a", "UInt8"), ("c", "UInt8"), ("al", "String")], [], ct: ct);
        await using var c = await new ClickHouseProvider().OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        var v = Version();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ClickHouseFunctions.EnsureAsync(c, v, CancellationToken.None));
        Assert.Contains(why, ex.Message);
        Assert.Equal(columnsVisible ? 1 : 0, server.Requests.Count(r => r.Sql.Contains("FROM system.functions", StringComparison.Ordinal)));
        Assert.Null(ClickHouseBuiltins.For(v));
        Assert.False(ClickHouseBuiltins.Wanted(v, DateTime.UtcNow));
        Assert.True(ClickHouseBuiltins.Wanted(v, DateTime.UtcNow + ClickHouseBuiltins.RetryAfter + TimeSpan.FromSeconds(1)));
    }

    /// <summary>
    /// The built-ins are cached per server version for the whole test process, which also runs the fixture's integration
    /// tests: the fake must never report the fixture's version (CI, 2026-12-09).
    /// </summary>
    [Fact]
    public void The_fake_server_never_reports_the_fixtures_version()
    {
        Assert.Matches(@"^\d+\.\d+", FakeClickHouseServer.FixtureImageVersion());
        Assert.NotEqual(FakeClickHouseServer.Version, FakeClickHouseServer.FixtureImageVersion());
    }

    [Fact]
    public async Task A_server_version_without_a_number_is_never_read_or_cached()
    {
        await using var server = new FakeClickHouseServer();
        await using var c = await new ClickHouseProvider().OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        var asked = server.Requests.Count;
        await ClickHouseFunctions.EnsureAsync(c, "ClickHouse ", CancellationToken.None);
        Assert.Equal(asked, server.Requests.Count);
        Assert.Null(ClickHouseBuiltins.For("ClickHouse "));
    }

    [Fact]
    public async Task A_refused_read_leaves_completion_without_built_ins_and_is_not_repeated_at_once()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = (_, s, ct) => ErrorAsync(s, ct);
        await using var c = await new ClickHouseProvider().OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        var v = Version();
        // Thrown for the refresh to log (it catches it); remembered.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ClickHouseFunctions.EnsureAsync(c, v, CancellationToken.None));
        Assert.Contains("Not enough privileges", ex.Message);
        Assert.Null(ClickHouseBuiltins.For(v));
        var asked = server.Requests.Count;
        await ClickHouseFunctions.EnsureAsync(c, v, CancellationToken.None);
        Assert.Equal(asked, server.Requests.Count); // remembered: the next refresh does not ask again
    }

    [Fact]
    public async Task A_server_that_never_answers_is_given_up_after_the_limit_and_a_cancel_ends_it_at_once()
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = (_, _, ct) => Task.Delay(Timeout.Infinite, ct);
        await using var c = await new ClickHouseProvider().OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        var v = Version();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ClickHouseFunctions.EnsureAsync(c, v, CancellationToken.None, TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Contains("no answer within 1 s", ex.Message);
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.5, 10);
        Assert.Null(ClickHouseBuiltins.For(v));
        Assert.False(ClickHouseBuiltins.Wanted(v, DateTime.UtcNow));
        // The caller's cancel is a cancel, not a failure to remember.
        await using var c2 = await new ClickHouseProvider().OpenAsync(ProfileOf(server), "pw", null, null, CancellationToken.None);
        var v2 = Version();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClickHouseFunctions.EnsureAsync(c2, v2, cts.Token).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(ClickHouseBuiltins.Wanted(v2, DateTime.UtcNow));
    }
}
