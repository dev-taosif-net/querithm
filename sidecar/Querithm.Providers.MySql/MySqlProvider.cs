using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using MySqlConnector;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Providers.MySql;

/// <summary>
/// MySQL and MariaDB (Phase D2): one provider family, two products told apart on the connection (<see cref="Product"/>).
/// Pooled server connections; TLS VerifyFull by default (Required is an explicit, warned downgrade); local-infile off on
/// every connection, whatever a profile or pasted string says; user variables allowed for the editor. Ships hidden behind the
/// dev setting until its release gates pass. TiDB (Phase D7) is its own engine on this provider: <see cref="TiDbProvider"/>
/// overrides what differs (virtual members), so MySQL / MariaDB behaviour stays exactly as it is here.
/// </summary>
public class MySqlProvider : IDbProvider
{
    public virtual Engine Engine => Engine.MySql;
    public Dialect Dialect => Dialect.MySql;
    /// <summary>A database switch is COM_INIT_DB on the same connection (one roundtrip).</summary>
    public bool DatabaseScopedConnections => false;
    public virtual IDialectService Language { get; } = new MySqlLanguageService();
    public bool StopOnBatchError => true;
    public virtual IMetadataProvider Metadata { get; } = new MySqlMetadata();
    public virtual IPlanProvider Plans { get; } = new MySqlPlans();
    public virtual IObjectScripter Scripter { get; } = new MySqlScripter();
    public ITraceProvider? Trace => null;
    public IDebugProvider? Debugger => null;
    public virtual IDataEditDialect DataEdit { get; } = new MySqlDataEdit();
    public virtual IImportDialect Import { get; } = new MySqlImport();
    public virtual ISchemaCompareDialect? SchemaCompare { get; } = new MySqlSchemaCompare();
    public virtual IDataCompareDialect? DataCompare { get; } = new MySqlDataCompare();
    public virtual IReferenceFinder? References { get; } = new MySqlReferenceFinder();
    public virtual IActivityProvider? Activity { get; } = new MySqlActivity();
    public virtual ILinkedServerProvider? LinkedServers { get; } = new MySqlLinkedServers();
    public virtual ITransactionControl Transactions { get; } = new MySqlTransactions();

    public virtual EngineTraits Traits { get; } = new()
    {
        Name = "MySQL / MariaDB", DefaultDatabase = null, DefaultSchema = null, DefaultPort = 3306, DefaultAuth = AuthKind.Password,
        AuthKinds = [AuthKind.Password], Locations = [LocationKind.Server],
        // lower_case_table_names is a server setting fixed at initialization: until it is read, names match exactly.
        NameMatch = StringComparer.Ordinal,
        ReadsRemainingRows = true, // MySqlConnector reads the rest of the result packets (P2)
        ObjectIdsAreNames = true,
    };

    public virtual string? FeatureRefusal(Feature feature) => feature switch
    {
        Feature.ChangeDatabase or Feature.Transactions => null,
        Feature.DataEdit or Feature.Import or Feature.Monitor => null,
        Feature.SchemaCompare or Feature.SchemaCompareApply => null,
        Feature.DataCompare or Feature.DataCompareApply => null,
        Feature.References => null,
        _ => "Not available for MySQL / MariaDB.",
    };

    public virtual string? ValidateProfile(Profile p)
    {
        if ((p.Location ?? LocationKind.Server) != LocationKind.Server) return $"A {Traits.Name} profile connects to a server.";
        return p.Auth is AuthKind.Password or AuthKind.Sql ? null : $"{Traits.Name} signs in with a user name and password.";
    }

    public static bool IsMariaDb(DbConnection c) => c.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);

    public virtual ProductInfo Product(DbConnection connection) => new() { Name = IsMariaDb(connection) ? "MariaDB" : "MySQL", Version = CleanVersion(connection.ServerVersion, IsMariaDb(connection)) };

    /// <summary>
    /// PT9-1: the handshake's version text is whatever the server (or a MITM before TLS) sends, and it is shown in the
    /// status bar and the Test result: only its leading version token is kept ("8.0.36", "10.11.6-MariaDB-1"). MariaDB
    /// sends "5.5.5-" first for old clients; that prefix is dropped.
    /// </summary>
    internal static string CleanVersion(string? raw, bool mariaDb)
    {
        var text = raw ?? "";
        if (mariaDb && text.StartsWith("5.5.5-", StringComparison.Ordinal)) text = text[6..];
        var n = 0;
        while (n < text.Length && n < 64 && (char.IsAsciiLetterOrDigit(text[n]) || text[n] is '.' or '-' or '+' or '_' or '~')) n++;
        return n == 0 ? "unknown" : text[..n];
    }
    public ConnectionLifetime LifetimeFor(Profile profile) => ConnectionLifetime.Pooled;

    public (string Host, int Port, string? Refusal) TunnelTarget(Profile p)
    {
        var host = (p.Host ?? "localhost").Trim();
        if (host.StartsWith('/')) return ("", 0, "A Unix socket is a file on the server's machine; it cannot go through an SSH tunnel. Use the TCP host and port.");
        return (host, p.Port ?? Traits.DefaultPort ?? 3306, null);
    }

    /// <summary>
    /// The driver dials the forward on 127.0.0.1; VerifyFull still checks the certificate against the real server name
    /// (PT5-4) through <see cref="CertificateCheck"/>, set on the connection in <see cref="OpenAsync"/>.
    /// </summary>
    public (Profile Profile, string? Note) RouteThrough(Profile p, string host, int port)
    {
        var routed = p with { Host = host, Port = port };
        if (MapSsl(p.TlsMode) != MySqlSslMode.VerifyFull) return (routed, null);
        var options = new Dictionary<string, string>(p.Options ?? []) { [TunnelTlsHostOption] = (p.Host ?? "localhost").Trim() };
        return (routed with { Options = options }, null);
    }

    /// <summary>
    /// Set by <see cref="RouteThrough"/> only: the real server name. Read only for a loopback host, so a stored option
    /// cannot retarget a direct connection.
    /// </summary>
    internal const string TunnelTlsHostOption = "tunnelTlsHost";

    internal static string? TunnelTlsHost(Profile p) =>
        MapSsl(p.TlsMode) == MySqlSslMode.VerifyFull && p.Options?.GetValueOrDefault(TunnelTlsHostOption) is { Length: > 0 } h
            && IPAddress.TryParse(p.Host, out var ip) && IPAddress.IsLoopback(ip) ? h : null;

    /// <summary>MariaDB 11.4 and later proves its own certificate with the password, and the driver is the one that knows how.</summary>
    protected virtual bool ServerMayProveItsCertificate => true;

    /// <summary>
    /// The certificate check that Querithm makes in the driver's place, or null where the driver's own has to do. MySqlConnector
    /// checks a certificate at once only in Required mode, through the connection's callback. Under Verify full and Verify CA it
    /// signs in first, whatever the certificate, for MariaDB's proof by password: a server in the middle asks for the password
    /// itself, and gets it (measured with 2.6.2: every mode, with and without a CA file). So Querithm checks wherever that proof
    /// is not needed: the profile names a CA file, the server is no MariaDB, or the name is another one than the driver dials.
    /// What is left is in OPEN-ITEMS (2026-12-26).
    /// </summary>
    /// <param name="refused">Hears why the certificate was refused.</param>
    internal RemoteCertificateValidationCallback? CertificateCheck(Profile p, Action<TlsCertReason> refused)
    {
        var mode = MapSsl(p.TlsMode);
        if (mode is not (MySqlSslMode.VerifyFull or MySqlSslMode.VerifyCA)) return null;
        var realHost = TunnelTlsHost(p);
        if (realHost == null && string.IsNullOrEmpty(p.CaPath) && ServerMayProveItsCertificate) return null;
        var rule = mode == MySqlSslMode.VerifyFull ? CertificateRule.ChainAndName : CertificateRule.Chain;
        var roots = ServerCertificate.Roots(p.CaPath);
        return (_, certificate, chain, errors) =>
        {
            // The driver's rule: the CA file is for a certificate that the system does not trust, and one that it trusts must not
            // be revoked under Verify full (which its Required mode does not ask). Through a tunnel only the CA file counts.
            var bySystem = realHost == null && (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0;
            var problem = ServerCertificate.Problem(certificate, chain, errors, rule, realHost, bySystem ? null : roots);
            if (problem == null && bySystem && rule == CertificateRule.ChainAndName && !IsNotRevoked(certificate!, chain, null)) problem = TlsCertReason.Other;
            if (problem is { } reason) refused(reason);
            return problem == null;
        };
    }

    /// <summary>The CA says that the certificate is still good. One it does not answer for is refused, as the driver does.</summary>
    /// <param name="roots">For the tests: the trusted CAs instead of the system's.</param>
    internal static bool IsNotRevoked(X509Certificate certificate, X509Chain? handshake, X509Certificate2Collection? roots)
    {
        using var leaf = new X509Certificate2(certificate);
        using var chain = ServerCertificate.ChainFor(handshake, ServerCertificate.HandshakePolicy(X509RevocationMode.Online));
        if (roots != null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        }
        return chain.Build(leaf);
    }

    /// <summary>A refusal of <see cref="CertificateCheck"/> in the words that <see cref="TlsCertificateClassifier"/> reads.</summary>
    static AuthenticationException Refused(TlsCertReason reason, Exception inner) => new("The server's certificate was refused before the sign-in: " + reason switch
    {
        TlsCertReason.NameMismatch => "RemoteCertificateNameMismatch",
        TlsCertReason.Expired => "NotTimeValid",
        TlsCertReason.UntrustedRoot => "RemoteCertificateChainErrors",
        _ => "certificate could not be verified",
    }, inner);

    static MySqlSslMode MapSsl(TlsMode m) => m switch
    {
        TlsMode.Default or TlsMode.VerifyFull or TlsMode.Strict => MySqlSslMode.VerifyFull,
        TlsMode.VerifyCa => MySqlSslMode.VerifyCA,
        TlsMode.Require or TlsMode.Mandatory => MySqlSslMode.Required,
        TlsMode.Prefer or TlsMode.Optional => MySqlSslMode.Preferred,
        TlsMode.Disable => MySqlSslMode.None,
        _ => MySqlSslMode.VerifyFull,
    };

    /// <summary>
    /// The connection string Querithm builds itself: nothing from a profile's extras reaches it, so AllowLoadLocalInfile
    /// stays false (with a verified TLS connection MySqlConnector would open any file the server names).
    /// </summary>
    public virtual string BuildConnectionString(Profile p, string? secret, string? database)
    {
        var b = new MySqlConnectionStringBuilder
        {
            Server = string.IsNullOrWhiteSpace(p.Host) ? "localhost" : p.Host,
            Port = (uint)(p.Port ?? Traits.DefaultPort ?? 3306),
            UserID = p.Username ?? "",
            Password = secret ?? "",
            Database = database ?? p.DatabaseDefault ?? "",
            SslMode = MapSsl(p.TlsMode),
            Pooling = false,
            AllowUserVariables = true,
            AllowLoadLocalInfile = false,
            AllowPublicKeyRetrieval = false,
            // PT1-3: a negative value would wrap to 4294967295 s; it means the default instead (0 stays "no limit").
            ConnectionTimeout = (uint)(p.TimeoutS is { } t && t >= 0 ? t : 15),
            DefaultCommandTimeout = (uint)Math.Max(0, p.CommandTimeoutS ?? 0),
            ApplicationName = "Querithm",
            AllowZeroDateTime = true,
        };
        if (!string.IsNullOrEmpty(p.CaPath)) b.SslCa = p.CaPath;
        if (p.Host?.StartsWith('/') == true) b.ConnectionProtocol = MySqlConnectionProtocol.UnixSocket;
        return b.ConnectionString;
    }

    // Keywords ParseConnectionString maps onto profile fields (MySqlConnector's canonical spellings); anything else the
    // driver knows is reported as not applied.
    static readonly HashSet<string> Mapped = new(StringComparer.OrdinalIgnoreCase) { "Server", "Port", "User ID", "Password", "Database", "SSL Mode", "SSL CA" };

    // MySqlConnector's documented spelling where Npgsql's differs (SslMode vs SSL Mode), and its default port.
    static readonly HashSet<string> OwnSpellings = new(StringComparer.OrdinalIgnoreCase) { "SslMode", "SslCa" };
    static readonly HashSet<string> Conventional = new(StringComparer.OrdinalIgnoreCase) { "Server", "Uid", "User ID", "User", "Pwd", "Password", "Database", "Port", "SslMode" };

    public ConnectionStringAffinity ConnectionStringAffinity(IReadOnlyDictionary<string, string> keywords) => new(
        ConnectionStringKeywords.CountKeys(keywords, OwnSpellings) + (ConnectionStringKeywords.HasPort(keywords, Traits.DefaultPort ?? 3306) ? 1 : 0),
        ConnectionStringKeywords.CountKeys(keywords, Conventional));

    // MySqlConnector's ContainsKey is true only for a keyword already set; reading an unknown one throws ("Option 'x' not
    // supported."), a known one gives its default.
    static bool Knows(string keyword)
    {
        try { _ = new MySqlConnectionStringBuilder()[keyword]; return true; }
        catch (ArgumentException) { return false; }
    }

    public ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis)
    {
        // ADO.NET quoting rules (shared with the other drivers): a quoted or braced value holding ";" or "=" stays whole, so
        // no part of a password can turn up as an unknown keyword.
        var k = ConnectionStringKeywords.Apply(connectionString, () => new MySqlConnectionStringBuilder(), Knows);
        var b = k.Builder;
        var notApplied = k.Named.Where(n => !Mapped.Contains(n)).ToList();
        // M3: the builder reads an absent SslMode as Preferred, so only a string that names it (any spelling the driver
        // accepts) changes the mode; otherwise the editor's (VerifyFull by default) stays.
        var tls = basis.TlsMode;
        var notes = new List<string>();
        if (k.Has("SSL Mode"))
        {
            tls = b.SslMode switch { MySqlSslMode.Required => TlsMode.Require, MySqlSslMode.VerifyCA => TlsMode.VerifyCa, MySqlSslMode.None => TlsMode.Disable, MySqlSslMode.Preferred => TlsMode.Prefer, _ => TlsMode.Default };
            var setting = $"SslMode={b.SslMode}";
            if (b.SslMode == MySqlSslMode.None) notes.Add(WeakTls.NotEncrypted(setting));
            else if (b.SslMode == MySqlSslMode.Preferred) notes.Add(WeakTls.Downgradable(setting));
            else if (b.SslMode == MySqlSslMode.Required) notes.Add(WeakTls.CertNotChecked(setting));
            else if (b.SslMode == MySqlSslMode.VerifyCA) notes.Add(WeakTls.HostNotChecked(setting));
        }
        if (k.Has("Server") && FailoverNote(b.Server) is { } failover) notes.Add(failover);
        if (k.Has("SSL CA") && !string.IsNullOrEmpty(b.SslCa))
            notes.Add($"SslCa={b.SslCa}: the server's certificate may come from the CA file {b.SslCa} as well as from the system's trusted CAs; remove it unless you know that file is your server's CA.");
        int? PortOf() => b.Port == 3306 ? null : (int)b.Port;
        // A field the string does not name keeps the editor's value (as PostgreSQL and SQL Server do); a new server
        // without a port takes the default one.
        var (host, port) = k.Has("Server") ? (b.Server, k.Has("Port") ? PortOf() : null)
            : k.Has("Port") ? (basis.Host, PortOf())
            : (basis.Host, basis.Port);
        var p = basis with
        {
            Engine = Engine, Host = host, Port = port, Username = k.Has("User ID") && !string.IsNullOrEmpty(b.UserID) ? b.UserID : basis.Username,
            DatabaseDefault = k.Has("Database") && !string.IsNullOrEmpty(b.Database) ? b.Database : basis.DatabaseDefault, Auth = AuthKind.Password,
            TlsMode = tls,
            CaPath = k.Has("SSL CA") && !string.IsNullOrEmpty(b.SslCa) ? b.SslCa : basis.CaPath,
        };
        return new ParseConnectionStringResult
        {
            Profile = p, Secret = k.Has("Password") && !string.IsNullOrEmpty(b.Password) ? b.Password : null, Unknown = [.. k.Unknown], NotApplied = [.. notApplied], Notes = [.. notes],
        };
    }

    /// <summary>
    /// PT9-3: MySqlConnector tries each host of a comma-separated list, so decoys can hide the server actually used; the
    /// note names every host.
    /// </summary>
    internal static string? FailoverNote(string? hostList)
    {
        if (hostList == null || !hostList.Contains(',')) return null;
        var hosts = hostList.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return $"This connection string names {hosts.Length} servers, tried until one answers: {string.Join(", ", hosts)}. Check that each one is a server you mean to use.";
    }

    /// <summary>The statement is not one whose rows the text proves to be a table's (<see cref="MySqlResultShape"/>).</summary>
    public string? ResultEditRefusal(string batchText, int resultInBatch, SchemaSnapshot? snapshot) => MySqlResultShape.Read(batchText, snapshot).Refusal;

    /// <summary>
    /// The protocol names each column's database, table and column as stored (org_table / org_name) and its FROM alias; what the
    /// statement's text does not confirm is dropped (<see cref="MySqlResultShape"/>).
    /// One table read under two aliases (a self-join) gives no origins: a row key could name either row.
    /// </summary>
    public TracedOrigins ResultOrigins(IReadOnlyList<DbColumn> columns, string batchText, int resultInBatch, SchemaSnapshot? snapshot, string? scope)
    {
        // The database an unqualified name is looked up in, then the names of the statement that are no saved table's (Temporary, View).
        var names = scope?.Split('\0') ?? [""];
        return MySqlResultShape.Read(batchText, snapshot).Keep(Named(columns, snapshot),
            [.. columns.Select(c => c is MySqlDbColumn m ? new DriverColumn(m.BaseSchemaName, m.BaseTableName, m.TableName, m.BaseColumnName, m.ColumnName) : default)], Reach);

        string? Reach(string? schema, string name, int column)
        {
            var same = StringComparer.OrdinalIgnoreCase;
            var database = schema ?? names[0];
            if (names.Skip(1).Contains($"{Temporary}{database}.{name}", same)) return $"a TEMPORARY table hides {name}: these rows are its own, not the ones of {database}.{name}";
            // MySQL and TiDB name a view like a table: the metadata may still have the table that gave its name away (RENAME).
            if (names.Skip(1).Contains($"{View}{database}.{name}", same)) return $"{database}.{name} is a view";
            // MariaDB names the table under a view; a view of another database has its tables where that says.
            return database.Length > 0 && !same.Equals((columns[column] as MySqlDbColumn)?.BaseSchemaName, database)
                ? $"{name} is {database}.{name} here (USE), and its rows come from another database" : null;
        }
    }

    const string Temporary = "t:", View = "v:";

    public bool ChangesNames(string batchText, SchemaSnapshot? snapshot) => MySqlResultShape.ChangesNames(batchText);
    /// <summary>A text with several statements (under a DELIMITER) gives no result that is edited.</summary>
    public TableMoves MovesTables(string batchText, int afterResult, SchemaSnapshot? snapshot) => afterResult >= 0 ? TableMoves.None : MySqlResultShape.MovesTables(batchText);
    public bool ReadsRowCount(string batchText) => MySqlResultShape.ReadsRowCount(batchText);
    public string? ReadsEarlierRun(string batchText) => MySqlResultShape.ReadsEarlierRun(batchText);

    /// <summary>Tables of one run the server is asked about, a round trip each; nothing is edited in a run with more on such a connection.</summary>
    const int MaxAsked = 16;

    /// <summary>
    /// The database the connection is in, then each table of the statement that is a TEMPORARY one or a view: no catalog lists
    /// the first (SHOW CREATE TABLE says it), and the protocol names them like the table they hide, even in another database's name.
    /// </summary>
    public async Task<string?> ReadNamesAsync(DbConnection connection, IReadOnlyList<string> batches, CancellationToken ct)
    {
        var tables = new HashSet<(string? Schema, string Name)>();
        foreach (var text in batches)
        {
            if (MySqlResultShape.Tables(text) is not { } named) return IDbProvider.NamesUnknown;
            tables.UnionWith(named);
            if (tables.Count > MaxAsked) return IDbProvider.NamesTooMany;
        }
        if (tables.Count == 0) return null;
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT DATABASE(), @@autocommit" + (ReadsPast(connection) is { } past ? $", {past}" : "");
        string database;
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return IDbProvider.NamesUnknown;
            if (Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture) == 0) return IDbProvider.NamesNotAsked; // SHOW CREATE TABLE would open a transaction
            if (r.FieldCount > 2 && !r.IsDBNull(2) && Convert.ToInt32(r.GetValue(2), CultureInfo.InvariantCulture) != 0) return IDbProvider.NamesPast;
            database = r.IsDBNull(0) ? "" : r.GetString(0);
        }
        var found = new List<string> { database };
        foreach (var (schema, name) in tables)
            if (await KindAsync(cmd, schema, name, ct).ConfigureAwait(false) is { } kind) found.Add($"{kind}{schema ?? database}.{name}");
        return string.Join('\0', found);
    }

    /// <summary>An expression that is not 0 where the session is set to read the rows of an earlier time; null where the server has no such setting.</summary>
    protected virtual string? ReadsPast(DbConnection connection) => IsMariaDb(connection) && HasSystemVersioning(connection.ServerVersion) ? "@@system_versioning_asof <> 'DEFAULT'" : null;

    /// <summary>MariaDB has the setting since 10.3.4; asked for before that, the whole question would fail.</summary>
    internal static bool HasSystemVersioning(string serverVersion) =>
        !Version.TryParse(CleanVersion(serverVersion, mariaDb: true).Split('-', '+', '~', '_')[0], out var version) || version >= new Version(10, 3, 4);

    /// <summary><see cref="Temporary"/> or <see cref="View"/>; null for a saved table and a name that is none.</summary>
    static async Task<string?> KindAsync(DbCommand cmd, string? schema, string name, CancellationToken ct)
    {
        cmd.CommandText = $"SHOW CREATE TABLE {(schema == null ? "" : MySqlTokenizer.Quote(schema) + ".")}{MySqlTokenizer.Quote(name)}";
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false) || r.FieldCount < 2) return null;
            return r.GetName(0).Equals("View", StringComparison.OrdinalIgnoreCase) ? View
                : r.GetValue(1) is string text && text.StartsWith("CREATE TEMPORARY", StringComparison.OrdinalIgnoreCase) ? Temporary : null;
        }
        catch (MySqlException e) when (e.ErrorCode is MySqlErrorCode.NoSuchTable or MySqlErrorCode.UnknownDatabase) { return null; /* the statement will say it itself */ }
    }

    public async Task<string?> HiddenTableAsync(DbConnection connection, string schema, string table, bool inTransaction, CancellationToken ct, bool view = false)
    {
        if (inTransaction)
            return $"this tab has run statements that can put a TEMPORARY table in the place of {schema}.{table}, and Querithm does not ask the server inside your transaction. Commit or roll back, and apply again";
        await using var cmd = connection.CreateCommand();
        return await KindAsync(cmd, schema, table, ct).ConfigureAwait(false) switch
        {
            Temporary => $"a TEMPORARY table hides {schema}.{table} on this connection. Drop the temporary table, or reconnect, and try again",
            View when !view => $"{schema}.{table} is a view now: run the query again",
            _ => null,
        };
    }

    /// <summary>
    /// Ids are made of names here, so the table's age is asked: one that is younger than the rows is another one, or was altered. In whole
    /// seconds: a table made in the second the rows were read in passes, and on MySQL and TiDB so does an older one that was given the name since
    /// (a RENAME leaves its CREATE_TIME; what another tab renames is known, <c>MovedNames</c>). A partitioned table may have no time (MariaDB).
    /// </summary>
    public async Task<string?> AnotherTableAsync(DbCommand command, RowsTable rows, CancellationToken ct)
    {
        command.CommandText = "SELECT TABLE_NAME, TABLE_TYPE, TIMESTAMPDIFF(MICROSECOND, CREATE_TIME, SYSDATE(6)) FROM information_schema.TABLES WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t";
        command.Parameters.Add(new MySqlParameter("@s", rows.Schema));
        command.Parameters.Add(new MySqlParameter("@t", rows.Table));
        string? type = null;
        long? age = null;
        await using (var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                if (type == null || r.GetString(0) == rows.Table) (type, age) = (r.GetString(1), r.IsDBNull(2) ? null : Convert.ToInt64(r.GetValue(2), CultureInfo.InvariantCulture));
        if (type == null) return rows.Replaced;
        if (type.Contains("VIEW", StringComparison.OrdinalIgnoreCase)) return rows.IsView;
        return rows.ReadAgo is { } ago && age / 1000 < (long)ago.TotalMilliseconds ? rows.Newer : null;
    }

    /// <summary>What the server said of the names, else the database the driver knows the connection is in.</summary>
    public virtual string? OriginScope(DbConnection connection, IReadOnlyList<DbColumn> columns, string batchText, string? names) => names ?? connection.Database;

    /// <summary>The origins the server names.</summary>
    TracedOrigins Named(IReadOnlyList<DbColumn> columns, SchemaSnapshot? snapshot)
    {
        if (snapshot == null) return TracedOrigins.None;
        var names = Traits.NameMatch;
        var origins = new ColumnOrigin?[columns.Count];
        var aliasOf = new Dictionary<long, string?>();
        // A table of this database the server named but the snapshot does not hold (created since it was read): newer
        // metadata traces it. Another database's table is never in this snapshot, whatever its age.
        string? missing = null, elsewhere = null;
        for (var i = 0; i < columns.Count; i++)
        {
            if (columns[i] is not MySqlDbColumn c || string.IsNullOrEmpty(c.BaseTableName) || string.IsNullOrEmpty(c.BaseColumnName)) continue;
            var obj = snapshot.Objects.FirstOrDefault(o => o.Kind is ObjectKind.Table or ObjectKind.View && names.Equals(o.Schema, c.BaseSchemaName) && names.Equals(o.Name, c.BaseTableName));
            if (obj == null)
            {
                if (string.IsNullOrEmpty(c.BaseSchemaName) || string.Equals(c.BaseSchemaName, snapshot.Database, StringComparison.OrdinalIgnoreCase)) missing ??= c.BaseTableName;
                else elsewhere ??= $"{c.BaseSchemaName}.{c.BaseTableName} is in database {c.BaseSchemaName}, not this tab's database ({snapshot.Database}) — switch the tab to {c.BaseSchemaName} to edit it";
                continue;
            }
            // One namespace: the metadata was read while a table gave its name to a view.
            if (snapshot.Objects.Any(o => o.Kind is ObjectKind.Table or ObjectKind.View && o.Kind != obj.Kind && names.Equals(o.Schema, obj.Schema) && names.Equals(o.Name, obj.Name)))
                return new TracedOrigins(null, $"{obj.Name} is both a table and a view in this database's cached metadata", Stale: true);
            if (aliasOf.TryGetValue(obj.Id, out var alias) && !string.Equals(alias, c.TableName, StringComparison.Ordinal))
                return new TracedOrigins(null, $"the same table ({obj.Name}) appears more than once in the query");
            aliasOf[obj.Id] = c.TableName;
            // Column names are case-insensitive in MySQL / MariaDB.
            var col = obj.Columns?.FirstOrDefault(x => string.Equals(x.Name, c.BaseColumnName, StringComparison.OrdinalIgnoreCase));
            origins[i] = new ColumnOrigin(obj.Id, col?.Name ?? c.BaseColumnName);
        }
        // MySQL lists no TEMPORARY table in information_schema, so none ever reaches the metadata: said, since the recheck
        // cannot change that (the protocol does not tell a temporary table from one created since the metadata was read).
        return missing != null ? new TracedOrigins(origins, $"{missing} is not in this database's cached metadata (a TEMPORARY table never is)", Stale: true) : new TracedOrigins(origins, elsewhere);
    }

    /// <summary>
    /// Why this provider will not use the server its handshake describes, or null. A TiDB server under a MySQL / MariaDB
    /// profile is refused (owner decision 2026-12-14, when TiDB left the dev setting): it speaks MySQL's protocol, but its
    /// plans (no FORMAT=JSON), executable comments and transaction rules are TiDB's, which only a TiDB profile handles.
    /// Only a TiDB a TiDB profile opens (8.5 and later): an older one is refused there, so it keeps opening here as before
    /// rather than being reachable by no connection at all.
    /// </summary>
    protected internal virtual string? RefuseServer(string serverVersion) =>
        serverVersion.Contains("TiDB", StringComparison.OrdinalIgnoreCase) && TiDbProvider.ServerRefusal(serverVersion) == null ? TiDbUnderMySqlRefusal : null;

    public const string TiDbUnderMySqlRefusal = "This server is TiDB. Use a TiDB connection for it: a MySQL / MariaDB connection does not know TiDB's plans, comments and transaction rules.";

    public virtual async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        var connectionString = BuildConnectionString(profile, secret, database);
        TlsCertReason? refused = null;
        var verify = CertificateCheck(profile, reason => refused = reason);
        if (verify != null)
        {
            var b = new MySqlConnectionStringBuilder(connectionString) { SslMode = MySqlSslMode.Required };
            b.Remove("SslCa");
            connectionString = b.ConnectionString;
        }
        var c = new MySqlConnection(connectionString);
        if (verify != null) c.RemoteCertificateValidationCallback = verify;
        try
        {
            await c.OpenAsync(ct).ConfigureAwait(false);
            // The handshake's version names the product, so this costs no round trip.
            if (RefuseServer(c.ServerVersion) is { } refusal) throw new NotSupportedException(refusal);
            try
            {
                var role = await SetUpAsync(c, afterReset: false, HasRoles(c), ct).ConfigureAwait(false);
                Roles.AddOrUpdate(c, new System.Runtime.CompilerServices.StrongBox<string?>(role.Role));
            }
            catch (MySqlException e) when (HasRoles(c) && e.Number > 0 && c.State == System.Data.ConnectionState.Open)
            {
                // A server that calls itself MySQL 8 and has no CURRENT_ROLE(). Without a role to compare, its connections are never reset.
                await SetUpAsync(c, afterReset: false, withRole: false, ct).ConfigureAwait(false);
            }
            return c;
        }
        catch (Exception ex)
        {
            await c.DisposeAsync().ConfigureAwait(false);
            if (refused is { } reason && !ct.IsCancellationRequested) throw Refused(reason, ex);
            throw;
        }
    }

    /// <summary>
    /// What every connection of ours has set, in one round trip, when it opens and after a reset: the catalog markers hash GROUP_CONCAT
    /// output, which the default 1 KB limit would truncate silently. With it the role that is active, where the server has
    /// roles, and after a reset the character set the driver asks for when it signs in (a reset gives the server's own) and
    /// the server's <c>init_connect</c>, which runs at sign-in and not after a reset.
    /// </summary>
    static async Task<(string? Role, string? InitConnect)> SetUpAsync(MySqlConnection c, bool afterReset, bool withRole, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        var role = withRole ? "CURRENT_ROLE()" : "NULL";
        cmd.CommandText = (afterReset ? "SET NAMES utf8mb4; " : "") + "SET SESSION group_concat_max_len = 16777216; SELECT " + role + (afterReset ? ", @@GLOBAL.init_connect" : ", NULL");
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? (r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)) : (null, null);
    }

    /// <summary>CURRENT_ROLE() exists: MySQL 8, MariaDB 10 (TiDB's reset puts the role back itself).</summary>
    static bool HasRoles(MySqlConnection c) =>
        !TiDbProvider.IsTiDb(c) && int.TryParse(CleanVersion(c.ServerVersion, IsMariaDb(c)).Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) && major >= (IsMariaDb(c) ? 10 : 8);

    /// <summary>The role each connection had when it opened.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbConnection, System.Runtime.CompilerServices.StrongBox<string?>> Roles = new();

    /// <summary>
    /// The connections with a statement the driver prepared. The driver remembers it by its text for as long as the connection lives, and is
    /// not told that a reset dropped it on the server: the next import of the same shape would execute it (error 1243).
    /// </summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbConnection, object> Prepared = new();

    internal static void WillPrepare(DbConnection c) => Prepared.AddOrUpdate(c, c.GetType());

    public virtual SessionTrace LeavesOnSession(string text) => MySqlSessionTrace.Read(text);

    /// <summary>
    /// COM_RESET_CONNECTION (MySQL 5.7.3, MariaDB 10.2.4; an older server answers with an error): session variables, user variables,
    /// temporary tables, prepared statements, LOCK TABLES and GET_LOCK go; the database stays. It keeps the active role
    /// (measured on MySQL 8.4 and MariaDB 11.8), and SET ROLE DEFAULT is no way back where every granted role is active at
    /// sign-in, so a connection whose role is another one than when it opened cannot be reset. Nor can one on a server
    /// with an <c>init_connect</c>, or one the driver prepared a statement on (<see cref="Prepared"/>).
    /// </summary>
    public virtual async Task<bool> ResetAsync(DbConnection connection, CancellationToken ct)
    {
        var c = (MySqlConnection)connection;
        if (!Roles.TryGetValue(c, out var opened) || Prepared.TryGetValue(c, out _)) return false;
        await c.ResetConnectionAsync(ct).ConfigureAwait(false);
        var now = await SetUpAsync(c, afterReset: true, HasRoles(c), ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(now.InitConnect) && string.Equals(opened.Value, now.Role, StringComparison.Ordinal);
    }

    public Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct) => ((MySqlConnection)connection).ChangeDatabaseAsync(database, ct);
    public string? CurrentDatabase(DbConnection connection) => string.IsNullOrEmpty(connection.Database) ? null : connection.Database;
    public string ServerVersion(DbConnection connection) => $"{Product(connection).Name} {Product(connection).Version}";
    public virtual Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<int?>(((MySqlConnection)connection).ServerThread);

    /// <summary>
    /// Warnings MySqlConnector already raised through InfoMessage during the current batch (it does for statements without
    /// a result set, not for SELECTs), per connection: SHOW WARNINGS after the batch leaves those out, so each reaches the
    /// tab once.
    /// </summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbConnection, List<(int Number, string Message)>> Raised = new();

    static List<(int Number, string Message)> RaisedOn(DbConnection c) => Raised.GetValue(c, _ => []);

    /// <summary>The list of the statement before, as last told, and that statement (MariaDB, <see cref="KeptWarnings"/>).</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbConnection, StrongBox<(string Batch, (int Number, string Message)[] List)>> Told = new();

    static void Tell(DbConnection c, string batch, (int, string)[] list) => Told.GetValue(c, _ => new()).Value = (batch, list);

    /// <summary>
    /// MariaDB keeps the list of warnings over a statement that names no table and warns of nothing (measured on 11.8; MySQL 8.4
    /// clears it), so SHOW WARNINGS after it answers with what was told already. Another text that raised exactly the same
    /// warnings cannot be told from that and is taken for it.
    /// </summary>
    static bool KeptWarnings(DbConnection c, string batch, (int, string)[] list) =>
        IsMariaDb(c) && Told.TryGetValue(c, out var told) && told.Value.List is { Length: > 0 } before && told.Value.Batch != batch && before.AsSpan().SequenceEqual(list)
        && MySqlResultShape.Tables(batch) is { Count: 0 };

    /// <summary>
    /// The warnings of the batch that just ran: SHOW WARNINGS after each successful statement that returned rows (a diagnostic
    /// statement: it reads, and does not clear, the list), minus those the driver raised itself (<see cref="Raised"/>). After any
    /// other the driver has read them, and only when there were some: a statement of ours there made ROW_COUNT() -1 for the
    /// routine or prepared statement that came next.
    /// </summary>
    public Task<IReadOnlyList<ProviderMessage>> AfterBatchMessagesAsync(DbConnection connection, string batchText, bool returnedRows, CancellationToken ct)
    {
        if (returnedRows) return WarningsAsync(connection, batchText, ct);
        var raised = RaisedOn(connection);
        lock (raised)
        {
            // One that warned of nothing and names no table (SET @a = 1) leaves the list as it was told.
            var kept = raised.Count == 0 && IsMariaDb(connection) && Told.TryGetValue(connection, out var told) && told.Value.List is { Length: > 0 } && MySqlResultShape.Tables(batchText) is not { Count: > 0 };
            if (!kept) Tell(connection, batchText, [.. raised.Take(ShownWarnings)]);
            raised.Clear();
        }
        return Task.FromResult<IReadOnlyList<ProviderMessage>>([]);
    }

    public Task<IReadOnlyList<ProviderMessage>> AfterBatchMessagesAsync(DbConnection connection, CancellationToken ct) => WarningsAsync(connection, null, ct);

    const int ShownWarnings = 50;

    protected virtual string ShowWarningsSql => $"SHOW WARNINGS LIMIT {ShownWarnings}";

    /// <summary>The server's list (at most <see cref="ShownWarnings"/> kept), minus what the driver raised itself and what was told for the statement before.</summary>
    async Task<IReadOnlyList<ProviderMessage>> WarningsAsync(DbConnection connection, string? batchText, CancellationToken ct)
    {
        var raised = RaisedOn(connection);
        List<(int Number, string Message)> already;
        lock (raised)
        {
            already = [.. raised];
            raised.Clear();
        }
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = ShowWarningsSql;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<ProviderMessage>();
        var all = new List<(int, string)>();
        while (list.Count < ShownWarnings && await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var level = r.GetString(0);
            var number = Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture);
            var message = r.GetString(2);
            all.Add((number, message));
            var at = already.IndexOf((number, message));
            if (at >= 0) { already.RemoveAt(at); continue; } // sent once already, through InfoMessage
            list.Add(new ProviderMessage(level.Equals("Error", StringComparison.OrdinalIgnoreCase) ? Severity.Error : level.Equals("Note", StringComparison.OrdinalIgnoreCase) ? Severity.Info : Severity.Warning,
                message, Number: number));
        }
        if (batchText == null) return list;
        (int, string)[] listed = [.. all];
        if (KeptWarnings(connection, batchText, listed)) return []; // and told stays: the next statement may keep them too
        Tell(connection, batchText, listed);
        return list;
    }

    /// <summary>Any InfoMessage MySqlConnector does raise, forwarded as is and remembered for <see cref="AfterBatchMessagesAsync"/>.</summary>
    public IDisposable SubscribeMessages(DbConnection connection, Action<ProviderMessage> onMessage)
    {
        var c = (MySqlConnection)connection;
        var raised = RaisedOn(connection);
        lock (raised) raised.Clear();
        Told.Remove(connection); // also after a statement whose warnings were not read: what the next one keeps of them is news
        void Handler(object? sender, MySqlInfoMessageEventArgs e)
        {
            foreach (var err in e.Errors)
            {
                lock (raised) raised.Add(((int)err.ErrorCode, err.Message));
                onMessage(new ProviderMessage(err.Level.Equals("Error", StringComparison.OrdinalIgnoreCase) ? Severity.Error : err.Level.Equals("Note", StringComparison.OrdinalIgnoreCase) ? Severity.Info : Severity.Warning,
                    err.Message, Number: (int)err.ErrorCode));
            }
        }
        c.InfoMessage += Handler;
        return new Unsubscribe(() => c.InfoMessage -= Handler);
    }

    public virtual TlsCertError? ClassifyTlsCertificateError(Exception ex, Profile profile)
    {
        if (MapSsl(profile.TlsMode) is not (MySqlSslMode.VerifyFull or MySqlSslMode.VerifyCA)) return null;
        if (TlsCertificateClassifier.TryClassify(ex) is not { } m) return null;
        var endpoint = TlsCertificateClassifier.FormatEndpoint(profile.Host, profile.Port, Traits.DefaultPort ?? 3306);
        return new TlsCertError
        {
            Engine = Engine,
            Host = endpoint,
            Reason = m.Reason,
            CanTrustCert = false,
            StrictMode = false,
            CanSwitchToRequire = true,
            SupportsCaPath = true,
            Message = $"Connected to {Traits.Name} at {endpoint}, but its TLS certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(m.Reason)}). Provide the server's CA certificate file under Encryption, or switch Encryption to Require to encrypt without checking the certificate.",
            Detail = m.Detail,
        };
    }

    public virtual IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null)
    {
        // Only classify client/connect-time TLS certificate errors — never server SQL errors (Number > 0) or non-TLS exceptions.
        var isClientTls = commandText == null && (ex is System.Security.Authentication.AuthenticationException || ex is MySqlException { Number: 0 });
        if (isClientTls && TlsCertificateClassifier.TryClassify(ex) is { } cert)
            return [new ProviderMessage(Severity.Error,
                $"Connected to {Traits.Name}, but its TLS certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(cert.Reason)}). Provide the server's CA certificate file under Encryption, or switch Encryption to Require.")];
        return ex is MySqlException m
            ? [new ProviderMessage(Severity.Error, m.Number is 1148 or 3948 or 2068
                ? "LOAD DATA LOCAL is turned off: it lets the server name any file on this computer to read. Use Import data… instead."
                : SignInReason(m.Message) ?? m.Message, Number: m.Number)]
            : [new ProviderMessage(Severity.Error, SignInReason(ex.Message) ?? ex.Message)];
    }

    /// <summary>
    /// Sign-in failures the driver words in its own options (ServerRSAPublicKeyFile, AllowPublicKeyRetrieval), said in
    /// Querithm's terms. These are the driver's messages, not SQL.
    /// </summary>
    public static string? SignInReason(string driverMessage)
    {
        if (driverMessage.Contains("caching_sha2_password", StringComparison.Ordinal) && driverMessage.Contains("secure connection", StringComparison.Ordinal))
            return "The account signs in with caching_sha2_password, and the server asked for the full password: Querithm sends it only over TLS (or to this computer itself). " +
                   "Turn TLS on for this connection. Once a TLS sign-in succeeded, plain connections may work until the server's sign-in cache is cleared (a restart or FLUSH PRIVILEGES) — why this can look intermittent.";
        // "…not supported by any of the available plugins" or "You must install the MySqlConnector.Authentication.Ed25519 package…".
        foreach (var plugin in new[] { "client_ed25519", "parsec" })
            if (driverMessage.Contains(plugin, StringComparison.Ordinal))
                return $"The account signs in with MariaDB's {(plugin == "parsec" ? "parsec" : "ed25519")} method, which is not supported by Querithm yet. Use an account with a password method (mysql_native_password).";
        return null;
    }

    public (string? Before, string? After) SessionOptionsSql(ExecuteOptions options) => (null, null);

    public void AddParameter(DbCommand command, QueryParameter parameter)
    {
        var name = parameter.Name.StartsWith('@') ? parameter.Name : "@" + parameter.Name;
        command.Parameters.Add(new MySqlParameter(name, parameter.IsNull ? DBNull.Value : (object?)parameter.Value ?? DBNull.Value));
    }

    /// <summary>
    /// MySQL reports stable column types. Unsigned BIGINT, zero dates (0000-00-00), BIT, spatial values and DECIMAL beyond
    /// 28 digits are read losslessly as text (the generic encoder's fallback, or <see cref="ReadAsString"/>).
    /// </summary>
    public ColumnHint GetColumnHint(DbColumn column)
    {
        var t = (column.DataTypeName ?? "").ToUpperInvariant();
        return t is "DATETIME" or "DATE" or "TIMESTAMP" or "BIT" or "GEOMETRY" or "POINT" or "LINESTRING" or "POLYGON" or "YEAR" ? ColumnHint.ProviderString : ColumnHint.Default;
    }

    public string? ReadAsString(DbDataReader reader, int ordinal)
    {
        var r = (MySqlDataReader)reader;
        var type = r.GetDataTypeName(ordinal).ToUpperInvariant();
        if (type.StartsWith("DECIMAL", StringComparison.Ordinal)) return r.GetMySqlDecimal(ordinal).ToString();
        if (type is "DATETIME" or "DATE" or "TIMESTAMP") return r.GetMySqlDateTime(ordinal) is var d && d.IsValidDateTime
            ? (type == "DATE" ? d.GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.GetDateTime().ToString("yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture))
            : d.ToString(); // a zero date stays "0000-00-00 …", never a made-up value
        var v = r.GetValue(ordinal);
        return v switch
        {
            byte[] b => "0x" + Convert.ToHexString(b),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => Convert.ToString(v, CultureInfo.InvariantCulture),
        };
    }

    public bool IsPlanResultSet(DbDataReader reader) => false;

    public virtual Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct)
    {
        var product = Product(connection);
        return Task.FromResult(new Capabilities
        {
            Trace = CapabilityInfo.No("Querithm does not implement tracing for MySQL / MariaDB."),
            Debugger = CapabilityInfo.No("Querithm does not implement debugging for MySQL / MariaDB."),
            EstimatedPlan = CapabilityInfo.Yes,
            // SELECT and TABLE statements only (MySqlPlans.WriteRefusal says why for the rest).
            ActualPlan = IsMariaDb(connection) || MySqlPlans.SupportsExplainAnalyze(connection.ServerVersion)
                ? CapabilityInfo.Yes : CapabilityInfo.No("EXPLAIN ANALYZE needs MySQL 8.0.18 or later."),
            CreateOrAlter = false,
            EncryptStrict = false,
            MajorVersion = int.TryParse(connection.ServerVersion.Split('.')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) ? major : null,
            EngineEdition = product.Name,
            CompletionTier = "tier1+tier2",
            Namespaces = NamespaceModel.Databases,
            Product = product,
        });
    }

    public virtual async Task<DatabaseInfo[]> ListDatabasesAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA ORDER BY SCHEMA_NAME";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<DatabaseInfo>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = r.GetString(0);
            list.Add(new DatabaseInfo { Name = name, IsSystem = IsSystemDatabase(name), State = "ONLINE" });
        }
        return list.OrderBy(d => d.IsSystem).ThenBy(d => d.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The server's own databases, listed after the user's.</summary>
    protected virtual bool IsSystemDatabase(string name) => name is "information_schema" or "mysql" or "performance_schema" or "sys";

    public async Task ValidateAsync(DbConnection connection, CancellationToken ct)
    {
        if (!await ((MySqlConnection)connection).PingAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("The server did not answer.");
    }

    /// <summary>MySqlConnector cancels with KILL QUERY on a side connection, then closes the connection after its CancellationTimeout.</summary>
    public virtual void Cancel(DbCommand command) => command.Cancel();

    /// <summary>P2: a statement KILL QUERY stopped ends with 1317 (ER_QUERY_INTERRUPTED).</summary>
    public virtual bool IsCancelError(Exception error) => error is MySqlException { ErrorCode: MySqlErrorCode.QueryInterrupted };

    sealed class Unsubscribe(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
