using System.Data.Common;
using System.Text.Json;
using Querithm.Contract;
using Querithm.Tests.FileEngines;
using Xunit.Abstractions;

namespace Querithm.Tests.Integration;

/// <summary>
/// What completion writes, run on the server engines (QUERITHM_IT=1; the file engines do the same in process: NestedNameTests,
/// AddedJoinsTests, SnippetTests). A class per product, so they run side by side, each in databases of its own.
/// </summary>
public abstract class CompletionOnServersTests(string product, ITestOutputHelper output)
{
    static string Corpus(string product) => product switch { "mssql" => "tsql", "mysql" or "mariadb" => "mySql", "tiDb" => "tidb", _ => product };

    /// <summary>
    /// The resolver of the nested statements (fixtures/nestedNames.ts) against the server: each table holds one row with a number
    /// of its own in every column, so `text = n` in the innermost WHERE finds a row exactly when the text means that table.
    /// </summary>
    [IntegrationFact]
    public async Task The_server_reads_each_nested_name_as_the_resolver_says()
    {
        await using var db = await CompletionServer.OpenAsync(product);
        var engine = Corpus(product);
        var numbers = new Dictionary<string, int>();
        if (product == "pg" || product == "cockroachDb") await db.ExecAsync("CREATE SCHEMA sales");
        if (product == "mssql") await db.ExecAsync("CREATE SCHEMA sales");
        foreach (var t in NestedNameTests.Tables(engine))
        {
            numbers[t.Columns[0].Type] = 100 + numbers.Count;
            var name = product is "mssql" or "cockroachDb" ? $"{t.Database}.{t.Schema}.{t.Name}" : $"{t.Schema}.{t.Name}";
            await db.ExecAsync($"CREATE TABLE {name} ({string.Join(", ", t.Columns.Select(c => c.Name + " INT"))}){(product == "clickHouse" ? " ENGINE = MergeTree ORDER BY tuple()" : "")}");
            await db.ExecAsync($"INSERT INTO {name} VALUES ({string.Join(", ", t.Columns.Select(_ => numbers[t.Columns[0].Type]))})");
        }
        var wrong = new List<string>();
        int ran = 0, outside = 0, unsupported = 0;
        async Task<string?> WrongAsync(NestedNameTests.Case c, IEnumerable<(string Text, string Type)> texts)
        {
            var condition = string.Join(" AND ", texts.Select(t => t.Type == "CTE" ? $"{t.Text} IN (1, 2)" : $"{t.Text} = {numbers[t.Type]}"));
            try { return (await db.RowsAsync(c.Probe.Replace("|", condition, StringComparison.Ordinal))).Count == 0 ? "means another table" : null; }
            catch (DbException e) { return e.Message.Split('\n')[0]; }
        }
        foreach (var c in NestedNameTests.Cases(engine))
        {
            var texts = c.Meanings.ToArray();
            // MariaDB's derived tables see nothing outside them, nor do ClickHouse's where they are joined to another table.
            if (product is "mariadb" or "clickHouse" && c.Outside is { } far)
            {
                outside += far.Length;
                if (await WrongAsync(c, [.. texts.Where(t => t.Text == far[0])]) == null) wrong.Add($"{c.Id} {far[0]}: the server takes it now\n    {c.Probe}");
                texts = [.. texts.Where(t => !far.Contains(t.Text))];
            }
            ran += texts.Length;
            // All of a statement's names at once; one by one only where that says no.
            if (texts.Length == 0 || await WrongAsync(c, texts) == null) continue;
            foreach (var t in texts)
                if (await WrongAsync(c, [t]) is { } why)
                {
                    // Resolved, and refused all the same: ClickHouse runs a correlated subquery of one level only.
                    if (product == "clickHouse" && why.Contains("Correlated subquery is not supported yet", StringComparison.Ordinal)) { ran--; unsupported++; }
                    else wrong.Add($"{c.Id} {t.Text} for {t.Type}: {why}\n    {c.Probe}");
                }
        }
        output.WriteLine($"{product}: {ran} names, {wrong.Count} wrong, {outside} outside a derived table, {unsupported} the server cannot run");
        Assert.True(ran > 350, $"{product}: only {ran} names checked");
        Assert.True(wrong.Count == 0, $"{product}: {wrong.Count} of {ran}:\n{string.Join("\n", wrong.Take(12))}");
    }

    // ---- the texts of fixtures/serverQueries.ts ----

    sealed record Added(string Query, string[] After);
    sealed record Texts(string Engine, Added[] Added, string[] Joins, string[] Postfix);
    sealed record File(Dictionary<string, string> Tables, string[][] Keys, Texts[] Engines) : AddedJoinsTests.Corpus(Tables, Keys);

    static File Read([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        JsonSerializer.Deserialize<File>(System.IO.File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "server-queries.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    static AddedJoinsTests.Ddl Ddl(string product) => product switch
    {
        "mssql" => new() { Open = '[', Close = ']' },
        "oracle" => new() { Number = "NUMBER(18)", Text = "VARCHAR2(40)", DatePrefix = "DATE " },
        "clickHouse" => new() { Number = "Int64", Text = "String", Date = "Date", Open = '`', Close = '`', Keys = false, NullableWord = true, After = " ENGINE = MergeTree ORDER BY tuple()" },
        "mysql" or "mariadb" or "tiDb" => new() { Open = '`', Close = '`' },
        _ => new(),
    };

    static async Task<(CompletionServer Db, File File, Texts Texts)> OpenAsync(string product)
    {
        var file = Read();
        var db = await CompletionServer.OpenAsync(product);
        try
        {
            foreach (var sql in AddedJoinsTests.Setup(file, product == "clickHouse", AddedJoinsTests.Seed, Ddl(product))) await db.ExecAsync(sql);
            // ClickHouse keeps no key to one row: each parent is there twice, and a query must not get its rows twice for that.
            if (product == "clickHouse") foreach (var t in new[] { "customers", "agents", "products", "cities" }) await db.ExecAsync($"INSERT INTO {t} SELECT * FROM {t}");
            return (db, file, file.Engines.Single(e => e.Engine == Corpus(product)));
        }
        catch { await db.DisposeAsync(); throw; }
    }

    /// <summary>
    /// A column of another table, accepted: the query runs, and says what it said before (AddedJoinsTests does the same on
    /// the file engines, with more of each).
    /// </summary>
    [IntegrationFact]
    public async Task A_query_says_what_it_said_before_a_table_was_added()
    {
        var (db, _, texts) = await OpenAsync(product);
        await using var __ = db;
        var bad = new List<string>();
        var ran = 0;
        foreach (var x in texts.Added)
        {
            List<string> before;
            try { before = await db.RowsAsync(x.Query.Replace("#", "'X'", StringComparison.Ordinal)); }
            catch (DbException e) { bad.Add($"does not run as it stands: {x.Query}\n    {e.Message.Split('\n')[0]}"); continue; }
            foreach (var marked in x.After)
            {
                ran++;
                var several = marked.StartsWith("several ", StringComparison.Ordinal);
                var text = several ? marked["several ".Length..] : marked;
                try
                {
                    await db.RowsAsync(AddedJoinsTests.Real(text));
                    var after = await db.RowsAsync(AddedJoinsTests.Constant(text));
                    if (!AddedJoinsTests.Same(x.Query, several, before, after)) bad.Add($"{x.Query}\n    {text}\n    before {string.Join(" ", before)}\n    after  {string.Join(" ", after)}");
                }
                catch (DbException e) { bad.Add($"{x.Query}\n    {text}\n    {e.Message.Split('\n')[0]}"); }
            }
        }
        output.WriteLine($"{product}: {ran} rows run before and after, {bad.Count} bad");
        Assert.True(bad.Count == 0, $"{product}: {bad.Count} bad of {ran}:\n{string.Join("\n", bad.Take(20))}");
    }

    /// <summary>Every row of JOIN and ON (a key, a name link, a link table, a CTE, a name in quotes) and every postfix word leaves a statement the server runs.</summary>
    [IntegrationFact]
    public async Task Join_rows_and_postfix_words_leave_statements_that_run()
    {
        var (db, _, texts) = await OpenAsync(product);
        await using var __ = db;
        var bad = new List<string>();
        foreach (var sql in texts.Joins.Concat(texts.Postfix))
            try { await db.RowsAsync(sql); }
            catch (DbException e) { bad.Add($"{sql.Replace('\n', ' ')}\n    {e.Message.Split('\n')[0]}"); }
        output.WriteLine($"{product}: {texts.Joins.Length} joins and conditions, {texts.Postfix.Length} postfix words, {bad.Count} bad");
        Assert.True(bad.Count == 0, $"{product}: {bad.Count} bad:\n{string.Join("\n", bad.Take(20))}");
    }

    /// <summary>Surround With around a value, a query and a statement: each of the dialect's templates runs.</summary>
    [IntegrationFact]
    public async Task Surrounds_run()
    {
        await using var db = await CompletionServer.OpenAsync(product);
        var dialect = product switch { "mssql" => Dialect.Tsql, "pg" => Dialect.Pg, "cockroachDb" => Dialect.CockroachDb, "oracle" => Dialect.Oracle, "clickHouse" => Dialect.ClickHouse, _ => Dialect.MySql };
        await db.ExecAsync($"CREATE TABLE t (a INT){(product == "clickHouse" ? " ENGINE = MergeTree ORDER BY tuple()" : "")}");
        await db.ExecAsync("INSERT INTO t VALUES (1)");
        var all = SnippetTests.Surrounds(dialect);
        foreach (var s in all)
        {
            // What runs alone, and what stands in a routine's body (PL/pgSQL, PL/SQL).
            var statement = SnippetTests.Around(s, s.Prefix == "swwhile" ? "UPDATE t SET a = a + 1;" : "UPDATE t SET a = 1;").Replace("condition", s.Prefix == "swwhile" ? "(SELECT MAX(a) FROM t) < 3" : "1 = 1", StringComparison.Ordinal);
            var sql = s.Prefix switch
            {
                "swcase" => $"SELECT {SnippetTests.Around(s, "a").Replace("condition", "1 = 1", StringComparison.Ordinal)} FROM t",
                "swcoalesce" => $"SELECT {SnippetTests.Around(s, "a")} FROM t",
                "swexists" => $"SELECT a FROM t WHERE {SnippetTests.Around(s, "SELECT a FROM t")}",
                "swsub" or "swcte" => SnippetTests.Around(s, "SELECT a FROM t").TrimEnd(';'),
                "swif" or "swexcept" when dialect is Dialect.Pg or Dialect.CockroachDb => $"DO $$ BEGIN {statement} END $$",
                "swif" or "swexcept" when dialect == Dialect.Oracle => $"BEGIN {statement} END;",
                _ => statement,
            };
            try { await db.ExecAsync(sql); }
            catch (DbException e) { Assert.Fail($"{product} {s.Prefix}: {e.Message}\n{sql}"); }
        }
        output.WriteLine($"{product}: {all.Length} surrounds run");
    }
}

public sealed class CompletionOnSqlServerTests(ITestOutputHelper output) : CompletionOnServersTests("mssql", output);
public sealed class CompletionOnPostgresTests(ITestOutputHelper output) : CompletionOnServersTests("pg", output);
public sealed class CompletionOnCockroachDbTests(ITestOutputHelper output) : CompletionOnServersTests("cockroachDb", output);
public sealed class CompletionOnMySqlTests(ITestOutputHelper output) : CompletionOnServersTests("mysql", output);
public sealed class CompletionOnMariaDbTests(ITestOutputHelper output) : CompletionOnServersTests("mariadb", output);
public sealed class CompletionOnTiDbTests(ITestOutputHelper output) : CompletionOnServersTests("tiDb", output);
public sealed class CompletionOnOracleTests(ITestOutputHelper output) : CompletionOnServersTests("oracle", output);
public sealed class CompletionOnClickHouseTests(ITestOutputHelper output) : CompletionOnServersTests("clickHouse", output);
