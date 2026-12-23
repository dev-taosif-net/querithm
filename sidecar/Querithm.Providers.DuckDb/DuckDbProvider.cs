using System.Data.Common;
using System.Globalization;
using DuckDB.NET.Data;
using DuckDB.NET.Native;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.DuckDb;

namespace Querithm.Providers.DuckDb;

/// <summary>
/// DuckDB (Phase D3): a granted database file (read-only unless the user allowed writes in the shell's dialog) or an
/// in-memory database, one connection per tab (session-owned, D0d), opened under the file and configuration policy of
/// <see cref="DuckDbInstances"/> before any user SQL. Ships hidden behind the dev setting until its release gates pass.
/// <paramref name="memoryLimitBytes"/> and <paramref name="threads"/> override the instance defaults (tests only; the Host
/// passes neither): DuckDB's default thread count is the number of cores.
/// </summary>
public sealed class DuckDbProvider(string? dataDir = null, long? memoryLimitBytes = null, int? threads = null) : IDbProvider
{
    public Engine Engine => Engine.DuckDb;
    public Dialect Dialect => Dialect.DuckDb;
    public bool DatabaseScopedConnections => false;
    public IDialectService Language { get; } = new DuckDbLanguageService();
    /// <summary>One statement per batch; the first error stops the script (later statements may depend on it).</summary>
    public bool StopOnBatchError => true;
    public IMetadataProvider Metadata { get; } = new DuckDbMetadata();
    public IPlanProvider Plans { get; } = new DuckDbPlans();
    public IObjectScripter Scripter { get; } = new DuckDbScripter();
    public ITraceProvider? Trace => null;
    public IDebugProvider? Debugger => null;
    public IDataEditDialect DataEdit { get; } = new DuckDbDataEdit();
    public IImportDialect Import { get; } = new DuckDbImport();
    public ISchemaCompareDialect? SchemaCompare => null;
    public IDataCompareDialect? DataCompare => null;
    public IReferenceFinder? References => Querithm.Intelligence.DuckDb.DuckDbLanguageService.References;
    /// <summary>Completion Phase 2 slice 1b: no schema compare, but the DDL a rename script needs.</summary>
    public IRenameScripts? RenameScripts { get; } = new DuckDbRenameScripts();
    public IActivityProvider? Activity => null;
    public ITransactionControl Transactions { get; } = new DuckDbTransactions();

    public EngineTraits Traits { get; } = new()
    {
        Name = "DuckDB", DefaultDatabase = null, DefaultSchema = "main", DefaultPort = null, DefaultAuth = AuthKind.None,
        AuthKinds = [AuthKind.None], Locations = [LocationKind.File, LocationKind.Memory],
        // DuckDB keeps the case of names but compares them case-insensitively, quoted or not.
        NameMatch = StringComparer.OrdinalIgnoreCase,
        OneAccessModePerFile = true, // DuckDbInstances: one instance, one mode per file
    };

    public string? FeatureRefusal(Feature feature) => feature switch
    {
        Feature.ChangeDatabase => "A DuckDB connection is one database; open another file in a connection of its own.",
        Feature.Transactions => null,
        Feature.DataEdit => null,
        Feature.Import => null,
        Feature.SchemaCompare or Feature.SchemaCompareApply => "Schema compare is not available for DuckDB yet.",
        Feature.DataCompare or Feature.DataCompareApply => "Data compare is not available for DuckDB yet.",
        Feature.References => null,
        Feature.Monitor => "A DuckDB database runs inside Querithm: there is no server activity to monitor.",
        _ => "Not available for DuckDB.",
    };

    public string? ValidateProfile(Profile p)
    {
        if (p.Location is not (LocationKind.File or LocationKind.Memory)) return "A DuckDB connection is a database file or an in-memory database.";
        return p.Auth != AuthKind.None ? "A DuckDB database takes no sign-in." : null;
    }

    public ProductInfo Product(DbConnection connection) => new() { Name = "DuckDB", Version = connection.ServerVersion };
    public ConnectionLifetime LifetimeFor(Profile profile) => ConnectionLifetime.SessionOwned;

    public (Profile Profile, string? Note) RouteThrough(Profile profile, string host, int port) => (profile, "A DuckDB database is a file on this computer; there is no tunnel.");
    public (string Host, int Port, string? Refusal) TunnelTarget(Profile profile) => ("", 0, "A DuckDB database is a file on this computer; it cannot go through an SSH tunnel.");

    public string BuildConnectionString(Profile profile, string? secret, string? database) =>
        throw new NotSupportedException("A DuckDB connection is opened from its file grant, never from a connection string.");

    public ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis) =>
        throw new ArgumentException("A DuckDB database is picked with the file dialog, not read from a connection string.");

    /// <summary>One table read twice, a set operator, or a table of another catalog than the session's.</summary>
    public string? ResultEditRefusal(string batchText, int resultInBatch, SchemaSnapshot? snapshot) => DuckDbResultSources.EditRefusal(batchText, snapshot);

    /// <summary>The driver reports no base table or column: origins are predicted from the statement's tokens.</summary>
    public TracedOrigins ResultOrigins(IReadOnlyList<DbColumn> columns, string batchText, int resultInBatch, SchemaSnapshot? snapshot, string? scope)
    {
        if (snapshot == null || resultInBatch != 0) return TracedOrigins.None;
        // What ReadNamesAsync said stands after the session's own state.
        var moved = scope?.IndexOf(Moved) is >= 0 and var at ? scope[(at + 1)..] : "";
        // A view the metadata has as one is read as such.
        if (moved.Length > 0 && moved.Split('\0').FirstOrDefault(v => !snapshot.Objects.Any(o => o.Kind == ObjectKind.View && o.Name.Equals(v, StringComparison.OrdinalIgnoreCase)
            )) is { } view)
            return new TracedOrigins(null, $"{view} is a view now", Stale: true);
        var session = DuckDbResultSources.Session.Parse(scope?.Split(Moved)[0]);
        var traced = DuckDbResultSources.Trace(batchText, snapshot, Traits.DefaultSchema!, columns.Select(c => c.ColumnName).ToList(), session);
        return session == null && traced.Columns?.Any(c => c != null) == true ? new TracedOrigins(null, "the session's current schema could not be read, so which table this query read is not known") : traced;
    }

    const char Moved = '\u0002';

    public bool ChangesNames(string batchText, SchemaSnapshot? snapshot) => Querithm.Intelligence.PgSql.Structure.NameChanges.MoveNames(batchText, DuckDbResultSources.Code);

    /// <summary>The table names of the statement that a view has now: an earlier statement may have renamed the table and given its name away, which the metadata does not know yet.</summary>
    public async Task<string?> ReadNamesAsync(DbConnection connection, IReadOnlyList<string> batches, CancellationToken ct)
    {
        var tables = new List<string>();
        foreach (var text in batches)
        {
            if (DuckDbResultSources.AllTables(text) is not { } named) return IDbProvider.NamesUnknown;
            tables = [.. tables.Union(named, StringComparer.OrdinalIgnoreCase)];
            if (tables.Count > MaxAsked) return IDbProvider.NamesTooMany;
        }
        if (tables.Count == 0) return null;
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT view_name FROM duckdb_views() WHERE NOT internal AND lower(view_name) IN ({string.Join(", ", tables.Select((_, i) => $"lower($n{i})"))})";
        for (var i = 0; i < tables.Count; i++) cmd.Parameters.Add(new DuckDBParameter($"n{i}", tables[i]));
        var views = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) views.Add(r.GetString(0));
        return views.Count == 0 ? null : string.Join('\0', views);
    }

    const int MaxAsked = 64;

    /// <summary>Bare table names one result asks the temp schema for; a statement with more is not traced.</summary>
    const int MaxProbes = 16;

    /// <summary>
    /// Where the statement's names were looked up (<see cref="DuckDbResultSources.Session"/>), asked of the connection itself: USE, SET
    /// search_path and temporary tables are its own state, and the metadata may be older than they are. A temporary table is
    /// asked for by name (about 2 ms when there is none; listing duckdb_tables() took 119 ms in a database of 5,000 tables): a
    /// name that is not found fails while the query is bound, which leaves the user's transaction as it was (measured).
    /// </summary>
    public string? OriginScope(DbConnection connection, IReadOnlyList<DbColumn> columns, string batchText, string? names)
    {
        // A statement that names no table has not looked at the file: asking would take the snapshot of a transaction the user had
        // only begun, and it would not see what is committed until its first own read.
        if (DuckDbResultSources.AllTables(batchText) is not { Count: > 0 }) return null;
        var tables = DuckDbResultSources.BareTables(batchText);
        if (tables.Count > MaxProbes) return null;
        string database, schema, path;
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT current_database(), current_schema(), current_setting('search_path')";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            (database, schema, path) = (r.GetString(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2));
        }
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in tables)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT * FROM temp.main.{DuckDbTokenizer.Quote(name)} LIMIT 0";
            try
            {
                using var r = cmd.ExecuteReader();
                hidden.Add(name);
            }
            // No such temporary table. (The driver gives a prepare error no type; any other failure leaves the scope unread, which refuses.)
            catch (DuckDBException e) when (e.Message.StartsWith("Catalog Error", StringComparison.Ordinal)) { }
        }
        return new DuckDbResultSources.Session(database, schema, !path.Contains(','), hidden).Write() + (names == null ? "" : Moved + names);
    }

    /// <summary>Exactly the granted file in exactly its mode, or a private in-memory database, under the policy (DuckDbInstances).</summary>
    public async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        if (profile.Location != LocationKind.Memory && file == null) throw new InvalidOperationException("A DuckDB file opens only through its grant.");
        var c = await DuckDbInstances.OpenAsync(dataDir, profile.Location == LocationKind.Memory ? null : file, ct, memoryLimitBytes, threads).ConfigureAwait(false);
        try
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT current_database()";
            DuckDbMetadata.Remember(c, Convert.ToString(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) ?? "memory");
            return c;
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct) =>
        string.Equals(database, DuckDbMetadata.DatabaseOf(connection), StringComparison.OrdinalIgnoreCase) ? Task.CompletedTask : throw new NotSupportedException(FeatureRefusal(Feature.ChangeDatabase));

    public string? CurrentDatabase(DbConnection connection) => DuckDbMetadata.DatabaseOf(connection);
    public string ServerVersion(DbConnection connection) => $"DuckDB {connection.ServerVersion}";
    public Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<int?>(null);

    public IDisposable SubscribeMessages(DbConnection connection, Action<ProviderMessage> onMessage) => Nop.Instance;

    /// <summary>The engine runs in this process: its own error is always its answer.</summary>
    public bool OutcomeKnown(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is DuckDBException) return true;
        return false;
    }

    /// <summary>The engine's error, with what to do about the cases a user meets (refusals, locks, read-only, cancel, driver limits).</summary>
    public IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null)
    {
        var text = ex switch
        {
            DuckDBException { ErrorType: DuckDBErrorType.Interrupt } => "The statement was cancelled.",
            DuckDBException { ErrorType: DuckDBErrorType.Permission } e =>
                $"Not allowed here: Querithm opens only the picked database, with file access, extensions and settings locked. ({First(e.Message)})",
            DuckDBException e when e.Message.Contains("Could not set lock on file", StringComparison.OrdinalIgnoreCase) =>
                $"The database file is open in another program, and DuckDB lets only one program write to a file at a time. Close it there, or open the file read-only. ({First(e.Message)})",
            DuckDBException e when e.Message.Contains("read-only mode", StringComparison.OrdinalIgnoreCase) =>
                $"The database is open read-only. Allow writes to this file for this connection to change it. ({First(e.Message)})",
            DuckDBException e when e.Message.Contains("not a valid DuckDB database", StringComparison.OrdinalIgnoreCase)
                                   || e.Message.Contains("Corrupt", StringComparison.OrdinalIgnoreCase) =>
                $"The file is not a valid DuckDB database, or it is damaged. ({First(e.Message)})",
            DuckDBException e when e.Message.Contains("configuration has been locked", StringComparison.OrdinalIgnoreCase) =>
                $"DuckDB settings are fixed by Querithm for this connection: only schema and search_path can change. ({First(e.Message)})",
            DuckDBException e => First(e.Message),
            ArgumentException e when e.Message.Contains("Unrecognised type", StringComparison.OrdinalIgnoreCase) =>
                $"The DuckDB driver cannot read a column of this result ({e.Message}). Cast it to VARCHAR in the query to see it as text.",
            InvalidOperationException e when e.Message.Contains("infinite", StringComparison.OrdinalIgnoreCase) =>
                "The DuckDB driver cannot read an infinite date or timestamp. Cast that column to VARCHAR in the query to see it as text.",
            _ => ex.Message,
        };
        return [new ProviderMessage(Severity.Error, text)];
    }

    /// <summary>DuckDB errors carry a JSON tail and context lines after the first line; the first line is the message.</summary>
    static string First(string message)
    {
        var line = message.Split('\n')[0].Trim();
        return line.Length == 0 ? message : line;
    }

    public (string? Before, string? After) SessionOptionsSql(ExecuteOptions options) => (null, null);

    /// <summary>
    /// $name binds by name; ?, ?1 (the run dialog's name for the first ?) and $1 bind by position, in the order given.
    /// Values travel as VARCHAR and DuckDB casts them to the type the statement expects (never string substitution).
    /// </summary>
    public void AddParameter(DbCommand command, QueryParameter parameter)
    {
        var value = parameter.IsNull ? DBNull.Value : (object?)parameter.Value ?? DBNull.Value;
        var name = parameter.Name.TrimStart('$', ':', '@');
        var positional = name.Length == 0 || name[0] == '?' || char.IsAsciiDigit(name[0]);
        command.Parameters.Add(positional ? new DuckDBParameter(value) : new DuckDBParameter(name, value));
    }

    public ColumnHint GetColumnHint(DbColumn column) => DuckDbValues.Hint(column);
    public string? ReadAsString(DbDataReader reader, int ordinal) => DuckDbValues.Text(reader, ordinal);
    public bool IsPlanResultSet(DbDataReader reader) => false;

    public Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(new Capabilities
    {
        Trace = CapabilityInfo.No("Querithm does not implement tracing for DuckDB."),
        Debugger = CapabilityInfo.No("DuckDB has no stored procedures to debug."),
        EstimatedPlan = CapabilityInfo.Yes,
        ActualPlan = CapabilityInfo.Yes,
        CreateOrAlter = false,
        EncryptStrict = false,
        MajorVersion = int.TryParse(connection.ServerVersion.TrimStart('v').Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? major : null,
        EngineEdition = "DuckDB",
        CompletionTier = "tier1+tier2",
        Namespaces = NamespaceModel.Schemas,
        Product = Product(connection),
    });

    public Task<DatabaseInfo[]> ListDatabasesAsync(DbConnection connection, CancellationToken ct) =>
        Task.FromResult(new[] { new DatabaseInfo { Name = DuckDbMetadata.DatabaseOf(connection), IsSystem = false, State = "ONLINE" } });

    public async Task ValidateAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1";
        await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    /// <summary>DuckDBCommand.Cancel interrupts the connection's running query (duckdb_interrupt), out of band.</summary>
    public void Cancel(DbCommand command) => command.Cancel();

    sealed class Nop : IDisposable
    {
        public static readonly Nop Instance = new();
        public void Dispose() { }
    }
}
