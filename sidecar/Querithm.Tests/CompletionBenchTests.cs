using System.Diagnostics;
using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Metadata;
using Querithm.Core.Store;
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
/// Tier 2's half of the completion benchmark (§14 #43, scripts/bench/completion): answers the requests its replay wrote
/// with the real language services and <see cref="CompletionFilter"/>, in process and without a server, and times them.
/// Runs under <c>pnpm bench -- --completion</c>, which names its directory in QUERITHM_BENCH_COMPLETION; a plain test run
/// answers a small request of its own per engine.
/// </summary>
[Collection("timing")]
public class CompletionBenchTests(Xunit.Abstractions.ITestOutputHelper output)
{
    public sealed record Request(string Doc, string Head, string Word, string Tail, int From);
    public sealed record EngineRequests(string File, Engine Engine, Dialect Dialect, string Database, string? Schema, SchemaSnapshot Snapshot, string[] Queries, Request[] Requests, Request[]? Holdout = null);
    public sealed record Answer(int Length, int[] Items);
    public sealed record EngineAnswers(CompletionItem[] Items, Answer[][] Answers, double[] Ms);

    public static TheoryData<Engine> Engines => new(Enum.GetValues<Engine>());

    static IDialectService Service(Engine engine) => engine switch
    {
        Engine.Mssql => new TSqlLanguageService(),
        Engine.Pg => new PgLanguageService(),
        Engine.MySql => new MySqlLanguageService(),
        Engine.Oracle => new OracleLanguageService(),
        Engine.Sqlite => new SqliteLanguageService(),
        Engine.DuckDb => new DuckDbLanguageService(),
        Engine.ClickHouse => new ClickHouseLanguageService(),
        Engine.CockroachDb => new CockroachDbLanguageService(),
        Engine.TiDb => new TiDbLanguageService(),
        Engine.Cassandra => new CassandraLanguageService(),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "an engine without a completion benchmark"),
    };

    static Dialect DialectOf(Engine engine) => engine switch
    {
        Engine.Mssql => Dialect.Tsql, Engine.Pg => Dialect.Pg, Engine.MySql or Engine.TiDb => Dialect.MySql, Engine.Oracle => Dialect.Oracle, Engine.Sqlite => Dialect.Sqlite,
        Engine.DuckDb => Dialect.DuckDb, Engine.ClickHouse => Dialect.ClickHouse, Engine.CockroachDb => Dialect.CockroachDb, Engine.Cassandra => Dialect.Cql,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "an engine without a completion benchmark"),
    };

    /// <summary>One request as LanguageService.CompleteAsync answers it: the dialect's items through the filter.</summary>
    static CompletionItem[] Complete(IDialectService service, ISchemaSource source, EngineRequests e, string doc, string text, int offset) =>
        CompletionFilter.Apply(service.Complete(new CompleteParams
        {
            DocId = doc, Text = text, Offset = offset, Dialect = e.Dialect, ProfileId = e.Snapshot.ProfileId, Database = e.Database, Schema = e.Schema,
        }, source, CancellationToken.None), text, offset, CancellationToken.None);

    /// <summary>
    /// The answers to an engine's requests. A request is asked at the length of the word where the product first asks; an
    /// answer at the cap serves only that length (list.ts covers), so the next longer one is asked too.
    /// </summary>
    static EngineAnswers AnswerAll(EngineRequests e)
    {
        var service = Service(e.Engine);
        var source = new FakeSchema(e.Snapshot, e.Database);
        var items = new List<CompletionItem>();
        var known = new Dictionary<CompletionItem, int>();
        var ms = new List<double>();
        var answers = new Answer[e.Requests.Length][];
        // The services' first answers include their JIT and the word lists they build once.
        foreach (var r in e.Requests.Take(200)) Complete(service, source, e, "warm-up", r.Head + r.Word + r.Tail, r.Head.Length + r.Word.Length);
        service.Forget("warm-up");
        for (var i = 0; i < e.Requests.Length; i++)
        {
            var r = e.Requests[i];
            var given = new List<Answer>();
            for (var length = r.From; length < Math.Max(r.Word.Length, r.From + 1); length++)
            {
                var text = string.Concat(r.Head, r.Word.AsSpan(0, length), r.Tail);
                var t0 = Stopwatch.GetTimestamp();
                var answer = Complete(service, source, e, r.Doc, text, r.Head.Length + length);
                ms.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                given.Add(new Answer(length, [.. answer.Select(Number)]));
                // The next length the webview asks at (list.ts covers): each while the answer is capped, else the first one long
                // enough for a typo that nothing of a shorter word's answer matches.
                if (answer.Length >= CompletionFilter.MaxItems) continue;
                var quote = r.Word.Length > 0 && r.Word[0] is '[' or '"' or '`' ? 1 : 0;
                if (length - quote >= CompletionTypo.MinWord) break;
                var longer = Math.Max(length + 1, quote + CompletionTypo.MinWord);
                while (longer < r.Word.Length && answer.Any(x => CompletionMatch.Matches(r.Word[quote..longer], x.Label))) longer++;
                length = longer - 1;
            }
            answers[i] = [.. given];
        }
        return new EngineAnswers([.. items], answers, [.. ms.Select(m => Math.Round(m, 3))]);

        int Number(CompletionItem item)
        {
            item = item with { Documentation = null }; // not part of the list's rows
            if (!known.TryGetValue(item, out var n)) { known[item] = n = items.Count; items.Add(item); }
            return n;
        }
    }

    [Fact]
    [Trait("Category", "Measure")]
    public void Answers_the_replays_requests()
    {
        if (Environment.GetEnvironmentVariable("QUERITHM_BENCH_COMPLETION") is not { Length: > 0 } dir) return;
        var all = JsonSerializer.Deserialize<EngineRequests[]>(File.ReadAllText(Path.Combine(dir, "requests.json")), Json.Options)!;
        var invalid = all.SelectMany(Invalid).ToArray();
        Assert.True(invalid.Length == 0, "queries their engine refuses:\n" + string.Join("\n", invalid));
        File.WriteAllText(Path.Combine(dir, "snippets.json"), JsonSerializer.Serialize(BuiltInSnippets.All, Json.Options));
        foreach (var e in all)
        {
            var sw = Stopwatch.StartNew();
            var a = AnswerAll(e);
            File.WriteAllText(Path.Combine(dir, $"answers-{e.File}.json"), JsonSerializer.Serialize(a, Json.Options));
            // The hold-out set (holdout.ts), apart: its times are not the corpus'.
            if (e.Holdout is { } holdout) File.WriteAllText(Path.Combine(dir, $"holdout-{e.File}.json"), JsonSerializer.Serialize(AnswerAll(e with { Requests = holdout }), Json.Options));
            output.WriteLine($"{e.File}: {a.Ms.Length} requests in {sw.ElapsedMilliseconds} ms, {a.Items.Length} items");
        }
        File.WriteAllText(Path.Combine(dir, "fixtures.json"), JsonSerializer.Serialize(new { large = all.ToDictionary(e => e.File, LargeSchemaP95), ctes = all.Where(e => e.Engine != Engine.Cassandra).ToDictionary(e => e.File, ChainedCtesP95), // CQL has no CTE
            declarations = new { mssql = Math.Round(CompletionCacheTimingTests.Keystrokes().Times[10], 2) } }, Json.Options));
    }

    [Theory, MemberData(nameof(Engines))]
    public void Answers_a_request_on_every_engine(Engine engine)
    {
        var id = engine == Engine.Oracle ? "CUSTOMER_ID" : "customer_id";
        var snapshot = new SchemaSnapshot
        {
            ProfileId = "bench", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [new SnapObject { Id = 1, Schema = DefaultSchema(engine, "shop"), Name = engine == Engine.Oracle ? "ORDERS" : "orders", Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = id, Type = "int" }] }],
        };
        // CQL gives a table no other name.
        var head = engine == Engine.Cassandra ? "SELECT * FROM orders WHERE " : "SELECT * FROM orders o WHERE o.";
        var a = AnswerAll(new EngineRequests("x", engine, DialectOf(engine), "shop", engine == Engine.Oracle ? "APP" : null, snapshot, [],
            [new Request("d", head, "customer_id", "", 0), new Request("d", head, "customer_id", "", 3), new Request("d", head, "custmer_id", "", 1)]));
        // Once a word; a second time where the first answer has nothing for it and a typo may (list.ts covers).
        Assert.Equal([[0], [3], [1, 5]], a.Answers.Select(x => x.Select(y => y.Length).ToArray()));
        Assert.All(a.Answers, x => Assert.Contains(x[^1].Items, n => a.Items[n].Label == id));
        Assert.Equal(4, a.Ms.Length);
    }

    static string DefaultSchema(Engine engine, string database) => engine switch
    {
        Engine.Mssql => "dbo", Engine.Pg or Engine.CockroachDb => "public", Engine.Oracle => "APP", Engine.Sqlite or Engine.DuckDb => "main", _ => database,
    };

    // ---- the queries themselves ----

    /// <summary>The queries an engine's own parser refuses, where one runs in process: SQL Server (ScriptDom), SQLite and DuckDB.</summary>
    static IEnumerable<string> Invalid(EngineRequests e) => e.Engine switch
    {
        Engine.Mssql => e.Queries.SelectMany((q, i) => new TSqlLanguageService().Diagnostics(new DiagnosticsParams { DocId = "corpus", Text = q, Dialect = Dialect.Tsql })
            .Where(d => d.Severity == Severity.Error).Select(d => $"mssql:{i + 1}: {d.Message}")),
        Engine.Sqlite => Prepared(e, new SqliteConnection("Data Source=:memory:")),
        Engine.DuckDb => Prepared(e, new DuckDBConnection("Data Source=:memory:")),
        _ => [],
    };

    static IEnumerable<string> Prepared(EngineRequests e, System.Data.Common.DbConnection c)
    {
        using (c)
        {
            c.Open();
            string Q(string name) => $"\"{name}\"";
            void Run(string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
            if (e.Engine == Engine.DuckDb) foreach (var s in e.Snapshot.Objects.Select(o => o.Schema).Distinct().Where(s => s != "main")) Run($"CREATE SCHEMA {Q(s)}");
            foreach (var t in e.Snapshot.Objects.Where(o => o.Kind is ObjectKind.Table or ObjectKind.View))
            {
                var key = t.Columns!.Where(x => x.Pk).Select(x => Q(x.Name)).ToArray();
                Run($"CREATE TABLE {Q(t.Schema)}.{Q(t.Name)} ({string.Join(", ", t.Columns!.Select(x => $"{Q(x.Name)} {x.Type}"))}{(key.Length > 0 ? $", PRIMARY KEY ({string.Join(", ", key)})" : "")})");
            }
            for (var i = 0; i < e.Queries.Length; i++)
            {
                var sql = e.Queries[i];
                if (sql.Contains("read_csv", StringComparison.Ordinal)) continue; // reads a file that is not there
                string? why = null;
                try { Run("EXPLAIN " + sql.TrimEnd(';')); } catch (Exception x) when (x is System.Data.Common.DbException) { why = x.Message; }
                if (why != null) yield return $"{e.File}:{i + 1}: {why.Split('\n')[0]}";
            }
        }
    }

    // ---- the two fixtures of #4b and #5c ----

    static double P95(Action run)
    {
        for (var i = 0; i < 5; i++) run();
        var times = new List<double>();
        for (var i = 0; i < 40; i++) { var t0 = Stopwatch.GetTimestamp(); run(); times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds); }
        times.Sort();
        return Math.Round(CompletionBudgetTimingTests.Percentile(times, 0.95), 2);
    }

    /// <summary>#4b's schema (fixtures/largeSchema.ts: 5,000 tables of 21 columns, 3,000 foreign keys) and its three statements: the slowest one's p95.</summary>
    static double LargeSchemaP95(EngineRequests e)
    {
        string N(string s) => e.Engine == Engine.Oracle ? s.ToUpperInvariant() : e.Engine == Engine.Cassandra ? s.ToLowerInvariant() : s;
        var schema = DefaultSchema(e.Engine, "db");
        string Table(int t) => N($"Table{t % 5000:D4}");
        var snapshot = new SchemaSnapshot
        {
            ProfileId = "p", Database = "db", Status = SnapshotStatus.Fresh,
            Objects = [.. Enumerable.Range(0, 5000).Select(t => new SnapObject
            {
                Id = t + 1, Schema = schema, Name = Table(t), Kind = ObjectKind.Table,
                Columns = [.. Enumerable.Range(0, 21).Select(c => new SnapColumn { Name = N(c == 0 ? "Id" : c == 1 ? $"{Table(t + 1)}Id" : $"Col{c}"), Type = "int", Nullable = true, Pk = c == 0, Ordinal = c + 1, KeyRole = e.Engine == Engine.Cassandra && c == 0 ? KeyRole.Partition : null })],
            })],
            Fks = e.Engine == Engine.Cassandra ? [] : [.. Enumerable.Range(0, 3000).Select(i => new SnapFk { Name = $"fk{i}", Parent = i + 1, Referenced = (i + 1) % 5000 + 1, Columns = [new FkColumnPair { Parent = N($"{Table(i + 1)}Id"), Referenced = N("Id") }] })],
        };
        var at = e with { Database = "db", Schema = e.Engine == Engine.Oracle ? "APP" : null, Snapshot = snapshot };
        var service = Service(e.Engine);
        var source = new FakeSchema(snapshot, "db");
        // CQL has no join: a condition on the one table instead.
        return new[] { "SELECT * FROM ", "SELECT * FROM Tab", e.Engine == Engine.Cassandra ? "SELECT * FROM table0001 WHERE " : "SELECT * FROM Table0001 a JOIN " }.Max(sql => P95(() => Complete(service, source, at, "large", sql, sql.Length)));
    }

    /// <summary>#5c's statement: 8 chained CTEs of 30 columns.</summary>
    static double ChainedCtesP95(EngineRequests e)
    {
        var sql = CompletionBudgetTests.CteChain(e.Engine == Engine.Oracle ? "oracle" : "", 8, 30);
        var at = sql.IndexOf('|');
        sql = sql.Remove(at, 1);
        var service = Service(e.Engine);
        var source = new FakeSchema(e.Snapshot, e.Database);
        return P95(() => Complete(service, source, e, "ctes", sql, at));
    }
}
