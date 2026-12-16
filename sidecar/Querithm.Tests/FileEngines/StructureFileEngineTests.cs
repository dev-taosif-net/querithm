using System.Data.Common;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// Completion Phase 2 slice 1d: the dialect facts the statement structure states, asked of the two engines that run inside
/// this process: which words cannot be a bare column, and which clauses may name a select-list alias.
/// </summary>
public sealed class StructureFileEngineTests
{
    static DbConnection Open(string engine)
    {
        DbConnection c = engine == "sqlite" ? new SqliteConnection("Data Source=:memory:") : new DuckDBConnection("Data Source=:memory:");
        c.Open();
        return c;
    }

    static List<DbColumn>? Run(DbConnection c, string sql)
    {
        try
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            return r.FieldCount == 0 ? [] : [.. r.GetColumnSchema()];
        }
        catch (DbException) { return null; }
    }

    [Fact]
    public void Sqlites_reserved_words_are_the_ones_it_refuses_as_a_column()
    {
        using var c = Open("sqlite");
        Assert.NotNull(Run(c, $"CREATE TABLE kw ({string.Join(", ", SqliteCompletion.Keywords.Select(k => $"\"{k}\" INTEGER"))})"));
        // Not a column: a syntax error, or a value (NULL, CURRENT_DATE) with no table behind it.
        var reserved = SqliteCompletion.Keywords.Where(k => Run(c, $"SELECT {k} FROM kw") is not [{ BaseTableName: "kw" }]);
        Assert.Equal(StatementStructure.SqliteReserved.Order(StringComparer.Ordinal), reserved.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Duckdbs_names_among_its_quoted_words_are_the_ones_it_reads_as_a_column()
    {
        using var c = Open("duckdb");
        var words = DuckDbLanguageService.ReservedWords;
        Assert.NotNull(Run(c, $"CREATE TABLE kw ({string.Join(", ", words.Select(k => $"\"{k}\" INTEGER"))})"));
        var names = words.Where(k => k is not ("NULL" or "TRUE" or "FALSE") && Run(c, $"SELECT {k} FROM kw") != null);
        Assert.Equal(StatementStructure.DuckDbNames.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public void A_clause_takes_an_alias_exactly_where_the_structure_says(string engine)
    {
        using var c = Open(engine);
        Assert.NotNull(Run(c, "CREATE TABLE t (id INTEGER, v INTEGER)"));
        var rules = engine == "sqlite" ? SqliteCompletion.Rules : DuckDbLanguageService.RulesFor("main");
        var structure = StatementScope.Read(rules.Tokenize("SELECT 1").Where(t => !t.IsTrivia).ToList(), rules).Structure;
        foreach (var (clause, sql) in new[]
        {
            (ClauseKind.SelectList, "SELECT id AS q, {0} AS r FROM t"), (ClauseKind.On, "SELECT a.id AS q FROM t a JOIN t b ON b.id = {0}"), (ClauseKind.Where, "SELECT id AS q FROM t WHERE {0} > 0"),
            (ClauseKind.GroupBy, "SELECT id AS q FROM t GROUP BY {0}"), (ClauseKind.Having, "SELECT id AS q FROM t GROUP BY id HAVING {0} > 0"), (ClauseKind.OrderBy, "SELECT id AS q FROM t ORDER BY {0}"),
            (ClauseKind.Window, "SELECT id AS q, count(*) OVER w FROM t WINDOW w AS (ORDER BY {0})"), (ClauseKind.Limit, "SELECT id AS q FROM t LIMIT {0}"),
            (ClauseKind.Qualify, "SELECT id AS q FROM t QUALIFY row_number() OVER (ORDER BY id) = {0}"), (ClauseKind.DistinctOn, "SELECT DISTINCT ON ({0}) id AS q FROM t"),
        })
        {
            if (engine == "sqlite" && clause is ClauseKind.Qualify or ClauseKind.DistinctOn) continue;
            var measured = Run(c, string.Format(sql, "q + 1")) != null ? SelectAliasUse.Anywhere : Run(c, string.Format(sql, "q")) != null ? SelectAliasUse.WholeItem : SelectAliasUse.None;
            Assert.Equal((clause, measured), (clause, structure.AliasesIn(clause)));
        }
    }
}
