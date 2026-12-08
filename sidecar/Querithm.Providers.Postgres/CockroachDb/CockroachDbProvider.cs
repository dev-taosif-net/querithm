using System.Data.Common;
using System.Runtime.CompilerServices;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// CockroachDB (Phase D6, hidden engine) over Npgsql's PostgreSQL wire protocol. Its own <see cref="Engine"/> and
/// <see cref="Dialect"/> (language calls route by dialect, §16 D6), living in the PostgreSQL provider's assembly: the
/// transport — data sources, TLS and SSH routing, cleartext refusal, notices, parameters, value reading — is the
/// PostgreSQL provider's, reached through <see cref="_pg"/> with CockroachDB's defaults (port 26257, database
/// <c>defaultdb</c>). What CockroachDB does differently is its own: product detection (a PostgreSQL server is refused),
/// catalog markers, text plans, transaction state, the 40001 / 40003 outcomes, the guard's extra statements, and the
/// features left out until proven on the pinned fixture (<see cref="FeatureRefusal"/>).
/// </summary>
public sealed class CockroachDbProvider : IDbProvider
{
    public const int DefaultPort = 26257;
    public const string DefaultDatabaseName = "defaultdb";

    readonly PostgresProvider _pg = new();

    /// <summary>The product a connection reported at open (its <c>version()</c>), until the connection is collected.</summary>
    static readonly ConditionalWeakTable<DbConnection, ProductInfo> Products = new();

    public Engine Engine => Engine.CockroachDb;
    public Dialect Dialect => Dialect.CockroachDb;
    public bool StopOnBatchError => true;
    public bool DatabaseScopedConnections => true;
    public IDialectService Language { get; } = new CockroachDbLanguageService();
    public IMetadataProvider Metadata { get; } = new CockroachDbMetadata();
    public IPlanProvider Plans { get; } = new CockroachDbPlans();
    public IObjectScripter Scripter { get; } = new CockroachDbScripter();
    public ITraceProvider? Trace => null;
    public IDebugProvider? Debugger => null;
    public IDataEditDialect DataEdit { get; } = new CockroachDbDataEdit();
    public IImportDialect Import { get; } = new CockroachDbImport();
    public ISchemaCompareDialect? SchemaCompare => null;
    public IDataCompareDialect? DataCompare => null;
    public IReferenceFinder? References { get; } = new Querithm.Intelligence.PgSql.CockroachDbReferenceFinder();
    public IRenameScripts? RenameScripts { get; } = new CockroachDbRenameScripts();
    public IActivityProvider? Activity => null;

    /// <summary>
    /// Features not yet proven against the pinned fixture are refused with the reason (CLAUDE.md §2), in the sidecar as well
    /// as in the UI; each has an OPEN-ITEMS entry with what proving it takes.
    /// </summary>
    public string? FeatureRefusal(Feature feature) => feature switch
    {
        Feature.Transactions => null,
        // A pool per database, as on PostgreSQL: the tab's database list switches it (USE / SET database are refused).
        Feature.ChangeDatabase => null,
        // Grid edit: keys from the primary key, crdb_internal_mvcc_timestamp as the row version (CockroachDbDataEdit).
        Feature.DataEdit => null,
        // Import into a table: batched INSERTs, no DDL inside the load (CockroachDbImport).
        Feature.Import => null,
        Feature.SchemaCompare or Feature.SchemaCompareApply =>
            "Schema compare is not available for CockroachDB yet: its catalog (column families, hash-sharded and partial indexes, regions) needs its own compare rules.",
        Feature.DataCompare or Feature.DataCompareApply =>
            "Data compare is not available for CockroachDB yet: keyed reads in one consistent snapshot on both sides are not yet proven on CockroachDB.",
        // Find usages reads view and routine text (pg_depend is empty there); a rename is refused while one reads the target.
        Feature.References => null,
        Feature.Monitor =>
            "The activity monitor is not available for CockroachDB: its session and lock views (crdb_internal) are closed to ordinary sessions from v26, and the PostgreSQL views it would read are empty there.",
        _ => "Not available for CockroachDB yet.",
    };

    public ConnectionLifetime LifetimeFor(Profile profile) => ConnectionLifetime.Pooled;

    public EngineTraits Traits { get; } = new()
    {
        Name = "CockroachDB", DefaultDatabase = DefaultDatabaseName, DefaultSchema = "public", DefaultPort = DefaultPort, DefaultAuth = AuthKind.Password,
        AuthKinds = [AuthKind.Password], Locations = [LocationKind.Server], NameMatch = StringComparer.Ordinal,
        ReadsRemainingRows = true,
    };

    public string? ValidateProfile(Profile p)
    {
        if ((p.Location ?? LocationKind.Server) != LocationKind.Server) return "A CockroachDB profile connects to a server; it has no file or memory location.";
        // Sql is accepted as the same password sign-in (connection strings and older profiles say so).
        return p.Auth is AuthKind.Password or AuthKind.Sql ? null : "CockroachDB signs in with a user name and password (SCRAM); certificate and single sign-on logins are not supported in Querithm yet.";
    }

    /// <summary>The profile as the PostgreSQL transport reads it: CockroachDB's port and database when the profile names none.</summary>
    static Profile WithDefaults(Profile p) => p with
    {
        Port = p.Port is > 0 ? p.Port : DefaultPort,
        DatabaseDefault = string.IsNullOrWhiteSpace(p.DatabaseDefault) ? DefaultDatabaseName : p.DatabaseDefault,
    };

    public ProductInfo Product(DbConnection connection) =>
        Products.TryGetValue(connection, out var p) ? p : new ProductInfo { Name = "CockroachDB", Version = null };

    /// <summary>"CockroachDB CCL v26.2.13 (x86_64-…)" → (true, "26.2.13"); a PostgreSQL version() → (false, null).</summary>
    internal static (bool IsCockroach, string? Version) ParseVersion(string? text)
    {
        if (text == null || !text.StartsWith("CockroachDB", StringComparison.Ordinal)) return (false, null);
        var v = text.IndexOf(" v", StringComparison.Ordinal);
        if (v < 0) return (true, null);
        var end = text.IndexOf(' ', v + 2);
        return (true, end < 0 ? text[(v + 2)..] : text[(v + 2)..end]);
    }

    internal static int? Major(string? version) =>
        version != null && int.TryParse(version.Split('.')[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var m) ? m : null;

    public const string NotCockroachRefusal =
        "This server is not CockroachDB (it answered as PostgreSQL). Use a PostgreSQL profile for it.";

    public async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        var conn = await _pg.OpenAsync(WithDefaults(profile), secret, database, file, ct).ConfigureAwait(false);
        try
        {
            // Product detection (§6): one round trip at open. The server must be CockroachDB: PostgreSQL wire compatibility
            // is not CockroachDB's catalog, plans or transaction rules.
            string? text;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT version()";
                text = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            }
            var (crdb, version) = ParseVersion(text);
            if (!crdb) throw new NotCockroachDbException(NotCockroachRefusal);
            Products.AddOrUpdate(conn, new ProductInfo { Name = "CockroachDB", Version = version });
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The server answered as PostgreSQL, not CockroachDB.</summary>
    public sealed class NotCockroachDbException(string message) : InvalidOperationException(message);

    public string BuildConnectionString(Profile profile, string? secret, string? database) => _pg.BuildConnectionString(WithDefaults(profile), secret, database);
    public void ForgetConnections(string profileId) => _pg.ForgetConnections(profileId);
    public (Profile Profile, string? Note) RouteThrough(Profile profile, string host, int port) => _pg.RouteThrough(WithDefaults(profile), host, port);
    public (string Host, int Port, string? Refusal) TunnelTarget(Profile profile) => _pg.TunnelTarget(WithDefaults(profile));

    /// <summary>libpq keywords and URIs as PostgreSQL reads them (CockroachDB's own connection strings are postgresql:// URIs).</summary>
    public ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis) => _pg.ParseConnectionString(connectionString, basis);

    /// <summary>The PostgreSQL keywords; the default port says CockroachDB (26257) rather than PostgreSQL (5432).</summary>
    public ConnectionStringAffinity ConnectionStringAffinity(IReadOnlyDictionary<string, string> keywords)
    {
        var pg = _pg.ConnectionStringAffinity(keywords);
        var distinctive = pg.Distinctive - (ConnectionStringKeywords.HasPort(keywords, 5432) ? 1 : 0) + (ConnectionStringKeywords.HasPort(keywords, DefaultPort) ? 1 : 0);
        return new ConnectionStringAffinity(distinctive, pg.Conventional);
    }

    /// <summary>
    /// As on PostgreSQL (RowDescription names each column's table and attnum), with CockroachDB's ids: user tables have
    /// descriptor ids from 100 (measured v26.2: 106, 108, …) and its virtual catalogs ids near 2^32, so a table the snapshot
    /// does not hold yet is called stale in that range rather than from PostgreSQL's 16384.
    /// </summary>
    public TracedOrigins ResultOrigins(IReadOnlyList<DbColumn> columns, string batchText, int resultInBatch, SchemaSnapshot? snapshot, string? scope) =>
        PostgresProvider.Origins(columns, snapshot, oid => oid is >= FirstUserId and < FirstVirtualId);

    /// <summary>CockroachDB's first user descriptor id, and where its virtual catalog tables' ids begin (v26.2).</summary>
    const uint FirstUserId = 100, FirstVirtualId = 4_000_000_000;

    public string? ResultEditRefusal(string batchText, int resultInBatch, SchemaSnapshot? snapshot) => _pg.ResultEditRefusal(batchText, resultInBatch, snapshot);

    /// <summary>A 40003 (result is ambiguous) from a COMMIT or from a statement that committed on its own.</summary>
    public bool OutcomeUnknown(Exception ex) => ex is CommitOutcomeUnknownException || ex is PostgresException { SqlState: CockroachDbErrors.AmbiguousResult };

    public Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct) =>
        throw new NotSupportedException("CockroachDB connections stay in one database here; Core opens a pool per database.");

    public string? CurrentDatabase(DbConnection connection) => connection.Database;

    public string ServerVersion(DbConnection connection) => $"CockroachDB {Product(connection).Version}".TrimEnd();

    /// <summary>
    /// No session identity (§16 D6): Npgsql's process id is CockroachDB's cancel key, not a session id, and the session
    /// views that would map one (crdb_internal) are closed from v26; nothing reads a CockroachDB session id yet (no monitor).
    /// </summary>
    public Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<int?>(null);

    public ITransactionControl Transactions => CockroachDbTransactions.Instance;

    public IDisposable SubscribeMessages(DbConnection connection, Action<ProviderMessage> onMessage) => _pg.SubscribeMessages(connection, onMessage);

    public TlsCertError? ClassifyTlsCertificateError(Exception ex, Profile profile)
    {
        if (_pg.ClassifyTlsCertificateError(ex, profile) is not { } pg) return null;
        var endpoint = TlsCertificateClassifier.FormatEndpoint(profile.Host, profile.Port, DefaultPort);
        return pg with
        {
            Engine = Engine.CockroachDb,
            Host = endpoint,
            Message = $"Connected to CockroachDB at {endpoint}, but its TLS certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(pg.Reason)}). Provide the cluster's CA certificate file (ca.crt) under Encryption, check the host name, or switch Encryption to Require.",
        };
    }

    /// <summary>The PostgreSQL translation, with CockroachDB's own words first for a retry error or an ambiguous commit, and its name for a refused product.</summary>
    public IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null)
    {
        if (ex is NotCockroachDbException) return [new ProviderMessage(Severity.Error, ex.Message)];
        var messages = _pg.TranslateException(ex, commandText).ToList();
        if (messages.Count > 0)
        {
            var first = messages[0].Message.Replace("Connected to PostgreSQL", "Connected to CockroachDB", StringComparison.Ordinal);
            if (CockroachDbErrors.Explanation(ex) is { } explanation) first = explanation + "\n" + first;
            messages[0] = messages[0] with { Message = first };
        }
        return messages;
    }

    public (string? Before, string? After) SessionOptionsSql(ExecuteOptions options) => (null, null);
    public void AddParameter(DbCommand command, QueryParameter parameter) => _pg.AddParameter(command, parameter);
    public ColumnHint GetColumnHint(DbColumn column) => _pg.GetColumnHint(column);
    public string? ReadAsString(DbDataReader reader, int ordinal) => _pg.ReadAsString(reader, ordinal);
    public bool IsPlanResultSet(DbDataReader reader) => false;

    public Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct)
    {
        var product = Product(connection);
        return Task.FromResult(new Capabilities
        {
            Trace = CapabilityInfo.No("Trace (Extended Events) is SQL Server only."),
            Debugger = CapabilityInfo.No("CockroachDB has no step debugger for routines."),
            EstimatedPlan = CapabilityInfo.Yes,
            ActualPlan = new CapabilityInfo { Available = true, Reason = "EXPLAIN ANALYZE runs the query (inside a rolled-back transaction)." },
            CreateOrAlter = false,
            EncryptStrict = false,
            MajorVersion = Major(product.Version),
            EngineEdition = "CockroachDB",
            CompletionTier = "tier1+tier2",
            Product = product,
        });
    }

    /// <summary>Every database the login may connect to; <c>system</c> and <c>postgres</c> are the cluster's own.</summary>
    public async Task<DatabaseInfo[]> ListDatabasesAsync(DbConnection connection, CancellationToken ct) =>
        await CockroachDbErrors.ReadAsync(async t =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT datname, datname IN ('system','postgres') FROM pg_database WHERE datallowconn AND NOT datistemplate ORDER BY 2, 1";
            await using var r = await cmd.ExecuteReaderAsync(t).ConfigureAwait(false);
            var list = new List<DatabaseInfo>();
            while (await r.ReadAsync(t).ConfigureAwait(false)) list.Add(new DatabaseInfo { Name = r.GetString(0), IsSystem = r.GetBoolean(1), State = "ONLINE" });
            return list.ToArray();
        }, ct).ConfigureAwait(false);

    public Task ValidateAsync(DbConnection connection, CancellationToken ct) => _pg.ValidateAsync(connection, ct);

    /// <summary>Npgsql's CancelRequest, out of band; CockroachDB serves it on the node the connection reached (§7 step 4).</summary>
    public void Cancel(DbCommand command) => command.Cancel();
}
