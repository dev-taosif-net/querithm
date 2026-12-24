namespace Querithm.Contract;

public sealed record DatabaseInfo
{
    public required string Name { get; init; }
    public bool IsSystem { get; init; }
    public string? State { get; init; }
}

public sealed record SnapshotParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    /// <summary>
    /// Phase D0d: the session whose view this is. Required for an in-memory database (its objects exist only in that
    /// session) and adds a session's own objects (temporary tables) to a shared snapshot; it must belong to the profile.
    /// </summary>
    public string? SessionId { get; init; }
    /// <summary>
    /// With <see cref="SessionId"/> on a file database: only the session's own objects and foreign keys, for a caller that
    /// holds the database's shared snapshot and lays them over it (completion Phase 2 slice 7). Ignored elsewhere.
    /// </summary>
    public bool? Own { get; init; }
}

/// <summary>Phase D8 (Cassandra): what a column is for its table's rows, beside being an ordinary one.</summary>
public enum KeyRole { Partition, Clustering, Static }

public sealed record SnapColumn
{
    public required string Name { get; init; }
    /// <summary>Display type, e.g. decimal(18,2), nvarchar(50), int.</summary>
    public required string Type { get; init; }
    public bool Nullable { get; init; }
    public bool Identity { get; init; }
    public bool Computed { get; init; }
    public bool Pk { get; init; }
    public string? Default { get; init; }
    /// <summary>Server column number (column_id / attnum); maps result columns back to their table column.</summary>
    public int Ordinal { get; init; }
    /// <summary>
    /// Phase 1 item 7: the column's description (SQL Server MS_Description, PostgreSQL / Oracle / DuckDB COMMENT, MySQL
    /// COLUMN_COMMENT), at most <c>MetadataStore.MaxCommentLength</c> characters; null when it has none (always on SQLite).
    /// </summary>
    public string? Comment { get; init; }
    /// <summary>
    /// Phase D8 (Cassandra): in the partition key, a clustering column, or static (one value per partition); null for every other
    /// column and on every other engine.
    /// </summary>
    public KeyRole? KeyRole { get; init; }
    /// <summary>A partition key or clustering column's place in that part of the key, from 1; null for every other column.</summary>
    public int? KeyPosition { get; init; }
    /// <summary>A clustering column kept in descending order (CLUSTERING ORDER BY … DESC): true or false; null for every other column.</summary>
    public bool? KeyDescending { get; init; }
}

public sealed record SnapParam
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public int Ordinal { get; init; }
    public bool Output { get; init; }
    public bool HasDefault { get; init; }
    /// <summary>
    /// Phase 1 item 7: the default as written (SQL Server, read with ScriptDom from the module's definition: the catalog
    /// has no default for a T-SQL parameter), at most <c>MetadataStore.MaxCommentLength</c> characters; null when unknown.
    /// </summary>
    public string? Default { get; init; }
}

public sealed record FkColumnPair
{
    public required string Parent { get; init; }
    public required string Referenced { get; init; }
}

public sealed record SnapFk
{
    public required string Name { get; init; }
    public long Parent { get; init; }
    public long Referenced { get; init; }
    public required FkColumnPair[] Columns { get; init; }
}

public sealed record SnapObject
{
    public long Id { get; init; }
    public required string Schema { get; init; }
    public required string Name { get; init; }
    public ObjectKind Kind { get; init; }
    public SnapColumn[]? Columns { get; init; }
    public SnapParam[]? Params { get; init; }
    public string? ReturnType { get; init; }
    public long? ModifyDate { get; init; }
    /// <summary>Triggers: the table or view the trigger belongs to; null for every other kind.</summary>
    public long? ParentObjectId { get; init; }
    /// <summary>
    /// MySQL / MariaDB: the storage engine of a table that cannot roll its changes back (MyISAM, MEMORY, ARCHIVE, Aria …); null
    /// for a transactional table and every other engine. Grid editing refuses such a table: Apply runs in a transaction that
    /// is rolled back on any failure, which would leave the rows already written. Internal: sidecar-only, never in the UI
    /// contract (ContractGen and the JSON context read public properties only).
    /// </summary>
    internal string? NoRollbackEngine { get; init; }
    /// <summary>
    /// Phase D4 S10 (Oracle): whether a table's ROWID keeps naming the same row, for the grid's ROWID fallback key
    /// (<see cref="Providers.IDataEditDialect.RowAddress"/>): "heap" (an ordinary table, row movement disabled), "iot" (an
    /// index-organized table: its ROWIDs are logical) or "moves" (row movement enabled: an update of the partition key, a
    /// shrink or a flashback gives the row a new ROWID). Null for other engines and kinds, and for a table cached before
    /// D4 S10. Internal like <see cref="NoRollbackEngine"/>: sidecar-only.
    /// </summary>
    internal string? RowAddress { get; init; }
    /// <summary>Phase D4: shown beside the name in the explorer — "invalid", "materialized view", "external table"; null for most objects.</summary>
    public string? Note { get; init; }
    /// <summary>
    /// Phase D4 (Oracle): a package body's specification (same owner and name); null for every other kind, and for a body
    /// whose specification is not listed. Not <see cref="ParentObjectId"/>, which stays the trigger's table.
    /// </summary>
    public long? SpecObjectId { get; init; }
    /// <summary>
    /// Phase D4 (Oracle): a package specification's subprograms as declared, one line per overload
    /// (<c>P(A IN NUMBER)</c>, <c>F(X IN NUMBER) RETURN NUMBER</c>), for display only: members have no identity yet, so
    /// completion, navigation, rename and compare do not use them. Null for every other kind.
    /// </summary>
    public string[]? Members { get; init; }
    /// <summary>
    /// Phase D4 S09 (Oracle): the object a synonym names, when that object is in this snapshot (a table, view, routine or
    /// another synonym of a listed schema; not one across a database link). Tier-2 completion reads a synonym's columns and
    /// routines through it. Null for every other kind and engine.
    /// </summary>
    public long? TargetObjectId { get; init; }
    /// <summary>
    /// Phase 1 item 7: the object's description (SQL Server MS_Description, PostgreSQL / Oracle / DuckDB COMMENT, MySQL
    /// TABLE_COMMENT / ROUTINE_COMMENT), at most <c>MetadataStore.MaxCommentLength</c> characters; null when it has none.
    /// </summary>
    public string? Comment { get; init; }
    /// <summary>
    /// Phase 1 item 7: a table's indexes and keys (primary key first), for index-name slots in completion and the hover.
    /// Null for other kinds and for a table without any.
    /// </summary>
    public IndexInfo[]? Indexes { get; init; }
    /// <summary>
    /// Set where the object was sent without its details (<see cref="SchemaSnapshot.NamesOnly"/>): how many columns — or
    /// parameters, for a routine — it has; 0 when only other details were left out. <c>meta.objects</c> reads them. Null for
    /// an object sent whole, one without any details included.
    /// </summary>
    public int? DetailCount { get; init; }
}

public sealed record SchemaSnapshot
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    public SnapshotStatus Status { get; init; }
    public long? RefreshedAt { get; init; }
    public string? ServerVersion { get; init; }
    public string? Error { get; init; }
    public required SnapObject[] Objects { get; init; }
    public required SnapFk[] Fks { get; init; }
    /// <summary>Phase D0d: set when this view is a session's (an in-memory database, or a shared snapshot with the session's own objects).</summary>
    public string? SessionId { get; init; }
    /// <summary>
    /// Phase D4: what the last refresh could not read (an object kind the login has no access to, with the reason): the
    /// snapshot is fresh but those objects are missing from it. Null when nothing was left out.
    /// </summary>
    public string[]? Notes { get; init; }
    /// <summary>
    /// Completion audit M6: the schemas an unqualified name resolves to for this profile's login, in order, as the last
    /// refresh read them — SQL Server: the user's default schema (dbo comes after it on the server); PostgreSQL: the
    /// session's effective search path (<c>current_schemas(false)</c>). Null where the engine has no such setting or it
    /// was not read; completion then uses the engine's default (dbo, public).
    /// </summary>
    public string[]? SearchPath { get; init; }
    /// <summary>
    /// How the server reads names, as the last refresh read it (MySQL / MariaDB; null elsewhere, or not read): completion
    /// tier 2 lexes and compares by it (completion audit, low item).
    /// </summary>
    public NameRules? NameRules { get; init; }
    /// <summary>
    /// The large-schema mode (completion Phase 2 slice 7): the schema holds more columns, parameters and indexes than one
    /// message should carry, so the objects came by name, without columns, parameters, indexes, members and comments; those
    /// of the objects in use are read with <c>meta.objects</c>. Null for a schema sent whole, as all but the largest are.
    /// </summary>
    public bool? NamesOnly { get; init; }
}

/// <summary>
/// MySQL / MariaDB / TiDB settings that change how a script is read: <see cref="AnsiQuotes"/> (sql_mode ANSI_QUOTES: "x" is a
/// name, not a string) and <see cref="TableNamesCaseSensitive"/> (lower_case_table_names = 0: `Sales` and `sales` are
/// two tables; database names too).
/// </summary>
public sealed record NameRules
{
    public bool AnsiQuotes { get; init; }
    public bool TableNamesCaseSensitive { get; init; }
    /// <summary>sql_mode ONLY_FULL_GROUP_BY: a column neither grouped nor aggregated is refused (lang.check); null when it was not read.</summary>
    public bool? OnlyFullGroupBy { get; init; }
}

/// <summary>meta.objects: objects of the cached snapshot with their details — changed ones, or those a schema sent by name left out.</summary>
public sealed record ObjectsParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    /// <summary>At most <c>MetadataService.MaxDetailIds</c>; an id that is no object of the snapshot (any more) is left out of the answer.</summary>
    public required long[] Ids { get; init; }
    /// <summary>
    /// Phase D0d: the session whose view this is. Required for an in-memory database (its objects exist only in that
    /// session) and adds a session's own objects (temporary tables) to a shared snapshot; it must belong to the profile.
    /// </summary>
    public string? SessionId { get; init; }
}

/// <summary>
/// meta.columns: columns by the first letters of their name, over every table and view of the cached snapshot (completion
/// Phase 2 slice 4). For a schema sent by name, whose columns the webview does not have.
/// </summary>
public sealed record ColumnsParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    /// <summary>What the names start with, whatever their case; may be empty with <see cref="Alias"/> or <see cref="Ids"/>.</summary>
    public required string Prefix { get; init; }
    /// <summary>An alias the table must be able to stand for: a word of its name starts with the alias's first letter.</summary>
    public string? Alias { get; init; }
    /// <summary>Only these tables (at most <c>MetadataService.MaxDetailIds</c>).</summary>
    public long[]? Ids { get; init; }
    /// <summary>Columns the table should have too: those that have more of them come first (at most <c>MetadataService.MaxHaving</c>;
    /// one of more than 256 characters is passed over).</summary>
    public string[]? Having { get; init; }
    /// <summary>At most this many, 1 to 200 (default 200).</summary>
    public int? Limit { get; init; }
    /// <summary>As in <see cref="ObjectsParams.SessionId"/>.</summary>
    public string? SessionId { get; init; }
}

/// <summary>A column meta.columns found, and the table or view it is in.</summary>
public sealed record ColumnMatch
{
    public long ObjectId { get; init; }
    public required SnapColumn Column { get; init; }
    /// <summary>How many tables and views of the database have a column of this name.</summary>
    public int Tables { get; init; }
    /// <summary>How many of <see cref="ColumnsParams.Having"/> the table has.</summary>
    public int Having { get; init; }
}

/// <summary>
/// meta.foreignKeys: the foreign keys of the given tables (an FK belongs to the table it is declared on), for patching a
/// cached snapshot after an incremental refresh (completion audit 2026-11-25, H12).
/// </summary>
public sealed record ForeignKeysParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    /// <summary>The tables whose foreign keys are wanted (at most <c>MetadataService.MaxObjectIds</c>).</summary>
    public required long[] Ids { get; init; }
    /// <summary>Phase D0d: the session whose view this is, as for meta.objects.</summary>
    public string? SessionId { get; init; }
}

public sealed record RefreshParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    public bool Full { get; init; }
    /// <summary>
    /// Phase D0d: the session whose view this is. Required for an in-memory database (its objects exist only in that
    /// session) and adds a session's own objects (temporary tables) to a shared snapshot; it must belong to the profile.
    /// </summary>
    public string? SessionId { get; init; }
}

public sealed record JobRef
{
    public required string JobId { get; init; }
}

public sealed record MetaUpdatedEvent
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    public SnapshotStatus Status { get; init; }
    public int Changed { get; init; }
    public long[]? ChangedIds { get; init; }
    public long[]? RemovedIds { get; init; }
    public bool Full { get; init; }
    public string? Error { get; init; }
    public double ElapsedMs { get; init; }
    /// <summary>Phase D0d: the session whose view changed; null = the shared snapshot every tab on the profile sees.</summary>
    public string? SessionId { get; init; }
    /// <summary>Phase D4: <see cref="SchemaSnapshot.Notes"/> after a fresh refresh (null: nothing was left out).</summary>
    public string[]? Notes { get; init; }
    /// <summary>
    /// Completion audit M6: <see cref="SchemaSnapshot.SearchPath"/> after a refresh (null: none read). A refresh that changed
    /// no object can still change it (ALTER ROLE … SET search_path), so the webview applies it on every update.
    /// </summary>
    public string[]? SearchPath { get; init; }
}

public sealed record ObjectRef
{
    public string? ProfileId { get; init; }
    public string? Database { get; init; }
    public required string Schema { get; init; }
    public required string Name { get; init; }
    public ObjectKind Kind { get; init; }
    public long? ObjectId { get; init; }
}

public sealed record ObjectDetailsParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    public long ObjectId { get; init; }
    /// <summary>
    /// Phase D0d: the session whose view this is. Required for an in-memory database (its objects exist only in that
    /// session) and adds a session's own objects (temporary tables) to a shared snapshot; it must belong to the profile.
    /// </summary>
    public string? SessionId { get; init; }
}

public sealed record IndexInfo
{
    public required string Name { get; init; }
    public bool IsUnique { get; init; }
    public bool IsPrimary { get; init; }
    public required string[] Columns { get; init; }
    /// <summary>
    /// The index cannot prove a row unique (partial / filtered, an expression key part, disabled or invalid): grid editing never
    /// uses it as a row key. Internal: sidecar-only, never in the UI contract.
    /// </summary>
    internal bool NotAKey { get; init; }
    /// <summary>A PRIMARY KEY or UNIQUE constraint, not a CREATE INDEX index (DuckDB, <see cref="Providers.IndexRow.Constraint"/>). Internal: sidecar-only.</summary>
    internal bool Constraint { get; init; }
}

public sealed record ObjectDetails
{
    public required SnapColumn[] Columns { get; init; }
    public required SnapParam[] Params { get; init; }
    public required IndexInfo[] Indexes { get; init; }
    public required SnapFk[] ForeignKeys { get; init; }
    public required SnapFk[] ReferencedBy { get; init; }
}

public sealed record DefinitionParams
{
    public required string SessionId { get; init; }
    public required ObjectRef Object { get; init; }
    /// <summary>
    /// Optional: names this call so <c>meta.cancel</c> can stop it (the status bar's Cancel). 1–64 characters of
    /// <c>[A-Za-z0-9_-]</c>, chosen by the webview, unique among its running calls.
    /// </summary>
    public string? CancelId { get; init; }
}

public sealed record DefinitionResult
{
    public required string Sql { get; init; }
    public required string DefinitionHash { get; init; }
    public long? ObjectId { get; init; }
    public long? ModifyDate { get; init; }
}

public enum DependencyDirection { Uses, UsedBy }

public sealed record Dependency
{
    public DependencyDirection Direction { get; init; }
    public required ObjectRef Object { get; init; }
    /// <summary>
    /// What the related object is beyond its kind, where the engine says (ClickHouse: "materialized view", "dictionary",
    /// "live view"; null for a plain view or table), as the explorer notes objects (<c>ObjectStamp.Note</c>).
    /// </summary>
    public string? Note { get; init; }
}

public sealed record SearchParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    public required string Text { get; init; }
    public ObjectKind[]? Kinds { get; init; }
    public int? Limit { get; init; }
    /// <summary>
    /// Phase D0d: the session whose view this is. Required for an in-memory database (its objects exist only in that
    /// session) and adds a session's own objects (temporary tables) to a shared snapshot; it must belong to the profile.
    /// </summary>
    public string? SessionId { get; init; }
}

/// <summary>Enable / Disable: triggers only; the statement is text for a new tab, never executed by the sidecar.</summary>
public enum ScriptKind { Create, Alter, DropCreate, Drop, Execute, SelectTop, Enable, Disable }

public sealed record ScriptParams
{
    public required string SessionId { get; init; }
    public required ObjectRef Object { get; init; }
    public ScriptKind Kind { get; init; }
    /// <summary>Phase D4 (Oracle): a package specification's CREATE / ALTER script also carries its body. Ignored for every other kind.</summary>
    public bool WithBody { get; init; }
    /// <summary>
    /// Phase D4 S11 (Oracle): EXECUTE with the Execute dialog's values, by parameter name; the sidecar turns each into a
    /// literal of the parameter's type (or refuses it). Null: a template with NULL / defaults. Ignored by other kinds.
    /// </summary>
    public ScriptArgument[]? Arguments { get; init; }
    /// <summary>
    /// Optional: names this call so <c>meta.cancel</c> can stop it (the status bar's Cancel). 1–64 characters of
    /// <c>[A-Za-z0-9_-]</c>, chosen by the webview, unique among its running calls.
    /// </summary>
    public string? CancelId { get; init; }
}

/// <summary>One Execute dialog value: the parameter's name as the catalog spells it, and its value (NULL, the default, or text).</summary>
public sealed record ScriptArgument
{
    public required string Name { get; init; }
    public required GridValue Value { get; init; }
}

/// <summary>Stops the metadata call that was sent with this <c>CancelId</c> (meta.script, meta.definition, meta.dependencies, meta.rowCounts).</summary>
public sealed record CallCancelParams
{
    public required string CancelId { get; init; }
}

public sealed record SqlText
{
    public required string Sql { get; init; }
}

public sealed record RowCountsParams
{
    public required string SessionId { get; init; }
    public string? Database { get; init; }
    public required long[] ObjectIds { get; init; }
    /// <summary>
    /// Optional: names this call so <c>meta.cancel</c> can stop it (the status bar's Cancel). 1–64 characters of
    /// <c>[A-Za-z0-9_-]</c>, chosen by the webview, unique among its running calls.
    /// </summary>
    public string? CancelId { get; init; }
}

/// <summary>Rows per table for the ER diagram's "Load row counts"; null when the server has no count yet.</summary>
public sealed record RowCount
{
    public long ObjectId { get; init; }
    public long? Rows { get; init; }
    /// <summary>Planner statistics (PostgreSQL reltuples, SQL Server sys.partitions), not an exact count.</summary>
    public bool Estimated { get; init; }
    /// <summary>Phase D4: when the statistics the estimate comes from were gathered (Unix ms; Oracle LAST_ANALYZED), null when the engine does not say.</summary>
    public long? AnalyzedAt { get; init; }
}

/// <summary>One server-level linked or external server (SQL Server sys.servers, MySQL/MariaDB mysql.servers). Never carries passwords or secrets; text fields are scrubbed before leaving the sidecar.</summary>
public sealed record LinkedServerInfo
{
    public required string Name { get; init; }
    public string? Product { get; init; }
    public string? Provider { get; init; }
    public string? DataSource { get; init; }
    public string? Catalog { get; init; }
    /// <summary>Short non-secret summary shown beside the name in Object Explorer.</summary>
    public string? Note { get; init; }
    /// <summary>True when remote catalogs and tables can be browsed lazily on expand (SQL Server).</summary>
    public bool CanBrowse { get; init; }
    /// <summary>True when the engine can test connectivity to this server (SQL Server sp_testlinkedserver).</summary>
    public bool CanTest { get; init; }
}

/// <summary>Reply of meta.linkedServers; <see cref="Note"/> reports non-fatal permission limits (e.g. mysql.servers SELECT denied).</summary>
public sealed record LinkedServersResult
{
    public required LinkedServerInfo[] Servers { get; init; }
    public string? Note { get; init; }
}

/// <summary>Identifies a server-level linked/external server on a session (used by meta.linkedCatalogs and meta.testLinkedServer).</summary>
public sealed record LinkedServerRef
{
    public required string SessionId { get; init; }
    public required string ServerName { get; init; }
}

public sealed record LinkedCatalogInfo
{
    public required string Name { get; init; }
    public string? Description { get; init; }
}

public sealed record LinkedTablesParams
{
    public required string SessionId { get; init; }
    public required string ServerName { get; init; }
    public string? Catalog { get; init; }
    /// <summary>Maximum number of remote tables/views to return (clamped to the sidecar's hard cap of 5,000).</summary>
    public int? Limit { get; init; }
}

public enum LinkedTableKind { Table, View }

public sealed record LinkedTableInfo
{
    public required string Schema { get; init; }
    public required string Name { get; init; }
    public required LinkedTableKind Kind { get; init; }
}

public sealed record LinkedTablesResult
{
    public required LinkedTableInfo[] Tables { get; init; }
    /// <summary>True when more remote objects existed than the cap returned.</summary>
    public bool Truncated { get; init; }
    public string? Note { get; init; }
}

public sealed record LinkedTestResult
{
    public bool Ok { get; init; }
    public double ElapsedMs { get; init; }
    public string? Error { get; init; }
}
