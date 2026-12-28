using System.Data.Common;

namespace Querithm.Contract.Providers;

/// <summary>
/// One database engine. Core never references a driver type; everything engine-specific goes
/// through this interface (§7 Architecture: database-specific features stay explicit).
/// </summary>
/// <summary>A result column's source: a snapshot object and one of its column names.</summary>
public sealed record ColumnOrigin(long ObjectId, string Column);

/// <summary>
/// What a provider traced of a result set's columns. <see cref="Columns"/>: the table column behind each result column
/// (a null entry = computed or unknown; a null array = nothing could be traced). <see cref="Why"/>: when a table's
/// columns could not be traced, the reason in words for the user (without the "Read-only: " prefix). <see cref="Stale"/>:
/// the cached metadata being out of date may be that reason — the query names a table the snapshot does not hold, or
/// the result's columns differ from the cached ones — so Core reads the metadata again and decides once more.
/// </summary>
public sealed record TracedOrigins(ColumnOrigin?[]? Columns, string? Why = null, bool Stale = false)
{
    /// <summary>Nothing traced, no reason known.</summary>
    public static readonly TracedOrigins None = new((ColumnOrigin?[]?)null);
    /// <summary>The columns are not those of the statement whose turn it is: the batch's later result sets are not the ones their place says either.</summary>
    public bool AnotherSet { get; init; }
    /// <summary>
    /// By object id: a table the statement names without a schema although the server looks for that name somewhere else first (SQL Server: the
    /// user's default schema, null here, and then dbo; Oracle: the current schema, and then the PUBLIC synonyms). What another session or a procedure
    /// made there since the metadata was read is what the rows are of. Null: there is none.
    /// </summary>
    public IReadOnlyDictionary<long, (string? Schema, string Name)>? Bare { get; init; }
}

/// <summary>The table a grid's rows are of, by the metadata, as Apply asks the server about it: see <see cref="IDbProvider.AnotherTableAsync"/>.</summary>
public sealed record RowsTable(string Schema, string Table, long ObjectId)
{
    /// <summary>The name the statement had for it, where the server may find another table by it: <see cref="TracedOrigins.Bare"/>.</summary>
    public (string? Schema, string Name)? Bare { get; init; }
    /// <summary>
    /// How long ago the rows were read, where <see cref="ObjectId"/> alone does not tell the table from one that took its place since: the
    /// metadata that names it was read after the rows, or its ids are made of names. Null elsewhere.
    /// </summary>
    public TimeSpan? ReadAgo { get; init; }
    /// <summary>What <see cref="IDbProvider.TableMark"/> said while the rows were read.</summary>
    public string? Mark { get; init; }
    /// <summary>Querithm itself changed the structure of the database since: that it is another one now says nothing.</summary>
    public bool StructureChanged { get; init; }

    public string Replaced => $"The table {Schema}.{Table} was replaced or renamed since its metadata was read";
    public string Newer => $"The table {Schema}.{Table} was made, replaced or altered after these rows were read";
    public string MayBeNewer => $"The structure of the database was changed after these rows were read, and {Schema}.{Table} may have been replaced";
    public string IsView => $"{Schema}.{Table} is a view now";
    public string Unread => $"Whether {Schema}.{Table} is still the table these rows came from could not be read";
    /// <param name="by">What has the name now.</param>
    public string Taken(string by) => $"{by} was made since the metadata was read, and these rows may be its and not {Schema}.{Table}'s";
}

/// <summary>
/// How one data result set of a batch matches the batch's statements, where the driver gives no more than its number (SQL
/// Server). <see cref="Count"/>: the data result sets the statements return when each runs; null when that cannot be counted.
/// <see cref="Firm"/>: no earlier statement can have added one (a trigger that returns rows), so the number alone says which
/// statement it is, as long as none failed and each before it looked like its own. Otherwise only the count at the batch's end proves it.
/// </summary>
public sealed record BatchResults(int? Count, bool Firm)
{
    /// <summary>The data result sets, from the batch's first, that are known to be a certain statement's: no row of a later one is edited.</summary>
    public int Known { get; init; }
}

public interface IDbProvider
{
    Engine Engine { get; }
    Dialect Dialect { get; }

    /// <summary>PostgreSQL: a database is a separate connection, so the pool key includes it (§6).</summary>
    bool DatabaseScopedConnections { get; }

    IDialectService Language { get; }

    /// <summary>
    /// SQL Server keeps running the next GO batch after an error (SSMS semantics); PostgreSQL scripts run one
    /// statement per batch and stop at the first error, since later statements in a failed transaction cannot run.
    /// </summary>
    bool StopOnBatchError { get; }

    /// <summary>
    /// True when closing the connection from another thread is a safe last resort for a command whose cancel the server
    /// never acknowledged: <c>Close()</c> returns at once and the pending driver call fails cleanly (SqlClient, measured:
    /// 24 ms / 36 ms). False by default: Npgsql's Close drains the running command (blocked over 25 s) and MySqlConnector's
    /// leaves the pending call with a NullReferenceException — both break such a connection themselves after their
    /// CancellationTimeout — and closing under a running native command (SQLite, DuckDB) is unsafe while their interrupt
    /// always stops it. A run that still does not stop is reported to the user instead (§7 step 4).
    /// </summary>
    bool CloseAbortsCommand => false;

    IMetadataProvider Metadata { get; }
    IPlanProvider Plans { get; }
    IObjectScripter Scripter { get; }
    ITraceProvider? Trace { get; }
    IDebugProvider? Debugger { get; }
    /// <summary>Writing grid edits back.</summary>
    IDataEditDialect DataEdit { get; }
    /// <summary>Importing files: types, compatibility checks, DDL and the native bulk loader.</summary>
    IImportDialect Import { get; }
    /// <summary>Schema compare and migration scripts; null where the engine has none yet (degrades with a reason).</summary>
    ISchemaCompareDialect? SchemaCompare { get; }
    /// <summary>
    /// Completion Phase 2 slice 1b: the DDL a rename script needs. Every schema-compare dialect has it; an engine without
    /// schema compare (SQLite, DuckDB) gives a dialect of just these statements.
    /// </summary>
    IRenameScripts? RenameScripts => SchemaCompare;
    /// <summary>Data compare; null where the engine has none yet (degrades with a reason).</summary>
    IDataCompareDialect? DataCompare { get; }
    /// <summary>Find usages and rename; null where the engine has no reference finder yet.</summary>
    IReferenceFinder? References { get; }
    /// <summary>Server activity monitor (Phase B); null degrades the monitor with a reason.</summary>
    IActivityProvider? Activity { get; }
    /// <summary>Server-level linked / external servers (SQL Server, MySQL / MariaDB); null on engines without them.</summary>
    ILinkedServerProvider? LinkedServers => null;

    /// <summary>
    /// Null when the provider implements <paramref name="feature"/>, else the reason shown to the user (Phase D0a). Static:
    /// what depends on the server (version, permissions) is narrowed by <see cref="GetCapabilitiesAsync"/>. Every RPC that
    /// needs the feature refuses with this reason, whatever the UI shows.
    /// </summary>
    string? FeatureRefusal(Feature feature);

    /// <summary>
    /// Null when this engine accepts the profile's location and sign-in, else the reason (Phase D0a); checked on save,
    /// test and open, so an invalid combination never reaches the driver.
    /// </summary>
    string? ValidateProfile(Profile profile);

    /// <summary>The product behind an open connection (name and version as detected).</summary>
    ProductInfo Product(DbConnection connection);

    /// <summary>
    /// Phase D0d: who owns the profile's physical connections. Pooled: Core's per-profile pool lends one per execution
    /// (servers). SessionOwned: each session opens one lazily and keeps it until the tab closes (file and memory
    /// databases); nothing else borrows it, and helpers wait for the session's execution lock to use it.
    /// </summary>
    ConnectionLifetime LifetimeFor(Profile profile);

    /// <summary>Phase D0e: the engine's facts Core used to branch on (defaults, sign-ins, locations, name matching).</summary>
    EngineTraits Traits { get; }

    /// <summary>
    /// The profile rewritten to reach the server through a local SSH forward at host:port, keeping TLS
    /// checks against the real server name where the driver can; <c>Note</c> says what could not be kept.
    /// </summary>
    (Profile Profile, string? Note) RouteThrough(Profile profile, string host, int port);

    /// <summary>The server's TCP endpoint as the SSH bastion must reach it, or why it cannot be tunnelled.</summary>
    (string Host, int Port, string? Refusal) TunnelTarget(Profile profile);

    /// <summary>
    /// How many connections one <see cref="OpenAsync"/> of the <paramref name="routed"/> profile makes through the SSH forward
    /// (the forward admits only those it expects where the OS cannot name a connection's process). One for every engine but
    /// Oracle with Verify full, which checks the certificate on a handshake of its own first (D4 S07).
    /// </summary>
    int TunnelConnectsPerOpen(Profile routed) => 1;

    /// <summary>Connection string with driver pooling off (Core pools physical connections itself).</summary>
    string BuildConnectionString(Profile profile, string? secret, string? database);

    /// <summary>
    /// Drops whatever driver-level state the provider keeps for the profile's connections (L19: Npgsql data sources,
    /// which hold the connection string and its password). Called with the profile's pools: disconnect, delete, a
    /// changed secret or setting. Nothing by default: the other drivers keep no state of their own (pooling is off).
    /// </summary>
    void ForgetConnections(string profileId) { }

    /// <summary>
    /// Reads a connection string with this driver's own keyword rules into <paramref name="basis"/> (same engine).
    /// Fields the string does not name keep their basis values; throws ArgumentException when it is malformed.
    /// </summary>
    ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis);

    /// <summary>
    /// How typical a pasted connection string is of this engine, used only to rank drivers that read it equally well
    /// (Npgsql and MySqlConnector both accept Server / User ID / Port / Database). <paramref name="keywords"/> is the string
    /// split with ADO.NET quoting rules (case-insensitive keys, as typed); nothing here throws. None by default.
    /// </summary>
    ConnectionStringAffinity ConnectionStringAffinity(IReadOnlyDictionary<string, string> keywords) => default;

    /// <summary>
    /// The table column behind each column of a result set (null where computed or unknown), used to mark keys in the
    /// grid and to decide whether it can be edited. Exact or nothing: a guess would label the wrong column.
    /// <paramref name="resultInBatch"/> counts the batch's data result sets from 0. Reads only its arguments —
    /// <paramref name="columns"/> is the reader's column schema, kept by Core — because Core calls it again after the
    /// reader is gone, with a newer <paramref name="snapshot"/>, when the first answer was <see cref="TracedOrigins.Stale"/>.
    /// <paramref name="scope"/> is what <see cref="OriginScope"/> returned for the batch's connection.
    /// </summary>
    TracedOrigins ResultOrigins(IReadOnlyList<DbColumn> columns, string batchText, int resultInBatch, SchemaSnapshot? snapshot, string? scope);

    /// <summary>
    /// Phase D4 S10: the state of the connection a batch runs on that <see cref="ResultOrigins"/> depends on, read once
    /// when the result set starts (Oracle: the session's current schema, where an unqualified table name is looked up; SQLite: the
    /// temporary views, when <paramref name="columns"/> name a table; DuckDB: the current database and schema, and which of
    /// <paramref name="batchText"/>'s tables a temporary one hides; MySQL, MariaDB, TiDB, SQL Server: the database it is in); null
    /// elsewhere. Must not touch the connection's network, nor begin anything the user's statement had not: it reads what the
    /// provider already knows of it. <paramref name="names"/>: what <see cref="ReadNamesAsync"/> said before the batch ran.
    /// </summary>
    string? OriginScope(DbConnection connection, IReadOnlyList<DbColumn> columns, string batchText, string? names) => names;

    /// <summary>
    /// The same, with what <see cref="ScopeBefore"/> said right before the batch was sent (null: nothing), for an engine whose names could
    /// have meant other tables while the statement ran than they do once its result is there (DuckDB).
    /// </summary>
    string? OriginScope(DbConnection connection, IReadOnlyList<DbColumn> columns, string batchText, string? names, string? before) => OriginScope(connection, columns, batchText, names);

    /// <summary>
    /// Read from the connection right before <paramref name="batchText"/> is sent on it, for <see cref="OriginScope(DbConnection, IReadOnlyList{DbColumn}, string, string?, string?)"/>.
    /// Asked before every batch, in the user's transaction too, so only an engine that runs in this process may ask anything
    /// (DuckDB), and it must change nothing the statement could see. Null: nothing to say.
    /// </summary>
    string? ScopeBefore(DbConnection connection, string batchText) => null;

    /// <summary>
    /// The names of tables that statements of the batch may take from a table or give to another (DROP, RENAME, CREATE, a routine that
    /// may do any of them): results of the run read before them are not edited under such a name. <paramref name="afterResult"/>: -1
    /// for the whole batch, else only the statements after that data result set of it, and only names its own statement holds
    /// (nothing where a batch is one statement). Nothing where the driver ties a result to its table by the server's own id.
    /// </summary>
    TableMoves MovesTables(string batchText, int afterResult, SchemaSnapshot? snapshot) => TableMoves.None;

    /// <summary>
    /// Why the table the server has under that name now may not be the one the grid's rows were read from (one of <see cref="RowsTable"/>'s
    /// sentences), or null; asked right before a grid write, which names its table: the metadata may be older than a DROP, a RENAME, another
    /// session's new table or the end of a transaction. Asked once, on the write's connection and in its transaction, so it must fail no transaction.
    /// </summary>
    Task<string?> AnotherTableAsync(DbCommand command, RowsTable rows, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// What tells the tables of a result from others of their names, read while its rows are (SQLite: where each begins in the file), for
    /// <see cref="AnotherTableAsync"/>. As <see cref="OriginScope(DbConnection, IReadOnlyList{DbColumn}, string, string?)"/>: no round trip, and it begins nothing.
    /// </summary>
    string? TableMark(DbConnection connection, IReadOnlyList<DbColumn> columns) => null;

    /// <summary>
    /// The text may leave its connection reading table names another way than the metadata was read (USE, SET search_path, a
    /// temporary table, EXECUTE AS, a routine that can do any of them): later results of the same run are not edited, and before
    /// each later run <see cref="ReadNamesAsync"/> is asked. False where the driver names every table beyond doubt. A false alarm
    /// costs edits, a missed one may cost a wrong row (third review of the grid-edit proof, 2026-12-16).
    /// <paramref name="snapshot"/>: null when the names are already in doubt on the connection.
    /// </summary>
    bool ChangesNames(string batchText, SchemaSnapshot? snapshot) => false;

    /// <summary>
    /// What the names of the tables in <paramref name="batches"/> mean on the connection now, for <see cref="OriginScope"/>; null when
    /// they read no table. Asked at most once a run, before its first statement, with no transaction open: a question of
    /// Querithm's between two statements of the user's has answered @@ROWCOUNT, and has ended their transaction (§16,
    /// 2026-12-16). <see cref="NamesUnknown"/> when it cannot be told, <see cref="NamesNotAsked"/> when asking would itself open
    /// a transaction, <see cref="NamesTooMany"/> when the run names more tables than are asked about, <see cref="NamesPast"/> when the session is set to
    /// read rows of an earlier time. It may wait for a lock as the statement will
    /// (SQL Server: a second at most, for its locks on names), and Cancel ends it.
    /// </summary>
    Task<string?> ReadNamesAsync(DbConnection connection, IReadOnlyList<string> batches, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// Whether the text reads the row count of the statement before it, itself or in a routine it runs (MySQL, MariaDB, TiDB:
    /// ROW_COUNT()). The warnings of that statement are not read then, by Querithm or by the driver for it: reading them is a
    /// statement, and the count would be its own. Asked before every batch that another follows, so it must cost little.
    /// </summary>
    bool ReadsRowCount(string batchText) => false;

    /// <summary>
    /// The batches after which nothing was asked, since the next one read their row count: asked now, once nothing of theirs is
    /// read any more (TiDB: the database a USE among them switched to). No round trip where none of them needs one.
    /// </summary>
    Task AfterUnaskedAsync(DbConnection connection, IReadOnlyList<string> batches, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// What the run's first batch reads of the statement before it, as the user wrote it (<c>@@ROWCOUNT</c>, <c>ROW_COUNT()</c>, SHOW
    /// WARNINGS); null for none. It never is the previous run's: the transaction state was asked in between (and the connection may
    /// have gone through the pool), so the run says that instead of taking a branch without a word.
    /// </summary>
    string? ReadsEarlierRun(string batchText) => null;

    /// <summary>
    /// Why a write to <paramref name="schema"/>.<paramref name="table"/> on this connection, or a data compare's read of it, would reach another table than the
    /// metadata's (MySQL, MariaDB, TiDB: a TEMPORARY table hides it, also under its full name), or null. Asked before the grid
    /// writes on a connection where <see cref="ChangesNames"/> found something: it need not be the one the rows were read on.
    /// <paramref name="inTransaction"/>: the server is not asked, and the write is refused where it would have to be.
    /// <paramref name="view"/>: it is a view in the metadata already.
    /// </summary>
    Task<string?> HiddenTableAsync(DbConnection connection, string schema, string table, bool inTransaction, CancellationToken ct, bool view = false) => Task.FromResult<string?>(null);

    /// <summary>The answers of <see cref="ReadNamesAsync"/> that are none: no result of the run is edited.</summary>
    const string NamesUnknown = "\u0001", NamesNotAsked = "\u0003", NamesTooMany = "\u0004", NamesPast = "\u0006";

    /// <summary>See <see cref="BatchResults"/>; null when a result set is its statement's beyond doubt (one statement a batch) or the batch is not read.</summary>
    BatchResults? ResultSetsOf(string batchText, int resultInBatch, SchemaSnapshot? snapshot) => null;

    /// <summary>The reader's column schema, as the driver gives it.</summary>
    IReadOnlyList<DbColumn> ColumnSchema(DbDataReader reader) => reader.GetColumnSchema();

    /// <summary>
    /// Phase D4 S11: the schema a tab's unqualified names resolve to when the engine has no fixed default schema but the
    /// login is one (Oracle: the user is the schema), in the catalog's spelling; null elsewhere (<see cref="EngineTraits.DefaultSchema"/>).
    /// </summary>
    string? LoginSchema(Profile profile) => null;

    /// <summary>
    /// Why data result set <paramref name="resultInBatch"/> of <paramref name="batchText"/> cannot be edited in the grid
    /// whatever <see cref="ResultOrigins"/> reports (without the "Read-only: " prefix), or null. Grid-edit audit: a
    /// self-join gives both aliases one table id and SQLite names the leftmost table for a UNION's columns, so a row key
    /// could update another row than the one shown. Read from the engine's tokens or AST, never a regular expression.
    /// </summary>
    string? ResultEditRefusal(string batchText, int resultInBatch, SchemaSnapshot? snapshot) => null;

    /// <summary>
    /// Phase D6: the error says the server could not tell whether the write took effect — a COMMIT, or a statement that
    /// committed on its own (CockroachDB's 40003, result is ambiguous) — or, on an engine without transactions, that a write
    /// stopped part-way (ClickHouse). An import or grid apply then reports the outcome as unknown, never as "nothing was
    /// written", and sends nothing again; a statement the user ran says so too (§7). A lost connection alone is not this: Core
    /// sees that itself, and only for the statement in flight. Default: only <see cref="CommitOutcomeUnknownException"/>.
    /// </summary>
    bool OutcomeUnknown(Exception ex) => ex is CommitOutcomeUnknownException;

    /// <summary>
    /// The error says that its connection is gone, whatever the connection's state reads: SqlClient closes a broken one a moment later,
    /// on another thread, and refuses every command until then. Core then treats the connection as lost at once. Default: the state tells.
    /// </summary>
    bool ConnectionGone(Exception ex) => false;

    /// <summary>
    /// The error settles what became of the statement although its connection is gone: it is the server's own answer (a killed
    /// session: the server rolled the statement back), or the statement never left. Core then claims no unknown outcome.
    /// Default: an SQLSTATE, which only a server's answer carries, except class 08 (a proxy or the server saying a connection failed).
    /// </summary>
    bool OutcomeKnown(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is DbException { SqlState: { Length: > 0 } state } && !state.StartsWith("08", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// The server itself answered (a refused password, no such database), so its address was reached. Asked where an open through an
    /// SSH tunnel failed, before Core looks whether the SSH server gets there (<see cref="TunnelTexts.NoAnswer"/>).
    /// </summary>
    bool ServerAnswered(Exception ex) => OutcomeKnown(ex);

    /// <summary>
    /// After an open the server refused for the database alone (there is none of that name, or this login may not enter it): a database
    /// that every login may enter, to list the others from. Null after any other failure, and where a connection needs no database.
    /// </summary>
    string? ListingDatabaseAfter(Exception refused) => null;

    /// <summary>
    /// The connection runs through an SSH tunnel; <paramref name="tunnelAlive"/> says whether that is still up. For a provider whose text
    /// about a lost connection names a cause: the tunnel's end is another one, which Core tells.
    /// </summary>
    void RunsThroughTunnel(DbConnection connection, Func<bool> tunnelAlive) { }

    /// <summary>
    /// Creates and opens a physical connection. <paramref name="file"/> is the injected grant of a file profile (Phase
    /// D0c): the provider opens exactly that path in exactly that mode and never creates a file; Core checks the file's
    /// identity before and after. Server providers ignore it.
    /// </summary>
    Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct);

    Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct);
    string? CurrentDatabase(DbConnection connection);

    /// <summary>
    /// What a run of <paramref name="text"/> leaves on its connection for whoever uses it next: settings, temporary tables, locks, a
    /// role (ARCHITECTURE §6 rule 8). Read from the engine's tokens or AST before the text is sent; what the text does not settle
    /// counts as left. The database is not meant: Core follows that itself. Default: something, for an engine that does not say.
    /// </summary>
    SessionTrace LeavesOnSession(string text) => SessionTrace.Kept;

    /// <summary>
    /// Makes the connection as <see cref="OpenAsync"/> left it, but for its database: whatever earlier runs left on it is gone, and what the
    /// provider sets on a new connection is set again. Never called while a transaction is open. False = this engine, server or
    /// connection has no safe reset: the pool closes the connection instead. So it does after an exception or a cancel, with
    /// which nobody knows how far the reset came.
    /// </summary>
    Task<bool> ResetAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// The database the server has the connection in, asked of the server where it does not report a USE
    /// (<see cref="EngineTraits.DatabaseNotReported"/>), and what <see cref="CurrentDatabase"/> says from then on; null = in none.
    /// </summary>
    Task<string?> ReadDatabaseAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(CurrentDatabase(connection));

    string ServerVersion(DbConnection connection);
    Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct);

    /// <summary>Begin, commit, rollback, savepoints and state for every caller (Phase D0b).</summary>
    ITransactionControl Transactions { get; }

    /// <summary>
    /// Phase D2: messages the driver does not push by itself, read after each successful batch (MySQL / MariaDB: SHOW
    /// WARNINGS). None by default.
    /// </summary>
    Task<IReadOnlyList<ProviderMessage>> AfterBatchMessagesAsync(DbConnection connection, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderMessage>>([]);

    /// <summary>
    /// Phase D4: <see cref="AfterBatchMessagesAsync(DbConnection, CancellationToken)"/> with the batch that just ran, for
    /// messages that depend on it (Oracle: the compile errors of the PL/SQL unit a <c>CREATE</c> made, which the driver
    /// does not raise). <paramref name="returnedRows"/>: it gave a result set (MySqlConnector reports the warnings of any other
    /// statement itself). Lines are relative to <paramref name="batchText"/>; a message with <see cref="ProviderMessage.FailsRun"/> marks the run failed.
    /// </summary>
    Task<IReadOnlyList<ProviderMessage>> AfterBatchMessagesAsync(DbConnection connection, string batchText, bool returnedRows, CancellationToken ct) =>
        AfterBatchMessagesAsync(connection, ct);

    /// <summary>
    /// Phase D4: messages to read after a batch that failed on a connection still open (Oracle: the DBMS_OUTPUT lines a
    /// block printed before it raised, which would otherwise surface after some later statement). None by default; never
    /// errors of their own (a failure here is logged and dropped).
    /// </summary>
    Task<IReadOnlyList<ProviderMessage>> FailedBatchMessagesAsync(DbConnection connection, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderMessage>>([]);

    /// <summary>
    /// Phase D8: messages about the whole run, read once after its last statement (also one that failed) on a connection still open:
    /// what Cassandra's server traced. The time the run shows does not count it. The statements have ended, so a failure or a
    /// Cancel here never changes how the run ended. The provider bounds their number: they do not count toward the run's
    /// limit on messages. None by default.
    /// </summary>
    Task<IReadOnlyList<ProviderMessage>> AfterRunMessagesAsync(DbConnection connection, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderMessage>>([]);

    /// <summary>
    /// Phase D4: turns the engine's server-output buffer on or off for this connection (Oracle DBMS_OUTPUT), so that
    /// <see cref="AfterBatchMessagesAsync(DbConnection, string, CancellationToken)"/> reads it back. Called before the
    /// first batch of every run with the session's setting, and where the script toggles it. Nothing by default.
    /// </summary>
    Task SetServerOutputAsync(DbConnection connection, bool on, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Phase D4: driver settings for a user command, applied after its parameters were added and before it runs (Oracle:
    /// bind by name, fetch sizes). Nothing by default.
    /// </summary>
    void PrepareCommand(DbCommand command) { }

    /// <summary>
    /// The same with the run's options and its row limit, for an engine whose client has to know them before the statement is sent
    /// (Phase D8, Cassandra: rows are asked for page by page, so the client asks for no more than the limit). Core calls only this
    /// one; by default it is <see cref="PrepareCommand(DbCommand)"/>.
    /// </summary>
    /// <param name="maxRows">The rows the run shows of each result, 0 for all of them.</param>
    void PrepareCommand(DbCommand command, ExecuteOptions options, int maxRows) => PrepareCommand(command);

    /// <summary>
    /// Phase D4: the shape of each column of the reader's current result set where the provider knows better than the
    /// reader's CLR type and <see cref="DbColumn"/> (ODP.NET reports NUMBER(12,3) as Double and no precision); null
    /// entries (or a null list) keep the default mapping. Read once per result set, before any row.
    /// </summary>
    IReadOnlyList<ColumnShape?>? DescribeColumns(DbDataReader reader) => null;

    /// <summary>Forwards server info/notice/print messages. Dispose to unsubscribe.</summary>
    IDisposable SubscribeMessages(DbConnection connection, Action<ProviderMessage> onMessage);

    /// <summary>Errors from a failed command, with server line numbers where known (relative to <paramref name="commandText"/>).</summary>
    IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null);

    /// <summary>
    /// Classifies a connect-time TLS certificate validation failure so the UI can explain it clearly and offer an explicit
    /// recovery action; null for every other error (unreachable hosts, wrong credentials, TLS protocol mismatches).
    /// </summary>
    TlsCertError? ClassifyTlsCertificateError(Exception ex, Profile profile) => null;

    /// <summary>Statements to run before/after the user's batches for the given options (SET STATISTICS ...).</summary>
    (string? Before, string? After) SessionOptionsSql(ExecuteOptions options);

    void AddParameter(DbCommand command, QueryParameter parameter);

    /// <summary>Lets the provider override the default CLR-type → Arrow mapping for one column.</summary>
    ColumnHint GetColumnHint(DbColumn column);

    /// <summary>Reads a column flagged <see cref="ColumnHint.ProviderString"/> or a decimal that overflows System.Decimal.</summary>
    string? ReadAsString(DbDataReader reader, int ordinal);

    /// <summary>True when this result set is an actual-plan XML set (SET STATISTICS XML ON).</summary>
    bool IsPlanResultSet(DbDataReader reader);

    Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct);
    Task<DatabaseInfo[]> ListDatabasesAsync(DbConnection connection, CancellationToken ct);
    Task ValidateAsync(DbConnection connection, CancellationToken ct);

    /// <summary>Statement that cancels server work for this connection out of band.</summary>
    void Cancel(DbCommand command);

    /// <summary>
    /// Performance stress 2026-11-30 P2: <paramref name="error"/> is the error a statement ends with when
    /// <see cref="Cancel"/> stopped it (SQL Server's "Operation cancelled by user", PostgreSQL 57014, MySQL 1317), and
    /// nothing else — a dropped connection or the statement's own error is not. The row limit's stop swallows only this.
    /// </summary>
    bool IsCancelError(Exception error) => false;
}

/// <summary>
/// Per-engine facts as data (Phase D0e), so Core never branches on <see cref="Engine"/> for them: a new engine states its
/// own instead of silently taking SQL Server's or PostgreSQL's.
/// </summary>
public sealed record EngineTraits
{
    /// <summary>Display name ("SQL Server").</summary>
    public required string Name { get; init; }
    /// <summary>The database a session opens when the profile names none (PostgreSQL "postgres"; null = the login's default).</summary>
    public string? DefaultDatabase { get; init; }
    /// <summary>The schema unqualified names resolve to ("dbo", "public"); null where the engine has none.</summary>
    public string? DefaultSchema { get; init; }
    public int? DefaultPort { get; init; }
    /// <summary>The sign-in a new profile (or a connection string read for this engine) starts with.</summary>
    public required AuthKind DefaultAuth { get; init; }
    public required AuthKind[] AuthKinds { get; init; }
    public required LocationKind[] Locations { get; init; }
    /// <summary>
    /// The engine opens a file or memory itself instead of dialling a server (SQLite, DuckDB), so its driver runs every statement
    /// to its end on the thread that calls it: Core keeps a thread of the pool free for each of its connections (§7 "A thread for Cancel").
    /// </summary>
    public bool RunsInThisProcess => Locations.Any(l => l is LocationKind.File or LocationKind.Memory);
    /// <summary>
    /// How user-given names are matched against catalog names (refactor targets, compare column pairing) — not identity:
    /// identity keys (pools, caches, the store) always keep exact names, so distinct objects are never merged.
    /// SQL Server: case-insensitive (its default collations); PostgreSQL: exact (the catalog holds folded names).
    /// </summary>
    public required StringComparer NameMatch { get; init; }
    /// <summary>
    /// Phase D1: a command timeout the engine's driver needs whatever the profile says — Microsoft.Data.Sqlite uses the
    /// command timeout only as its lock-wait (SQLITE_BUSY) budget and retries forever at 0, so SQLite fixes it. Null = the
    /// profile's command timeout.
    /// </summary>
    public int? FixedCommandTimeoutS { get; init; }
    /// <summary>
    /// The engine holds one access mode per file in a process (DuckDB: one instance per file, read-only or with writes), so a
    /// tab's connection in the other mode waits for helper connections on the file to close (SessionManager, 2026-12-07).
    /// </summary>
    public bool OneAccessModePerFile { get; init; }
    /// <summary>
    /// Phase D4 (O6): why the engine cannot run on this computer at all (Oracle's driver has no Intel macOS build), or null.
    /// The engine is listed with the reason (the picker shows it disabled), and every profile of it is refused with it.
    /// </summary>
    public string? Unavailable { get; init; }
    /// <summary>
    /// Performance stress 2026-11-30 P2: the driver reads every row the server still sends before it leaves a result set
    /// it was not read to its end (SqlClient over TDS, Npgsql, MySqlConnector), so a result the row limit cut short
    /// costs the rest of its rows unless the statement is stopped (<see cref="IDialectService.IsPlainQuery"/>). False:
    /// closing the reader stops the server's work at once (Oracle's cursor, SQLite's and DuckDB's steps).
    /// </summary>
    public bool ReadsRemainingRows { get; init; }
    /// <summary>
    /// Phase D7: the driver's own cancel (a cancelled token, a command timeout) breaks the connection on this product, so a
    /// user batch is cancelled only through <see cref="IDbProvider.Cancel"/> and the driver gets no token to cancel it with
    /// (Core's registration still calls Cancel). TiDB: MySqlConnector follows its KILL QUERY with <c>SELECT SLEEP(0) INTO
    /// @var</c>, which TiDB cannot parse, and the connection is left unusable — an open transaction lost with it. Such a
    /// provider also sets <see cref="FixedCommandTimeoutS"/> to 0 and applies the profile's timeout itself.
    /// </summary>
    public bool CancelsOnlyThroughProvider { get; init; }
    /// <summary>
    /// The ids of the metadata's objects are made of their names (SQLite, DuckDB, the MySQL family), so a table that got another
    /// one's name has its id: Apply cannot tell the two apart by it, and a verdict given before is taken back
    /// (<see cref="IDbProvider.MovesTables"/>).
    /// </summary>
    public bool ObjectIdsAreNames { get; init; }
    /// <summary>
    /// A routine may begin the session's transaction, or end one the text began, and the text of a run does not show it (SQL Server's
    /// procedures). Where an edit verdict depends on that, <see cref="ITransactionControl.StateAsync"/> is asked between two batches, also inside the
    /// user's transaction: it must read no table, so that it waits for no lock, and it must begin nothing.
    /// </summary>
    public bool RoutinesMoveTransactions { get; init; }
    /// <summary>
    /// A query does not keep others from dropping or renaming its table until its rows are there (Oracle, TiDB), so the table may be gone when the
    /// first of them comes: what was replaced since the statement was sent counts, not since then.
    /// </summary>
    public bool ReadsHoldNoTable { get; init; }
    /// <summary>
    /// An open transaction may show the tables as they were when it first read, although another session has renamed or replaced one since: DuckDB,
    /// SQLite in WAL mode, and TiDB without its metadata lock (measured on 8.5.8; the lock is on unless the server's settings say otherwise).
    /// </summary>
    public bool TransactionsKeepOldTables { get; init; }
    /// <summary>
    /// The server does not tell the driver when a statement switches the database (TiDB sends no session tracking), so
    /// <see cref="IDbProvider.CurrentDatabase"/> proves nothing of a connection another run had: the pool sets the database at every
    /// reuse. One round trip each.
    /// </summary>
    public bool DatabaseNotReported { get; init; }
    /// <summary>
    /// Phase D8: a batch is one request, and its reader is there only once the server answered it. From then on what became of the
    /// statement is known, so a Cancel, rows that could not be shown or a connection lost while they were read never add that a
    /// write "may or may not have been applied" (Cassandra, whose client tells a conditional write's answer itself). False: a
    /// batch may still be running after its first result.
    /// </summary>
    public bool AnswerSettlesStatement { get; init; }
    /// <summary>
    /// Phase D8: a run may say with which consistency level its statements go, and ask the server to trace them (Cassandra:
    /// <see cref="ExecuteOptions.Consistency"/>, <see cref="ExecuteOptions.SerialConsistency"/>, <see cref="ExecuteOptions.Tracing"/>).
    /// False: Core refuses a run that asks for either, so nobody believes in a level that was never sent.
    /// </summary>
    public bool ConsistencyAndTracing { get; init; }
    /// <summary>
    /// Phase D9: the engine's language is commands, one on each line, and not SQL (the webview's <c>commandLines</c>). The warm-up
    /// hands such an engine no SQL of Querithm's own. Features that write SQL are the provider's to refuse (<see cref="IDbProvider.FeatureRefusal"/>).
    /// </summary>
    public bool CommandLines { get; init; }
}

/// <summary>What a batch may do to the names of tables: see <see cref="IDbProvider.MovesTables"/>.</summary>
/// <param name="Names">Taken from a table or given to one, as they are written; the schema is null where none is.</param>
/// <param name="Any">It cannot be told which: a routine, a block, a statement that is not read.</param>
/// <param name="Undone">It may roll back: names that earlier statements of the transaction moved mean again what they did before them.</param>
/// <param name="Settled">
/// No later rollback undoes what came before it: it begins or commits a transaction, or rolls all of it back. Never said where
/// transactions nest (SQL Server), so that a COMMIT may only count down.
/// </param>
/// <param name="Begins">It may open a transaction.</param>
/// <param name="Commits">It has a COMMIT, and behind it no transaction begins.</param>
/// <param name="Implicit">From it on, any statement on the connection may open a transaction (SQL Server's SET IMPLICIT_TRANSACTIONS), in later runs too.</param>
/// <param name="Skips">
/// The server may pass over statements, in later runs on the connection too, so that what a text says may not have happened (SQL Server's SET NOEXEC,
/// PARSEONLY, FMTONLY and SHOWPLAN_… ON).
/// </param>
public sealed record TableMoves(IReadOnlyList<(string? Schema, string Name)> Names, bool Any = false, bool Undone = false, bool Settled = false, bool Begins = false, bool Commits = false, bool Implicit = false, bool Skips = false)
{
    /// <summary>What stands before the result in its own batch, where a rollback after the result may undo it (<see cref="Undone"/>).</summary>
    public TableMoves? Before { get; init; }

    /// <summary>
    /// What stands behind the last ROLLBACK that surely ran and ended all that was open, where the whole batch was asked for (SQL Server);
    /// null where none did, or the batch itself <see cref="Skips"/>. The end of a later transaction concerns only this.
    /// </summary>
    public TableMoves? Since { get; init; }

    /// <summary>The last it says of <see cref="Implicit"/> turns that off again, in a statement that surely ran if the batch did.</summary>
    public bool Explicit { get; init; }

    /// <summary>It changes the structure of the database, whatever of it: what the version in a SQLite file counts.</summary>
    public bool Structure { get; init; }

    /// <summary>All <see cref="Names"/> are temporary tables': no other connection sees what it does with them.</summary>
    public bool Own { get; init; }

    public bool Moves => Any || Names.Count > 0;

    public static readonly TableMoves None = new([]);
    public static readonly TableMoves Unknown = new([], Any: true);
}

/// <summary>See <see cref="IDbProvider.LifetimeFor"/>.</summary>
public enum ConnectionLifetime { Pooled, SessionOwned }

/// <summary>What a run may leave on its connection (<see cref="IDbProvider.LeavesOnSession"/>).</summary>
public enum SessionTrace
{
    /// <summary>Nothing: anybody may use the connection next.</summary>
    None,
    /// <summary>Nothing the text shows, but it does not rule it out (a trigger, a function in a view): reset before anybody else uses it.</summary>
    Perhaps,
    /// <summary>The text leaves something its tab may count on in its next run: as before, and the connection stays the tab's while the pool has room for another.</summary>
    Kept,
}

/// <summary>Engine features that a provider may not implement (Phase D0a); see <see cref="IDbProvider.FeatureRefusal"/>.</summary>
public enum Feature
{
    ChangeDatabase, Transactions, DataEdit, Import, SchemaCompare, SchemaCompareApply, DataCompare, DataCompareApply, References, Monitor,
}

public enum ColumnHint
{
    Default,
    /// <summary>Read with <see cref="IDbProvider.ReadAsString"/> into Utf8.</summary>
    ProviderString,
    /// <summary>Read raw bytes (UDTs such as geography) into Binary.</summary>
    ProviderBytes,
    /// <summary>Unbounded string type (nvarchar(max), text, xml): LargeUtf8, truncated at 1 MB.</summary>
    LargeText,
    /// <summary>
    /// Phase D0f: the reported type is not a guarantee (SQLite declared types and affinity): one stable Utf8 column with
    /// lossless text per value and each value's storage class in a sibling column, never a typed builder a later row
    /// could break.
    /// </summary>
    Dynamic,
}

/// <summary>
/// Phase D4: one result column as the provider describes it (<see cref="IDbProvider.DescribeColumns"/>). The encoder
/// dispatches on <see cref="Clr"/> alone (a DateTime is a timestamp, whatever the type name says) and shows
/// <see cref="TypeName"/>. <see cref="OpenText"/> / <see cref="OpenBinary"/> stream a large value in chunks (checked for
/// cancel between them) instead of the reader's whole-value default; <see cref="TimestampMicros"/> reads a timestamp as
/// microseconds since 1970-01-01 (dates outside DateTime's range, such as Oracle's BC dates); <see cref="ReadOffset"/> reads a
/// DateTimeOffset column through the driver's own accessor.
/// </summary>
public sealed record ColumnShape(Type Clr, string TypeName, ColumnHint Hint = ColumnHint.Default, int? Precision = null, int? Scale = null)
{
    public Func<DbDataReader, int, TextReader>? OpenText { get; init; }
    public Func<DbDataReader, int, Stream>? OpenBinary { get; init; }
    public Func<DbDataReader, int, long>? TimestampMicros { get; init; }
    /// <summary>Phase D5: reads a <see cref="DateTimeOffset"/> column where the driver's <c>GetFieldValue&lt;DateTimeOffset&gt;</c> does not (ClickHouse.Driver).</summary>
    public Func<DbDataReader, int, DateTimeOffset>? ReadOffset { get; init; }
    /// <summary>
    /// Lead review of D5: a <see cref="ColumnHint.Dynamic"/> column's value as the provider reads it (instead of
    /// <c>GetValue</c>): ClickHouse reads String as bytes and returns text for UTF-8 and the bytes (a blob) otherwise.
    /// </summary>
    public Func<DbDataReader, int, object?>? ReadDynamic { get; init; }
}

/// <summary>A dynamically typed value's storage class, sent per cell in the <c>&lt;col&gt;__class</c> sibling (Phase D0f).</summary>
public enum StorageClass : byte { Null = 0, Integer = 1, Real = 2, Text = 3, Blob = 4 }

/// <param name="FailsRun">
/// An after-batch message that is the batch's own failure (Oracle: a compile error the driver does not raise), so the run is
/// Failed. False by default: other after-batch rows are shown only (MySQL's SHOW WARNINGS may still list an earlier statement's
/// error, such as a cancelled query's 1317, after a statement that does not clear the diagnostics area — D4 S13).
/// </param>
/// <param name="SaysOutcome">
/// It says what became of the statement, as far as that can be known (Cassandra: "applied", "not applied", "done", "may still be
/// applied"), so a run that was cancelled at the same moment adds no guess of its own. Such a run shows it also after a flood.
/// </param>
public sealed record ProviderMessage(
    Severity Severity,
    string Message,
    int? Line = null,
    string? Procedure = null,
    int? Number = null,
    int? State = null,
    int? Class = null,
    int? Column = null,
    bool FailsRun = false,
    bool SaysOutcome = false);
