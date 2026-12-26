using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Providers.Sqlite;

/// <summary>
/// SQLite (Phase D1): a granted database file (read-only unless the user allowed writes in the shell's dialog) or an
/// in-memory database, one connection per tab (session-owned, D0d), hardened before any user SQL. Schema and data compare
/// (D1): <see cref="SqliteSchemaCompare"/> and <see cref="SqliteDataCompare"/>.
/// </summary>
public sealed class SqliteProvider : IDbProvider
{
    /// <summary>How long a statement waits for another connection's lock before SQLITE_BUSY (the busy budget, seconds).</summary>
    public const int BusyTimeoutSeconds = 5;

    public Engine Engine => Engine.Sqlite;
    public Dialect Dialect => Dialect.Sqlite;
    public bool DatabaseScopedConnections => false;
    public IDialectService Language { get; } = new SqliteLanguageService();
    /// <summary>One statement per batch; the first error stops the script (later statements may depend on it).</summary>
    public bool StopOnBatchError => true;
    public IMetadataProvider Metadata { get; } = new SqliteMetadata();
    public IPlanProvider Plans { get; } = new SqlitePlans();
    public IObjectScripter Scripter { get; } = new SqliteScripter();
    public ITraceProvider? Trace => null;
    public IDebugProvider? Debugger => null;
    public IDataEditDialect DataEdit { get; } = new SqliteDataEdit();
    public IImportDialect Import { get; } = new SqliteImport();
    /// <summary>Phase D1: compare between granted files; a migration or sync script writes only where its tab's grant allows writes.</summary>
    public ISchemaCompareDialect? SchemaCompare { get; } = new SqliteSchemaCompare();
    public IDataCompareDialect? DataCompare { get; } = new SqliteDataCompare();
    public IReferenceFinder? References => SqliteCompletion.References;
    /// <summary>Completion Phase 2 slice 1b: the DDL a rename script needs (BEGIN … COMMIT, no foreign-key guard: renames rewrite references themselves).</summary>
    public IRenameScripts? RenameScripts { get; } = new SqliteRenameScripts();
    public IActivityProvider? Activity => null;
    public ITransactionControl Transactions { get; } = new SqliteTransactions();

    public EngineTraits Traits { get; } = new()
    {
        Name = "SQLite", DefaultDatabase = "main", DefaultSchema = "main", DefaultPort = null, DefaultAuth = AuthKind.None,
        AuthKinds = [AuthKind.None], Locations = [LocationKind.File, LocationKind.Memory],
        // SQLite compares identifiers case-insensitively (ASCII).
        NameMatch = AsciiNames.Comparer,
        // The driver's command timeout is its busy-retry budget only (a running statement is never timed out by it).
        FixedCommandTimeoutS = BusyTimeoutSeconds,
        ObjectIdsAreNames = true,
        TransactionsKeepOldTables = true,
    };

    public string? FeatureRefusal(Feature feature) => feature switch
    {
        Feature.ChangeDatabase => "A SQLite connection is one database file; open another file in a connection of its own.",
        Feature.Transactions => null,
        Feature.DataEdit => null,
        Feature.Import => null,
        Feature.SchemaCompare or Feature.SchemaCompareApply => null,
        Feature.DataCompare or Feature.DataCompareApply => null,
        Feature.References => null,
        Feature.Monitor => "A SQLite database is a file on this computer: there is no server activity to monitor.",
        _ => "Not available for SQLite.",
    };

    public string? ValidateProfile(Profile p)
    {
        if (p.Location is not (LocationKind.File or LocationKind.Memory)) return "A SQLite connection is a database file or an in-memory database.";
        return p.Auth != AuthKind.None ? "A SQLite database takes no sign-in." : null;
    }

    public ProductInfo Product(DbConnection connection) => new() { Name = "SQLite", Version = connection.ServerVersion };
    public ConnectionLifetime LifetimeFor(Profile profile) => ConnectionLifetime.SessionOwned;

    public (Profile Profile, string? Note) RouteThrough(Profile profile, string host, int port) => (profile, "A SQLite database is a file on this computer; there is no tunnel.");
    public (string Host, int Port, string? Refusal) TunnelTarget(Profile profile) => ("", 0, "A SQLite database is a file on this computer; it cannot go through an SSH tunnel.");

    public string BuildConnectionString(Profile profile, string? secret, string? database) =>
        throw new NotSupportedException("A SQLite connection is opened from its file grant, never from a connection string.");

    public ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis) =>
        throw new ArgumentException("A SQLite database is picked with the file dialog, not read from a connection string.");

    /// <summary>
    /// The statement is not one whose rows the text proves to be a table's (<see cref="ResultProof"/>): SQLite names one base table
    /// for every alias, the leftmost query's for a compound SELECT, and the tables under a view.
    /// </summary>
    public string? ResultEditRefusal(string batchText, int resultInBatch, SchemaSnapshot? snapshot) => SqliteResultShape.Read(batchText, snapshot).Refusal;

    /// <summary>
    /// The session's temporary views, one name a line: a name without a schema means such a view before the table it hides, the
    /// driver names the tables under it, and no metadata lists it. (A view of the file that the metadata does not hold yet
    /// needs no look: its tables are not the ones the text names.) Read only when the result has a table's column, and from the
    /// temp schema alone: reading main's (until 2026-12-16) opened a read snapshot in a transaction the user had only begun, so
    /// that a later INSERT failed with "database is locked", and waited a second time for a locked file.
    /// </summary>
    public string? OriginScope(DbConnection connection, IReadOnlyList<DbColumn> columns, string batchText, string? names)
    {
        if (!columns.Any(c => !string.IsNullOrEmpty(c.BaseTableName))) return null;
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM temp.sqlite_schema WHERE type = 'view'";
        using var reader = cmd.ExecuteReader();
        var views = new System.Text.StringBuilder();
        while (reader.Read()) views.Append(reader.GetString(0)).Append('\n');
        return views.ToString();
    }

    /// <summary>
    /// Of each table the driver names: the page it begins on and its text, and the schema's version. The reader of its rows is open, so
    /// a transaction the user began has its view of the file already.
    /// </summary>
    public string? TableMark(DbConnection connection, IReadOnlyList<DbColumn> columns)
    {
        var tables = columns.Where(c => !string.IsNullOrEmpty(c.BaseTableName) && !string.IsNullOrEmpty(c.BaseCatalogName)).Select(c => (c.BaseCatalogName!, c.BaseTableName!)).Distinct().ToList();
        if (tables.Count == 0) return null;
        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 1; // a result without rows holds no lock, and another program's may keep these questions waiting
        return string.Join('\0', tables.Select(t =>
        {
            var (version, page, text) = MarkOf(cmd, t.Item1, t.Item2);
            return string.Join('\u0001', t.Item1, t.Item2, version, page, text);
        }));
    }

    static (string Version, string Page, string Text) MarkOf(DbCommand cmd, string schema, string table)
    {
        var name = SqliteTokenizer.Quote(schema);
        cmd.Parameters.Clear();
        cmd.CommandText = $"PRAGMA {name}.schema_version";
        var version = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
        cmd.CommandText = $"SELECT rootpage, sql FROM {name}.sqlite_schema WHERE type = 'table' AND name = @t COLLATE NOCASE";
        cmd.Parameters.Add(new SqliteParameter("@t", table));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (version, r.GetInt64(0).ToString(CultureInfo.InvariantCulture), r.GetString(1)) : (version, "", "");
    }

    /// <summary>
    /// Ids are made of names here. A table with another text is another one or was altered; one that begins on another page is another one, or
    /// VACUUM moved it. One that was dropped and made again just so may begin on the page of the first: then only the schema's version is
    /// another, which every DDL changes, so that counts where no tab ran one.
    /// </summary>
    public Task<string?> AnotherTableAsync(DbCommand command, RowsTable rows, CancellationToken ct)
    {
        if (rows.ReadAgo == null) return Task.FromResult<string?>(null); // no rows of a result
        if (rows.Mark?.Split('\0').Select(m => m.Split('\u0001', 5)).FirstOrDefault(m => m.Length == 5 && Traits.NameMatch.Equals(m[0], rows.Schema) && Traits.NameMatch.Equals(m[1], rows.Table)) is not [_, _, var version, var page, var text])
            return Task.FromResult<string?>(rows.Unread);
        var now = MarkOf(command, rows.Schema, rows.Table);
        return Task.FromResult(now.Text.Length == 0 ? rows.Replaced : now.Text != text ? rows.Newer : now.Page != page || now.Version != version && !rows.StructureChanged ? rows.MayBeNewer : null);
    }

    public TableMoves MovesTables(string batchText, int afterResult, SchemaSnapshot? snapshot) => afterResult >= 0 ? TableMoves.None : SqliteResultShape.MovesTables(batchText);

    /// <summary>
    /// The base table and column SQLite reports for each result column (sqlite3_column_database_name / _table_name /
    /// _origin_name), matched to the snapshot's table of that schema and name: a temporary table hides main's of the same
    /// name, and is never edited as it. Where the driver names no schema, a name in both gives no origin.
    /// </summary>
    public TracedOrigins ResultOrigins(IReadOnlyList<DbColumn> columns, string batchText, int resultInBatch, SchemaSnapshot? snapshot, string? scope)
    {
        if (snapshot == null) return TracedOrigins.None;
        if (scope == null && columns.Any(c => !string.IsNullOrEmpty(c.BaseTableName))) return new TracedOrigins(null, "the session's temporary views could not be read, and one of them may hide a table of this query");
        var hiding = scope is { Length: > 0 } ? scope.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(AsciiNames.Comparer) : null;
        return SqliteResultShape.Read(batchText, snapshot, hiding).Keep(Named(columns, snapshot), [.. columns.Select(c => new DriverColumn(c.BaseCatalogName, c.BaseTableName, null, c.BaseColumnName, c.ColumnName))]);
    }

    /// <summary>
    /// Microsoft.Data.Sqlite looks each column's table up in the file for its schema. SQLite names a recursive CTE as the
    /// table of its own columns, so for <c>WITH RECURSIVE t … SELECT * FROM t</c> that failed the whole query with "no such
    /// table: t" (since 0.1.0). Such a result has names and types, and no table.
    /// </summary>
    public IReadOnlyList<DbColumn> ColumnSchema(DbDataReader reader)
    {
        try { return reader.GetColumnSchema(); }
        catch (SqliteException) { return [.. Enumerable.Range(0, reader.FieldCount).Select(i => new NamedColumn(reader.GetName(i), i))]; }
    }

    sealed class NamedColumn : DbColumn
    {
        public NamedColumn(string name, int ordinal) => (ColumnName, ColumnOrdinal) = (name, ordinal);
    }

    /// <summary>The origins the driver names.</summary>
    static TracedOrigins Named(IReadOnlyList<DbColumn> columns, SchemaSnapshot snapshot)
    {
        var origins = new ColumnOrigin?[columns.Count];
        // A table SQLite named but the snapshot does not hold, or a column it does not list (created or altered since it
        // was read): newer metadata traces it. A name in both main and temp never does.
        string? missing = null, twice = null;
        for (var i = 0; i < columns.Count; i++)
        {
            var table = columns[i].BaseTableName;
            var column = columns[i].BaseColumnName;
            if (string.IsNullOrEmpty(table) || string.IsNullOrEmpty(column)) continue;
            var database = columns[i].BaseCatalogName;
            var matches = snapshot.Objects.Where(o => o.Kind == ObjectKind.Table && AsciiNames.Comparer.Equals(o.Name, table)
                                                      && (string.IsNullOrEmpty(database) || string.Equals(o.Schema, database, StringComparison.OrdinalIgnoreCase))).Take(2).ToList();
            var own = table.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase);
            if (matches.Count == 2) twice ??= $"table {table} exists in more than one schema (main and temp), so its rows cannot be told apart";
            // sqlite_master and its kin are SQLite's own, and an attached database's tables are another file's: no snapshot
            // of this database lists them.
            else if (matches.Count == 0) { if (!own && !Attached(columns[i])) missing ??= table; }
            else if (matches[0].Columns?.FirstOrDefault(c => AsciiNames.Comparer.Equals(c.Name, column))?.Name is { } name) origins[i] = new ColumnOrigin(matches[0].Id, name);
            // rowid and its aliases are not listed columns: nothing newer metadata would add.
            else if (!RowIdNames.Contains(column)) missing ??= table;
        }
        return missing != null ? new TracedOrigins(origins, $"{missing} is not in this database's cached metadata as the file has it now", Stale: true) : new TracedOrigins(origins, twice);
    }

    static readonly HashSet<string> RowIdNames = new(["rowid", "oid", "_rowid_"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The column's database, where the driver reports one, is neither main nor temp: an ATTACHed file.</summary>
    static bool Attached(DbColumn c) =>
        !string.IsNullOrEmpty(c.BaseCatalogName) && !string.Equals(c.BaseCatalogName, "main", StringComparison.OrdinalIgnoreCase) && !string.Equals(c.BaseCatalogName, "temp", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Exactly the granted file in exactly its mode — never ReadWriteCreate, so a missing file is never created — or a
    /// private in-memory database. Pooling off (Core owns the one connection), private cache, a busy budget, then hardening.
    /// </summary>
    public async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        var b = new SqliteConnectionStringBuilder { Pooling = false, Cache = SqliteCacheMode.Private, DefaultTimeout = BusyTimeoutSeconds, ForeignKeys = true };
        if (profile.Location == LocationKind.Memory)
        {
            b.DataSource = ":memory:";
            b.Mode = SqliteOpenMode.Memory;
        }
        else
        {
            if (file == null) throw new InvalidOperationException("A SQLite file opens only through its grant.");
            b.DataSource = file.Path;
            b.Mode = file.Mode == FileAccessMode.ReadWrite ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly;
        }
        var c = new SqliteConnection(b.ToString());
        try
        {
            await c.OpenAsync(ct).ConfigureAwait(false);
            SqliteHardening.Apply(c);
            return c;
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct) =>
        string.Equals(database, "main", StringComparison.OrdinalIgnoreCase) ? Task.CompletedTask : throw new NotSupportedException(FeatureRefusal(Feature.ChangeDatabase));

    public string? CurrentDatabase(DbConnection connection) => "main";
    public string ServerVersion(DbConnection connection) => $"SQLite {connection.ServerVersion}";
    public Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<int?>(null);

    public IDisposable SubscribeMessages(DbConnection connection, Action<ProviderMessage> onMessage) => Nop.Instance;

    /// <summary>The engine runs in this process: its own error is always its answer.</summary>
    public bool OutcomeKnown(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is SqliteException) return true;
        return false;
    }

    /// <summary>The engine's error, with what to do about the cases a user meets (locks, read-only, refusals, cancel).</summary>
    public IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null)
    {
        if (ex is not SqliteException e) return [new ProviderMessage(Severity.Error, ex.Message)];
        var text = (e.SqliteErrorCode & 0xFF) switch
        {
            5 or 6 => $"The database is locked by another connection (waited {BusyTimeoutSeconds} s). Try again when it has finished writing. ({e.Message})",
            8 => $"The database is open read-only. Allow writes to this file for this connection to change it. ({e.Message})",
            9 => "The statement was cancelled.",
            SqliteHardening.SqliteAuth => $"Not allowed here: Querithm opens only the picked database file and keeps its protections on. ({e.Message})",
            11 or 26 => $"The file is not a valid SQLite database, or it is damaged. ({e.Message})",
            _ => e.Message,
        };
        return [new ProviderMessage(Severity.Error, text, Number: e.SqliteErrorCode)];
    }

    public (string? Before, string? After) SessionOptionsSql(ExecuteOptions options) => (null, null);

    public void AddParameter(DbCommand command, QueryParameter parameter)
    {
        // A bare ? has no name to bind to: number them the way SQLite does (?1, ?2, …), as the run dialog names them.
        if (command.Parameters.Count == 0) command.CommandText = SqliteTokenizer.NumberAnonymousParameters(command.CommandText);
        var name = parameter.Name.Length > 0 && parameter.Name[0] is ':' or '@' or '$' or '?' ? parameter.Name : ":" + parameter.Name;
        command.Parameters.Add(new SqliteParameter(name, parameter.IsNull ? DBNull.Value : (object?)parameter.Value ?? DBNull.Value));
    }

    /// <summary>Phase D0f: no SQLite column's reported type is a guarantee (affinity, mixed storage classes): all are dynamic.</summary>
    public ColumnHint GetColumnHint(DbColumn column) => ColumnHint.Dynamic;

    public string? ReadAsString(DbDataReader reader, int ordinal) => Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    public bool IsPlanResultSet(DbDataReader reader) => false;

    public Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(new Capabilities
    {
        Trace = CapabilityInfo.No("Querithm does not implement tracing for SQLite."),
        Debugger = CapabilityInfo.No("Querithm does not implement debugging for SQLite."),
        EstimatedPlan = CapabilityInfo.Yes,
        ActualPlan = CapabilityInfo.No("SQLite has no actual plans: EXPLAIN QUERY PLAN shows the planner's choice only."),
        CreateOrAlter = false,
        EncryptStrict = false,
        MajorVersion = int.TryParse(connection.ServerVersion.Split('.')[0], out var major) ? major : null,
        EngineEdition = "SQLite",
        CompletionTier = "tier1+tier2",
        Namespaces = NamespaceModel.Attached,
        Product = Product(connection),
    });

    public Task<DatabaseInfo[]> ListDatabasesAsync(DbConnection connection, CancellationToken ct) =>
        Task.FromResult(new[] { new DatabaseInfo { Name = "main", IsSystem = false, State = "ONLINE" } });

    public async Task ValidateAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1";
        await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    /// <summary>sqlite3_interrupt on the connection (SqliteCommand.Cancel does nothing): out of band, connection-wide.</summary>
    public void Cancel(DbCommand command)
    {
        if (command.Connection is SqliteConnection c) SqliteHardening.Interrupt(c);
    }

    sealed class Nop : IDisposable
    {
        public static readonly Nop Instance = new();
        public void Dispose() { }
    }
}
