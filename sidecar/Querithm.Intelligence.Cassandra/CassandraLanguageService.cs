using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// CQL dialect intelligence (Phase D8), on <see cref="CqlTokenizer"/> tokens — never regex over query text. CQL has one table
/// per statement and no aliases, joins or subqueries, so it does not use PostgreSQL's scope engine: a statement is read flat
/// (<see cref="CqlStatement"/>). There is no CQL parser in the sidecar, so diagnostics stay empty and the server reports
/// syntax errors when a statement runs.
/// <para>
/// No member here names a <see cref="Dialect"/>: the provider that returns this service from <see cref="IDbProvider.Language"/>
/// ties it to its dialect.
/// </para>
/// </summary>
public sealed class CassandraLanguageService : IDialectService
{
    public Classification Classify(string text) => CqlClassifier.Classify(text);

    public void ReadEffect(string batchText, BatchEffect effect) => CqlClassifier.ReadEffect(batchText, effect);

    public Redaction RedactSecrets(string text) => CqlRedaction.Apply(text);

    /// <inheritdoc cref="CqlRedaction.MayCarrySecret"/>
    public static bool MayCarrySecret(string text, params IEnumerable<string?> values) => CqlRedaction.MayCarrySecret(text, values);

    /// <summary>How many statements a text holds, those of a batch one by one.</summary>
    public static int CountStatements(string text) => CqlScript.Split(CqlTokenizer.Tokenize(text)).Sum(part => CqlScript.Statements(part).Count);

    public CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cancel = Tier2Cancellation.Use(ct);
        return CqlCompletion.Complete(p, schema, ct);
    }

    public SignatureHelp Signature(SignatureParams p, ISchemaSource schema, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cancel = Tier2Cancellation.Use(ct);
        return CqlCompletion.Signature(p, schema, ct);
    }

    public CheckResult Check(CheckParams p, ISchemaSource schema, CancellationToken ct) => CqlChecks.Check(p, schema, ct);

    public Diagnostic[] Diagnostics(DiagnosticsParams p) => [];

    /// <summary>The webview formats CQL itself (S6); the sidecar gives the text back unchanged.</summary>
    public FormatResult Format(FormatParams p) => new() { Text = p.Text };

    /// <summary>One region per request that takes more than one line: a statement, or a whole batch.</summary>
    public FoldingRange[] Folding(FoldingParams p) =>
        CqlScript.Split(CqlTokenizer.Tokenize(p.Text)).Where(part => EndLine(part) > part.Code[0].Line)
            .Select(part => new FoldingRange { StartLine = part.Code[0].Line, EndLine = EndLine(part) }).ToArray();

    /// <summary>The line the last token ends on (a function's $$ body runs over many).</summary>
    internal static int EndLine(CqlPart part) => part.Code[^1].Line + part.Code[^1].Text.AsSpan().Count('\n');

    /// <summary>
    /// One SELECT and nothing else. It always only reads: CQL has no SELECT … INTO and no locking clause, and a user
    /// function gets values, never a session it could write with.
    /// </summary>
    public bool IsPlainQuery(string batchText, SchemaSnapshot? schema)
    {
        var errors = new List<CqlLexError>();
        return CqlScript.Split(CqlTokenizer.Tokenize(batchText, errors)) is [{ Batch: false } only] && errors.Count == 0 && only.Code[0].Is("SELECT");
    }

    public void Forget(string docId)
    {
        DocumentCaches.Forget(docId); // the live checks' answers
        CqlHead.Forget(docId);
        CqlOutline.Forget(docId);
    }
}
