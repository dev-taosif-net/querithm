using System.Data.Common;

namespace Querithm.Contract.Providers;

/// <summary>Cached schema for (profile, database), read by tier-2 intelligence. Never hits a server.</summary>
public interface ISchemaSource
{
    SchemaSnapshot? Get(string? profileId, string? database);
    IReadOnlyList<string> Databases(string? profileId);

    /// <summary>
    /// The session ran something that may have given it names no snapshot lists: a temporary table, an attached file, another
    /// search path, a routine (lang.check then says nothing about unqualified table names).
    /// </summary>
    bool SessionMayDiffer => false;
}

/// <summary>Dialect intelligence: AST/token based, never regex over query text (§15 rule 6).</summary>
public interface IDialectService
{
    Classification Classify(string text);

    /// <summary>
    /// Tier-2 completion. CPU work only (no I/O), but it can grow with the script: <paramref name="ct"/> fires when a
    /// newer request for the same document arrives or the request's deadline passes (§9), and the engine then throws
    /// <see cref="OperationCanceledException"/> at its next check instead of finishing an answer nobody reads.
    /// </summary>
    CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct);
    Diagnostic[] Diagnostics(DiagnosticsParams p);

    /// <summary>
    /// lang.check: the document's names against the cached schema. Nothing is reported that the snapshot does not prove, so
    /// an unread or changing one answers <see cref="CheckResult.Ready"/> = false. <paramref name="ct"/> as for <see cref="Complete"/>.
    /// </summary>
    CheckResult Check(CheckParams p, ISchemaSource schema, CancellationToken ct) => new() { Ready = false, Diagnostics = [] };
    FormatResult Format(FormatParams p);

    /// <summary>Signature help; <paramref name="ct"/> as for <see cref="Complete"/>.</summary>
    SignatureHelp Signature(SignatureParams p, ISchemaSource schema, CancellationToken ct);
    FoldingRange[] Folding(FoldingParams p);

    /// <summary>
    /// The text with every secret literal (a password, a credential's or secret's key) masked as <c>&lt;redacted&gt;</c> (not a literal, so a re-run fails), on the
    /// engine's tokens (L4); applied before query text is kept (history, the monitor's text store).
    /// </summary>
    Redaction RedactSecrets(string text);

    /// <summary>
    /// M12, lang.forget: the document (a closed tab, a deleted notebook cell) is gone, so every cache this engine keeps
    /// for it (parse, tokens, statement splits, USE / SET scans) is dropped now instead of waiting for its bound.
    /// </summary>
    void Forget(string docId);

    /// <summary>
    /// Performance stress 2026-11-30 P2: whether <paramref name="batchText"/> is exactly one statement that only reads, so
    /// a result set the row limit cut short may be cancelled on the server instead of read to its end. Without that the
    /// driver reads and drops every remaining row before the run can end (SqlClient, Npgsql and MySqlConnector all do: a
    /// 1M-row table capped at 50,000 rows took 3.0 s / 5.4 s / 0.7 s instead of 0.4 s / 1.3 s / 0.05 s).
    /// "Only reads" must hold for the whole statement: no <c>INTO</c>, no locking clause, nothing that runs other code
    /// that could write (a user function on engines whose functions may, a view over one, a remote query). Engine tokens
    /// or AST only, never regex (§15 rule 6). False — keep reading, the old and always-correct behavior — unless the
    /// engine says so; engines whose driver stops at once when a reader is closed (Oracle, SQLite, DuckDB) need not answer.
    /// SQL Server (its functions cannot write) and MySQL / MariaDB answer; PostgreSQL never does, by decision (2026-12-01):
    /// hidden code no text shows (row-level security, inheritance and foreign partitions, domains, temporary views).
    /// </summary>
    /// <param name="batchText">One batch of the run.</param>
    /// <param name="schema">
    /// The cached schema of the run's database when it was read from the server at least once, else null — an
    /// unread database is an empty snapshot, which proves nothing. An engine whose views or functions can write accepts
    /// only relations it finds as tables there, and treats a null schema as not plain.
    /// </param>
    bool IsPlainQuery(string batchText, SchemaSnapshot? schema) => false;

    /// <summary>
    /// Reports what each statement of a text (a batch, or all the batches before it) does, in order, to
    /// <paramref name="effect"/>: a write, code the text does not show, or the start and end of a transaction. Asked only for
    /// a run whose batch got no answer (a lost connection, a write the server could not vouch for), so the user is told what
    /// may stand (§7). Engine tokens or AST only. A statement no list here knows is <see cref="WriteEffect.Possible"/>; so is a
    /// query that calls a function of the user's (<see cref="BatchEffect.Catalog"/>), on an engine whose functions can write. Where the text does not settle which transaction is open, say so
    /// (<see cref="BatchEffect.NotCertain"/>, <see cref="BatchEffect.Call"/>, <see cref="BatchEffect.MayEnd"/>) rather than guess.
    /// No default: a new engine has to say it.
    /// </summary>
    void ReadEffect(string batchText, BatchEffect effect);
}

/// <summary>
/// One catalog object and its change marker; <paramref name="ParentObjectId"/> is a trigger's table or view.
/// <paramref name="SessionLocal"/> (Phase D0d): the object exists only for the connection that read it (a temporary
/// table): it goes to that session's view, never into the snapshot other tabs share.
/// <paramref name="NoRollbackEngine"/> (MySQL / MariaDB): the storage engine of a table whose changes cannot be rolled back.
/// <paramref name="Note"/> (Phase D4): what the explorer shows beside the name — "invalid", "materialized view", "external table".
/// <paramref name="TargetObjectId"/> (Phase D4 S09, Oracle): the listed object a synonym names (<see cref="SnapObject.TargetObjectId"/>).
/// <paramref name="RowAddress"/> (Phase D4 S10, Oracle): whether a table's ROWID keeps naming the same row (<see cref="SnapObject.RowAddress"/>).
/// </summary>
public sealed record ObjectStamp(long Id, string Schema, string Name, ObjectKind Kind, long Marker, string? ReturnType, long? ParentObjectId = null, bool SessionLocal = false,
    string? NoRollbackEngine = null, string? Note = null, long? SpecObjectId = null, long? TargetObjectId = null, string? RowAddress = null);

/// <param name="Comment">Phase 1 item 7: the column's description (<see cref="SnapColumn.Comment"/>).</param>
/// <param name="KeyRole">Phase D8 (Cassandra): the column's part in the table's key (<see cref="SnapColumn.KeyRole"/>); null on every other engine.</param>
/// <param name="KeyPosition">Its place in that part, from 1 (<see cref="SnapColumn.KeyPosition"/>).</param>
/// <param name="KeyDescending">A clustering column's direction (<see cref="SnapColumn.KeyDescending"/>).</param>
public sealed record ColumnRow(
    long ObjectId, int Ordinal, string Name, string TypeName, int? MaxLen, int? Precision, int? Scale,
    bool Nullable, bool Identity, bool Computed, string? Default, string? Comment = null,
    KeyRole? KeyRole = null, int? KeyPosition = null, bool? KeyDescending = null);

/// <param name="Default">Phase 1 item 7: the default as written, when the engine says it (<see cref="SnapParam.Default"/>).</param>
public sealed record ParamRow(long ObjectId, int Ordinal, string Name, string TypeName, int? MaxLen, bool Output, bool HasDefault, string? Default = null);

/// <summary>One index; <paramref name="NotAKey"/>: partial / filtered, an expression key part, disabled or invalid — never a grid row key.</summary>
/// <param name="Constraint">
/// The row is a PRIMARY KEY or UNIQUE constraint rather than an index made with CREATE INDEX, where the engine lists both
/// (DuckDB: a CREATE INDEX blocks a rename, a constraint does not). False where the engine does not tell them apart.
/// </param>
public sealed record IndexRow(long ObjectId, string Name, bool Unique, bool Primary, string[] Columns, bool NotAKey = false, bool Constraint = false);

public sealed record FkRow(string Name, long Parent, long Referenced, FkColumnPair[] Columns);

/// <param name="Notes">
/// What could not be read of an object, found while reading its details (a SQLite view over a dropped table): kept as
/// the object's <see cref="SnapObject.Note"/> until it is read again, unless its stamp carries a note of its own.
/// </param>
/// <param name="ReadAgain">
/// Tables whose parts still do not fit together after the provider's own second look: replaced between two of the reads, each time. The next
/// refresh reads them again, though their stamp is the same.
/// </param>
public sealed record MetadataBundle(
    IReadOnlyList<ColumnRow> Columns,
    IReadOnlyList<ParamRow> Params,
    IReadOnlyList<IndexRow> Indexes,
    IReadOnlyList<FkRow> Fks,
    IReadOnlyList<MemberRow>? Members = null,
    IReadOnlyList<ObjectNote>? Notes = null,
    IReadOnlyList<ObjectNote>? Comments = null,
    IReadOnlyCollection<long>? ReadAgain = null);

/// <summary>
/// A note on one object from its detail read (<see cref="MetadataBundle.Notes"/>), or its description
/// (<see cref="MetadataBundle.Comments"/>, Phase 1 item 7: <see cref="SnapObject.Comment"/>).
/// </summary>
public sealed record ObjectNote(long ObjectId, string Note);

/// <summary>Phase D4 (Oracle): one subprogram of a package specification as declared, display text only (<see cref="SnapObject.Members"/>).</summary>
public sealed record MemberRow(long ObjectId, int Ordinal, string Text);

/// <summary>Catalog queries (§8). Implementations batch by object id (chunks of 500).</summary>
public interface IMetadataProvider
{
    /// <summary>All objects with their change marker (modify_date ticks / xmin) in one query.</summary>
    Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection connection, CancellationToken ct);
    Task<MetadataBundle> GetDetailsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct);
    Task<string?> GetDefinitionAsync(DbConnection connection, ObjectRef obj, CancellationToken ct);
    /// <summary>Definitions of many modules in one query per 500 ids; null for an encrypted module.</summary>
    Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct);
    Task<Dependency[]> GetDependenciesAsync(DbConnection connection, ObjectRef obj, CancellationToken ct);
    /// <summary>Turns a fetched definition into an editable script (CREATE → CREATE OR ALTER / OR REPLACE).</summary>
    string ToEditableScript(string definition, Capabilities caps);
    /// <summary>Row counts of tables from catalog statistics in one query (no table scans), chunked by 500 ids.</summary>
    Task<RowCount[]> GetRowCountsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct);

    /// <summary>
    /// Phase D4: what the last <see cref="GetStampsAsync"/> / <see cref="GetDetailsAsync"/> on this connection could not read
    /// — an object kind the login has no access to, with the reason — shown with the snapshot instead of failing the
    /// refresh. Empty for an engine whose catalog is read whole or not at all.
    /// </summary>
    IReadOnlyList<string> Notes(DbConnection connection) => [];

    /// <summary>
    /// Completion audit M6: the schemas an unqualified name resolves to on this connection, in order
    /// (<see cref="SchemaSnapshot.SearchPath"/>), or null where the engine has no per-login setting. Read with every refresh.
    /// </summary>
    Task<string[]?> SearchPathAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<string[]?>(null);

    /// <summary>
    /// How the server reads names on this connection (<see cref="SchemaSnapshot.NameRules"/>), or null where the engine
    /// has no such setting. Read with every refresh, next to <see cref="SearchPathAsync"/>.
    /// </summary>
    Task<NameRules?> NameRulesAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<NameRules?>(null);

    /// <summary>
    /// Phase D5 (ClickHouse): reads what completion takes from the server itself instead of a bundled list (its built-in
    /// functions), kept per <paramref name="serverVersion"/> (the snapshot's) for the sidecar process. Called with every
    /// refresh after the catalog; the provider returns at once when it has them. Bounded by the provider; a failure must
    /// not fail the refresh (the caller logs it and goes on). Default: nothing to read.
    /// </summary>
    Task PrepareCompletionAsync(DbConnection connection, string? serverVersion, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Plans (§11). Core runs <see cref="GetPlanAsync"/> as one execution on the session (queueing, cancel escalation,
/// history) after the query guard, and wraps an actual plan in a transaction it always rolls back — a savepoint inside
/// the user's open transaction — through the provider's <see cref="ITransactionControl"/>, so the provider only plans.
/// </summary>
public interface IPlanProvider
{
    Task<PlanResult> GetPlanAsync(DbConnection connection, string sql, PlanMode mode, CancellationToken ct);
    PlanTree Parse(string raw);

    /// <summary>
    /// Why this engine will not plan <paramref name="sql"/> in <paramref name="mode"/> (shown to the user as is), or null.
    /// Checked by Core before anything runs: an engine without actual plans, text that would turn the plan mode off and
    /// run what follows, a statement whose actual plan could not be undone. Tokens or AST only, never regex over SQL.
    /// </summary>
    string? Refusal(string sql, PlanMode mode) => null;
}

/// <summary>Script as CREATE/ALTER/DROP/EXEC. SMO first; catalog-view fallback implements the same interface (§2).</summary>
public interface IObjectScripter
{
    Task<string> ScriptAsync(DbConnection connection, ObjectRef obj, ScriptKind kind, CancellationToken ct);

    /// <summary>
    /// The script is read by a library that takes no token (SQL Server's SMO, for tables): Core opens a connection for it alone, so that
    /// a read the server never answers holds nothing of a tab's or the pool's.
    /// </summary>
    bool NeedsOwnConnection(ObjectRef obj, ScriptKind kind) => false;

    /// <summary>Phase D4 (Oracle): <paramref name="withBody"/> — a package specification's script also carries its body. Other engines ignore it.</summary>
    Task<string> ScriptAsync(DbConnection connection, ObjectRef obj, ScriptKind kind, bool withBody, CancellationToken ct) => ScriptAsync(connection, obj, kind, ct);

    /// <summary>
    /// Phase D4 S11 (Oracle): EXECUTE with the Execute dialog's values, typed against the routine's own parameters. Engines
    /// whose dialog builds the call in the webview refuse values sent here.
    /// </summary>
    Task<string> ScriptExecuteAsync(DbConnection connection, ObjectRef obj, IReadOnlyList<ScriptArgument> values, CancellationToken ct) =>
        values.Count == 0 ? ScriptAsync(connection, obj, ScriptKind.Execute, ct)
            : Task.FromException<string>(new NotSupportedException("This engine's Execute dialog builds the call itself: no values are taken here."));
}

/// <summary>SQL Server Extended Events trace (§11). Not a debugger.</summary>
public interface ITraceProvider
{
    Task<CapabilityInfo> CheckAsync(DbConnection connection, CancellationToken ct);
    Task StartAsync(DbConnection control, string sessionName, int spid, CancellationToken ct);
    Task<IReadOnlyList<TraceEvent>> PollAsync(DbConnection control, string sessionName, long afterSeq, CancellationToken ct);
    Task StopAsync(DbConnection control, string sessionName, CancellationToken ct);
    Task DropOrphansAsync(DbConnection control, string prefix, CancellationToken ct);
}

/// <summary>Step debugger (PostgreSQL pldebugger only in v1, §11).</summary>
public interface IDebugProvider
{
    Task<CapabilityInfo> CheckAsync(DbConnection connection, CancellationToken ct);
    Task<IDebugSession> AttachAsync(Func<CancellationToken, Task<DbConnection>> open, long functionOid, string callSql, Action<DebugEvent> onEvent, string debugId, CancellationToken ct);
}

public interface IDebugSession : IAsyncDisposable
{
    Task SetBreakpointAsync(long functionOid, int line, CancellationToken ct);
    Task DropBreakpointAsync(long functionOid, int line, CancellationToken ct);
    Task StepAsync(DebugStepKind kind, CancellationToken ct);
    Task<string> GetSourceAsync(long functionOid, CancellationToken ct);
}

/// <summary>
/// Server-level linked / external servers (SQL Server sys.servers + lazy sp_catalogs / sp_tables_ex / sp_testlinkedserver;
/// MySQL / MariaDB mysql.servers without credentials). Null on engines without server-level external servers.
/// </summary>
public interface ILinkedServerProvider
{
    Task<LinkedServersResult> ListServersAsync(DbConnection connection, CancellationToken ct);

    Task<LinkedCatalogInfo[]> ListCatalogsAsync(DbConnection connection, string serverName, CancellationToken ct) =>
        Task.FromException<LinkedCatalogInfo[]>(new NotSupportedException("Browsing remote catalogs is not supported on this engine."));

    Task<LinkedTablesResult> ListTablesAsync(DbConnection connection, string serverName, string? catalog, int limit, CancellationToken ct) =>
        Task.FromException<LinkedTablesResult>(new NotSupportedException("Browsing remote tables is not supported on this engine."));

    Task<LinkedTestResult> TestAsync(DbConnection connection, string serverName, CancellationToken ct) =>
        Task.FromException<LinkedTestResult>(new NotSupportedException("Testing external servers is not supported on this engine."));
}
