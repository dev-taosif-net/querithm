using System.Diagnostics;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Tests;

/// <summary>
/// Code audit 2026-11-25 (M6): a document read cold slower than the tier-2 deadline was never cached — every request read
/// it from the start and was cancelled at its deadline (a 16 MB document needs 2.1–8.8 s, the deadline is 3 s). Here
/// each request has a 100 ms deadline on a document whose cold read takes longer: before, none ever answered; now the
/// document is read once in the background and a later request answers from it.
/// <para>
/// Not Cassandra: CQL has no document that is read before a request can be answered. Its first request reads the text above the
/// cursor itself, and the next ones go on from where a request ended (CqlHead); IncrementalDocumentTests holds both to the same budget.
/// </para>
/// </summary>
[Collection("timing")]
public class LargeDocumentBuildTests(Xunit.Abstractions.ITestOutputHelper output)
{
    static SnapColumn C(string name) => new() { Name = name, Type = "integer" };

    static SchemaSnapshot Shop(string engine)
    {
        string N(string s) => engine == "oracle" ? s.ToUpperInvariant() : s;
        var schema = engine switch { "pg" or "cockroach" => "public", "mysql" or "clickhouse" => "shop", "oracle" => "APP", "sqlite" or "duckdb" => "main", _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here") };
        return new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [new SnapObject { Id = 1, Schema = schema, Name = N("orders"), Kind = ObjectKind.Table, Columns = [C(N("id")), C(N("status"))] }],
        };
    }

    static IDialectService Service(string engine) => engine switch
    {
        "pg" => new PgLanguageService(), "mysql" => new MySqlLanguageService(), "oracle" => new OracleLanguageService(),
        "sqlite" => new SqliteLanguageService(), "clickhouse" => new ClickHouseLanguageService(), "cockroach" => new CockroachDbLanguageService(),
        "duckdb" => new DuckDbLanguageService(),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "pg" => Dialect.Pg, "mysql" => Dialect.MySql, "oracle" => Dialect.Oracle, "sqlite" => Dialect.Sqlite, "clickhouse" => Dialect.ClickHouse,
        "cockroach" => Dialect.CockroachDb, "duckdb" => Dialect.DuckDb,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    [Theory]
    [InlineData("pg")]
    [InlineData("mysql")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("clickhouse")]
    [InlineData("cockroach")]
    public void A_document_read_slower_than_the_deadline_is_read_once_and_then_answers(string engine)
    {
        var sb = new StringBuilder(BackgroundBuild.MinChars + 200);
        for (var i = 0; sb.Length < BackgroundBuild.MinChars + 100; i++)
            sb.Append("SELECT o.id, o.status FROM orders o WHERE o.id > ").Append(i).Append(";\n");
        sb.Append("SELECT o.");
        var offset = sb.Length;
        var text = sb.Append(" FROM orders o").ToString();
        var request = new CompleteParams
        {
            DocId = "large-" + Guid.NewGuid(), Text = text, Offset = offset, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop",
            Schema = engine == "oracle" ? "APP" : null,
        };
        var svc = Service(engine);
        var schema = new FakeSchema(Shop(engine), "shop");
        var sw = Stopwatch.StartNew();
        CompletionItem[]? items = null;
        var attempts = 0;
        while (items == null && sw.Elapsed < TimeSpan.FromSeconds(60))
        {
            attempts++;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            try { items = svc.Complete(request, schema, deadline.Token); }
            catch (OperationCanceledException) { Thread.Sleep(50); }
        }
        output.WriteLine($"{engine}: answered after {sw.ElapsedMilliseconds} ms, {attempts} request(s)");
        Assert.NotNull(items);
        Assert.Contains(items, i => i.Label.Equals("status", StringComparison.OrdinalIgnoreCase));
        svc.Forget(request.DocId);
        Assert.False(DocumentCaches.Holds(request.DocId));
    }

    static PgCompletionRules Rules(string engine) => engine switch
    {
        "pg" => PgCompletionRules.Postgres,
        "mysql" => MySqlCompletion.RulesFor(MySqlLexMode.Default, "shop"),
        "oracle" => OracleCompletion.RulesFor("APP"),
        "sqlite" => SqliteCompletion.Rules,
        "clickhouse" => ClickHouseLanguageService.RulesFor("shop"),
        "cockroach" => PgCompletionRules.Cockroach,
        "duckdb" => DuckDbLanguageService.RulesFor("main"),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    /// <summary>
    /// The script's table changes are a whole-document scan, read with the long document in the background. Before (dev CI
    /// run 48219890129, and locally alone), only the tokens and statements were: the first request that resolved a column
    /// scanned the whole 2 MB script for CREATE / ALTER / DROP TABLE (MySQL, Oracle, SQLite and DuckDB also built every
    /// statement's leading tokens to tell a routine apart, since then only a CREATE statement's), the scan ran past the
    /// request's deadline and was cancelled before it was kept, and every next request started it again: no answer, ever
    /// (PostgreSQL skips the routine check, so it stayed under the deadline). Shown without a clock: a request already cancelled still gets the changes.
    /// </summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("mysql")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    [InlineData("clickhouse")]
    [InlineData("cockroach")]
    public void A_long_documents_table_changes_are_read_with_it_in_the_background(string engine)
    {
        var rules = Rules(engine);
        var sb = new StringBuilder(BackgroundBuild.MinChars + 200);
        sb.Append("CREATE TABLE made (id INT, note INT);\n");
        for (var i = 0; sb.Length < BackgroundBuild.MinChars + 100; i++) sb.Append("SELECT o.id FROM orders o WHERE o.id > ").Append(i).Append(";\n");
        var text = sb.ToString();
        var docId = "tables-" + Guid.NewGuid();
        PgDocument doc;
        using (PgCompletionRules.Use(rules)) doc = PgDocument.Get(text, docId); // the background read, waited for
        try
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            List<ScriptTable> made;
            using (Tier2Cancellation.Use(cancelled.Token)) made = doc.ScriptTablesNamed(engine == "oracle" ? "MADE" : "made");
            var table = Assert.Single(made);
            Assert.Equal(TableChange.Create, table.Change);
        }
        finally { PgDocument.Forget(docId); }
    }

    /// <summary>
    /// Second round: the read checked that it was still current, then stored; a forget between the two left the forgotten
    /// document cached. The store is undone now when the read is no longer current after it.
    /// </summary>
    [Fact]
    public void A_forget_that_lands_during_the_store_undoes_it()
    {
        var docId = "race-" + Guid.NewGuid();
        var stored = 0;
        var undone = 0;
        var value = BackgroundBuild.Run("doc:test|" + docId, "text", () => "value",
            store: _ => { stored++; BackgroundBuild.Forget(docId); }, // the forget runs right after the store
            unstore: _ => undone++);
        Assert.Equal("value", value);
        Assert.Equal(1, stored);
        Assert.Equal(1, undone);
        // Without a forget nothing is undone.
        BackgroundBuild.Run("doc:test|" + docId + "b", "text", () => "value", store: _ => stored++, unstore: _ => undone++);
        Assert.Equal(1, undone);
    }

    /// <summary>
    /// Second round: Oracle's schema-switch scan and its document were read in the background on two pool threads, and
    /// each lexed the whole text. The scan's lex is shared with the document build now.
    /// </summary>
    [Fact]
    public void A_long_oracle_document_is_lexed_once()
    {
        var sb = new StringBuilder("ALTER SESSION SET CURRENT_SCHEMA = APP;\n");
        for (var i = 0; sb.Length < BackgroundBuild.MinChars + 100; i++) sb.Append("SELECT o.id FROM orders o WHERE o.id > ").Append(i).Append(";\n");
        sb.Append("SELECT o.");
        var offset = sb.Length;
        var text = sb.Append(" FROM orders o").ToString();
        var request = new CompleteParams { DocId = "lex-" + Guid.NewGuid(), Text = text, Offset = offset, Dialect = Dialect.Oracle, ProfileId = "p", Database = "shop", Schema = "APP" };
        var before = OracleCompletion.LargeLexes;
        var items = new OracleLanguageService().Complete(request, new FakeSchema(Shop("oracle"), "shop"), CancellationToken.None);
        Assert.Contains(items, i => i.Label == "STATUS");
        Assert.Equal(1, OracleCompletion.LargeLexes - before);
        new OracleLanguageService().Forget(request.DocId);
    }

    /// <summary>lang.forget ends a background read: it neither runs on nor stores the document after the forget.</summary>
    [Fact]
    public void Forget_ends_a_background_read()
    {
        var text = string.Concat(Enumerable.Repeat("SELECT o.id FROM orders o WHERE o.id > 1;\n", BackgroundBuild.MinChars / 40 + 10)) + "SELECT o.";
        var svc = new DuckDbLanguageService();
        var docId = "large-forget-" + Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(1));
        try { svc.Complete(new CompleteParams { DocId = docId, Text = text, Offset = text.Length, Dialect = Dialect.DuckDb, ProfileId = "p", Database = "shop" }, new FakeSchema(Shop("duckdb"), "shop"), deadline.Token); }
        catch (OperationCanceledException) { /* expected: the read goes on in the background */ }
        svc.Forget(docId);
        var sw = Stopwatch.StartNew();
        while (BackgroundBuild.Count > 0 && sw.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(20);
        Assert.False(DocumentCaches.Holds(docId));
    }
}
