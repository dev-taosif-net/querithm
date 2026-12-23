using System.Diagnostics;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;
using Querithm.Intelligence.TSql.Completion;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// Completion audit 2026-11-25, H1–H3: tier 2's work stays bounded on every engine. Chained CTEs and nested derived
/// tables resolve each level once (before: 6 CTEs of 10 columns took 1.5 s on PostgreSQL's engine, growing about 6× per
/// level); a cancelled request stops; the RPC layer cancels a document's older request and ends one at its deadline; the
/// statement at the cursor is never kept in the T-SQL parse cache.
/// </summary>
public class CompletionBudgetTests(Xunit.Abstractions.ITestOutputHelper output)
{
    public static TheoryData<string> Engines => new() { "tsql", "pg", "mysql", "oracle", "sqlite", "duckdb" };

    static readonly SchemaSnapshot Empty = new() { ProfileId = "p", Database = "db", Status = SnapshotStatus.Fresh, Objects = [], Fks = [] };

    static IDialectService Service(string engine) => engine switch
    {
        "tsql" => new TSqlLanguageService(),
        "pg" => new PgLanguageService(),
        "mysql" => new MySqlLanguageService(),
        "oracle" => new OracleLanguageService(),
        "sqlite" => new SqliteLanguageService(),
        _ => new DuckDbLanguageService(),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "tsql" => Dialect.Tsql, "pg" => Dialect.Pg, "mysql" => Dialect.MySql, "oracle" => Dialect.Oracle, "sqlite" => Dialect.Sqlite, _ => Dialect.DuckDb,
    };

    internal static CompletionItem[] Complete(string engine, string marked, CancellationToken ct)
    {
        var at = marked.IndexOf('|');
        return Service(engine).Complete(new CompleteParams
        {
            DocId = "budget-" + Guid.NewGuid(), Text = marked.Remove(at, 1), Offset = at, Dialect = DialectOf(engine), ProfileId = "p", Database = "db",
            Schema = engine == "oracle" ? "APP" : null,
        }, new FakeSchema(Empty, "db"), ct);
    }

    static string Columns(int n, string? from = null) => string.Join(", ", Enumerable.Range(0, n).Select(i => from == null ? $"1 AS a{i}" : $"a{i}")) + (from != null ? " FROM " + from : "");

    /// <summary>WITH c1 AS (SELECT 1 AS a0, …), c2 AS (SELECT a0, … FROM c1), … SELECT | FROM ck.</summary>
    internal static string CteChain(string engine, int levels, int cols)
    {
        var dual = engine == "oracle" ? " FROM dual" : "";
        var sb = new System.Text.StringBuilder($"WITH c1 AS (SELECT {Columns(cols)}{dual})");
        for (var k = 2; k <= levels; k++) sb.Append($", c{k} AS (SELECT {Columns(cols, $"c{k - 1}")})");
        return sb.Append($" SELECT | FROM c{levels}").ToString();
    }

    /// <summary>SELECT | FROM (SELECT a0, … FROM (SELECT … FROM (SELECT 1 AS a0, …) d3) d2) d1.</summary>
    static string DerivedChain(string engine, int levels, int cols)
    {
        var dual = engine == "oracle" ? " FROM dual" : "";
        var inner = $"(SELECT {Columns(cols)}{dual}) d{levels}";
        for (var k = levels - 1; k >= 1; k--) inner = $"(SELECT {Columns(cols, inner)}) d{k}";
        return $"SELECT | FROM {inner}";
    }

    /// <summary>
    /// Twice the levels cost about twice the work: 1.3 to 1.8 times in fact. Each level resolved more than once multiplied it
    /// (six levels cost 900 times the three, and 1.5 s).
    /// </summary>
    static void ResolvesEachLevelOnce(string engine, Func<int, string> nested)
    {
        CompletionItem[] items = [];
        long Cost(int levels)
        {
            Complete(engine, nested(levels), CancellationToken.None); // what the first call builds once
            return Work.Least(() => items = Complete(engine, nested(levels), CancellationToken.None));
        }
        var (three, six) = (Cost(3), Cost(6));
        var labels = items.Where(i => i.Kind == CompletionKind.Column).Select(i => i.Label).ToList();
        Assert.True(labels.Any(l => l.EndsWith("a9", StringComparison.OrdinalIgnoreCase)), $"{engine}: no a9 in [{string.Join(", ", labels.Take(30))}]");
        Assert.True(six < 3 * three, $"{engine}: {three:N0} bytes for 3 levels, {six:N0} for 6");
    }

    [Theory, MemberData(nameof(Engines))]
    public void Chained_ctes_resolve_each_level_once(string engine) => ResolvesEachLevelOnce(engine, n => CteChain(engine, n, 10));

    /// <summary>
    /// SQL Server reads a CTE once per reference to it, so a plain chain says nothing of whether its columns are kept: here
    /// each reads the one before twice, and five more levels would double the work five times.
    /// </summary>
    [Fact]
    public void A_cte_read_twice_is_resolved_once()
    {
        static string Twice(int levels)
        {
            var sb = new System.Text.StringBuilder($"WITH c1 AS (SELECT {Columns(10)})");
            for (var k = 2; k <= levels; k++) sb.Append($", c{k} AS (SELECT x.*, y.a0 AS b{k} FROM c{k - 1} x JOIN c{k - 1} y ON x.a0 = y.a0)");
            return sb.Append($" SELECT | FROM c{levels}").ToString();
        }
        long Cost(int levels)
        {
            Complete("tsql", Twice(levels), CancellationToken.None);
            return Work.Least(() => Assert.Contains(Complete("tsql", Twice(levels), CancellationToken.None), i => i.Label.EndsWith("a9", StringComparison.OrdinalIgnoreCase)));
        }
        var (five, ten) = (Cost(5), Cost(10));
        Assert.True(ten < 4 * five, $"{five:N0} bytes for 5 CTEs, {ten:N0} for 10");
    }

    [Theory, MemberData(nameof(Engines))]
    public void Nested_derived_tables_resolve_each_level_once(string engine) => ResolvesEachLevelOnce(engine, n => DerivedChain(engine, n, 10));

    [Theory, MemberData(nameof(Engines))]
    public void A_cancelled_request_throws_instead_of_answering(string engine)
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Complete(engine, CteChain(engine, 3, 4), cts.Token));
        var text = "SELECT coalesce(1, ";
        Assert.ThrowsAny<OperationCanceledException>(() => Service(engine).Signature(new SignatureParams
        {
            DocId = "budget-sig", Text = text, Offset = text.Length, Dialect = DialectOf(engine), ProfileId = "p", Database = "db",
        }, new FakeSchema(Empty, "db"), cts.Token));
    }

    [Fact]
    public void The_tsql_statement_at_the_cursor_is_never_kept_in_the_parse_cache()
    {
        var sql = "SELECT o.OrderId, o.CustomerId FROM dbo.Orders o JOIN dbo.Customers c ON c.CustomerId = o.CustomerId WHERE o.";
        for (var i = 0; i < 40; i++) Complete("tsql", sql + "Status = " + i + " AND o.|", CancellationToken.None);
        Assert.DoesNotContain(StatementParser.CachedTexts, t => t.Contains(StatementAnalysis.Placeholder, StringComparison.Ordinal));
        Assert.True(StatementParser.CachedChars <= StatementParser.MaxCachedChars);
    }

    static string LongStatement(int terms, string tail) =>
        "SELECT o.OrderId FROM dbo.Orders o WHERE " + string.Join(" OR ", Enumerable.Range(0, terms).Select(i => $"o.Id = {i}")) + " AND o.|" + tail;

    /// <summary>Completion time and one ScriptDom parse of the statement, measured together so a loaded test run scales both.</summary>
    static (double CompleteMs, double ParseMs) TimeAgainstOneParse(string marked)
    {
        Complete("tsql", marked, CancellationToken.None); // JIT
        var one = Stopwatch.StartNew();
        TSqlParsing.ParseText(TSqlParsing.NewParser(), marked.Replace("|", "x"), out _);
        var parseMs = one.Elapsed.TotalMilliseconds;
        var sw = Stopwatch.StartNew();
        Complete("tsql", marked, CancellationToken.None);
        return (sw.Elapsed.TotalMilliseconds, parseMs);
    }

    [Fact]
    public void The_tsql_ladder_never_parses_a_statement_past_its_size_cap()
    {
        // ~290,000 characters, past MaxAstText: no parse per keystroke at all (lexing and the token fallback only).
        var marked = LongStatement(20_000, "");
        Assert.True(marked.Length > StatementAnalysis.MaxAstText);
        var (ms, parseMs) = TimeAgainstOneParse(marked);
        Assert.True(ms < parseMs, $"{ms:F0} ms; one parse {parseMs:F0} ms");
    }

    // ------------------------------------------------------------------------------------------- RPC: newest wins

    /// <summary>Waits for its token on "slow" text (the work a newer keystroke makes useless), answers "fast" at once.</summary>
    internal sealed class BlockingLanguage : IDialectService
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        T Work<T>(string text, CancellationToken ct, T answer)
        {
            if (text != "slow") return answer;
            Started.TrySetResult();
            ct.WaitHandle.WaitOne(2 * Soon);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("never cancelled");
        }

        public CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct) =>
            Work(p.Text, ct, new[] { new CompletionItem { Label = "fast", Kind = CompletionKind.Keyword, SortText = "fast" } });

        public SignatureHelp Signature(SignatureParams p, ISchemaSource schema, CancellationToken ct) => Work(p.Text, ct, new SignatureHelp { Signatures = [] });
        public CheckResult Check(CheckParams p, ISchemaSource schema, CancellationToken ct) => Work(p.Text, ct, new CheckResult { Ready = true, Diagnostics = [] });
        public Classification Classify(string text) => throw new NotSupportedException();
        public Diagnostic[] Diagnostics(DiagnosticsParams p) => [];
        public FormatResult Format(FormatParams p) => throw new NotSupportedException();
        public FoldingRange[] Folding(FoldingParams p) => [];
        public Redaction RedactSecrets(string text) => throw new NotSupportedException();
        public void Forget(string docId) { }
        public void ReadEffect(string batchText, BatchEffect effect) { }
    }

    internal static (LanguageService Service, BlockingLanguage Language) Rpc(TimeSpan? deadline = null)
    {
        var language = new BlockingLanguage();
        var providers = new ProviderRegistry([new FakeDbProvider().As(Engine.Mssql, language)]);
        return (new LanguageService(providers, new FakeSchema(Empty, "db"), deadline), language);
    }

    /// <summary>
    /// Ends a wait for what never comes (a request that must be cancelled gets twice it as its own deadline, which would look
    /// like the cancel); no claim about how soon it does. The older request holds a pool thread, and beside
    /// busy processes the pool took over 10 s to give the next one a thread (2026-12-16).
    /// </summary>
    internal static readonly TimeSpan Soon = TestTime.Of(TimeSpan.FromSeconds(60));

    internal static CompleteParams Req(string doc, string text) => new() { DocId = doc, Text = text, Offset = 0, Dialect = Dialect.Tsql };

    [Fact]
    public async Task A_newer_completion_for_the_document_cancels_the_older_one()
    {
        var (svc, language) = Rpc(2 * Soon);
        var older = svc.CompleteAsync(Req("doc", "slow"));
        await language.Started.Task.WaitAsync(Soon);
        var newer = await svc.CompleteAsync(Req("doc", "fast")).WaitAsync(Soon);
        Assert.Contains(newer, i => i.Label == "fast");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => older.WaitAsync(Soon));
    }

    [Fact]
    public async Task A_newer_signature_request_cancels_the_older_one()
    {
        var (svc, language) = Rpc(2 * Soon);
        var older = svc.SignatureAsync(new SignatureParams { DocId = "doc", Text = "slow", Offset = 0, Dialect = Dialect.Tsql });
        await language.Started.Task.WaitAsync(Soon);
        await svc.SignatureAsync(new SignatureParams { DocId = "doc", Text = "fast", Offset = 0, Dialect = Dialect.Tsql }).WaitAsync(Soon);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => older.WaitAsync(Soon));
    }

    [Fact]
    public async Task A_newer_check_cancels_the_older_one_and_one_alone_ends_at_the_deadline()
    {
        CheckParams Check(string text) => new() { DocId = "doc", Text = text, Dialect = Dialect.Tsql };
        var (svc, language) = Rpc();
        var older = svc.CheckAsync(Check("slow"));
        await language.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True((await svc.CheckAsync(Check("fast")).WaitAsync(TimeSpan.FromSeconds(10))).Ready);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => older.WaitAsync(TimeSpan.FromSeconds(10)));
        (svc, _) = Rpc(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.CheckAsync(Check("slow")).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Lang_signature_validates_its_input_like_lang_complete()
    {
        var (svc, _) = Rpc();
        await Assert.ThrowsAsync<Core.QuerithmException>(() => svc.SignatureAsync(new SignatureParams { DocId = "", Text = "x", Dialect = Dialect.Tsql }));
        await Assert.ThrowsAsync<Core.QuerithmException>(() => svc.SignatureAsync(new SignatureParams { DocId = "d", Text = "x", Offset = 5, Dialect = Dialect.Tsql }));
        await Assert.ThrowsAsync<Core.QuerithmException>(() => svc.SignatureAsync(new SignatureParams { DocId = new string('d', 600), Text = "x", Dialect = Dialect.Tsql }));
        await Assert.ThrowsAsync<Core.QuerithmException>(() => svc.CompleteAsync(Req("d", "x") with { Database = new string('x', 2000) }));
        await Assert.ThrowsAsync<Core.QuerithmException>(() => svc.DiagnosticsAsync(new DiagnosticsParams { DocId = new string('d', 600), Text = "x", Dialect = Dialect.Tsql }));
        await Assert.ThrowsAsync<Core.QuerithmException>(() => svc.FoldingAsync(new FoldingParams { DocId = "", Text = "x", Dialect = Dialect.Tsql }));
    }

    [Fact]
    public void Nearest_rank_p95_of_twenty_samples_is_the_nineteenth_not_the_max()
    {
        // Regression (release v0.1.8, macos-15): times[19] on 20 samples checked the max (p100), so a single
        // 54.2 ms outlier failed Chained_ctes_eight_by_thirty_per_engine while the median was 4.67 ms.
        var distinct = Enumerable.Range(1, 20).Select(i => (double)i).ToList();
        Assert.Equal(1.0, CompletionBudgetTimingTests.Percentile(distinct, 0.0));
        Assert.Equal(10.0, CompletionBudgetTimingTests.Percentile(distinct, 0.5));
        Assert.Equal(19.0, CompletionBudgetTimingTests.Percentile(distinct, 0.95));
        Assert.Equal(20.0, CompletionBudgetTimingTests.Percentile(distinct, 1.0));
        var oneSlow = Enumerable.Repeat(5.0, 19).Append(55.0).ToList();
        Assert.Equal(5.0, CompletionBudgetTimingTests.Percentile(oneSlow, 0.95));
        var twoSlow = Enumerable.Repeat(5.0, 18).Concat([55.0, 60.0]).ToList();
        Assert.Equal(55.0, CompletionBudgetTimingTests.Percentile(twoSlow, 0.95));
        Assert.Throws<ArgumentException>(() => CompletionBudgetTimingTests.Percentile([], 0.95));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompletionBudgetTimingTests.Percentile(distinct, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompletionBudgetTimingTests.Percentile(distinct, -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompletionBudgetTimingTests.Percentile(distinct, 1.1));
    }
}

/// <summary>
/// The wall-clock gates of <see cref="CompletionBudgetTests"/>, run alone (<see cref="TimingCollection"/>): in the full
/// parallel suite the T-SQL p95 of the chained CTEs read 51.5 ms against 12 ms run alone (2026-11-25, this machine).
/// </summary>
[Collection("timing")]
public class CompletionBudgetTimingTests(Xunit.Abstractions.ITestOutputHelper output)
{
    static CompletionItem[] Complete(string engine, string marked, CancellationToken ct) => CompletionBudgetTests.Complete(engine, marked, ct);
    static string CteChain(string engine, int levels, int cols) => CompletionBudgetTests.CteChain(engine, levels, cols);
    static (LanguageService Service, CompletionBudgetTests.BlockingLanguage Language) Rpc(TimeSpan? deadline = null) => CompletionBudgetTests.Rpc(deadline);
    static CompleteParams Req(string doc, string text) => CompletionBudgetTests.Req(doc, text);

    /// <summary>Nearest-rank percentile of a non-empty sorted sample list (matches Tier2CompletionTests.P and MonitorBench.P).</summary>
    internal static double Percentile(IReadOnlyList<double> sorted, double q)
    {
        if (sorted.Count == 0) throw new ArgumentException("samples cannot be empty", nameof(sorted));
        if (double.IsNaN(q) || q < 0 || q > 1) throw new ArgumentOutOfRangeException(nameof(q));
        return sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    [Fact]
    public async Task Another_documents_request_leaves_a_running_one_alone_until_its_deadline()
    {
        var (svc, language) = Rpc(TimeSpan.FromMilliseconds(1000));
        var sw = Stopwatch.StartNew();
        var first = svc.CompleteAsync(Req("doc-a", "slow"));
        // When it ended, not when this test got to look: the other request alone may take longer than the deadline.
        var ended = first.ContinueWith(_ => sw.ElapsedMilliseconds, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await language.Started.Task.WaitAsync(CompletionBudgetTests.Soon);
        await svc.CompleteAsync(Req("doc-b", "fast")).WaitAsync(CompletionBudgetTests.Soon);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(CompletionBudgetTests.Soon));
        Assert.True(await ended >= 800, $"ended after {await ended} ms, before its deadline: the other document's request cancelled it");
    }

    /// <summary>
    /// §14 #5c: tier 2 through 8 chained CTEs of 30 columns, in process, every engine (20 runs, p95; asserted on a quiet
    /// machine only, and by the bench as 43tier2ctes). Everywhere: twice the CTEs, about twice the work.
    /// </summary>
    [Fact]
    [Trait("Category", "Measure")]
    public void Chained_ctes_eight_by_thirty_per_engine()
    {
        foreach (var engine in new[] { "tsql", "pg", "mysql", "oracle", "sqlite", "duckdb" })
        {
            var sql = CteChain(engine, 8, 30);
            Complete(engine, sql, CancellationToken.None); // JIT
            var times = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                var sw = Stopwatch.StartNew();
                Complete(engine, sql, CancellationToken.None);
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            var p50 = Percentile(times, 0.5);
            var p95 = Percentile(times, 0.95);
            output.WriteLine($"{engine}: 8 CTEs x 30 columns, median {p50:F2} ms, p95 {p95:F2} ms, max {times[^1]:F2} ms");
            if (Work.Strict) Assert.True(p95 < TestTime.Budget(50), $"{engine}: p95 {p95:F1} ms (median {p50:F1} ms, max {times[^1]:F1} ms)");
            Complete(engine, CteChain(engine, 4, 30), CancellationToken.None);
            var four = Work.Least(() => Complete(engine, CteChain(engine, 4, 30), CancellationToken.None));
            var eight = Work.Least(() => Complete(engine, sql, CancellationToken.None));
            Assert.True(eight < 3 * four, $"{engine}: {four:N0} bytes for 4 CTEs, {eight:N0} for 8");
        }
    }

    /// <summary>
    /// Phase 0 exit criterion (audit 2026-11-25): a superseded request stops within 50 ms of the newer one arriving — its
    /// answer ends as cancelled and its engine work sees the token. Median of 10, and beside each a bare token that a pool
    /// thread waits for: on a busy machine the two grow alike (the threads wait for a processor), and ten of those is the limit.
    /// </summary>
    [Fact]
    public async Task A_superseded_request_stops_within_50_ms()
    {
        var times = new List<double>();
        var plain = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            plain.Add(await PlainCancel());
            var (svc, language) = Rpc(2 * CompletionBudgetTests.Soon);
            var older = svc.CompleteAsync(Req("doc", "slow"));
            await language.Started.Task.WaitAsync(CompletionBudgetTests.Soon);
            var sw = Stopwatch.StartNew();
            var newer = svc.CompleteAsync(Req("doc", "fast"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => older.WaitAsync(CompletionBudgetTests.Soon));
            times.Add(sw.Elapsed.TotalMilliseconds);
            await newer.WaitAsync(CompletionBudgetTests.Soon);
        }
        times.Sort();
        plain.Sort();
        output.WriteLine($"superseded request stopped after median {times[5]:F2} ms, max {times[^1]:F2} ms; a bare token {plain[5]:F2} ms");
        Assert.True(times[5] <= (Work.Strict ? 50 : Math.Max(TestTime.Budget(50), 10 * plain[5])), $"median {times[5]:F1} ms; a bare token {plain[5]:F1} ms");
    }

    /// <summary>Milliseconds from a token's cancel to the end of the pool work that waits for it.</summary>
    static async Task<double> PlainCancel()
    {
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = Task.Run(() => { started.SetResult(); cts.Token.WaitHandle.WaitOne(CompletionBudgetTests.Soon); });
        await started.Task.WaitAsync(CompletionBudgetTests.Soon);
        var sw = Stopwatch.StartNew();
        cts.Cancel();
        await work.WaitAsync(CompletionBudgetTests.Soon);
        return sw.Elapsed.TotalMilliseconds;
    }
}
