using Xunit.Abstractions;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>lang.check (completion Phase 2 slice 5): what it warns about on each engine, and above all what it does not.</summary>
public partial class LiveCheckTests(ITestOutputHelper output)
{
    /// <summary>The engines by the names of the benchmark's files.</summary>
    internal static readonly Dictionary<string, (IDialectService Service, Dialect Dialect)> Services = new()
    {
        ["pg"] = (new PgLanguageService(), Dialect.Pg), ["cockroachdb"] = (new CockroachDbLanguageService(), Dialect.CockroachDb), ["mssql"] = (new TSqlLanguageService(), Dialect.Tsql),
        ["mysql"] = (new MySqlLanguageService(), Dialect.MySql), ["tidb"] = (new TiDbLanguageService(), Dialect.MySql), ["oracle"] = (new OracleLanguageService(), Dialect.Oracle),
        ["sqlite"] = (new SqliteLanguageService(), Dialect.Sqlite), ["duckdb"] = (new DuckDbLanguageService(), Dialect.DuckDb), ["clickhouse"] = (new ClickHouseLanguageService(), Dialect.ClickHouse),
        ["cassandra"] = (new CassandraLanguageService(), Dialect.Cql),
    };

    public static TheoryData<string> Engines => new(Services.Keys);

    static readonly Dictionary<string, (SchemaSnapshot Snapshot, string? Login)> Schemas = [];

    internal static (SchemaSnapshot Snapshot, string? Login) SchemaOf(string engine)
    {
        lock (Schemas)
        {
            if (Schemas.TryGetValue(engine, out var known)) return known;
            var (snapshot, login) = BenchSchema.Load(engine);
            if (engine is "mysql" or "tidb") snapshot = snapshot with { NameRules = new NameRules { OnlyFullGroupBy = true } };
            return Schemas[engine] = (snapshot, login);
        }
    }

    internal static CheckResult Check(string engine, string text, SchemaSnapshot? snapshot = null, int? offset = null, ISchemaSource? source = null, int? from = null, int? to = null, string? loginSchema = null, string? docId = null)
    {
        var (bench, login) = SchemaOf(engine);
        snapshot ??= bench;
        return Services[engine].Service.Check(new CheckParams
        {
            DocId = docId ?? "check-" + Guid.NewGuid(), Text = text, Dialect = Services[engine].Dialect, ProfileId = snapshot.ProfileId, Database = snapshot.Database, Schema = loginSchema ?? login, Offset = offset, From = from, To = to,
        }, source ?? new FakeSchema(snapshot, snapshot.Database), CancellationToken.None);
    }

    static string Show(Diagnostic d, string text) => $"{d.Line}:{d.Column} {d.Code}: {d.Message} [{string.Join(" | ", (d.Fixes ?? []).Select(f => f.Title))}]   ‹{text.Split('\n')[d.Line - 1].Trim()}›";

    /// <summary>The queries people write (the completion benchmark's, every one valid on its engine): not one warning.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void The_benchmark_queries_give_no_warning(string engine)
    {
        var text = File.ReadAllText(Path.Combine(BenchSchema.Folder, "queries", engine + ".sql"));
        var result = Check(engine, text);
        Assert.True(result.Ready);
        foreach (var d in result.Diagnostics) output.WriteLine(Show(d, text));
        Assert.Empty(result.Diagnostics);
    }

    /// <summary>
    /// One letter added to a name of the schema, at every place the benchmark's queries write one: how many are reported, and
    /// nothing but the changed name's statement is.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void A_misspelt_name_in_the_benchmark_queries_is_reported(string engine)
    {
        var text = File.ReadAllText(Path.Combine(BenchSchema.Folder, "queries", engine + ".sql")).ReplaceLineEndings("\n");
        var (snapshot, _) = SchemaOf(engine);
        var tables = snapshot.Objects.Where(o => o.Kind is ObjectKind.Table or ObjectKind.View).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = snapshot.Objects.SelectMany(o => o.Columns ?? []).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (asked, caught) = (0, 0);
        var missed = new List<string>();
        foreach (var (start, end) in Words(text))
        {
            var word = text[start..end];
            if (!tables.Contains(word) && !columns.Contains(word)) continue;
            var changed = text[..end] + "q" + text[end..];
            asked++;
            var found = Check(engine, changed).Diagnostics;
            var offset = Offsets(changed);
            if (found.Any(d => offset(d.Line, d.Column) <= start && offset(d.EndLine, d.EndColumn) >= end)) caught++;
            else missed.Add($"{word} ‹{changed.Split('\n')[text.AsSpan(0, start).Count('\n')].Trim()}›" + (found.Length > 0 ? "   BUT " + Show(found[0], changed) : ""));
        }
        output.WriteLine($"{engine}: {caught} of {asked}");
        foreach (var m in missed) output.WriteLine("  " + m);
        Assert.True(caught > asked / 2, $"{engine}: {caught} of {asked}");
    }

    static Func<int, int, int> Offsets(string text)
    {
        var lines = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') lines.Add(i + 1);
        return (line, column) => lines[line - 1] + column - 1;
    }

    /// <summary>The words of a script outside its comments and strings.</summary>
    static IEnumerable<(int Start, int End)> Words(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text.AsSpan(i).StartsWith("--")) { while (i < text.Length && text[i] != '\n') i++; continue; }
            if (text[i] == '\'') { i++; while (i < text.Length && text[i] != '\'') i++; continue; }
            if (!char.IsLetter(text[i]) && text[i] != '_') continue;
            var start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '$')) i++;
            yield return (start, i--);
        }
    }
}
