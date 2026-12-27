using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Providers.Postgres;

/// <summary>PostgreSQL via Npgsql (§2). A database is a separate connection, so pools are per (profile, database) (§6).</summary>
public sealed class PostgresProvider : IDbProvider
{
    /// <summary>
    /// A data source (each with the resolver that reads user composites Npgsql cannot map) per profile and connection
    /// identity: the connection string without its password (L19). The profile is part of the key (8a review), so two
    /// profiles with the same settings never replace each other's entry. The password is never in the source's connection
    /// string: a password provider sends the entry's current one at each open, so a changed password or a refreshed Entra
    /// token (a new value every time) updates the entry instead of replacing the source. A source leaves the cache when its
    /// profile is forgotten or it is the least recently used past <see cref="MaxDataSources"/>, and is disposed only once
    /// the last connection made from it has closed (<see cref="SourceEntry.Open"/>): disposing it under an open connection
    /// failed that connection's next command.
    /// </summary>
    internal sealed class SourceEntry
    {
        public NpgsqlDataSource Source { get; set; } = null!;
        /// <summary>What the password provider sends for the next open (null = none in the connection string).</summary>
        public volatile string? Password;
        public long LastUse { get; set; }
        /// <summary>Connections made from the source and not closed yet, opens in flight included.</summary>
        public int Open;
        public bool Retired;
        public bool Disposed;
    }

    /// <summary>At most this many data sources stay cached; the least recently used one goes first.</summary>
    internal const int MaxDataSources = 64;

    static readonly object SourcesGate = new();
    static readonly Dictionary<string, SourceEntry> Sources = new(StringComparer.Ordinal);
    static long _uses;

    internal static int CachedDataSources { get { lock (SourcesGate) return Sources.Count; } }

    internal static string[] CacheSnapshot() { lock (SourcesGate) return [.. Sources.Keys]; }

    static string KeyPrefix(string profileId) => profileId + "\u001f";

    /// <summary>The cached source for the profile's connection string (made on first use), with its password set to the string's.</summary>
    internal static NpgsqlDataSource DataSourceFor(string profileId, string connectionString, string? tlsHost = null) => EntryFor(profileId, connectionString, lease: false, tlsHost).Source;

    /// <summary>Test seam: the password the source's provider sends for the next open.</summary>
    internal static string? PasswordOf(NpgsqlDataSource source) { lock (SourcesGate) return Sources.Values.FirstOrDefault(e => e.Source == source)?.Password; }

    /// <param name="tlsHost">
    /// The host name the server's certificate is checked against when it is not the one dialled (an SSH forward on
    /// 127.0.0.1, PT5-4): Npgsql's VerifyFull compares the certificate with the TLS target host, which this sets.
    /// </param>
    static SourceEntry EntryFor(string profileId, string connectionString, bool lease, string? tlsHost = null)
    {
        var identity = new NpgsqlConnectionStringBuilder(connectionString);
        var password = identity.Password;
        identity.Remove("Password");
        var key = KeyPrefix(profileId) + identity.ConnectionString + (tlsHost == null ? "" : "\u001fTLS=" + tlsHost);
        var retired = new List<SourceEntry>();
        SourceEntry entry;
        lock (SourcesGate)
        {
            if (!Sources.TryGetValue(key, out entry!))
            {
                while (Sources.Count >= MaxDataSources)
                {
                    var oldest = Sources.MinBy(kv => kv.Value.LastUse);
                    Sources.Remove(oldest.Key);
                    oldest.Value.Retired = true;
                    retired.Add(oldest.Value);
                }
                // Building is in-memory work (no I/O), so it may happen under the lock: concurrent first opens build only one.
                var made = new SourceEntry();
                var b = new NpgsqlDataSourceBuilder(identity.ConnectionString);
#pragma warning disable NPG9001 // experimental plugin API (see UnreadableUserTypesAsTextResolverFactory)
                b.AddTypeInfoResolverFactory(new UnreadableUserTypesAsTextResolverFactory());
#pragma warning restore NPG9001
                // Npgsql allows one source of passwords: a Passfile named in the profile's options stays the only one.
                if (string.IsNullOrEmpty(identity.Passfile))
                    b.UsePasswordProvider(_ => made.Password ?? "", (_, _) => ValueTask.FromResult(made.Password ?? ""));
                b.UseSslClientAuthenticationOptionsCallback(o => SetTls(o, tlsHost));
                made.Source = b.Build();
                Sources[key] = entry = made;
            }
            entry.Password = password;
            entry.LastUse = ++_uses;
            if (lease) entry.Open++;
        }
        foreach (var r in retired) DisposeIfIdle(r);
        return entry;
    }

    /// <summary>
    /// What Querithm changes in the handshake's options, which Npgsql has filled before (its own validation callback included):
    /// the name behind a tunnel, and that no address named in the certificate is dialled.
    /// </summary>
    internal static void SetTls(System.Net.Security.SslClientAuthenticationOptions o, string? tlsHost)
    {
        if (tlsHost != null) o.TargetHost = tlsHost;
        o.CertificateChainPolicy = ServerCertificate.HandshakePolicy(o.CertificateRevocationCheckMode);
    }

    /// <summary>
    /// A connection made from the cached source, which stays alive until the connection, once opened, closes — or, for one
    /// whose open failed, until <paramref name="release"/> runs (once either way).
    /// </summary>
    internal static NpgsqlConnection CreateConnection(string profileId, string connectionString, out Action release, string? tlsHost = null)
    {
        var entry = EntryFor(profileId, connectionString, lease: true, tlsHost);
        var done = 0;
        void Release()
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            lock (SourcesGate) entry.Open--;
            DisposeIfIdle(entry);
        }
        release = Release;
        NpgsqlConnection conn;
        try { conn = entry.Source.CreateConnection(); }
        catch
        {
            Release();
            throw;
        }
        // An opened connection releases its lease when it closes (Close, Dispose, or Npgsql breaking it all leave Open);
        // one that never opened is released by the caller (Npgsql has no Disposed event).
        conn.StateChange += (_, e) => { if (e.OriginalState == System.Data.ConnectionState.Open && e.CurrentState != System.Data.ConnectionState.Open) Release(); };
        return conn;
    }

    static void DisposeIfIdle(SourceEntry e)
    {
        lock (SourcesGate)
        {
            if (!e.Retired || e.Open > 0 || e.Disposed) return;
            e.Disposed = true;
        }
        e.Source.Dispose();
    }

    /// <summary>
    /// Drops every data source the profile used (disconnect, delete, a changed setting); each is disposed once its last
    /// connection has closed, so a connection still open (an idle pooled one, a tab's transaction) keeps working.
    /// </summary>
    public void ForgetConnections(string profileId)
    {
        List<SourceEntry> retired;
        lock (SourcesGate)
        {
            var keys = Sources.Keys.Where(k => k.StartsWith(KeyPrefix(profileId), StringComparison.Ordinal)).ToList();
            retired = keys.Select(k => Sources[k]).ToList();
            foreach (var k in keys) Sources.Remove(k);
            foreach (var e in retired) e.Retired = true;
        }
        foreach (var r in retired) DisposeIfIdle(r);
    }

    public Engine Engine => Engine.Pg;
    public Dialect Dialect => Dialect.Pg;
    public bool StopOnBatchError => true;
    public bool DatabaseScopedConnections => true;
    public IDialectService Language { get; } = new PgLanguageService();
    public IMetadataProvider Metadata { get; } = new PostgresMetadata();
    public IPlanProvider Plans { get; } = new PostgresPlans();
    public IObjectScripter Scripter { get; } = new PostgresScripter();
    public ITraceProvider? Trace => null;
    public IDebugProvider? Debugger { get; } = new PlDebugger();
    public IDataEditDialect DataEdit { get; } = new PostgresDataEdit();
    public IImportDialect Import { get; } = new PostgresImport();
    public ISchemaCompareDialect? SchemaCompare { get; } = new PostgresSchemaCompare();
    public IDataCompareDialect? DataCompare { get; } = new PostgresDataCompare();
    public IReferenceFinder? References { get; } = new Querithm.Intelligence.PgSql.PgReferenceFinder();
    public IActivityProvider? Activity { get; }

    public PostgresProvider() => Activity = new PostgresActivity(DataEdit);

    /// <summary>Every Phase D0a feature is implemented for PostgreSQL; server-dependent limits come from <see cref="GetCapabilitiesAsync"/>.</summary>
    public string? FeatureRefusal(Feature feature) => null;

    public ConnectionLifetime LifetimeFor(Profile profile) => ConnectionLifetime.Pooled;

    public EngineTraits Traits { get; } = new()
    {
        Name = "PostgreSQL", DefaultDatabase = "postgres", DefaultSchema = "public", DefaultPort = 5432, DefaultAuth = AuthKind.Password,
        AuthKinds = [AuthKind.Password, AuthKind.Kerberos, AuthKind.EntraToken], Locations = [LocationKind.Server], NameMatch = StringComparer.Ordinal,
        ReadsRemainingRows = true, // Npgsql consumes the rest of the result up to ReadyForQuery (P2)
    };

    public string? ValidateProfile(Profile p)
    {
        if ((p.Location ?? LocationKind.Server) != LocationKind.Server) return "A PostgreSQL profile connects to a server; it has no file or memory location.";
        // Password with an empty secret still covers trust/peer authentication; Sql is accepted as the same password sign-in.
        return p.Auth is AuthKind.None ? "PostgreSQL needs a sign-in: password/SCRAM (an empty password covers trust or peer), Kerberos or an Entra token." : null;
    }

    public ProductInfo Product(DbConnection connection) => new() { Name = "PostgreSQL", Version = ((NpgsqlConnection)connection).PostgreSqlVersion.ToString() };

    public string BuildConnectionString(Profile p, string? secret, string? database)
    {
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = p.Host ?? "localhost",
            Port = p.Port is > 0 ? p.Port.Value : 5432,
            Database = database ?? p.DatabaseDefault ?? "postgres",
            Username = p.Username,
            Timeout = p.TimeoutS ?? 15,
            CommandTimeout = p.CommandTimeoutS ?? 0,
            Pooling = false, // Core pools physical connections (§6)
            ApplicationName = p.Options?.GetValueOrDefault("appName") ?? "Querithm",
            // §13 rule 2: SSL Mode=Require by default; VerifyFull offered with a CA path.
            SslMode = p.TlsMode switch
            {
                TlsMode.Disable => SslMode.Disable,
                TlsMode.Prefer or TlsMode.Optional => SslMode.Prefer,
                TlsMode.VerifyCa => SslMode.VerifyCA,
                TlsMode.VerifyFull => SslMode.VerifyFull,
                _ => SslMode.Require,
            },
        };
        if (!string.IsNullOrEmpty(p.CaPath)) b.RootCertificate = p.CaPath;
        // PT5-1: without a checked certificate, whoever answers may be a TLS-terminating MITM, which can ask for the password
        // in clear text (AuthenticationCleartextPassword). Every other method is still accepted (SCRAM, MD5, Kerberos/GSS,
        // SSPI, trust), so md5 and scram servers keep working; a verified certificate (VerifyCA / VerifyFull) allows
        // cleartext too (LDAP / RADIUS / PAM servers, Azure Entra tokens). Channel binding stays Prefer (Npgsql's default):
        // Require would refuse servers without SCRAM-SHA-256-PLUS.
        if (b.SslMode is SslMode.Require or SslMode.Prefer or SslMode.Allow) b.RequireAuth = NoCleartextAuth;
        if (p.Auth is AuthKind.Password or AuthKind.Sql or AuthKind.EntraToken) b.Password = secret;
        if (p.Auth is AuthKind.Kerberos && !string.IsNullOrEmpty(p.Options?.GetValueOrDefault("kerberosServiceName")))
            b.KerberosServiceName = p.Options!["kerberosServiceName"];
        return b.ConnectionString;
    }

    /// <summary>Npgsql's Require Auth list: every method but cleartext "password".</summary>
    internal const string NoCleartextAuth = "ScramSHA256,MD5,GSS,SSPI,None";

    /// <summary>
    /// Set by <see cref="RouteThrough"/> only: the real server name its certificate is checked against when the driver
    /// dials an SSH forward. Read only for a loopback host, so a stored option cannot retarget a direct connection.
    /// </summary>
    internal const string TunnelTlsHostOption = "tunnelTlsHost";

    internal static string? TunnelTlsHost(Profile p) =>
        p.Options?.GetValueOrDefault(TunnelTlsHostOption) is { Length: > 0 } h && System.Net.IPAddress.TryParse(p.Host, out var ip) && System.Net.IPAddress.IsLoopback(ip) ? h : null;

    /// <summary>One TCP host; several hosts (failover lists) or a Unix socket directory cannot go through one SSH forward.</summary>
    public (string Host, int Port, string? Refusal) TunnelTarget(Profile p)
    {
        var host = (p.Host ?? "localhost").Trim();
        var port = p.Port is > 0 ? p.Port.Value : 5432;
        if (host.Contains(',')) return (host, port, "Several hosts (a failover list) cannot share one SSH tunnel; give one host.");
        if (host.StartsWith('/') || host.StartsWith('@')) return (host, port, "A Unix socket path cannot go through an SSH tunnel; give the server's TCP host.");
        return (host, port, null);
    }

    /// <summary>
    /// The driver dials the forward on 127.0.0.1; Verify full still checks the certificate against the real server name
    /// (PT5-4), which the TLS handshake is given as its target host (<see cref="TunnelTlsHostOption"/>).
    /// </summary>
    public (Profile Profile, string? Note) RouteThrough(Profile p, string host, int port)
    {
        var routed = p with { Host = host, Port = port };
        if (p.TlsMode != TlsMode.VerifyFull) return (routed, null);
        var options = new Dictionary<string, string>(p.Options ?? []) { [TunnelTlsHostOption] = (p.Host ?? "localhost").Trim() };
        return (routed with { Options = options }, null);
    }

    // Keywords ParseConnectionString maps onto profile fields; anything else the driver knows is reported as not applied.
    static readonly HashSet<string> Mapped = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Port", "Database", "Username", "Password", "SSL Mode", "Root Certificate", "Timeout", "Command Timeout",
        "Application Name", "Kerberos Service Name",
    };

    // libpq URI query parameters and the Npgsql keyword each one becomes.
    static readonly Dictionary<string, string> UriParams = new(StringComparer.OrdinalIgnoreCase)
    {
        ["host"] = "Host", ["port"] = "Port", ["dbname"] = "Database", ["user"] = "Username", ["password"] = "Password",
        ["sslmode"] = "SSL Mode", ["sslrootcert"] = "Root Certificate", ["connect_timeout"] = "Timeout",
        ["application_name"] = "Application Name", ["krbsrvname"] = "Kerberos Service Name",
    };

    // Npgsql's own spellings: MySqlConnector reads Host and Username too, but its documentation (and SQL Server's) says
    // Server and User ID.
    static readonly HashSet<string> OwnSpellings = new(StringComparer.OrdinalIgnoreCase) { "Host", "Username", "User Name" };
    static readonly HashSet<string> Conventional = new(StringComparer.OrdinalIgnoreCase) { "Host", "Username", "Database", "Password", "Port" };

    public ConnectionStringAffinity ConnectionStringAffinity(IReadOnlyDictionary<string, string> keywords) => new(
        ConnectionStringKeywords.CountKeys(keywords, OwnSpellings) + (ConnectionStringKeywords.HasPort(keywords, 5432) ? 1 : 0),
        ConnectionStringKeywords.CountKeys(keywords, Conventional));

    public ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis)
    {
        var uriUnknown = new List<string>();
        var text = connectionString.Trim();
        if (text.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
            text = FromUri(text, uriUnknown);

        var k = ConnectionStringKeywords.Apply(text, () => new NpgsqlConnectionStringBuilder());
        var b = k.Builder;
        var p = basis;
        var options = new Dictionary<string, string>(basis.Options ?? []);
        string? secret = null;

        var notes = new List<string>();
        if (k.Has("Host"))
        {
            p = p with { Host = NullIfEmpty(b.Host), Port = k.Has("Port") ? b.Port : null };
            if (FailoverNote(p.Host) is { } failover) notes.Add(failover);
        }
        else if (k.Has("Port")) p = p with { Port = b.Port };
        if (k.Has("Database")) p = p with { DatabaseDefault = NullIfEmpty(b.Database) };
        if (k.Has("Username")) p = p with { Username = NullIfEmpty(b.Username) };
        if (k.Has("Password"))
        {
            secret = NullIfEmpty(b.Password);
            // An Azure access token also travels as the password, so that choice is kept.
            if (p.Auth is not (AuthKind.Password or AuthKind.EntraToken)) p = p with { Auth = AuthKind.Password };
        }
        else if (k.Has("Kerberos Service Name")) p = p with { Auth = AuthKind.Kerberos };
        if (k.Has("Kerberos Service Name")) SetOption(options, "kerberosServiceName", NullIfEmpty(b.KerberosServiceName));

        // A mode the string does not name keeps the editor's (Require by default, §13 rule 2; M3); a weaker one is reported.
        if (k.Has("SSL Mode"))
        {
            p = p with
            {
                TlsMode = b.SslMode switch
                {
                    SslMode.Disable => TlsMode.Disable,
                    SslMode.Allow or SslMode.Prefer => TlsMode.Prefer,
                    SslMode.VerifyCA => TlsMode.VerifyCa,
                    SslMode.VerifyFull => TlsMode.VerifyFull,
                    _ => TlsMode.Default,
                },
            };
            if (b.SslMode == SslMode.Disable) notes.Add(WeakTls.NotEncrypted("SSL Mode=Disable"));
            else if (b.SslMode is SslMode.Allow or SslMode.Prefer) notes.Add(WeakTls.Downgradable($"SSL Mode={b.SslMode}"));
        }
        if (k.Has("Root Certificate"))
        {
            p = p with { CaPath = NullIfEmpty(b.RootCertificate) };
            if (p.CaPath != null) notes.Add(CaFileNote("Root Certificate", p.CaPath)); // PT5-2
        }
        if (k.Has("Timeout")) p = p with { TimeoutS = b.Timeout };
        if (k.Has("Command Timeout")) p = p with { CommandTimeoutS = b.CommandTimeout };
        if (k.Has("Application Name")) SetOption(options, "appName", NullIfEmpty(b.ApplicationName));

        return new ParseConnectionStringResult
        {
            Profile = p with { Options = options.Count > 0 ? options : null },
            Secret = secret,
            Unknown = [.. uriUnknown, .. k.Unknown],
            NotApplied = [.. k.Named.Where(n => !Mapped.Contains(n))],
            Notes = [.. notes],
        };
    }

    // The protocol's RowDescription names each column's table OID and attnum, so origins are exact and free.
    /// <summary>The statement is not one whose rows the text proves to be a table's (<see cref="ResultProof"/>): a self-join has one table OID for every alias.</summary>
    public string? ResultEditRefusal(string batchText, int resultInBatch, SchemaSnapshot? snapshot) => PgResultShape.Read(batchText).Refusal;

    /// <summary>By the name as the server reads it now: the catalog's rows are the ones of a REPEATABLE READ transaction's beginning.</summary>
    public async Task<string?> AnotherTableAsync(DbCommand command, RowsTable rows, CancellationToken ct)
    {
        command.CommandText = "SELECT to_regclass(@name)::oid::bigint";
        ((NpgsqlCommand)command).Parameters.Add(new NpgsqlParameter("name", NpgsqlTypes.NpgsqlDbType.Text) { Value = DataEdit.Quote(rows.Schema) + "." + DataEdit.Quote(rows.Table) });
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is long id && id == rows.ObjectId ? null : rows.Replaced;
    }

    /// <summary>OIDs below this belong to the system catalogs (PostgreSQL's FirstNormalObjectId): no snapshot lists them.</summary>
    const uint FirstUserOid = 16384;

    public TracedOrigins ResultOrigins(IReadOnlyList<DbColumn> columns, string batchText, int resultInBatch, SchemaSnapshot? snapshot, string? scope) =>
        scope == BackslashesEscape && batchText.Contains('\\')
            ? new TracedOrigins(null, "standard_conforming_strings is off, so a backslash in the query may end a string elsewhere than Querithm reads it")
            : Proven(PgResultShape.Read(batchText), columns, snapshot, oid => oid >= FirstUserOid);

    const string BackslashesEscape = "standard_conforming_strings=off";

    /// <summary>How the server reads a backslash in <c>'…'</c>: it reports the setting on every change, so nothing is asked.</summary>
    public string? OriginScope(DbConnection connection, IReadOnlyList<DbColumn> columns, string batchText, string? names) =>
        connection is NpgsqlConnection pg && pg.PostgresParameters.TryGetValue("standard_conforming_strings", out var on) && on == "off" ? BackslashesEscape : null;

    /// <summary>The origins the server names, as far as the statement confirms them.</summary>
    /// <param name="reach">See <see cref="ResultProof.Keep"/>.</param>
    internal static TracedOrigins Proven(ResultProof proof, IReadOnlyList<DbColumn> columns, SchemaSnapshot? snapshot, Func<uint, bool> isUserTable, Func<string?, string, int, string?>? reach = null)
    {
        var origins = Origins(columns, snapshot, isUserTable);
        if (origins.Columns is not { } found) return origins;
        var tables = new Dictionary<long, SnapObject?>();
        foreach (var id in found.Select(o => o?.ObjectId).OfType<long>().Distinct())
            if (snapshot!.Objects.First(x => x.Id == id) is { Note: PostgresMetadata.ParentNote } parent)
                return new TracedOrigins(null, $"other tables inherit from {parent.Schema}.{parent.Name}: their rows are shown with its own and may have the same key — query the table the row is in");
        return proof.Keep(origins, [.. found.Select((o, i) =>
        {
            if (o == null) return default;
            if (!tables.TryGetValue(o.ObjectId, out var t)) tables[o.ObjectId] = t = snapshot!.Objects.First(x => x.Id == o.ObjectId);
            // The server gives the column by its number: the name is the metadata's, and the result's own name tells when it is old.
            return new DriverColumn(t!.Schema, t.Name, null, o.Column, columns[i].ColumnName);
        })], reach);
    }

    /// <summary>The origins RowDescription gives; <paramref name="isUserTable"/> says which table OIDs a snapshot should hold.</summary>
    internal static TracedOrigins Origins(IReadOnlyList<DbColumn> columns, SchemaSnapshot? snapshot, Func<uint, bool> isUserTable)
    {
        if (snapshot == null) return TracedOrigins.None;
        var byId = snapshot.Objects.GroupBy(o => o.Id).ToDictionary(g => g.Key, g => g.First());
        var origins = new ColumnOrigin?[columns.Count];
        // A user table the server named but the snapshot does not hold (created, or dropped and created again, since it
        // was read: a new OID), or a column it does not list: newer metadata traces it. A temporary table is never listed.
        string? missing = null;
        for (var i = 0; i < columns.Count; i++)
        {
            if (columns[i] is not Npgsql.Schema.NpgsqlDbColumn { TableOID: > 0 } c) continue;
            if (byId.TryGetValue(c.TableOID, out var obj))
            {
                if (obj.Columns == null) continue; // listed without columns (a sequence): nothing to trace, nothing newer to read
                var col = obj.Columns.FirstOrDefault(x => x.Ordinal == c.ColumnAttributeNumber);
                if (col != null) origins[i] = new ColumnOrigin(obj.Id, col.Name);
                else if (c.ColumnAttributeNumber > 0) missing ??= $"{obj.Schema}.{obj.Name}";
            }
            else if (isUserTable(c.TableOID) && c.ColumnAttributeNumber > 0 && c.BaseSchemaName?.StartsWith("pg_", StringComparison.Ordinal) != true)
                missing ??= string.IsNullOrEmpty(c.BaseTableName) ? "the table this query reads"
                    : string.IsNullOrEmpty(c.BaseSchemaName) ? c.BaseTableName : $"{c.BaseSchemaName}.{c.BaseTableName}";
        }
        return missing == null ? new TracedOrigins(origins)
            : new TracedOrigins(origins, $"{missing} is not in this database's cached metadata as the server has it now", Stale: true);
    }

    /// <summary>
    /// postgres://user:password@host:port/database?param=value → Npgsql keywords (single host only). As in libpq, host and
    /// port may also come from the query (<c>postgresql:///db?host=h&amp;port=26257</c>), which overrides the authority; a
    /// parameter without a value, or a port that is not one, is listed as not applied (<see cref="ConnectionStringKeywords.Tokenize"/>
    /// skips it the same way, so the ranking and the profile read one port).
    /// </summary>
    static string FromUri(string text, List<string> unknown)
    {
        if (ConnectionStringKeywords.PostgresUri(text) is not { } uri)
            throw new ArgumentException("Not a valid postgres:// URI (multi-host URIs are not supported).");
        var authorityHost = uri.Host == ConnectionStringKeywords.NoHost ? "" : uri.Host;
        var query = ConnectionStringKeywords.PostgresUriQuery(uri).ToList();
        if (authorityHost.Length == 0 && !query.Any(q => string.Equals(q.Name, "host", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(q.Value)))
            throw new ArgumentException("Not a valid postgres:// URI: it names no host (multi-host URIs are not supported).");
        var b = new DbConnectionStringBuilder();
        if (authorityHost.Length > 0) b["Host"] = authorityHost.Trim('[', ']');
        if (uri.Port > 0) b["Port"] = uri.Port.ToString(CultureInfo.InvariantCulture);
        if (uri.UserInfo.Length > 0)
        {
            var colon = uri.UserInfo.IndexOf(':');
            b["Username"] = Uri.UnescapeDataString(colon < 0 ? uri.UserInfo : uri.UserInfo[..colon]);
            if (colon >= 0) b["Password"] = Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]);
        }
        var db = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        if (db.Length > 0) b["Database"] = db;
        foreach (var (name, value) in query)
        {
            if (!UriParams.TryGetValue(name, out var keyword)) unknown.Add(name);
            else if (value == null) unknown.Add($"{name} (no value)");
            else if (keyword == "Port")
            {
                if (ConnectionStringKeywords.PostgresUriPort(value) is { } port) b[keyword] = port;
                else unknown.Add($"{name} (invalid value)");
            }
            // libpq spells modes verify-full / verify-ca; Npgsql's enum has no hyphen.
            else b[keyword] = keyword == "SSL Mode" ? value.Replace("-", "") : value;
        }
        return b.ConnectionString;
    }

    static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>PT5-2: a pasted CA file replaces the system's trusted CAs for this connection.</summary>
    internal static string CaFileNote(string keyword, string path) =>
        $"{keyword}={path}: the server's certificate is checked against the CA file {path} instead of the system's trusted CAs; remove it unless you know that file is your server's CA.";

    /// <summary>
    /// PT9-3: a host list (Npgsql tries each in turn) can put decoys in front of the server actually used, and the editor,
    /// the tab and the status bar show only the start of it; the note names every host.
    /// </summary>
    internal static string? FailoverNote(string? hostList)
    {
        if (hostList == null || !hostList.Contains(',')) return null;
        var hosts = hostList.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return $"This connection string names {hosts.Length} servers, tried in order until one answers: {string.Join(", ", hosts)}. Check that each one is a server you mean to use.";
    }

    static void SetOption(Dictionary<string, string> options, string key, string? value)
    {
        if (value == null) options.Remove(key);
        else options[key] = value;
    }

    public async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        var connectionString = BuildConnectionString(profile, secret, database);
        // The lease keeps the source alive from here until the connection closes, so a ForgetConnections meanwhile cannot
        // dispose it under the open.
        var conn = CreateConnection(profile.Id, connectionString, out var release, profile.TlsMode == TlsMode.VerifyFull ? TunnelTlsHost(profile) : null);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            if (!AcceptsCockroachDb && IsCockroachDb(conn.PostgresParameters)) throw new NotSupportedException(CockroachDbUnderPostgresRefusal);
            return conn;
        }
        catch (Exception ex)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            release();
            if (IsRefusedCleartext(ex)) throw new NpgsqlException(CleartextRefused, ex);
            throw;
        }
    }

    /// <summary>
    /// Set by the CockroachDB provider, which opens through this one. A PostgreSQL profile refuses a CockroachDB server
    /// (owner decision 2026-12-14, when CockroachDB left the dev setting): its catalog reads fail on columns CockroachDB
    /// lacks (xmin), and its plans and transaction rules are CockroachDB's, which only a CockroachDB profile handles.
    /// </summary>
    internal bool AcceptsCockroachDb { get; init; }

    /// <summary>
    /// CockroachDB reports a <c>crdb_version</c> run-time parameter at sign-in (PostgreSQL never does), so the check needs
    /// no round trip.
    /// </summary>
    internal static bool IsCockroachDb(IReadOnlyDictionary<string, string> parameters) => parameters.ContainsKey("crdb_version");

    public const string CockroachDbUnderPostgresRefusal = "This server is CockroachDB. Use a CockroachDB connection for it: a PostgreSQL connection cannot read CockroachDB's catalog, plans and transaction rules.";

    internal const string CleartextRefused =
        "This server asked for the password in plain text, which Querithm sends only over a verified connection: set Encryption to Verify full (with the server's CA if it is not publicly trusted) and test again.";

    /// <summary>Npgsql's refusal of a method Require Auth leaves out: under <see cref="NoCleartextAuth"/> only "password" is.</summary>
    internal static bool IsRefusedCleartext(Exception ex) =>
        ex is NpgsqlException and not PostgresException && ex.Message.Contains("authentication method is not allowed", StringComparison.OrdinalIgnoreCase)
            && ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase);

    public Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct) =>
        throw new NotSupportedException("PostgreSQL connections are bound to one database; Core opens a pool per database.");

    public string? CurrentDatabase(DbConnection connection) => connection.Database;

    public SessionTrace LeavesOnSession(string text) => PgSessionTrace.Read(text, cockroach: false);

    /// <summary>
    /// DISCARD ALL: settings go back to what they were at sign-in (the login's own and the connection string's included), role and
    /// session authorization too; temporary tables, prepared statements, cursors, LISTEN and session advisory locks go. The
    /// provider sets nothing of its own on a connection.
    /// </summary>
    public async Task<bool> ResetAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DISCARD ALL";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    public string ServerVersion(DbConnection connection) => $"PostgreSQL {((NpgsqlConnection)connection).PostgreSqlVersion}";

    public Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<int?>(((NpgsqlConnection)connection).ProcessID);

    public ITransactionControl Transactions => PostgresTransactions.Instance;

    public IDisposable SubscribeMessages(DbConnection connection, Action<ProviderMessage> onMessage)
    {
        var c = (NpgsqlConnection)connection;
        void Handler(object sender, NpgsqlNoticeEventArgs e)
        {
            var n = e.Notice;
            var sev = n.Severity is "WARNING" ? Severity.Warning : Severity.Info;
            var text = string.IsNullOrEmpty(n.Detail) ? n.MessageText : $"{n.MessageText}\n{n.Detail}";
            var (proc, line) = ParseWhere(n.Where);
            onMessage(new ProviderMessage(sev, text, line, proc, null, null, null));
        }
        c.Notice += Handler;
        return new Unsubscribe(() => c.Notice -= Handler);
    }

    sealed class Unsubscribe(Action a) : IDisposable
    {
        public void Dispose() => a();
    }

    /// <summary>"PL/pgSQL function f(integer) line 5 at RAISE" → (f, 5).</summary>
    static (string? Proc, int? Line) ParseWhere(string? where)
    {
        if (string.IsNullOrEmpty(where)) return (null, null);
        var first = where.Split('\n')[0];
        const string fn = "function ";
        var fi = first.IndexOf(fn, StringComparison.Ordinal);
        var li = first.IndexOf(" line ", StringComparison.Ordinal);
        string? proc = fi >= 0 ? first[(fi + fn.Length)..(li > fi ? li : first.Length)].Trim() : null;
        int? line = null;
        if (li >= 0)
        {
            var rest = first[(li + 6)..];
            var digits = new string(rest.TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var n)) line = n;
        }
        return (proc, line);
    }

    public TlsCertError? ClassifyTlsCertificateError(Exception ex, Profile profile)
    {
        if (profile.TlsMode is not (TlsMode.VerifyFull or TlsMode.VerifyCa)) return null;
        if (TlsCertificateClassifier.TryClassify(ex) is not { } m) return null;
        var endpoint = TlsCertificateClassifier.FormatEndpoint(profile.Host, profile.Port, 5432);
        return new TlsCertError
        {
            Engine = Engine.Pg,
            Host = endpoint,
            Reason = m.Reason,
            CanTrustCert = false,
            StrictMode = false,
            CanSwitchToRequire = true,
            SupportsCaPath = true,
            Message = $"Connected to PostgreSQL at {endpoint}, but its TLS certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(m.Reason)}). Provide the server's CA certificate file under Encryption, check the host name, or switch Encryption to Require.",
            Detail = m.Detail,
        };
    }

    public IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null)
    {
        if (ex is PostgresException pg)
        {
            int? line = null;
            if (pg.Position > 0 && commandText != null)
            {
                // Npgsql sends each statement separately, so Position is relative to the failing statement.
                var stmt = pg.BatchCommand?.CommandText;
                var start = string.IsNullOrEmpty(stmt) ? 0 : Math.Max(0, commandText.IndexOf(stmt.Trim(), StringComparison.Ordinal));
                var pos = Math.Min(start + pg.Position - 1, commandText.Length);
                line = 1;
                for (var i = 0; i < pos; i++) if (commandText[i] == '\n') line++;
            }
            var (proc, procLine) = ParseWhere(pg.Where);
            var text = pg.MessageText;
            if (!string.IsNullOrEmpty(pg.Detail)) text += "\nDETAIL: " + pg.Detail;
            if (!string.IsNullOrEmpty(pg.Hint)) text += "\nHINT: " + pg.Hint;
            if (!string.IsNullOrEmpty(pg.Where)) text += "\nCONTEXT: " + pg.Where;
            return [new ProviderMessage(Severity.Error, $"{pg.SqlState}: {text}", line ?? procLine, proc)];
        }
        if (commandText == null && (ex is System.Security.Authentication.AuthenticationException || ex is NpgsqlException) && TlsCertificateClassifier.TryClassify(ex) is { } cert)
            return [new ProviderMessage(Severity.Error,
                $"Connected to PostgreSQL, but its TLS certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(cert.Reason)}). Provide the server's CA certificate file under Encryption, check the host name, or switch Encryption to Require.")];
        if (ex is NpgsqlException { InnerException: { } inner }) return [new ProviderMessage(Severity.Error, $"{ex.Message} {inner.Message}")];
        return [new ProviderMessage(Severity.Error, ex.Message)];
    }

    public (string? Before, string? After) SessionOptionsSql(ExecuteOptions options) => (null, null);

    public void AddParameter(DbCommand command, QueryParameter p)
    {
        // Values are sent as untyped text so the server resolves the type from context (never string substitution).
        var prm = p.Name.StartsWith('$') ? new NpgsqlParameter() : new NpgsqlParameter(p.Name.TrimStart(':', '@'), null);
        prm.NpgsqlDbType = NpgsqlDbType.Unknown;
        prm.Value = p.IsNull || p.Value == null ? DBNull.Value : p.Value;
        command.Parameters.Add(prm);
    }

    /// <summary>
    /// A routine with a SQL-standard body (<see cref="PgRoutineBody"/>) is one statement with ';' in it, and Npgsql cuts the text
    /// of a command at every ';' unless its parameters go by position. So it gets one that nothing refers to: a CREATE takes no
    /// parameters, and a <c>$1</c> in the body is the routine's own argument. The server refuses a second statement in such a command.
    /// </summary>
    public void PrepareCommand(DbCommand command)
    {
        if (!PgRoutineBody.IsOne(command.CommandText)) return;
        command.Parameters.Clear();
        // With a type: the server cannot tell the type of a parameter that is not used, and says so.
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = 0 });
    }

    public ColumnHint GetColumnHint(DbColumn column)
    {
        var tn = (column.DataTypeName ?? "").ToLowerInvariant();
        if (tn is "interval" or "time with time zone" or "timetz" or "money") return ColumnHint.ProviderString;
        if (tn is "numeric" && column.NumericPrecision is null or 0) return ColumnHint.ProviderString;
        if (column.DataType == null || column.DataType == typeof(object)) return ColumnHint.ProviderString;
        return ColumnHint.Default;
    }

    const uint NumericOid = 1700, IntervalOid = 1186, TimetzOid = 1266;

    public string? ReadAsString(DbDataReader reader, int ordinal)
    {
        var r = (NpgsqlDataReader)reader;
        // By type OID: the reader's type name carries the modifiers ("numeric(45)", "interval(3)", "time(2) with time zone").
        var oid = r.GetDataTypeOID(ordinal);
        if (oid == IntervalOid)
        {
            var iv = r.GetFieldValue<NpgsqlInterval>(ordinal);
            var parts = new List<string>();
            if (iv.Months != 0) parts.Add(iv.Months % 12 == 0 ? $"{iv.Months / 12} year{(Math.Abs(iv.Months) == 12 ? "" : "s")}" : $"{iv.Months} mon");
            if (iv.Days != 0) parts.Add($"{iv.Days} day{(Math.Abs(iv.Days) == 1 ? "" : "s")}");
            if (iv.Time != 0 || parts.Count == 0) parts.Add(TimeSpan.FromTicks(iv.Time * 10).ToString(@"hh\:mm\:ss\.FFFFFF", CultureInfo.InvariantCulture).TrimEnd('.'));
            return string.Join(" ", parts);
        }
        if (oid == NumericOid)
        {
            // Unconstrained numeric can be NaN, ±Infinity or wider than System.Decimal: render the wire value exactly.
            using var stream = r.GetStream(ordinal);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return PgBinaryText.Value(NumericOid, ms.ToArray());
        }
        var v = r.GetValue(ordinal);
        return v switch
        {
            null or DBNull => null,
            DateTimeOffset dto when oid == TimetzOid => dto.ToString("HH:mm:ss.FFFFFFzzz", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString(),
        };
    }

    public bool IsPlanResultSet(DbDataReader reader) => false;

    public async Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct)
    {
        var c = (NpgsqlConnection)connection;
        return await Task.FromResult(new Capabilities
        {
            Trace = new CapabilityInfo { Available = false, Reason = "Trace (Extended Events) is SQL Server only." },
            Debugger = new CapabilityInfo { Available = false, Reason = "Not checked" },
            EstimatedPlan = new CapabilityInfo { Available = true },
            ActualPlan = new CapabilityInfo { Available = true, Reason = "EXPLAIN ANALYZE runs the query (inside a rolled-back transaction)." },
            CreateOrAlter = false,
            EncryptStrict = false,
            MajorVersion = c.PostgreSqlVersion.Major,
            EngineEdition = "PostgreSQL",
            CompletionTier = "tier1+tier2",
            Product = Product(c),
        }).ConfigureAwait(false);
    }

    /// <summary>template1: every server has it, and everybody may connect to it unless its owner took that away. 3D000 no such database, 42501 no CONNECT.</summary>
    public string? ListingDatabaseAfter(Exception refused) => refused is PostgresException { SqlState: "3D000" or "42501" } ? "template1" : null;

    public async Task<DatabaseInfo[]> ListDatabasesAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT datname, datname IN ('postgres','template0','template1') FROM pg_database WHERE datallowconn AND NOT datistemplate ORDER BY 2, 1";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<DatabaseInfo>();
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(new DatabaseInfo { Name = r.GetString(0), IsSystem = r.GetBoolean(1), State = "ONLINE" });
        return list.ToArray();
    }

    public async Task ValidateAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1";
        cmd.CommandTimeout = 5;
        await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    public void Cancel(DbCommand command) => command.Cancel(); // CancelRequest, out of band (§7 step 4)
}
