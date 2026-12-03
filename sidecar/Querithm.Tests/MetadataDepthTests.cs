using Querithm.Intelligence.TSql;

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
