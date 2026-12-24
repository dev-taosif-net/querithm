using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// Names in nested statements, tier 2 (completion Phase 2 C6): the random statements of the webview's generator
/// (<c>src/editor/completion/__tests__/fixtures/nestedNames.ts</c>, written to nestedNames.json), each with every column text
/// that means one column at the cursor, worked out by a small resolver of its own. Every column offered means the table it
/// came from, and every one that can be named is offered. The resolver itself is checked on the engines that run in process.
/// Cassandra has no statement to nest and no name to resolve but its one table's: <see cref="Tier2ColumnTests"/> and CqlCompletionTests.
/// </summary>
public class NestedNameTests
{
    public sealed record Case(string Id, string Sql, string Probe, Dictionary<string, string[]> Means, string[] Qualifiers, Dictionary<string, string[]>? Also = null, string[]? Outside = null)
    {
        /// <summary>Every text with one meaning → the type of its table.</summary>
        public IEnumerable<(string Text, string Type)> Meanings => Means.Concat(Also ?? []).SelectMany(m => m.Value.Select(t => (t, m.Key)));
    }
    sealed record Column(string Name, string Type);
    sealed record Object(int Id, string Schema, string Name, Column[] Columns);
    sealed record Snapshot(string Database, Object[] Objects);
    sealed record Engine(string Name, Snapshot[] Snapshots, Case[] Cases);

    static readonly Lazy<Dictionary<string, Engine>> Engines = new(() =>
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src", "editor", "completion", "__tests__", "fixtures", "nestedNames.json")));
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return doc.RootElement.GetProperty("engines").EnumerateArray().ToDictionary(e => e.GetProperty("engine").GetString()!,
            e => new Engine(e.GetProperty("engine").GetString()!, e.GetProperty("snapshots").Deserialize<Snapshot[]>(web)!, e.GetProperty("cases").Deserialize<Case[]>(web)!));
    });

    static string Root([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        for (var d = new DirectoryInfo(Path.GetDirectoryName(here)!); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "src-tauri", "tauri.conf.json"))) return d.FullName;
        throw new InvalidOperationException("repository root not found above " + here);
    }

    internal static (string Database, string Schema, string Name, (string Name, string Type)[] Columns)[] Tables(string engine) =>
        [.. Engines.Value[engine].Snapshots.SelectMany(s => s.Objects.Select(o => (s.Database, o.Schema, o.Name, o.Columns.Select(c => (c.Name, c.Type)).ToArray())))];
    internal static Case[] Cases(string engine) => Engines.Value[engine].Cases;

    static (IDialectService Service, Dialect Dialect) Of(string engine) => engine switch
    {
        "tsql" => (new TSqlLanguageService(), Dialect.Tsql),
        "pg" => (new PgLanguageService(), Dialect.Pg),
        "mySql" => (new MySqlLanguageService(), Dialect.MySql),
        "tidb" => (new TiDbLanguageService(), Dialect.MySql),
        "oracle" => (new OracleLanguageService(), Dialect.Oracle),
        "sqlite" => (new SqliteLanguageService(), Dialect.Sqlite),
        "duckDb" => (new DuckDbLanguageService(), Dialect.DuckDb),
        "clickHouse" => (new ClickHouseLanguageService(), Dialect.ClickHouse),
        "cockroachDb" => (new CockroachDbLanguageService(), Dialect.CockroachDb),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    sealed class Source(SchemaSnapshot[] snapshots) : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) => snapshots.FirstOrDefault(s => s.Database == database);
        public IReadOnlyList<string> Databases(string? profileId) => [.. snapshots.Select(s => s.Database)];
    }

    public static TheoryData<string> Names => ["tsql", "pg", "mySql", "tidb", "oracle", "sqlite", "duckDb", "clickHouse", "cockroachDb"];

    [Theory, MemberData(nameof(Names))]
    public void Every_column_offered_means_its_table_and_every_nameable_one_is_offered(string name)
    {
        var engine = Engines.Value[name];
        var (service, dialect) = Of(name);
        var source = new Source([.. engine.Snapshots.Select(s => new SchemaSnapshot
        {
            ProfileId = "p", Database = s.Database, Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [.. s.Objects.Select(o => new SnapObject { Id = o.Id, Schema = o.Schema, Name = o.Name, Kind = ObjectKind.Table, Columns = [.. o.Columns.Select(c => new SnapColumn { Name = c.Name, Type = c.Type, Nullable = true })] })],
        })]);
        var failures = new List<string>();
        foreach (var c in engine.Cases)
        {
            var at = c.Sql.IndexOf('|');
            var offered = service.Complete(new CompleteParams
            {
                DocId = $"nested-{c.Id}", Text = c.Sql.Remove(at, 1), Offset = at, Dialect = dialect, ProfileId = "p", Database = "shop", Schema = name == "oracle" ? "APP" : null,
            }, source, CancellationToken.None).Where(i => i.Kind == CompletionKind.Column)
                .ToDictionary(i => i.InsertText ?? i.Label, i => i.TypeText() is { } t && t.StartsWith("t_", StringComparison.Ordinal) ? t : "CTE");
            var meant = c.Meanings.ToDictionary(x => x.Text, x => x.Type);
            var wrong = offered.Where(o => meant.GetValueOrDefault(o.Key) != o.Value).Select(o => $"{o.Key} is offered for {o.Value}, and means {meant.GetValueOrDefault(o.Key) ?? "nothing, or either of two"}")
                .Concat(c.Means.SelectMany(m => m.Value.GroupBy(t => t[(t.LastIndexOf('.') + 1)..])).Where(g => g.Any(t => t.Contains('.')) && !g.Any(offered.ContainsKey)).Select(g => "no " + string.Join(" / ", g))).ToList();
            // Tier 1's rows for the same statement: a column written another way would be a second row in the merged list.
            var qualifiers = offered.Keys.Select(t => t[..Math.Max(0, t.LastIndexOf('.'))]).Distinct().Order(StringComparer.Ordinal).ToArray();
            if (!qualifiers.SequenceEqual(c.Qualifiers.Order(StringComparer.Ordinal))) wrong.Add($"qualified with [{string.Join(", ", qualifiers)}], by tier 1 with [{string.Join(", ", c.Qualifiers)}]");
            if (wrong.Count > 0) failures.Add($"{c.Id}: {c.Sql}\n    {string.Join("\n    ", wrong.Take(4))}");
        }
        Assert.True(failures.Count == 0, $"{name}: {failures.Count} of {engine.Cases.Length}:\n{string.Join("\n", failures.Take(8))}");
    }

    /// <summary>
    /// The resolver against the engine: each table holds one row with a number of its own in every column, so `text = n` in
    /// the innermost WHERE finds a row exactly when the text means that table (a CTE's columns hold 1 and 2).
    /// </summary>
    [Theory, InlineData("sqlite"), InlineData("duckDb")]
    public void The_engine_reads_each_text_as_the_resolver_says(string name)
    {
        using System.Data.Common.DbConnection db = name == "sqlite" ? new SqliteConnection("Data Source=:memory:") : new DuckDBConnection("DataSource=:memory:");
        db.Open();
        object? Run(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }
        Run(name == "sqlite" ? "ATTACH ':memory:' AS crm" : "CREATE SCHEMA crm");
        var numbers = new Dictionary<string, int>();
        foreach (var t in Tables(name))
        {
            numbers[t.Columns[0].Type] = 100 + numbers.Count;
            Run($"CREATE TABLE {t.Schema}.{t.Name} ({string.Join(", ", t.Columns.Select(c => c.Name + " INTEGER"))})");
            Run($"INSERT INTO {t.Schema}.{t.Name} VALUES ({string.Join(", ", t.Columns.Select(_ => numbers[t.Columns[0].Type]))})");
        }
        var wrong = new List<string>();
        foreach (var c in Cases(name))
            foreach (var (text, type) in c.Meanings)
            {
                var condition = type == "CTE" ? $"{text} IN (1, 2)" : $"{text} = {numbers[type]}";
                string? why;
                try { why = Run(c.Probe.Replace("|", condition)) == null ? "means another table" : null; }
                catch (Exception e) when (e is System.Data.Common.DbException) { why = e.Message.Split('\n')[0]; }
                if (why != null) wrong.Add($"{c.Id} {text} for {type}: {why}\n    {c.Probe}");
            }
        Assert.True(wrong.Count == 0, $"{name}: {wrong.Count}:\n{string.Join("\n", wrong.Take(12))}");
    }
}
