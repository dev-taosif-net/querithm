using System.Data.Common;
using System.Runtime.CompilerServices;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// CockroachDB (Phase D6, exposed 2026-12-14) over Npgsql's PostgreSQL wire protocol. Its own <see cref="Engine"/> and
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

    readonly PostgresProvider _pg = new() { AcceptsCockroachDb = true };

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
    public ISchemaCompareDialect? SchemaCompare { get; } = new CockroachDbSchemaCompare();
    public IDataCompareDialect? DataCompare { get; } = new CockroachDbDataCompare();
    public IReferenceFinder? References { get; } = new Querithm.Intelligence.PgSql.CockroachDbReferenceFinder();
    public IRenameScripts? RenameScripts { get; } = new CockroachDbRenameScripts();
    public IActivityProvider? Activity { get; } = new CockroachDbActivity();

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
        // Schema compare on PostgreSQL's catalog reads with CockroachDB's differences (CockroachDbSchemaCompare); data
        // compare with key orders proven per type (CockroachDbDataCompare).
        Feature.SchemaCompare or Feature.SchemaCompareApply or Feature.DataCompare or Feature.DataCompareApply => null,
        // Find usages reads view and routine text (pg_depend is empty there); a rename is refused while one reads the target.
        Feature.References => null,
        // The cluster-wide session, query, transaction and lock views (CockroachDbActivity); waits, metrics, I/O and deadlocks degrade.
        Feature.Monitor => null,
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
        if (p.Auth is not (AuthKind.Password or AuthKind.Sql))
            return "CockroachDB signs in with a user name and password (SCRAM); certificate and single sign-on logins are not supported in Querithm yet.";
        return SshRefusal(p, OperatingSystem.IsMacOS());
    }

    /// <summary>
    /// Owner decision (2026-12-15), as ClickHouse does: macOS cannot say which process opened a loopback connection, so the SSH
    /// forward admits only the connections made while a connection opens. Npgsql sends a cancel request over a connection of
    /// its own later, which the forward would refuse; the driver's fallback then closes the tab's connection.
    /// </summary>
    internal static string? SshRefusal(Profile p, bool macOS) => p.Ssh != null && macOS ? MacSshRefusal : null;

    internal const string MacSshRefusal =
        "CockroachDB through an SSH tunnel is not available on macOS yet: the tunnel accepts only the connection made while connecting, and Cancel stops a query over a second connection, which the tunnel would refuse (the tab would lose its connection and any open transaction).";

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
        "This server is not CockroachDB (it answered as PostgreSQL). Use a PostgreSQL connection for it.";

    public async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        var conn = await _pg.OpenAsync(WithDefaults(profile), secret, database, file, ct).ConfigureAwait(false);
        try
        {
            Products.AddOrUpdate(conn, await DetectAsync(conn, (conn as NpgsqlConnection)?.PostgresParameters, ct).ConfigureAwait(false));
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Product detection (§6). The server must be CockroachDB: PostgreSQL wire compatibility is not CockroachDB's catalog,
    /// plans or transaction rules. CockroachDB names its product and version in the <c>crdb_version</c> run-time parameter
    /// at sign-in (measured on v26.2.13), so no round trip is needed; without it, or in a shape not read
    /// as CockroachDB's, one <c>SELECT version()</c> decides (a PostgreSQL server is refused there).
    /// </summary>
    internal static async Task<ProductInfo> DetectAsync(DbConnection conn, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
    {
        if (parameters?.GetValueOrDefault("crdb_version") is { } reported && ParseVersion(reported) is (true, var fromParameter))
            return new ProductInfo { Name = "CockroachDB", Version = fromParameter };
        string? text;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT version()";
            text = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        }
        var (crdb, version) = ParseVersion(text);
        if (!crdb) throw new NotCockroachDbException(NotCockroachRefusal);
        return new ProductInfo { Name = "CockroachDB", Version = version };
    }

    /// <summary>The server answered as PostgreSQL, not CockroachDB.</summary>
    public sealed class NotCockroachDbException(string message) : InvalidOperationException(message);

    public string BuildConnectionString(Profile profile, string? secret, string? database) => _pg.BuildConnectionString(WithDefaults(profile), secret, database);
    public void ForgetConnections(string profileId) => _pg.ForgetConnections(profileId);
    public (Profile Profile, string? Note) RouteThrough(Profile profile, string host, int port) => _pg.RouteThrough(WithDefaults(profile), host, port);
    public (string Host, int Port, string? Refusal) TunnelTarget(Profile profile) => _pg.TunnelTarget(WithDefaults(profile));

    /// <summary>
    /// libpq keywords and URIs as PostgreSQL reads them (CockroachDB's own connection strings are postgresql:// URIs). A
    /// Kerberos Service Name is not applied (OPEN-ITEMS 2026-12-08): CockroachDB signs in by password here, and PostgreSQL's
    /// reading turned the profile to Kerberos, which saving then refused.
    /// </summary>
    public ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis)
    {
        var r = _pg.ParseConnectionString(connectionString, basis);
        var named = r.Profile.Options?.ContainsKey("kerberosServiceName") == true;
        if (r.Profile.Auth != AuthKind.Kerberos && !named) return r;
        var options = r.Profile.Options is { } o ? new Dictionary<string, string>(o) : null;
        options?.Remove("kerberosServiceName");
        var profile = r.Profile with { Auth = r.Profile.Auth == AuthKind.Kerberos ? AuthKind.Password : r.Profile.Auth, Options = options };
        return r with { Profile = profile, NotApplied = r.NotApplied.Contains("Kerberos Service Name") ? r.NotApplied : [.. r.NotApplied, "Kerberos Service Name"] };
    }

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
        PostgresProvider.Proven(PgResultShape.ReadCockroach(batchText, snapshot), columns, snapshot, oid => oid is >= FirstUserId and < FirstVirtualId, Reach(columns, scope));

    /// <summary>By the name as the server reads it now: the catalog's rows are the ones of a REPEATABLE READ transaction's beginning.</summary>
    public async Task<string?> AnotherTableAsync(DbCommand command, RowsTable rows, CancellationToken ct)
    {
        command.CommandText = "SELECT to_regclass(@name)::oid::bigint";
        ((NpgsqlCommand)command).Parameters.Add(new NpgsqlParameter("name", NpgsqlTypes.NpgsqlDbType.Text) { Value = DataEdit.Quote(rows.Schema) + "." + DataEdit.Quote(rows.Table) });
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is long id && id == rows.ObjectId ? null : rows.Replaced;
    }

    public bool ChangesNames(string batchText, SchemaSnapshot? snapshot) => PgResultShape.ChangesNames(batchText);

    /// <summary>
    /// Which table each name of the statement is on this connection now. CockroachDB plans a view as its query, so a view the
    /// metadata does not hold (made a moment ago, or first on a search_path that was set) gives the columns of the tables
    /// under it, one of which may have the view's own name. to_regclass answers NULL for a name it does not find.
    /// </summary>
    public async Task<string?> ReadNamesAsync(DbConnection connection, IReadOnlyList<string> batches, CancellationToken ct)
    {
        var tables = new List<(string? Schema, string Name)>();
        foreach (var text in batches)
        {
            if (PgResultShape.CockroachTables(text) is not { } named) return IDbProvider.NamesUnknown;
            tables = [.. tables.Union(named)];
            if (tables.Count > 64) return IDbProvider.NamesTooMany;
        }
        if (tables.Count == 0) return null;
        await using var cmd = ((NpgsqlConnection)connection).CreateCommand();
        cmd.CommandText = $"SELECT {string.Join(", ", tables.Select((_, i) => $"COALESCE(to_regclass(${i + 1})::oid::int8, 0)"))}, current_setting('default_transaction_use_follower_reads') = 'on'";
        static string Quoted(string n) => "\"" + n.Replace("\"", "\"\"") + "\"";
        foreach (var (schema, name) in tables) cmd.Parameters.Add(new NpgsqlParameter { Value = (schema == null ? "" : Quoted(schema) + ".") + Quoted(name) });
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return IDbProvider.NamesUnknown;
        if (r.GetBoolean(tables.Count)) return IDbProvider.NamesPast;
        return string.Join('\0', tables.Select((t, i) => $"{r.GetInt64(i)}:{t.Schema}.{t.Name}"));
    }

    static Func<string?, string, int, string?>? Reach(IReadOnlyList<DbColumn> columns, string? names)
    {
        if (names == null) return null;
        var ids = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var entry in names.Split('\0'))
            if (entry.IndexOf(':') is > 0 and var at && uint.TryParse(entry.AsSpan(0, at), out var id)) ids[entry[(at + 1)..]] = id;
        return (schema, name, column) => ids.TryGetValue($"{schema}.{name}", out var id) && id != 0 && columns[column] is Npgsql.Schema.NpgsqlDbColumn c && c.TableOID == id ? null
            : $"{name} is another table or a view here than the one these columns come from (SET search_path, or an object made a moment ago)";
    }

    /// <summary>CockroachDB's first user descriptor id, and where its virtual catalog tables' ids begin (v26.2).</summary>
    const uint FirstUserId = 100, FirstVirtualId = 4_000_000_000;

    public string? ResultEditRefusal(string batchText, int resultInBatch, SchemaSnapshot? snapshot) => Querithm.Intelligence.PgSql.PgResultShape.ReadCockroach(batchText, snapshot).Refusal;

    /// <summary>A 40003 (result is ambiguous) from a COMMIT or from a statement that committed on its own.</summary>
    public bool OutcomeUnknown(Exception ex) => ex is CommitOutcomeUnknownException || ex is PostgresException { SqlState: CockroachDbErrors.AmbiguousResult };

    public Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct) =>
        throw new NotSupportedException("CockroachDB connections stay in one database here; Core opens a pool per database.");

    public string? CurrentDatabase(DbConnection connection) => connection.Database;

    public string ServerVersion(DbConnection connection) => $"CockroachDB {Product(connection).Version}".TrimEnd();

    /// <summary>
    /// No numeric session id (§16 D6): CockroachDB's session id is 128 bits (32 hex characters), so the monitor reads it
    /// itself (<see cref="CockroachDbActivity.IdentityAsync"/>, <c>current_setting('session_id')</c>) and keys on it.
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

    /// <summary><c>system</c>: every cluster has it, nobody can drop it, and any user may connect to it. There is no template1, and 26.2 refuses nobody for CONNECT.</summary>
    public string? ListingDatabaseAfter(Exception refused) => _pg.ListingDatabaseAfter(refused) != null ? "system" : null;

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

    public SessionTrace LeavesOnSession(string text) => PgSessionTrace.Read(text, cockroach: true);
    /// <summary>DISCARD ALL, as on PostgreSQL (measured on 26.2: settings, role, temporary tables and prepared statements go).</summary>
    public Task<bool> ResetAsync(DbConnection connection, CancellationToken ct) => _pg.ResetAsync(connection, ct);

    /// <summary>Npgsql's CancelRequest, out of band; CockroachDB serves it on the node the connection reached (§7 step 4).</summary>
    public void Cancel(DbCommand command) => command.Cancel();
}
