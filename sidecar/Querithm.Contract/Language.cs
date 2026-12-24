namespace Querithm.Contract;

public enum CompletionKind
{
    Keyword, Table, View, Column, Proc, Func, Variable, Parameter, Schema, Database, Alias, Cte,
    Snippet, Type, TempTable, Cursor,
    /// <summary>A synonym of a table or view (SQL Server, Oracle): its own icon, the target's columns.</summary>
    Synonym,
    /// <summary>A table-valued (set-returning) function used as a row source.</summary>
    TableFunction,
    /// <summary>A sequence (NEXT VALUE FOR, nextval, DROP SEQUENCE).</summary>
    Sequence,
    /// <summary>An index of a table (DROP INDEX, index hints).</summary>
    Index,
    /// <summary>A named constraint of a table (DROP CONSTRAINT).</summary>
    Constraint,
    /// <summary>An Oracle package (DROP / ALTER PACKAGE).</summary>
    Package,
}

public sealed record CompleteParams
{
    public required string DocId { get; init; }
    public required string Text { get; init; }
    /// <summary>UTF-16 offset of the cursor.</summary>
    public int Offset { get; init; }
    public Dialect Dialect { get; init; }
    public string? ProfileId { get; init; }
    public string? Database { get; init; }
    /// <summary>Phase D0d: the tab's session, so completion sees its in-memory database or temporary tables.</summary>
    public string? SessionId { get; init; }
    /// <summary>
    /// Phase D4 S09: the schema unqualified names resolve to before any <c>ALTER SESSION SET CURRENT_SCHEMA</c> in the text
    /// (Oracle: the signed-in user's schema, in dictionary spelling); null for the other engines. Only compared with names.
    /// </summary>
    public string? Schema { get; init; }
}

/// <summary>lang.usage.record: completion items the user accepted (lower-case names), for ranking.</summary>
public sealed record UsageRecordParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    public required string[] Items { get; init; }
}

/// <summary>lang.usage.list: what was accepted in a database, most recent first.</summary>
public sealed record UsageListParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
}

public sealed record CompletionUsage
{
    public required string Item { get; init; }
    public long Uses { get; init; }
    /// <summary>Unix milliseconds.</summary>
    public long LastUsedAt { get; init; }
    /// <summary>
    /// The ranking weight at <see cref="LastUsedAt"/>: each use halved the previous one per two weeks since it, then added
    /// 1. The webview decays it further up to the moment it ranks.
    /// </summary>
    public double Score { get; init; }
}

public sealed record CompletionItem
{
    public required string Label { get; init; }
    public CompletionKind Kind { get; init; }
    public string? Detail { get; init; }
    public string? InsertText { get; init; }
    public bool IsSnippet { get; init; }
    public string? SortText { get; init; }
    public string? Documentation { get; init; }
    /// <summary>
    /// A primary-key column of a snapshot table: true, else left out (null). The webview lists key columns first, as tier 1
    /// does, for a column only tier 2 offers too (a table the snapshot does not hold yet, §9).
    /// </summary>
    public bool? Pk { get; init; }
    /// <summary>
    /// A column of a query around the one the cursor is in: true, else left out (null). It ranks below the columns of that
    /// query's own FROM, as in tier 1 (completion Phase 2 C5).
    /// </summary>
    public bool? Outer { get; init; }
}

/// <summary>
/// M12: the webview disposed a document (a closed tab, a deleted notebook cell); every engine drops what it cached for
/// that docId (a document can change dialect, so all of them).
/// </summary>
public sealed record LangForgetParams
{
    public required string DocId { get; init; }
}

public sealed record DiagnosticsParams
{
    public required string DocId { get; init; }
    public required string Text { get; init; }
    public Dialect Dialect { get; init; }
}

public sealed record Diagnostic
{
    /// <summary>1-based.</summary>
    public int Line { get; init; }
    public int Column { get; init; }
    public int EndLine { get; init; }
    public int EndColumn { get; init; }
    public required string Message { get; init; }
    public Severity Severity { get; init; }
    /// <summary>What the message is about (<see cref="CheckCodes"/>); null for a syntax error.</summary>
    public string? Code { get; init; }
    /// <summary>Changes that would settle it, the likeliest first; null when there is none.</summary>
    public QuickFix[]? Fixes { get; init; }
    /// <summary>It is in the statement the cursor is in (<see cref="CheckParams.Offset"/>), which may still be being typed: true, else left out.</summary>
    public bool? AtCursor { get; init; }
}

/// <summary>One change offered for a <see cref="Diagnostic"/>: its edits are offsets in the text the request sent.</summary>
public sealed record QuickFix
{
    public required string Title { get; init; }
    public required TextEdit[] Edits { get; init; }
}

/// <summary>The stable codes of <c>lang.check</c>.</summary>
public static class CheckCodes
{
    public const string UnknownTable = "unknown-table";
    public const string UnknownColumn = "unknown-column";
    public const string UnknownAlias = "unknown-alias";
    public const string AmbiguousColumn = "ambiguous-column";
    public const string QualifiedSetTarget = "qualified-set-target";
    public const string NotGrouped = "not-grouped";
    public const string MissingJoin = "missing-join";
    /// <summary>CQL: a WHERE that leaves out part of the partition key where nothing else finds the rows.</summary>
    public const string PartialPartitionKey = "partial-partition-key";
    /// <summary>CQL: an ORDER BY on a column the rows are not kept in order of.</summary>
    public const string OrderByColumn = "order-by-column";
    /// <summary>CQL: a SET of a column of the primary key.</summary>
    public const string KeyColumnSet = "key-column-set";
}

/// <summary>
/// lang.check (completion Phase 2 slice 5): the names of a document compared with the cached schema. CPU work on the
/// snapshot the sidecar holds: it never asks a server and never starts a load.
/// </summary>
public sealed record CheckParams
{
    public required string DocId { get; init; }
    public required string Text { get; init; }
    public Dialect Dialect { get; init; }
    public string? ProfileId { get; init; }
    public string? Database { get; init; }
    /// <summary>The tab's session (see <see cref="CompleteParams.SessionId"/>).</summary>
    public string? SessionId { get; init; }
    /// <summary>See <see cref="CompleteParams.Schema"/>.</summary>
    public string? Schema { get; init; }
    /// <summary>UTF-16 offset of the cursor; null when the editor has none.</summary>
    public int? Offset { get; init; }
    /// <summary>UTF-16 offsets of the part to check; the rest is read for what it does to names. A long document is checked around them (<see cref="CheckResult.From"/>).</summary>
    public int? From { get; init; }
    public int? To { get; init; }
}

public sealed record CheckResult
{
    /// <summary>False: the schema is not here, is being read, or is known to have changed, so nothing was checked.</summary>
    public bool Ready { get; init; }
    public required Diagnostic[] Diagnostics { get; init; }
    /// <summary>The part of the text that was checked (UTF-16 offsets): all of it, unless it is long.</summary>
    public int From { get; init; }
    public int To { get; init; }
}

public enum KeywordCase { Upper, Lower, Preserve }

public sealed record FormatOptions
{
    public KeywordCase KeywordCase { get; init; }
    public int? IndentSize { get; init; }
    public bool LeadingCommas { get; init; }
    public bool? NewlineBeforeJoin { get; init; }
}

public sealed record FormatParams
{
    public required string Text { get; init; }
    public Dialect Dialect { get; init; }
    public FormatOptions? Options { get; init; }
}

public sealed record FormatResult
{
    public required string Text { get; init; }
    public string? Error { get; init; }
}

public sealed record SignatureParams
{
    public required string DocId { get; init; }
    public required string Text { get; init; }
    public int Offset { get; init; }
    public Dialect Dialect { get; init; }
    public string? ProfileId { get; init; }
    public string? Database { get; init; }
    /// <summary>Phase D0d: the tab's session (see <see cref="CompleteParams.SessionId"/>).</summary>
    public string? SessionId { get; init; }
    /// <summary>Phase D4 S09: see <see cref="CompleteParams.Schema"/>.</summary>
    public string? Schema { get; init; }
}

public sealed record ParameterInfo
{
    public required string Label { get; init; }
    public string? Documentation { get; init; }
}

public sealed record SignatureInfo
{
    public required string Label { get; init; }
    public string? Documentation { get; init; }
    public required ParameterInfo[] Parameters { get; init; }
}

public sealed record SignatureHelp
{
    public required SignatureInfo[] Signatures { get; init; }
    public int ActiveSignature { get; init; }
    public int ActiveParameter { get; init; }
}

public sealed record FoldingParams
{
    public required string DocId { get; init; }
    public required string Text { get; init; }
    public Dialect Dialect { get; init; }
}

public sealed record FoldingRange
{
    /// <summary>1-based.</summary>
    public int StartLine { get; init; }
    public int EndLine { get; init; }
    public string? Kind { get; init; }
}

public sealed record ClassifyParams
{
    public required string Text { get; init; }
    public Dialect Dialect { get; init; }
}

public sealed record BatchInfo
{
    public int Index { get; init; }
    /// <summary>1-based line of the batch's first character.</summary>
    public int StartLine { get; init; }
    public int EndLine { get; init; }
    public int StartOffset { get; init; }
    public int Length { get; init; }
    /// <summary>GO n repeat count.</summary>
    public int RepeatCount { get; init; } = 1;
}

public sealed record Classification
{
    public required DestructiveFinding[] Destructive { get; init; }
    public bool HasDdl { get; init; }
    public bool BeginsTransaction { get; init; }
    public bool EndsTransaction { get; init; }
    public string? UseDatabase { get; init; }
    public required BatchInfo[] Batches { get; init; }
    public required Diagnostic[] ParseErrors { get; init; }
    /// <summary>
    /// Phase D0c/D1: a statement the engine's file policy refuses outright (ATTACH, VACUUM INTO, extension loading, a
    /// filesystem-changing pragma). A hard error, never a confirmable guard: <c>confirmedDestructive</c> does not bypass it.
    /// </summary>
    public string? Refusal { get; init; }
    /// <summary>
    /// Phase D4: client commands that turn server output on or off (Oracle <c>SET SERVEROUTPUT ON|OFF</c>), in script
    /// order; each applies before batch <see cref="ServerOutputToggle.BeforeBatch"/> (= the batch count: after the last).
    /// </summary>
    public ServerOutputToggle[]? ServerOutput { get; init; }
}

public sealed record ServerOutputToggle
{
    public int BeforeBatch { get; init; }
    public bool On { get; init; }
}
