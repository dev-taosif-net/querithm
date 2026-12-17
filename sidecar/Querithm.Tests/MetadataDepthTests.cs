using Querithm.Intelligence.TSql;
using Xunit.Abstractions;

namespace Querithm.Tests;

/// <summary>
/// Completion audit Phase 1 item 7: a T-SQL module's parameter defaults read from its header (the catalog has none for
/// T-SQL parameters). Token based: commas inside a string, a type's parentheses or a comment never split a default.
/// </summary>
public class ModuleParameterDefaultsTests
{
    static Dictionary<string, string> Read(string sql) => ModuleParameterDefaults.Read(sql).ToDictionary(k => k.Key, k => k.Value);

    [Fact]
    public void A_procedure_without_parentheses_gives_each_default_as_written()
    {
        var d = Read("""
            CREATE PROCEDURE dbo.p @id int, @top int = 10, @name nvarchar(20) = N'a,b' /* , @x = 1 */, @f float = -1.5,
              @out int = NULL OUTPUT, @d datetime2(3) = '2020-01-01', @r int OUT
            AS SELECT 1;
            """);
        Assert.Equal(new Dictionary<string, string> { ["@top"] = "10", ["@name"] = "N'a,b'", ["@f"] = "-1.5", ["@out"] = "NULL", ["@d"] = "'2020-01-01'" }, d);
    }

    [Fact]
    public void A_procedure_with_parentheses_and_options_stops_at_the_list()
    {
        var d = Read("CREATE OR ALTER PROC [s].[p] (@a int = 1, @b varchar(10)) WITH RECOMPILE AS BEGIN DECLARE @c int = 5; END");
        Assert.Equal(new Dictionary<string, string> { ["@a"] = "1" }, d);
        // A default in the body (DECLARE @c int = 5) is never a parameter's.
        Assert.Equal(new Dictionary<string, string> { ["@a"] = "1" }, Read("ALTER PROCEDURE p @a int = 1 AS DECLARE @b int = 2"));
    }

    [Fact]
    public void AS_between_a_parameter_and_its_type_is_the_parameters_own()
    {
        // T-SQL allows `@p AS type`; the list ended at that AS before (review 2026-12-02).
        Assert.Equal(new Dictionary<string, string> { ["@a"] = "5", ["@b"] = "1" }, Read("CREATE PROCEDURE p @a AS int = 5, @b int = 1 AS SELECT @a"));
        Assert.Equal(new Dictionary<string, string> { ["@a"] = "5" }, Read("CREATE PROCEDURE p (@a AS int = 5) AS SELECT 1"));
        Assert.Equal(new Dictionary<string, string> { ["@b"] = "2" }, Read("CREATE PROCEDURE p @a int, @b AS int = 2 AS DECLARE @c int = 3"));
    }

    [Fact]
    public void A_function_reads_its_list_up_to_RETURNS()
    {
        Assert.Equal(new Dictionary<string, string> { ["@n"] = "(1 + 2)", ["@s"] = "SYSDATETIME()" },
            Read("CREATE FUNCTION dbo.f (@n int = (1 + 2), @s datetime2 = SYSDATETIME(), @t dbo.TT READONLY) RETURNS TABLE AS RETURN SELECT @n AS n"));
        Assert.Empty(Read("CREATE FUNCTION dbo.f () RETURNS int AS BEGIN RETURN 1 END"));
    }

    [Fact]
    public void Anything_that_is_not_a_procedure_or_function_header_gives_nothing()
    {
        Assert.Empty(Read("CREATE VIEW v AS SELECT 1 AS a"));
        Assert.Empty(Read("CREATE PROCEDURE p AS SELECT 1"));
        Assert.Empty(Read(""));
        Assert.Empty(Read(null!));
        Assert.Empty(Read("CREATE PROCEDURE p @a int = 'unterminated"));
    }

    [Fact]
    public void Only_the_first_64_KB_of_a_definition_are_read()
    {
        var head = "CREATE PROCEDURE p @a int = 1, " + string.Join(", ", Enumerable.Range(0, 8000).Select(i => $"@p{i} int"));
        var d = Read(head + ", @late int = 9 AS SELECT 1");
        Assert.Equal("1", d["@a"]);
        Assert.False(d.ContainsKey("@late"));
    }

    [Fact]
    public void A_header_cut_by_a_prefix_at_any_point_reads_as_the_whole_text()
    {
        // External review 2026-12-03 item 1: the text is lexed in growing prefixes (2 KB, then ×4). Whatever token the first
        // prefix cuts (a string default, a parameter name, the AS itself, a comment), the answer is the whole header's.
        var parser = TSqlParsing.NewParser();
        for (var pad = ModuleParameterDefaults.FirstPrefixChars - 120; pad < ModuleParameterDefaults.FirstPrefixChars + 40; pad++)
        {
            var filler = new string('x', pad - 60);
            var cases = new (string Sql, Dictionary<string, string> Want)[]
            {
                ($"CREATE PROCEDURE p @a int = 1, @s nvarchar(max) = N'{filler}' AS SELECT 1", new() { ["@a"] = "1", ["@s"] = $"N'{filler}'" }),
                ($"CREATE PROCEDURE p @a int = 1, @{filler} int = 7 AS SELECT 1", new() { ["@a"] = "1", [$"@{filler}"] = "7" }),
                ($"CREATE PROCEDURE p @a int = 1 /* {filler} */, @b int = 2 AS SELECT 1", new() { ["@a"] = "1", ["@b"] = "2" }),
                ($"CREATE PROCEDURE p @a int = 1, @b int = 2 {new string(' ', pad - 40)}AS SELECT @x = 3", new() { ["@a"] = "1", ["@b"] = "2" }),
                ($"CREATE FUNCTION f (@a int = 1, @b varchar(9) = 'q') -- {filler}\nRETURNS int AS BEGIN RETURN 1 END", new() { ["@a"] = "1", ["@b"] = "'q'" }),
                ($"/* {filler} */ CREATE PROCEDURE p @a int = 4 AS SELECT 1", new() { ["@a"] = "4" }),
            };
            foreach (var (sql, want) in cases)
            {
                var body = sql + "\n" + string.Concat(Enumerable.Repeat("DECLARE @z int = 9; SELECT @z;\n", 400));
                Assert.Equal(want, ModuleParameterDefaults.Read(body, parser).ToDictionary(k => k.Key, k => k.Value));
            }
        }
    }

    [Fact]
    public void A_name_that_only_starts_like_a_keyword_at_the_cut_is_not_read_as_one()
    {
        // A prefix that ends inside `ASSEMBLY_X` lexes an `AS` there, which ends a list without parentheses: trusting the
        // prefix's last token would lose @b's default.
        var parser = TSqlParsing.NewParser();
        for (var pad = ModuleParameterDefaults.FirstPrefixChars - 40; pad < ModuleParameterDefaults.FirstPrefixChars + 10; pad++)
        {
            var sql = "CREATE PROCEDURE p @a int = 1, @b sysname =" + new string(' ', pad - 43) + "ASSEMBLY_X AS SELECT 1" + NL + new string('-', 9000);
            Assert.Equal(new Dictionary<string, string> { ["@a"] = "1", ["@b"] = "ASSEMBLY_X" }, ModuleParameterDefaults.Read(sql, parser).ToDictionary(k => k.Key, k => k.Value));
        }
    }

    const string NL = "\n";
}

/// <summary>Review 2026-12-02: a PostgreSQL search_path setting read as the server reads it (case, quotes, commas, $user).</summary>
public class PgSearchPathNamesTests
{
    [Theory]
    [InlineData("\"$user\", public", "alice", new[] { "alice", "public" })]
    [InlineData("$user,public", "alice", new[] { "alice", "public" })]
    [InlineData("Sales, Public", "u", new[] { "sales", "public" })]
    [InlineData("\"Sales\", \"a,b\", \"x\"\"y\"", "u", new[] { "Sales", "a,b", "x\"y" })]
    [InlineData("  ", "u", new string[0])]
    [InlineData("a,,b", "u", new[] { "a", "b" })]
    [InlineData("Ärger, X", "u", new[] { "Ärger", "x" })]
    public void Names_follow_the_servers_own_reading(string setting, string user, string[] expected) =>
        Assert.Equal(expected, Querithm.Providers.Postgres.PostgresMetadata.SearchPathNames(setting, user));
}

/// <summary>
/// External review 2026-12-03 item 1: the cost of reading parameter defaults on a full SQL Server refresh, which fetches up
/// to <see cref="ModuleParameterDefaults.MaxHeaderChars"/> of every module with parameters (§14 #10e).
/// </summary>
[Collection("timing")]
public class ModuleParameterDefaultsTimingTests(ITestOutputHelper output)
{
    /// <summary>A procedure as the fixture writes them: a short header with defaults, then a body that fills 64 KB.</summary>
    internal static string Module(int n)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"CREATE PROCEDURE dbo.p{n} @id int, @top int = 10, @name nvarchar(40) = N'x', @from datetime2 = NULL, @flag bit = 0\nAS\nBEGIN\n");
        var i = 0;
        while (sb.Length < ModuleParameterDefaults.MaxHeaderChars - 200)
            sb.Append($"  SELECT o.OrderId, o.Total, c.Name FROM dbo.Orders{i % 40} o JOIN dbo.Customers c ON c.Id = o.CustomerId WHERE o.Total > @top AND c.Name = @name; -- line {i++}\n");
        return sb.Append("END\n").ToString();
    }

    [Fact]
    [Trait("Category", "Measure")]
    public void Five_hundred_64_KB_modules_read_their_defaults_within_the_budget()
    {
        var modules = Enumerable.Range(0, 500).Select(Module).ToArray();
        ModuleParameterDefaults.Read(modules[0]); // JIT
        var times = new List<double>();
        for (var run = 0; run < 5; run++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var found = 0;
            var parser = TSqlParsing.NewParser(); // as SqlServerMetadata: one per read
            foreach (var m in modules) found += ModuleParameterDefaults.Read(m, parser).Count;
            times.Add(sw.Elapsed.TotalMilliseconds);
            Assert.Equal(500 * 4, found);
        }
        times.Sort();
        output.WriteLine($"500 modules of {modules[0].Length / 1024} KB: median {times[2]:F1} ms, worst {times[4]:F1} ms");
        // Before (the whole 64 KB lexed per module, a parser each): 6,416 ms median on this machine under load. §14 #10e.
        // That fault is told at any load; the target itself on a quiet machine only (680 ms beside other work, 2026-12-17).
        Assert.True(times[2] < TestTime.Budget(Work.Strict ? 500 : 2_500), $"median {times[2]:F1} ms");
    }
}
