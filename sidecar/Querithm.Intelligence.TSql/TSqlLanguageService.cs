using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// Tier-2 T-SQL intelligence on ScriptDom (§9). One parse per document version, shared by every lang.* call. Every
/// call that parses or walks a tree runs on a deep stack (<see cref="DeepStack"/>): ScriptDom recurses, and a long OR or
/// UNION ALL chain overflowed a thread-pool thread's stack and ended the sidecar.
/// </summary>
public sealed class TSqlLanguageService : IDialectService
{
    public Classification Classify(string text) => DeepStack.Run(() => Classifier.Classify(TSqlParsing.Parse(text)));

    public Redaction RedactSecrets(string text) => TSqlRedaction.Redact(text);

    /// <summary>
    /// SQL Server views and functions cannot write, so <paramref name="schema"/> is not needed. Parsed uncached: the check
    /// runs once, at a row limit, and must not push an open document's tree out of the parses by text (two slots).
    /// </summary>
    public bool IsPlainQuery(string batchText, SchemaSnapshot? schema) =>
        batchText.Length <= PlainQuery.MaxText && DeepStack.Run(() => PlainQuery.Is(TSqlParsing.ParseUncached(batchText)));

    public void ReadEffect(string batchText, BatchEffect effect) => DeepStack.Run(() =>
    {
        TSqlBatchEffect.Read(TSqlParsing.ParseUncached(batchText), effect);
        return true;
    });

    public void Forget(string docId)
    {
        TSqlParsing.Forget(docId);
        var gone = Completion.DocModel.Forget(docId);
        ChunkedDiagnostics.Forget(docId);
        Querithm.Intelligence.Checks.CheckCache.Forget(docId);
        // The statement parses completion cached are shared by every document: they go with the last one; before that,
        // the closed document's own (those no open document holds) go now, the rest once stale.
        var last = Completion.DocModel.CachedDocuments == 0;
        if (!last && gone != null) Completion.StatementParser.ReleaseDocument(gone, Completion.DocModel.Cached);
        Completion.StatementParser.Release(lastDocument: last);
        // P4: and so do the parses by text alone, once no document holds a parse either.
        if (last) TSqlParsing.ReleaseUnheld();
    }

    /// <summary>
    /// A large text's chunks parse on their own deep stacks (one per worker), so the chunked path runs outside one: a
    /// deep thread held only to wait for the workers would reserve another 256 MiB for nothing (review 2026-11-26).
    /// </summary>
    public Diagnostic[] Diagnostics(DiagnosticsParams p) => ChunkedDiagnostics.TryDiagnose(p.Text, p.DocId) ?? DeepStack.Run(() =>
    {
        var parsed = TSqlParsing.Parse(p.Text, p.DocId);
        return parsed.Errors.Select(e =>
        {
            var len = TokenLengthAt(parsed, e.Offset);
            return new Diagnostic
            {
                Line = e.Line, Column = e.Column, EndLine = e.Line, EndColumn = e.Column + Math.Max(1, len), Message = e.Message, Severity = Severity.Error,
            };
        }).ToArray();
    });

    static int TokenLengthAt(ParsedScript parsed, int offset)
    {
        foreach (var t in parsed.Tokens)
            if (t.Offset == offset) return t.Text?.Split('\n')[0].Length ?? 1;
        return 1;
    }

    public CheckResult Check(CheckParams p, ISchemaSource schema, CancellationToken ct) => DeepStack.Run(() => Checks.TSqlChecks.Check(p, schema, ct));

    public FormatResult Format(FormatParams p) => DeepStack.Run(() => Formatting.Format(p.Text, p.Options));

    /// <summary>
    /// Folding needs the whole tree. A large text (diagnosed in chunks, never parsed whole otherwise) is not cached for its
    /// document (memory audit 2026-11-27 N-S4: its tree stayed resident beside the chunk cache until the LRU reached it):
    /// it joins the docId-less parses, at most <see cref="TSqlParsing.MaxLooseTexts"/> trees, so running the same text
    /// reuses it. The ranges are the same either way.
    /// </summary>
    public FoldingRange[] Folding(FoldingParams p) => DeepStack.Run(() => TSql.Folding.Ranges(
        p.Text.Length >= ChunkedDiagnostics.MinLength ? TSqlParsing.ParseTransient(p.Text, p.DocId) : TSqlParsing.Parse(p.Text, p.DocId)));

    public CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct) => DeepStack.Run(() => Completion.TSqlCompletion.Complete(p, schema, ct));

    public SignatureHelp Signature(SignatureParams p, ISchemaSource schema, CancellationToken ct) => Completion.TSqlSignature.Help(p, schema, ct);
}
