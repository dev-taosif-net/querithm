using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;
using Querithm.Host;
using Querithm.Intelligence.TSql;
using Querithm.Intelligence.TSql.Completion;
using Querithm.Tests.Fakes;
using PgCompletion = Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Tests;

/// <summary>The language caches read and count process-wide state: their tests run alone.</summary>
[CollectionDefinition("lang-caches", DisableParallelization = true)]
public sealed class LanguageCachesCollection;

/// <summary>
/// Memory audit 2026-11-27 (§3 C1, C2, H3, M6 and §8 N-S1 … N-S4): lang.forget and edits release what the language
/// services cached, docId-less parses stay few, the caches have a character budget, the warm-up warms one engine.
/// </summary>
[Collection("lang-caches")]
public class MemoryAuditLanguageTests
{
    static string Unique() => Guid.NewGuid().ToString("N");

    // ------------------------------------------------------------------------------------------------ C1

    [Fact]
    public void The_host_asks_the_gc_to_conserve_memory()
    {
        // The Host's runtimeconfig.json (copied next to the tests by the project reference) is what the sidecar starts with.
        var path = Path.Combine(AppContext.BaseDirectory, "querithm-sidecar.runtimeconfig.json");
        Assert.True(File.Exists(path), path);
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var value = json.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties").GetProperty("System.GC.ConserveMemory");
        Assert.Equal(7, value.GetInt32());
    }

    // ------------------------------------------------------------------------------------------------ C2: T-SQL parse cache

    [Fact]
    public void An_edit_drops_the_previous_versions_tree_from_the_text_cache()
    {
        var id = "edit-" + Unique();
        var v1 = $"SELECT 1 AS a_{Unique()}";
        var v2 = $"SELECT 2 AS b_{Unique()}";
        TSqlParsing.Parse(v1, id);
        Assert.True(TSqlParsing.IsCachedText(v1));
        TSqlParsing.Parse(v2, id);
        // Before: v1's tree stayed in the text cache, and 16 edits filled it with versions no tab showed.
        Assert.False(TSqlParsing.IsCachedText(v1));
        Assert.True(TSqlParsing.IsCachedText(v2));
        TSqlParsing.Forget(id);
        Assert.False(TSqlParsing.IsCachedText(v2));
    }

    [Fact]
    public void A_tree_two_tabs_hold_stays_until_the_last_lets_go()
    {
        var a = "tab-a-" + Unique();
        var b = "tab-b-" + Unique();
        var text = $"SELECT 1 AS same_{Unique()}";
        var parsed = TSqlParsing.Parse(text, a);
        Assert.Same(parsed, TSqlParsing.Parse(text, b));
        TSqlParsing.Parse(text + " ", a); // tab a edits away
        Assert.True(TSqlParsing.IsCachedText(text)); // tab b still shows it
        TSqlParsing.Forget(b);
        Assert.False(TSqlParsing.IsCachedText(text));
        TSqlParsing.Forget(a);
    }

    // ------------------------------------------------------------------------------------------------ N-S2: docId-less parses

    [Fact]
    public void Parses_without_a_document_keep_only_the_newest_few()
    {
        var service = new TSqlLanguageService();
        var texts = Enumerable.Range(0, TSqlParsing.MaxLooseTexts + 1).Select(i => $"DELETE FROM t{i}_{Unique()} WHERE id = 1").ToList();
        foreach (var t in texts) service.Classify(t); // a run's classification, lang.classify
        // Before: each run's script stayed as a full tree in a cache no lang.forget reached (16 of them).
        Assert.False(TSqlParsing.IsCachedText(texts[0]));
        Assert.True(TSqlParsing.IsCachedText(texts[^1]));
        Assert.True(TSqlParsing.CachedLooseTexts <= TSqlParsing.MaxLooseTexts);
        // The run parses again right after (the plan): still a hit.
        Assert.Same(TSqlParsing.Parse(texts[^1]), TSqlParsing.Parse(texts[^1]));
    }

    [Fact]
    public void A_run_of_the_text_the_editor_parsed_reuses_its_tree()
    {
        var id = "run-" + Unique();
        var text = $"SELECT 1 AS r_{Unique()}";
        var editor = TSqlParsing.Parse(text, id);
        // Other runs in between take the docId-less slots, not the editor's.
        for (var i = 0; i < TSqlParsing.MaxLooseTexts + 2; i++) TSqlParsing.Parse($"SELECT {i} AS other_{Unique()}");
        Assert.Same(editor, TSqlParsing.Parse(text));
        TSqlParsing.Forget(id);
    }

    [Fact]
    public void A_document_that_parses_what_a_run_parsed_takes_it_where_forget_reaches_it()
    {
        var id = "adopt-" + Unique();
        var text = $"SELECT 1 AS adopt_{Unique()}";
        var run = TSqlParsing.Parse(text);
        Assert.Same(run, TSqlParsing.Parse(text, id));
        TSqlParsing.Forget(id);
        Assert.False(TSqlParsing.IsCachedText(text));
    }

    // ------------------------------------------------------------------------------------------------ C2: chunked diagnostics

    /// <summary>A text past the chunked threshold whose every statement (and so every chunk) is unique to this call.</summary>
    static string BigUniqueScript()
    {
        var run = Unique();
        var sb = new StringBuilder();
        for (var i = 0; sb.Length < ChunkedDiagnostics.MinLength * 2; i++)
            sb.Append($"SELECT c{i}, d{i} FROM dbo.t_{run} WHERE id = {i};\n");
        return sb.ToString();
    }

    [Fact]
    public void Forgetting_a_document_releases_its_diagnostics_chunks()
    {
        var service = new TSqlLanguageService();
        var id = "chunks-" + Unique();
        var text = BigUniqueScript();
        var chunks = ChunkedDiagnostics.Split(text);
        Assert.True(chunks.Count >= 2);
        Assert.Empty(service.Diagnostics(new DiagnosticsParams { DocId = id, Text = text, Dialect = Dialect.Tsql }));
        Assert.All(chunks, c => Assert.True(ChunkedDiagnostics.IsCached(text, c)));
        // A second request on the same text parses nothing again.
        ChunkedDiagnostics.TryDiagnose(text, id, out var parsed);
        Assert.Equal(0, parsed);

        service.Forget(id);

        // Before: lang.forget never reached this cache; its chunks stayed until 512 had piled up.
        Assert.All(chunks, c => Assert.False(ChunkedDiagnostics.IsCached(text, c)));
        Assert.False(ChunkedDiagnostics.Holds(id));
    }

    [Fact]
    public void Chunks_another_document_uses_stay_and_an_edit_lets_go_of_the_old_ones()
    {
        var a = "chunks-a-" + Unique();
        var b = "chunks-b-" + Unique();
        var text = BigUniqueScript();
        var chunks = ChunkedDiagnostics.Split(text);
        ChunkedDiagnostics.TryDiagnose(text, a);
        ChunkedDiagnostics.TryDiagnose(text, b);
        ChunkedDiagnostics.Forget(a);
        Assert.All(chunks, c => Assert.True(ChunkedDiagnostics.IsCached(text, c))); // b still shows the text

        var edited = text.Insert(0, "SELECT 0 AS edited;\n");
        ChunkedDiagnostics.TryDiagnose(edited, b);
        var kept = ChunkedDiagnostics.Split(edited).Select(c => ChunkedDiagnostics.KeyOf(edited, c)).ToHashSet();
        foreach (var c in chunks)
            Assert.Equal(kept.Contains(ChunkedDiagnostics.KeyOf(text, c)), ChunkedDiagnostics.IsCached(text, c));
        Assert.Contains(chunks, c => !ChunkedDiagnostics.IsCached(text, c)); // the edited chunk's old version went
        ChunkedDiagnostics.Forget(b);
    }

    // ------------------------------------------------------------------------------------------------ N-S4: large folding

    [Fact]
    public void Folding_a_large_text_caches_no_whole_document_tree_and_gives_the_same_ranges()
    {
        var id = "fold-" + Unique();
        var text = LargeDocumentTests.BigProc() + $"\n/* {Unique()}\n*/\n";
        Assert.True(text.Length >= ChunkedDiagnostics.MinLength);
        var expected = Folding.Ranges(TSqlParsing.ParseUncached(text));
        Assert.NotEmpty(expected);

        var ranges = new TSqlLanguageService().Folding(new FoldingParams { DocId = id, Text = text, Dialect = Dialect.Tsql });

        Assert.Equal(expected, ranges);
        // Before: the whole document's tree stayed cached for the document beside the chunk cache.
        Assert.False(TSqlParsing.IsCached(id));
        Assert.True(TSqlParsing.CachedLooseTexts <= TSqlParsing.MaxLooseTexts);
    }

    [Fact]
    public void Running_a_large_text_just_folded_reuses_the_folding_tree()
    {
        var id = "fold-run-" + Unique();
        var text = LargeDocumentTests.BigProc() + $"\n/* {Unique()}\n*/\n";
        var service = new TSqlLanguageService();
        service.Folding(new FoldingParams { DocId = id, Text = text, Dialect = Dialect.Tsql });
        // The run's classification and plan parse by text alone (§14 execute → first batch): no second parse.
        var run = TSqlParsing.Parse(text);
        Assert.Same(run, TSqlParsing.ParseTransient(text, id));
        Assert.True(TSqlParsing.IsCachedText(text));
        Assert.False(TSqlParsing.IsCached(id));
        // Two more docId-less parses push it out: at most MaxLooseTexts such trees stay.
        for (var i = 0; i < TSqlParsing.MaxLooseTexts; i++) TSqlParsing.Parse($"SELECT {i} AS push_{Unique()}");
        Assert.False(TSqlParsing.IsCachedText(text));
    }

    // Performance stress 2026-11-30 P4: after lang.forget of a 12,000-line tab the heap still held its two last folding
    // trees (two 1 MB token arrays, the text twice, 1.3 million objects, ~60 MB) until other parses pushed them out.
    [Fact]
    public void Forgetting_a_large_document_drops_its_folding_tree_and_leaves_other_documents_trees()
    {
        var service = new TSqlLanguageService();
        var (mine, other) = ("fold-forget-" + Unique(), "fold-keep-" + Unique());
        var myText = LargeDocumentTests.BigProc() + $"\n/* {Unique()}\n*/\n";
        var otherText = LargeDocumentTests.BigProc() + $"\n/* {Unique()}\n*/\n";
        service.Folding(new FoldingParams { DocId = other, Text = otherText, Dialect = Dialect.Tsql });
        service.Folding(new FoldingParams { DocId = mine, Text = myText, Dialect = Dialect.Tsql });
        Assert.True(TSqlParsing.IsCachedText(myText));
        Assert.True(TSqlParsing.IsCachedText(otherText));

        service.Forget(mine);

        Assert.False(TSqlParsing.IsCachedText(myText));
        Assert.True(TSqlParsing.IsCachedText(otherText));
        service.Forget(other);
        Assert.False(TSqlParsing.IsCachedText(otherText));
    }

    [Fact]
    public void Closing_the_last_tsql_document_drops_the_parses_by_text_alone_too()
    {
        DocModel.ClearCache();
        TSqlParsing.ClearCache();
        var service = new TSqlLanguageService();
        // A run's classification parses by text alone: no document holds that tree.
        var ran = $"SELECT 1 AS ran_{Unique()}";
        TSqlParsing.Parse(ran);
        var id = "last-" + Unique();
        TSqlParsing.Parse($"SELECT 2 AS shown_{Unique()}", id);
        Assert.True(TSqlParsing.IsCachedText(ran)); // kept while a document is open: a run right after reuses it

        service.Forget(id);

        Assert.False(TSqlParsing.IsCachedText(ran));
    }

    [Fact]
    public void Folding_a_small_text_still_reuses_the_documents_parse()
    {
        var id = "fold-small-" + Unique();
        var text = $"BEGIN\n  SELECT 1 AS s_{Unique()}\nEND";
        var parsed = TSqlParsing.Parse(text, id);
        var ranges = new TSqlLanguageService().Folding(new FoldingParams { DocId = id, Text = text, Dialect = Dialect.Tsql });
        Assert.Equal(Folding.Ranges(parsed), ranges);
        Assert.True(TSqlParsing.IsCached(id));
        TSqlParsing.Forget(id);
    }

    // ------------------------------------------------------------------------------------------------ N-S1: statement cache

    [Fact]
    public void The_statement_parse_cache_empties_when_the_last_tsql_document_is_forgotten()
    {
        DocModel.ClearCache();
        StatementParser.ClearCache();
        var service = new TSqlLanguageService();
        var id = "decl-" + Unique();
        var variable = "@v_" + Unique();
        var text = $"DECLARE {variable} int;\nSELECT  FROM dbo.Orders";
        service.Complete(new CompleteParams { DocId = id, Text = text, Offset = text.Length - "FROM dbo.Orders".Length - 1, Dialect = Dialect.Tsql, ProfileId = "p", Database = "SalesDB" },
            new FakeSchema(FakeSchema.SalesDb(), "SalesDB"), CancellationToken.None);
        Assert.Contains(StatementParser.CachedTexts, t => t.Contains(variable, StringComparison.Ordinal));

        service.Forget(id);

        // Before: the declaration's tree stayed until a newcomer needed its room.
        Assert.DoesNotContain(StatementParser.CachedTexts, t => t.Contains(variable, StringComparison.Ordinal));
    }

    /// <summary>
    /// Completion audit low item ("lang.forget misses text-keyed caches"): with another T-SQL tab open, the closed tab's
    /// declarations stayed in the shared cache until a later sweep or eviction. Now they go at once; the open tab's stay,
    /// and so does a declaration both tabs hold.
    /// </summary>
    [Fact]
    public void Forgetting_one_of_two_documents_drops_only_its_own_statement_parses()
    {
        DocModel.ClearCache();
        StatementParser.ClearCache();
        var service = new TSqlLanguageService();
        var schema = new FakeSchema(FakeSchema.SalesDb(), "SalesDB");
        string Complete(string id, string decls)
        {
            var text = decls + "\nSELECT  FROM dbo.Orders";
            service.Complete(new CompleteParams { DocId = id, Text = text, Offset = text.Length - "FROM dbo.Orders".Length - 1, Dialect = Dialect.Tsql, ProfileId = "p", Database = "SalesDB" },
                schema, CancellationToken.None);
            return text;
        }
        var closed = "closed-" + Unique();
        var open = "open-" + Unique();
        var mine = "@mine_" + Unique();
        var theirs = "@theirs_" + Unique();
        var shared = "@shared_" + Unique();
        var proc = "p_" + Unique();
        Complete(closed, $"CREATE PROCEDURE dbo.{proc} @a int AS\nDECLARE {mine} int;\nDECLARE {shared} int;");
        Complete(open, $"DECLARE {theirs} int;\nDECLARE {shared} int;");
        Assert.Contains(StatementParser.CachedTexts, t => t.Contains(mine, StringComparison.Ordinal));
        Assert.Contains(StatementParser.CachedTexts, t => t.Contains(proc, StringComparison.Ordinal));

        service.Forget(closed);

        Assert.DoesNotContain(StatementParser.CachedTexts, t => t.Contains(mine, StringComparison.Ordinal));
        Assert.DoesNotContain(StatementParser.CachedTexts, t => t.Contains(proc, StringComparison.Ordinal)); // the header, with its repair suffix
        Assert.Contains(StatementParser.CachedTexts, t => t.Contains(theirs, StringComparison.Ordinal));
        Assert.Contains(StatementParser.CachedTexts, t => t.Contains(shared, StringComparison.Ordinal));
        service.Forget(open);
    }

    [Fact]
    public void A_request_still_running_on_a_closed_document_leaves_nothing_in_the_shared_cache()
    {
        // Gemini review 2026-12-08: a parse after lang.forget entered the cache with no document left to release it.
        DocModel.ClearCache();
        StatementParser.ClearCache();
        var id = "late-" + Unique();
        var text = $"DECLARE @late_{Unique()} int;" + ((char)10).ToString() + "SELECT 1";
        var model = DocModel.Get(text, id);
        Assert.Same(model, DocModel.Forget(id));
        var declaration = Declarations.SegText(model, model.Segs.First(s => s.Kind == SegKind.Statement));
        Assert.True(StatementParser.Parse(declaration, model).Ok);
        Assert.DoesNotContain(StatementParser.CachedTexts, t => t == declaration);
        Assert.Null(model.ParsedTexts);
    }

    [Fact]
    public void A_sweep_drops_only_statement_parses_unused_past_their_stale_time()
    {
        long now = 0;
        var cache = new ParseCache(100, 1_000_000, 10_000, TimeSpan.FromSeconds(10), () => now);
        cache.Add("SELECT 1", new StatementParser.Parsed(null, 0, -1));
        now = 5_000;
        cache.Add("SELECT 2", new StatementParser.Parsed(null, 0, -1));
        now = 12_000;
        Assert.Equal(1, cache.SweepStale());
        Assert.Equal(new[] { "SELECT 2" }, cache.Texts);
        Assert.Equal("SELECT 2".Length, cache.Chars);
    }

    // ------------------------------------------------------------------------------------------------ M6 / C2: character budgets

    /// <summary>A text just under the background-read size, cheap to lex (one comment).</summary>
    static string LargeComment() => "-- " + Unique() + new string('x', 1_900_000);

    [Fact]
    public void Tsql_document_models_stay_within_their_character_budget()
    {
        var ids = new List<string>();
        try
        {
            for (var i = 0; i < 6; i++)
            {
                var id = "budget-" + Unique();
                ids.Add(id);
                DocModel.Get(LargeComment(), id);
                // Before: only the count (256) bounded it: six 1.9M-character documents were all kept.
                Assert.True(DocModel.CachedChars <= CacheBudget.MaxChars, $"{DocModel.CachedChars:N0} characters");
                Assert.True(DocModel.IsCached(id)); // the document being edited keeps its model
            }
        }
        finally { foreach (var id in ids) DocModel.Forget(id); }
    }

    [Fact]
    public void Pg_family_documents_stay_within_their_character_budget()
    {
        var ids = new List<string>();
        try
        {
            for (var i = 0; i < 6; i++)
            {
                var id = "budget-" + Unique();
                ids.Add(id);
                PgCompletion.PgDocument.Get(LargeComment(), id);
                Assert.True(PgCompletion.PgDocument.CachedChars <= CacheBudget.MaxChars, $"{PgCompletion.PgDocument.CachedChars:N0} characters");
                Assert.True(PgCompletion.PgDocument.IsCached(id));
            }
        }
        finally { foreach (var id in ids) PgCompletion.DocumentCaches.Forget(id); }
    }

    sealed record ScanResult(int N);

    [Fact]
    public void Pg_family_document_scans_stay_within_their_character_budget()
    {
        var text = LargeComment();
        var keys = new List<string>();
        try
        {
            for (var i = 0; i < 6; i++)
            {
                var key = "scan|budget-" + Unique();
                keys.Add(key);
                // A new string per document, as each request's text is.
                PgCompletion.DocumentScan<ScanResult>.Get(key, new string(text.AsSpan()), _ => new ScanResult(i));
                Assert.True(PgCompletion.DocumentScan<ScanResult>.CachedChars <= CacheBudget.MaxChars);
            }
        }
        finally { foreach (var k in keys) PgCompletion.DocumentCaches.Forget(k[(k.IndexOf('|') + 1)..]); }
    }

    [Fact]
    public void The_budget_drops_the_largest_other_entries_first_and_keeps_the_current_one()
    {
        var cache = new ConcurrentDictionary<string, int>(StringComparer.Ordinal) { ["a"] = 50, ["b"] = 30, ["c"] = 10, ["now"] = 200 };
        CacheBudget.Trim(cache, "now", v => v, maxChars: 240);
        Assert.Equal(new[] { "b", "c", "now" }, cache.Keys.Order());
    }

    // ------------------------------------------------------------------------------------------------ N-S3: forget while running

    /// <summary>A T-SQL dialect whose diagnostics and folding wait on a gate, counting forgets.</summary>
    sealed class GatedLanguage : IDialectService
    {
        readonly TSqlLanguageService _inner = new();
        public readonly SemaphoreSlim Entered = new(0);
        public readonly ManualResetEventSlim Release = new(false);
        public readonly ConcurrentQueue<string> Forgotten = new();

        void Wait()
        {
            Entered.Release();
            Release.Wait(TimeSpan.FromSeconds(10));
        }

        public Classification Classify(string text) => _inner.Classify(text);
        public CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct) => [];
        public Diagnostic[] Diagnostics(DiagnosticsParams p) { Wait(); return []; }
        public FormatResult Format(FormatParams p) => _inner.Format(p);
        public SignatureHelp Signature(SignatureParams p, ISchemaSource schema, CancellationToken ct) => _inner.Signature(p, schema, ct);
        public FoldingRange[] Folding(FoldingParams p) { Wait(); return []; }
        public Redaction RedactSecrets(string text) => _inner.RedactSecrets(text);
        public void Forget(string docId) => Forgotten.Enqueue(docId);
        public void ReadEffect(string batchText, BatchEffect effect) { }
    }

    [Theory]
    [InlineData("diagnostics")]
    [InlineData("folding")]
    public async Task A_document_forgotten_while_its_diagnostics_or_folding_ran_is_forgotten_again_at_its_end(string kind)
    {
        var language = new GatedLanguage();
        var service = new LanguageService(new ProviderRegistry([new FakeDbProvider().As(Engine.Mssql, language)]), new FakeSchema(null));
        var id = "closing-" + Unique();
        var request = kind == "diagnostics"
            ? (Task)service.DiagnosticsAsync(new DiagnosticsParams { DocId = id, Text = "SELECT 1", Dialect = Dialect.Tsql })
            : service.FoldingAsync(new FoldingParams { DocId = id, Text = "SELECT 1", Dialect = Dialect.Tsql });
        Assert.True(await language.Entered.WaitAsync(TimeSpan.FromSeconds(10)));

        service.Forget(id); // the tab closes while the request still runs
        Assert.Single(language.Forgotten);
        language.Release.Set();
        await request.WaitAsync(TimeSpan.FromSeconds(10));

        // Before: whatever the request cached after the forget stayed (only completion and signature help forgot again).
        Assert.Equal(new[] { id, id }, language.Forgotten);
        // The mark is gone: a later request of a reused id does not forget it.
        await service.DiagnosticsAsync(new DiagnosticsParams { DocId = id, Text = "SELECT 1", Dialect = Dialect.Tsql }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, language.Forgotten.Count);
    }

    [Fact]
    public async Task A_forget_with_nothing_running_forgets_once()
    {
        var language = new GatedLanguage();
        language.Release.Set();
        var service = new LanguageService(new ProviderRegistry([new FakeDbProvider().As(Engine.Mssql, language)]), new FakeSchema(null));
        var id = "done-" + Unique();
        await service.DiagnosticsAsync(new DiagnosticsParams { DocId = id, Text = "SELECT 1", Dialect = Dialect.Tsql }).WaitAsync(TimeSpan.FromSeconds(10));
        service.Forget(id);
        await service.FoldingAsync(new FoldingParams { DocId = id, Text = "SELECT 1", Dialect = Dialect.Tsql }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { id }, language.Forgotten);
    }

    // ------------------------------------------------------------------------------------------------ H3: warm-up

    /// <summary>Counts what the warm-up calls on one engine.</summary>
    sealed class CountingLanguage : IDialectService
    {
        readonly TSqlLanguageService _inner = new();
        public int Classified;
        public readonly ConcurrentQueue<string> Forgotten = new();
        public readonly ConcurrentQueue<string> Completed = new();
        public readonly ConcurrentQueue<string> Texts = new();

        public Classification Classify(string text) { Interlocked.Increment(ref Classified); Texts.Enqueue(text); return _inner.Classify(text); }
        public CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct) { Completed.Enqueue(p.DocId); Texts.Enqueue(p.Text); return []; }
        public Diagnostic[] Diagnostics(DiagnosticsParams p) => [];
        public FormatResult Format(FormatParams p) => _inner.Format(p);
        public SignatureHelp Signature(SignatureParams p, ISchemaSource schema, CancellationToken ct) => _inner.Signature(p, schema, ct);
        public FoldingRange[] Folding(FoldingParams p) => [];
        public Redaction RedactSecrets(string text) => _inner.RedactSecrets(text);
        public void Forget(string docId) => Forgotten.Enqueue(docId);
        public void ReadEffect(string batchText, BatchEffect effect) { }
    }

    [Fact]
    public async Task Opening_a_session_warms_only_its_engine_once_and_forgets_the_warmup_document()
    {
        var mssql = new CountingLanguage();
        var pg = new CountingLanguage();
        await using var host = new TestHost(new FakeDbProvider().As(Engine.Mssql, mssql), new FakeDbProvider().As(Engine.Pg, pg));
        var profile = await host.Rpc.ProfileSave(new Profile { Id = "", Name = "pg", Engine = Engine.Pg, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        await host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = profile.Id, Secret = "x" });
        await host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = profile.Id, Secret = "x" });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!pg.Forgotten.Contains(LanguageWarmup.DocId) && DateTime.UtcNow < deadline) await Task.Delay(20);

        Assert.Equal(1, pg.Classified);
        Assert.Equal(new[] { LanguageWarmup.DocId }, pg.Completed);
        // Before: it was never forgotten, and the first session warmed every engine of the build.
        Assert.Contains(LanguageWarmup.DocId, pg.Forgotten);
        Assert.Equal(0, mssql.Classified);
        Assert.Empty(mssql.Completed);
    }

    [Fact]
    public async Task The_warmup_runs_once_per_engine_even_when_sessions_open_together()
    {
        var language = new CountingLanguage();
        var provider = new FakeDbProvider().As(Engine.Sqlite, language);
        var warmup = new LanguageWarmup(new FakeSchema(null));
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() => warmup.Request(provider), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default)).ToArray();
        var started = await Task.WhenAll(tasks);
        await Task.WhenAll(started).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(started.Distinct()); // every caller got the same warm-up
        Assert.Equal(1, language.Classified);
        Assert.Equal(new[] { Engine.Sqlite }, warmup.Started);
        Assert.Equal(new[] { LanguageWarmup.DocId }, language.Forgotten);
    }

    /// <summary>
    /// Phase D8: each dialect is warmed with a text that it can read, or the warm-up would warm only the error path. CQL has
    /// neither CTEs nor joins, so the shared text is not CQL.
    /// </summary>
    [Fact]
    public void The_warmup_text_of_CQL_is_CQL()
    {
        var language = new Querithm.Intelligence.Cassandra.CassandraLanguageService();
        var (text, offset) = LanguageWarmup.TextFor(Dialect.Cql);
        var read = language.Classify(text);
        Assert.Null(read.Refusal);
        Assert.Single(read.Batches);
        Assert.Contains(language.Complete(new CompleteParams { DocId = "d", Text = text, Offset = offset }, new FakeSchema(null), default), i => i.Kind == CompletionKind.Func);
        foreach (var other in Enum.GetValues<Dialect>().Where(d => d != Dialect.Cql)) Assert.StartsWith("WITH c AS", LanguageWarmup.TextFor(other).Text);
    }

    /// <summary>
    /// Phase D9: an engine of commands is never handed SQL of Querithm's own. A made-up value of the trait on the fake provider:
    /// no engine has it yet.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_warmup_hands_an_engine_of_commands_no_SQL(bool commandLines)
    {
        var language = new CountingLanguage();
        var provider = new FakeDbProvider().As(Engine.Pg, language);
        provider.Traits = provider.Traits with { CommandLines = commandLines };
        await new LanguageWarmup(new FakeSchema(null)).Request(provider).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { LanguageWarmup.DocId }, language.Completed); // warmed all the same
        Assert.Equal(new[] { LanguageWarmup.DocId }, language.Forgotten);
        Assert.Equal(2, language.Texts.Count);
        Assert.All(language.Texts, t => Assert.Equal(commandLines, t.Length == 0));
    }

    [Fact]
    public void No_engine_of_today_speaks_commands()
    {
        var dir = Directory.CreateTempSubdirectory("qwarm-traits-").FullName;
        try
        {
            var providers = EngineSetup.Providers(dir).ToArray();
            Assert.Equal(Enum.GetValues<Engine>().Order(), providers.Select(p => p.Engine).Order());
            Assert.All(providers, p => Assert.False(p.Traits.CommandLines, p.Traits.Name));
        }
        finally { TestFolder.Delete(dir); }
    }
}
