using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Metadata;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// Completion Phase 2 slice C3: tier 2's columns on every engine for a table outside the default schema, with and without
/// an alias, in each bare slot, and for names typed in upper case. Each case also runs through
/// <see cref="CompletionFilter"/>, which the corpus (<see cref="Tier2CorpusTests"/>) skips.
/// </summary>
public class Tier2ColumnTests
{
    static readonly string[] Engines = ["tsql", "pg", "cockroach", "mysql", "tidb", "oracle", "sqlite", "duckdb", "clickhouse", "cassandra"];

    /// <param name="Must">Labels as PostgreSQL spells them; <see cref="Label"/> gives each engine's.</param>
    public sealed record Case(string Id, string Sql, string[] Must, string[] MustNot);

    static (IDialectService Service, Dialect Dialect, string Main) Of(string engine) => engine switch
    {
        "tsql" => (new TSqlLanguageService(), Dialect.Tsql, "dbo"),
        "pg" => (new PgLanguageService(), Dialect.Pg, "public"),
        "cockroach" => (new CockroachDbLanguageService(), Dialect.CockroachDb, "public"),
        "mysql" => (new MySqlLanguageService(), Dialect.MySql, "shop"),
        "tidb" => (new TiDbLanguageService(), Dialect.MySql, "shop"),
        "oracle" => (new OracleLanguageService(), Dialect.Oracle, "APP"),
        "sqlite" => (new SqliteLanguageService(), Dialect.Sqlite, "main"),
        "duckdb" => (new DuckDbLanguageService(), Dialect.DuckDb, "main"),
        "clickhouse" => (new ClickHouseLanguageService(), Dialect.ClickHouse, "shop"),
        "cassandra" => (new CassandraLanguageService(), Dialect.Cql, "shop"),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    /// <summary>A label as the engine's catalog spells an unquoted name: Oracle upper case.</summary>
    static string Label(string engine, string s) => engine == "oracle" ? s.ToUpperInvariant() : s;

    /// <summary>
    /// saas.employee, saas.dept (saas is not the default schema: an attached file on SQLite) and the default schema's
    /// orders; saas.wide's 600 columns pass the filter's cut on their own.
    /// </summary>
    static SchemaSnapshot Snapshot(string engine)
    {
        string N(string s) => Label(engine, s);
        SnapObject T(long id, string schema, string name, params string[] cols) =>
            new() { Id = id, Schema = schema, Name = N(name), Kind = ObjectKind.Table, Columns = [.. cols.Select(c => new SnapColumn { Name = N(c), Type = "int" })] };
        return new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects =
            [
                T(1, Of(engine).Main, "orders", "order_no", "status"),
                T(2, N("saas"), "employee", "emp_id", "full_name", "dept_id"),
                T(3, N("saas"), "dept", "dept_id", "title"),
                T(4, N("saas"), "wide", [.. Enumerable.Range(0, 600).Select(i => $"c{i:D3}")]),
            ],
        };
    }

    /// <summary>
    /// CQL names one table a statement and never a column with its table: the slots a column stands in there, with the other
    /// keyspace's columns bare. (Which part of a key goes first is CqlCompletionTests'; these tables have none.)
    /// </summary>
    static IEnumerable<Case> CqlCases()
    {
        yield return new("SELECT |", "SELECT | FROM saas.employee", ["emp_id", "full_name", "dept_id"], ["order_no", "status", "title"]);
        yield return new("WHERE |", "SELECT * FROM saas.employee WHERE |", ["emp_id", "full_name"], ["order_no", "status"]);
        yield return new("AND |", "SELECT * FROM saas.employee WHERE emp_id = 1 AND |", ["full_name"], ["order_no", "status"]);
        yield return new("SET |", "UPDATE saas.employee SET |", ["full_name", "dept_id"], ["order_no", "status"]);
        yield return new("INSERT (|", "INSERT INTO saas.employee (|", ["emp_id", "full_name"], ["order_no", "status"]);
        yield return new("DELETE |", "DELETE | FROM saas.employee", ["full_name"], ["order_no", "status"]);
        yield return new("a word typed: WHERE full|", "SELECT * FROM saas.employee WHERE full|", ["full_name"], ["status"]);
        yield return new("a wide table: the typed word is kept", "SELECT * FROM saas.wide WHERE c599|", ["c599"], ["status"]);
        yield return new("upper case: SELECT |", "SELECT | FROM SAAS.EMPLOYEE", ["emp_id"], ["status"]);
        yield return new("upper case: the tab's keyspace", "SELECT | FROM ORDERS", ["order_no", "status"], ["emp_id"]);
        yield return new("quoted, in another case: no table", "SELECT | FROM \"ORDERS\"", [], ["order_no", "status"]);
    }

    static IEnumerable<Case> CasesOf(string engine)
    {
        if (engine == "cassandra")
        {
            foreach (var c in CqlCases()) yield return c;
            yield break;
        }
        yield return new("alias dot", "SELECT ebi.| FROM saas.employee ebi", ["emp_id", "full_name", "dept_id"], ["status", "title"]);
        yield return new("SELECT |", "SELECT | FROM saas.employee ebi", ["ebi.emp_id", "ebi.full_name"], ["order_no", "status"]);
        yield return new("WHERE |", "SELECT * FROM saas.employee ebi WHERE |", ["ebi.emp_id", "ebi.full_name"], ["order_no", "status"]);
        yield return new("AND |", "SELECT * FROM saas.employee ebi WHERE ebi.emp_id = 1 AND |", ["ebi.emp_id", "ebi.full_name"], ["order_no", "status"]);
        yield return new("ON |", "SELECT * FROM saas.employee ebi JOIN saas.dept d ON |", ["ebi.dept_id", "d.dept_id", "d.title"], ["order_no", "status"]);
        yield return new("GROUP BY |", "SELECT count(*) FROM saas.employee ebi GROUP BY |", ["ebi.emp_id", "ebi.full_name"], ["order_no", "status"]);
        yield return new("ORDER BY |", "SELECT * FROM saas.employee ebi ORDER BY |", ["ebi.emp_id", "ebi.full_name"], ["order_no", "status"]);
        yield return new("no alias: SELECT |", "SELECT | FROM saas.employee", ["emp_id", "full_name"], ["order_no", "status"]);
        yield return new("no alias: WHERE |", "SELECT * FROM saas.employee WHERE |", ["emp_id", "full_name"], ["order_no", "status"]);
        yield return new("a word typed: WHERE emp|", "SELECT * FROM saas.employee ebi WHERE emp|", ["ebi.emp_id"], ["status"]);
        // 600 columns beside the one meant: the typed word keeps it inside the filter's 500.
        yield return new("beside a wide table", "SELECT * FROM saas.wide w JOIN saas.employee ebi ON 1 = 1 WHERE full|", ["ebi.full_name"], ["status"]);

        // Names typed in upper case: the engine's own rule. ClickHouse compares exactly, so SAAS.EMPLOYEE is no table there;
        // the others fold or ignore case (MySQL / MariaDB and TiDB: lower_case_table_names not 0, the default reading).
        var exact = engine == "clickhouse";
        string[] Found(params string[] labels) => exact ? [] : labels;
        string[] Never(params string[] labels) => exact ? labels : ["status"];
        // The alias is written as the engine reads it: folded, or as typed.
        var alias = engine is "pg" or "cockroach" ? "ebi" : "EBI";
        yield return new("upper case: alias dot", "SELECT EBI.| FROM SAAS.EMPLOYEE EBI", Found("emp_id", "full_name"), Never("emp_id"));
        yield return new("upper case: WHERE |", "SELECT * FROM SAAS.EMPLOYEE EBI WHERE |", Found(alias + ".emp_id"), Never(alias + ".emp_id"));
        yield return new("upper case: no alias", "SELECT | FROM SAAS.EMPLOYEE", Found("emp_id"), Never("emp_id"));
        yield return new("upper case: only the alias at the cursor", "SELECT EBI.| FROM saas.employee ebi", Found("emp_id"), Never("emp_id"));
        yield return new("upper case: default schema", "SELECT | FROM ORDERS", Found("order_no", "status"), exact ? ["order_no"] : ["emp_id"]);
        yield return new("upper case: keywords and slots", "SELECT * FROM SAAS.EMPLOYEE EBI JOIN SAAS.DEPT D ON EBI.DEPT_ID = D.|", Found("dept_id", "title"), Never("title"));
    }

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var e in Engines)
            foreach (var c in CasesOf(e)) data.Add(e, c.Id);
        return data;
    }

    static (CompletionItem[] Items, string Text, int Offset) Complete(string engine, string marked)
    {
        var (service, dialect, main) = Of(engine);
        var at = marked.IndexOf('|');
        var text = marked.Remove(at, 1);
        var items = service.Complete(new CompleteParams
        {
            DocId = $"columns-{engine}-{Guid.NewGuid()}", Text = text, Offset = at, Dialect = dialect, ProfileId = "p", Database = "shop",
            Schema = engine == "oracle" ? main : null,
        }, engine == "cassandra" ? new FakeSchema(Snapshot(engine), "shop", "saas") : new FakeSchema(Snapshot(engine), "shop"), CancellationToken.None);
        return (items, text, at);
    }

    static void Check(string engine, Case c, CompletionItem[] items, string how)
    {
        // Columns only: a keyword or function of the same spelling is no column.
        var labels = items.Where(i => i.Kind == CompletionKind.Column).Select(i => i.Label).ToHashSet(StringComparer.Ordinal);
        var missing = c.Must.Select(m => Label(engine, m)).Where(m => !labels.Contains(m)).ToArray();
        var wrong = c.MustNot.Select(m => Label(engine, m)).Where(labels.Contains).ToArray();
        Assert.True(missing.Length == 0 && wrong.Length == 0,
            $"{engine} `{c.Sql}` ({how}): missing [{string.Join(", ", missing)}], should not offer [{string.Join(", ", wrong)}]; got [{string.Join(", ", labels.Take(40))}]");
    }

    [Theory, MemberData(nameof(Cases))]
    public void Offers_the_columns_of_the_tables_in_from(string engine, string id)
    {
        var c = CasesOf(engine).Single(x => x.Id == id);
        var (items, text, at) = Complete(engine, c.Sql);
        Check(engine, c, items, "as the service answers");
        var kept = CompletionFilter.Apply(items, text, at, CancellationToken.None);
        Assert.True(kept.Length <= CompletionFilter.MaxItems);
        Check(engine, c, kept, "as the webview gets it");
    }

    [Fact]
    public void The_wide_table_reaches_the_filters_cut()
    {
        // What "beside a wide table" relies on: without a typed word the answer is longer than the filter sends.
        foreach (var e in Engines)
        {
            var (items, text, at) = Complete(e, e == "cassandra" ? "SELECT * FROM saas.wide WHERE |" : "SELECT * FROM saas.wide w JOIN saas.employee ebi ON 1 = 1 WHERE |");
            Assert.True(items.Length > CompletionFilter.MaxItems, $"{e}: {items.Length} items");
            Assert.Equal(CompletionFilter.MaxItems, CompletionFilter.Apply(items, text, at, CancellationToken.None).Length);
        }
    }
}
