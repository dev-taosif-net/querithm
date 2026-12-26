using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Oracle.ManagedDataAccess.Client;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Oracle;

namespace Querithm.Providers.Oracle;

/// <summary>
/// Oracle (Phase D4), a hidden engine until D4 S13. Since D4 S03 a profile connects: Easy Connect to one service over TCPS
/// with the certificate and server name checked by default (plain TCP is an explicit, warned downgrade, §13 rule 2), a
/// password from the keyring, no sqlnet.ora / tnsnames.ora (O1), Oracle 19c or later. Transactions (<see
/// cref="OracleTransactions"/>), cancel (OracleCommand.Cancel: a break on the command's own connection) and ORA- errors
/// with their position work. Since D4 S04 every Oracle type reaches the grid typed or as exact text (<see cref="OracleTypes"/>),
/// DBMS_OUTPUT and compile errors are read after each batch (<see cref="OracleOutput"/>) and <c>:name</c> binds by name.
/// Since D4 S05 the catalog is read (<see cref="OracleMetadata"/>). Since D4 S07 a profile goes through an SSH tunnel, Verify
/// full still checking the real server name, and a lost connection says so. Since D4 S10 results of one plain table are
/// edited in the grid (<see cref="OracleDataEdit"/>) and files are imported with array binding (<see cref="OracleImport"/>);
/// the features still refusing say so until their session (D4 S11–S12).
/// </summary>
public sealed class OracleProvider : IDbProvider
{
    /// <summary>The oldest release Querithm connects to (the oldest in Oracle's premier or extended support).</summary>
    public const int MinimumMajor = 19;

    readonly string _oracleDir;

    /// <param name="dataDir">&lt;appDataDir&gt;/querithm: the empty TNS_ADMIN directory and CA trust wallets live under it. Tests may omit it (a temp directory).</param>
    public OracleProvider(string? dataDir = null)
        : this(dataDir, PlatformRefusal(OperatingSystem.IsMacOS(), System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture)) { }

    /// <param name="unavailable">Tests: the platform refusal this computer would give (<see cref="PlatformRefusal"/>).</param>
    internal OracleProvider(string? dataDir, string? unavailable)
    {
        _oracleDir = Path.Combine(dataDir ?? Path.Combine(Path.GetTempPath(), "querithm-tests"), "oracle");
        Traits = BaseTraits with { Unavailable = unavailable };
    }

    public Engine Engine => Engine.Oracle;
    public Dialect Dialect => Dialect.Oracle;
    /// <summary>A connection reaches one service (Easy Connect); schemas live inside it, and switching schema is not switching database.</summary>
    public bool DatabaseScopedConnections => false;
    public IDialectService Language { get; } = new OracleLanguageService();
    public bool StopOnBatchError => true;
    public IMetadataProvider Metadata => _metadata;
    readonly OracleMetadata _metadata = new();
    /// <summary>EXPLAIN PLAN / PLAN_TABLE and GATHER_PLAN_STATISTICS / V$SQL_PLAN_STATISTICS_ALL since D4 S09.</summary>
    public IPlanProvider Plans { get; } = new OraclePlans();
    /// <summary>Packages since D4 S08, every other kind since D4 S11.</summary>
    public IObjectScripter Scripter => _scripter ??= new OracleScripter(_metadata);
    OracleScripter? _scripter;
    public ITraceProvider? Trace => null;
    public IDebugProvider? Debugger => null;
    /// <summary>Grid edits since D4 S10.</summary>
    public IDataEditDialect DataEdit { get; } = new OracleDataEdit();
    /// <summary>Imports since D4 S10 (array-bound INSERT, never OracleBulkCopy).</summary>
    public IImportDialect Import { get; } = new OracleImport();
    /// <summary>Schema compare since D4 S11: one statement per step, no transaction (Oracle commits DDL).</summary>
    public ISchemaCompareDialect? SchemaCompare { get; } = new OracleSchemaCompare();
    /// <summary>Data compare since D4 S11: binary text order, exact NUMBER, '' = NULL, the sync script one PL/SQL block.</summary>
    public IDataCompareDialect? DataCompare { get; } = new OracleDataCompare();
    /// <summary>Find usages and rename since D4 S11, on tokens.</summary>
    public IReferenceFinder? References { get; } = new OracleReferenceFinder();
    /// <summary>The connection identity (§6 rule 7, D4 S03) and the activity monitor (D4 S12) from the V$ views the account may read.</summary>
    public IActivityProvider? Activity { get; } = new OracleActivity();
    public ITransactionControl Transactions { get; } = new OracleTransactions();

    public EngineTraits Traits { get; }

    static readonly EngineTraits BaseTraits = new()
    {
        // The service is the connection target (Easy Connect host:port/service); FREEPDB1 is only the fixture's. TCPS is the
        // default, so the default port is the TCPS one (2484); a plain TCP profile defaults to 1521.
        Name = "Oracle", DefaultDatabase = null, DefaultSchema = null, DefaultPort = OracleConnectionStrings.TcpsPort, DefaultAuth = AuthKind.Password,
        AuthKinds = [AuthKind.Password], Locations = [LocationKind.Server],
        // Unquoted names fold to upper case and the dictionary holds the folded names: matching is exact (D0e).
        NameMatch = StringComparer.Ordinal,
        ReadsHoldNoTable = true,
    };

    /// <summary>
    /// O6: ODP.NET Core runs on Windows, Linux and Apple-silicon macOS only (Oracle's platform list for 23.26), so on an Intel
    /// Mac the engine is listed disabled with this reason and its profiles refuse with it; null everywhere else.
    /// </summary>
    public static string? PlatformRefusal(bool macOs, System.Runtime.InteropServices.Architecture architecture) =>
        macOs && architecture != System.Runtime.InteropServices.Architecture.Arm64
            ? "Oracle's driver (ODP.NET) does not run on Intel Macs. Oracle connections work in Querithm on Apple-silicon Macs, Windows and Linux."
            : null;

    /// <summary>Each feature still refusing names the reason; the sessions that implement them (D4 S04–S12) clear their entry.</summary>
    public string? FeatureRefusal(Feature feature) => feature switch
    {
        Feature.Transactions => null,
        Feature.ChangeDatabase => ChangeDatabaseRefusal,
        Feature.DataEdit or Feature.Import => null,
        Feature.SchemaCompare or Feature.SchemaCompareApply => null,
        Feature.DataCompare or Feature.DataCompareApply => null,
        Feature.References => null,
        // D4 S12: implemented where the account may read V$SESSION; the monitor stops with the grant it needs otherwise.
        Feature.Monitor => null,
        _ => "Not available for Oracle yet.",
    };

    /// <summary>The user is the schema: a tab's bare names resolve in the login's own, folded as Oracle folds it (D4 S11 find usages).</summary>
    public string? LoginSchema(Profile profile) =>
        string.IsNullOrWhiteSpace(profile.Username) ? null : OracleIdentifiers.Identity(profile.Username.Trim());

    public const string ChangeDatabaseRefusal = "An Oracle connection reaches one service; open another service in a connection of its own.";

    public string? ValidateProfile(Profile p) =>
        Traits.Unavailable
        ?? (p.Options is { } o && (o.ContainsKey(OracleConnectionStrings.TunnelHostOption) || o.ContainsKey(OracleConnectionStrings.TunnelPortOption))
            ? "The tunnelHost and tunnelPort options are Querithm's own (set while an SSH tunnel is open); remove them from the profile."
            : null)
        ?? OracleConnectionStrings.Validate(p);

    static readonly ConditionalWeakTable<DbConnection, ProductInfo> Products = new();

    /// <summary>Read once at open (<see cref="ReadProductAsync"/>); the driver's handshake version until then.</summary>
    public ProductInfo Product(DbConnection connection) => ProductOf(connection);

    internal static ProductInfo ProductOf(DbConnection connection) =>
        Products.TryGetValue(connection, out var p) ? p : new ProductInfo { Name = "Oracle", Version = CleanVersion(connection.ServerVersion) };

    public ConnectionLifetime LifetimeFor(Profile profile) => ConnectionLifetime.Pooled;

    /// <summary>
    /// The listener's host and port as the bastion reaches them (the profile's own: Querithm writes one address). The port
    /// follows the transport, as for a direct connection (2484 TCPS, 1521 TCP).
    /// </summary>
    public (string Host, int Port, string? Refusal) TunnelTarget(Profile p)
    {
        if (OracleConnectionStrings.Validate(p) is { } why) return ("", 0, why);
        var host = (p.Host ?? "").Trim();
        if (host.Length == 0) host = "localhost";
        var (transport, _) = OracleConnectionStrings.TransportFor(p);
        return (host, p.Port ?? (transport == OracleConnectionStrings.Transport.Tcp ? OracleConnectionStrings.TcpPort : OracleConnectionStrings.TcpsPort), null);
    }

    /// <summary>
    /// The driver dials the forward; the real host and port ride along (<see cref="OracleConnectionStrings.TunnelOf"/>) so
    /// Verify full still checks the certificate against the server's own name (<see cref="OracleTunnelTls"/>, PT5-4) and a
    /// listener redirect is named for what it is.
    /// </summary>
    public (Profile Profile, string? Note) RouteThrough(Profile p, string host, int port)
    {
        var (realHost, realPort, _) = TunnelTarget(p);
        var options = new Dictionary<string, string>(p.Options ?? [])
        {
            [OracleConnectionStrings.TunnelHostOption] = realHost,
            [OracleConnectionStrings.TunnelPortOption] = realPort.ToString(CultureInfo.InvariantCulture),
        };
        return (p with { Host = host, Port = port, Options = options }, null);
    }

    /// <summary>Verify full through a tunnel opens two connections through the forward: Querithm's own TLS check, then the driver's.</summary>
    public int TunnelConnectsPerOpen(Profile routed) =>
        OracleConnectionStrings.TunnelOf(routed) != null && OracleConnectionStrings.TransportFor(routed).Transport == OracleConnectionStrings.Transport.Tcps ? 2 : 1;

    /// <summary>
    /// The directory named as TNS_ADMIN: Querithm's own and empty, so the driver finds no sqlnet.ora / tnsnames.ora (and
    /// does not fall back to the TNS_ADMIN environment variable or the application folder). A file someone put there is
    /// refused rather than read.
    /// </summary>
    internal string EmptyTnsAdmin()
    {
        var dir = Path.Combine(_oracleDir, "tns-admin");
        Directory.CreateDirectory(dir);
        if (Directory.EnumerateFileSystemEntries(dir).Any())
            throw new InvalidOperationException($"Querithm's Oracle network folder ({dir}) must be empty: Querithm does not read sqlnet.ora or tnsnames.ora. Remove what is in it.");
        return dir;
    }

    /// <summary>
    /// The profile's CA file as the driver's trust store: a PEM wallet (ewallet.pem holding only the CA certificates, no key)
    /// in a directory named by the certificates' hash under &lt;appDataDir&gt;/querithm/oracle/trust. Null without a CA file:
    /// the driver then checks the chain against the system's trusted roots.
    /// </summary>
    /// <summary>Test seam: sees the certificates <see cref="TrustWallet"/> read, just before it disposes them.</summary>
    internal static readonly AsyncLocal<Action<X509Certificate2Collection>?> TrustWalletRead = new();

    internal string? TrustWallet(Profile p)
    {
        if (string.IsNullOrEmpty(p.CaPath)) return null;
        X509Certificate2Collection roots = [];
        string text;
        try
        {
            try
            {
                roots.ImportFromPemFile(p.CaPath);
                if (roots.Count == 0) roots.Add(X509CertificateLoader.LoadCertificateFromFile(p.CaPath)); // DER
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                throw new InvalidOperationException($"The CA file {Path.GetFileName(p.CaPath)} could not be read as a certificate: {ex.Message}", ex);
            }
            var pem = new StringBuilder();
            foreach (var cert in roots) pem.Append(cert.ExportCertificatePem()).Append('\n');
            text = pem.ToString();
        }
        finally
        {
            // M7: only their PEM text is kept; each certificate holds a native handle until disposed, and every connection
            // string build reads the file again.
            TrustWalletRead.Value?.Invoke(roots);
            foreach (var cert in roots) cert.Dispose();
        }
        var dir = Path.Combine(_oracleDir, "trust", Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(text)))[..32].ToLowerInvariant());
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "ewallet.pem");
        if (!File.Exists(file) || File.ReadAllText(file) != text) File.WriteAllText(file, text);
        return dir;
    }

    /// <summary>Pooling off (Core pools); <paramref name="database"/> is ignored: the service is the profile's (<see cref="ChangeDatabaseAsync"/> refuses).</summary>
    public string BuildConnectionString(Profile profile, string? secret, string? database) =>
        OracleConnectionStrings.Build(profile, secret, EmptyTnsAdmin(), TrustWallet(profile));

    string BuildChecked(Profile profile, string? secret, string? certDn) =>
        OracleConnectionStrings.Build(profile, secret, EmptyTnsAdmin(), TrustWallet(profile), certDn);

    public ConnectionStringAffinity ConnectionStringAffinity(IReadOnlyDictionary<string, string> keywords) => OracleConnectionStrings.Affinity(keywords);

    public ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis) => OracleConnectionStrings.Parse(connectionString, basis);

    /// <summary>The connection's current schema as last read (<see cref="OracleSessionSchema"/>): where an unqualified name is looked up.</summary>
    public string? OriginScope(DbConnection connection, IReadOnlyList<DbColumn> columns, string batchText, string? names) =>
        names == null ? OracleSessionSchema.Of(connection) : OracleSessionSchema.Of(connection) + "\0" + names;

    public bool ChangesNames(string batchText, SchemaSnapshot? snapshot) =>
        Querithm.Intelligence.PgSql.Structure.NameChanges.MoveNames(batchText, OracleResultSources.Code) || OracleResultSources.MovesPublicSynonym(batchText, snapshot);

    public async Task<string?> AnotherTableAsync(DbCommand command, RowsTable rows, CancellationToken ct)
    {
        var cmd = (OracleCommand)command;
        cmd.BindByName = true;
        // A new table and a renamed one both have a new LAST_DDL_TIME, in whole seconds: one made in the second the rows were read in may pass.
        cmd.CommandText = $"""
            SELECT (SELECT COUNT(*) FROM all_objects WHERE owner = :s AND object_name = :t AND object_id = :i AND object_type = 'TABLE'),
                   {(rows.Bare == null ? "0" : "(SELECT COUNT(*) FROM all_objects WHERE owner = :bs AND object_name = :bt AND object_type IN ('TABLE', 'VIEW', 'SYNONYM'))")},
                   {(rows.ReadAgo == null ? "0" : "(SELECT ROUND((SYSDATE - last_ddl_time) * 86400000) + MOD(EXTRACT(SECOND FROM SYSTIMESTAMP), 1) * 1000 FROM all_objects WHERE owner = :s AND object_name = :t AND object_id = :i AND object_type = 'TABLE')")}
            FROM dual
            """;
        cmd.Parameters.Add(new OracleParameter("s", rows.Schema));
        cmd.Parameters.Add(new OracleParameter("t", rows.Table));
        cmd.Parameters.Add(new OracleParameter("i", OracleDbType.Int64) { Value = rows.ObjectId });
        if (rows.Bare is { } bare)
        {
            cmd.Parameters.Add(new OracleParameter("bs", bare.Schema));
            cmd.Parameters.Add(new OracleParameter("bt", bare.Name));
        }
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false) || r.GetDecimal(0) == 0) return rows.Replaced;
        if (r.GetDecimal(1) != 0) return rows.Taken($"{rows.Bare!.Value.Schema}.{rows.Bare.Value.Name}");
        return rows.ReadAgo is { } ago && r.GetDecimal(2) < (decimal)ago.TotalMilliseconds ? rows.Newer : null;
    }

    public TableMoves MovesTables(string batchText, int afterResult, SchemaSnapshot? snapshot) => afterResult >= 0 ? TableMoves.None : OracleResultSources.MovesTables(batchText);

    /// <summary>
    /// The table names of the statement that a view or synonym has now in its schema: an earlier statement may have renamed the table and
    /// given its name to a view or synonym. And, marked with <see cref="OracleResultSources.OwnMark"/>, which names without a schema the
    /// current schema has itself: where it has none, a PUBLIC synonym's table is read, and the metadata may be older than that.
    /// </summary>
    public async Task<string?> ReadNamesAsync(DbConnection connection, IReadOnlyList<string> batches, CancellationToken ct)
    {
        var tables = new List<(string? Schema, string Name)>();
        foreach (var text in batches)
        {
            if (OracleResultSources.Tables(text) is not { } named) return IDbProvider.NamesUnknown;
            tables = [.. tables.Union(named)];
            if (tables.Count > 64) return IDbProvider.NamesTooMany;
        }
        if (tables.Count == 0) return null;
        var bare = tables.Where(t => t.Schema == null).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        await using var cmd = (OracleCommand)connection.CreateCommand();
        cmd.BindByName = true;
        cmd.CommandText = $"""
            SELECT object_name, CASE WHEN owner = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') THEN 1 ELSE 0 END, object_type FROM all_objects WHERE object_type IN ('VIEW', 'SYNONYM', 'TABLE') AND ({string.Join(" OR ", tables.Select((t, i) =>
                $"object_name = :n{i} AND owner = {(t.Schema == null ? "SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')" : $":s{i}")}"))})
            """;
        for (var i = 0; i < tables.Count; i++)
        {
            cmd.Parameters.Add(new OracleParameter($"n{i}", tables[i].Name));
            if (tables[i].Schema is { } s) cmd.Parameters.Add(new OracleParameter($"s{i}", s));
        }
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var moved = new List<string>();
        // The mark alone: it was asked, so a name that is not there is not the schema's own.
        if (bare.Count > 0) moved.Add($"{OracleResultSources.OwnMark}");
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            if (r.GetString(2) != "TABLE") moved.Add(r.GetString(0));
            if (r.GetDecimal(1) == 1 && bare.Contains(r.GetString(0))) moved.Add(OracleResultSources.OwnMark + r.GetString(0));
        }
        return moved.Count == 0 ? null : string.Join('\0', moved);
    }

    /// <summary>
    /// D4 S10: predicted from the statement's tokens and the snapshot (<see cref="OracleResultSources"/>): ODP.NET's schema
    /// table names a base table without its schema, and the same table for both sides of a self-join. Only the first data
    /// result of a plain SQL batch; an unqualified name resolves in <paramref name="scope"/>, the current schema
    /// <see cref="OriginScope"/> read from the batch's connection (without it nothing unqualified is predicted).
    /// </summary>
    public TracedOrigins ResultOrigins(IReadOnlyList<DbColumn> columns, string batchText, int resultInBatch, SchemaSnapshot? snapshot, string? scope) =>
        snapshot == null || resultInBatch != 0 ? TracedOrigins.None
            : scope?.Split('\0')[1..].FirstOrDefault(n => n.Length > 0 && n[0] != OracleResultSources.OwnMark && !snapshot.Objects.Any(o => o.Kind is ObjectKind.View or ObjectKind.Synonym && o.Name == n)) is { } moved ? new TracedOrigins(null, $"{moved} is a view or synonym now", Stale: true)
            // A view or synonym the metadata holds has its own answer (a synonym of a table is traced).
            : OracleResultSources.Trace(batchText, snapshot, scope?.Split('\0')[0] is { Length: > 0 } schema ? schema : null, columns.Select(c => c.ColumnName).ToList(), OracleResultSources.Own(scope));

    /// <summary>A set operator (MINUS too), the same table twice, a database link, a synonym for a remote object.</summary>
    public string? ResultEditRefusal(string batchText, int resultInBatch, SchemaSnapshot? snapshot) => OracleResultSources.EditRefusal(batchText, snapshot);

    /// <summary>No <see cref="IDbProvider.ResetAsync"/>: ODP.NET offers none, and nothing Oracle runs as SQL undoes every ALTER SESSION.</summary>
    public SessionTrace LeavesOnSession(string text) => OracleLanguageService.SessionTraceOf(text);

    public async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        if (OracleConnectionStrings.Validate(profile) is { } why) throw new ArgumentException(why);
        var tunnel = OracleConnectionStrings.TunnelOf(profile);
        string? certDn = null;
        if (tunnel is { } real && OracleConnectionStrings.TransportFor(profile).Transport == OracleConnectionStrings.Transport.Tcps)
            certDn = await OracleTunnelTls.ServerSubjectAsync(profile.Host!, profile.Port!.Value, real.Host, profile.CaPath, profile.TimeoutS ?? 0, ct).ConfigureAwait(false);
        var c = new OracleConnection(BuildChecked(profile, secret, certDn));
        try
        {
            // Listed after Querithm's own TLS check (its connection to the forward has closed), just before the driver dials.
            var onForward = tunnel != null ? TunnelForward.Before(profile.Port!.Value) : null;
            try { await c.OpenAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (tunnel is { } t && OracleErrors.RedirectRefusal(ex, profile.Port!.Value, t.Host, t.Port) is { } redirect)
            {
                throw new InvalidOperationException(redirect, ex);
            }
            // A redirect the driver followed to an address it reaches directly opens outside the tunnel: refused, closed.
            if (tunnel is { } via && !TunnelForward.StayedOnForward(onForward!, profile.Port!.Value))
                throw new InvalidOperationException(OracleErrors.TunnelBypassed(via.Host, via.Port));
            var product = await ReadProductAsync(c, ct).ConfigureAwait(false);
            if (VersionRefusal(c.ServerVersion, product.Version) is { } tooOld) throw new NotSupportedException(tooOld);
            Products.AddOrUpdate(c, product);
            return c;
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Why a server older than Oracle 19c is refused (the handshake's version decides; <paramref name="shown"/> is the
    /// version the message names), or null. The connection is closed then, before the tab uses it.
    /// </summary>
    internal static string? VersionRefusal(string? serverVersion, string shown) =>
        MajorOf(serverVersion) is { } major && major < MinimumMajor
            ? $"This server runs Oracle {shown}. Querithm connects to Oracle {MinimumMajor}c or later."
            : null;

    internal static int? MajorOf(string? version) =>
        version != null && int.TryParse(version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? m : null;

    /// <summary>
    /// PRODUCT_COMPONENT_VERSION (readable by every account): the product line ("Oracle AI Database 26ai Free", "Oracle
    /// Database 19c Enterprise Edition") and the full version. Kept to printable characters and 96 of them.
    /// </summary>
    static async Task<ProductInfo> ReadProductAsync(OracleConnection c, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        // D4 S10: the session's current schema rides along (the grid resolves unqualified table names there), and the
        // database's character sets (data compare: the order Oracle sorts text keys in, OracleCharsets).
        cmd.CommandText = """
            SELECT PRODUCT, VERSION_FULL, SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA'),
              (SELECT value FROM NLS_DATABASE_PARAMETERS WHERE parameter = 'NLS_CHARACTERSET'),
              (SELECT value FROM NLS_DATABASE_PARAMETERS WHERE parameter = 'NLS_NCHAR_CHARACTERSET'),
              LENGTHB(RPAD('x', 4001, 'x'))
            FROM PRODUCT_COMPONENT_VERSION WHERE PRODUCT LIKE 'Oracle%' FETCH FIRST 1 ROWS ONLY
            """;
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                OracleSessionSchema.Set(c, r.IsDBNull(2) ? null : r.GetString(2));
                // MAX_STRING_SIZE without V$PARAMETER (not every login may read it): a 4,001-byte RPAD comes back whole only
                // under EXTENDED; STANDARD cuts it to 4,000.
                if (!r.IsDBNull(3))
                    OracleCharsets.Set(c, r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? 4000 : Convert.ToInt32(r.GetValue(5), CultureInfo.InvariantCulture));
                var name = Printable(r.IsDBNull(0) ? null : r.GetString(0));
                var version = CleanVersion(r.IsDBNull(1) ? c.ServerVersion : r.GetString(1));
                return new ProductInfo { Name = string.IsNullOrEmpty(name) ? "Oracle" : name, Version = version };
            }
        }
        catch (OracleException) { /* a locked-down dictionary: the handshake version stays */ }
        await OracleSessionSchema.RefreshAsync(c, ct).ConfigureAwait(false);
        return new ProductInfo { Name = "Oracle", Version = CleanVersion(c.ServerVersion) };
    }

    static string Printable(string? text)
    {
        var s = new string((text ?? "").Where(ch => ch is >= ' ' and <= '~').Take(96).ToArray()).Trim();
        return s;
    }

    /// <summary>The leading version token ("23.26.0.0.0"), digits and dots only, at most 32 characters.</summary>
    internal static string CleanVersion(string? raw)
    {
        var text = (raw ?? "").Trim();
        var n = 0;
        while (n < text.Length && n < 32 && (char.IsAsciiDigit(text[n]) || text[n] == '.')) n++;
        return n == 0 ? "unknown" : text[..n];
    }

    /// <summary>
    /// Nothing to do for the service the connection already reached (service names are case-insensitive: the listener
    /// reports "freepdb1" for a profile's "FREEPDB1"); any other service is refused with the reason.
    /// </summary>
    public Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct) =>
        string.Equals(CurrentDatabase(connection), database, StringComparison.OrdinalIgnoreCase)
            ? Task.CompletedTask
            : Task.FromException(new NotSupportedException(ChangeDatabaseRefusal));

    /// <summary>The service the connection reached (the profile's target), upper case as Oracle shows service names.</summary>
    public string? CurrentDatabase(DbConnection connection)
    {
        if (connection is not OracleConnection { State: System.Data.ConnectionState.Open } c) return null;
        var name = c.ServiceName;
        if (string.IsNullOrEmpty(name)) name = c.PDBName;
        if (string.IsNullOrEmpty(name)) name = c.DatabaseName;
        return string.IsNullOrEmpty(name) ? null : name.ToUpperInvariant();
    }

    public string ServerVersion(DbConnection connection) => $"{Product(connection).Name} {Product(connection).Version}";

    public async Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = OracleActivity.SidSql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>The driver raises no info messages of its own for SQL: DBMS_OUTPUT and compile errors are read after each batch.</summary>
    public IDisposable SubscribeMessages(DbConnection connection, Action<ProviderMessage> onMessage) => Nop.Instance;

    /// <summary>
    /// DBMS_OUTPUT lines (while server output is on) and the compile errors of a PL/SQL unit the batch created (<see cref="OracleOutput"/>).
    /// Also reads the current schema again after a batch that may have changed it (<see cref="OracleSessionSchema"/>).
    /// </summary>
    public async Task<IReadOnlyList<ProviderMessage>> AfterBatchMessagesAsync(DbConnection connection, string batchText, bool returnedRows, CancellationToken ct)
    {
        var messages = await OracleOutput.AfterBatchAsync(connection, batchText, ct).ConfigureAwait(false);
        await OracleSessionSchema.RefreshAsync(connection, ct).ConfigureAwait(false);
        return messages;
    }

    /// <summary>The DBMS_OUTPUT lines a failed block printed before it raised (and the current schema, read again when the block may have changed it).</summary>
    public async Task<IReadOnlyList<ProviderMessage>> FailedBatchMessagesAsync(DbConnection connection, CancellationToken ct)
    {
        var messages = await OracleOutput.AfterFailureAsync(connection, ct).ConfigureAwait(false);
        await OracleSessionSchema.RefreshAsync(connection, ct).ConfigureAwait(false);
        return messages;
    }

    /// <summary>
    /// DBMS_OUTPUT.ENABLE(NULL) / DISABLE, only when the connection's state changes (one round trip). Core calls it before
    /// every run on the connection it borrowed, so the current schema is read here too when a batch left it unknown and
    /// nothing read it after (a cancelled PL/SQL block): the run's results then resolve their table names (D4 S10).
    /// </summary>
    public async Task SetServerOutputAsync(DbConnection connection, bool on, CancellationToken ct)
    {
        await OracleSessionSchema.RefreshAsync(connection, ct).ConfigureAwait(false);
        await OracleOutput.SetAsync(connection, on, ct).ConfigureAwait(false);
    }

    public TlsCertError? ClassifyTlsCertificateError(Exception ex, Profile profile)
    {
        if (profile.TlsMode == TlsMode.Disable) return null;
        var m = TlsCertificateClassifier.TryClassify(ex);
        var isOracleCertError = ex is OracleException oe
            && (oe.Number is 29024 or 29003 or 29002 or 29106 || oe.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase));
        if (m == null && !isOracleCertError) return null;
        // The SSH tunnel's own check (OracleTunnelTls) already says exactly why, naming the server: keep its words.
        var tunnel = ex as OracleTunnelTls.CertificateRefusedException;
        var oracleTls = ex is OracleException o ? OracleErrors.TlsFailure(o) : tunnel?.Message;
        var reason = tunnel is { Reason: not TlsCertReason.Other } ? tunnel.Reason : m?.Reason ?? TlsCertReason.Other;
        var endpoint = TlsCertificateClassifier.FormatEndpoint(profile.Host, profile.Port, 2484);
        var message = oracleTls ?? $"The TLS (TCPS) connection to Oracle at {endpoint} was refused because the server's certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(reason)}). Give the CA file of the server's certificate under Encryption, or check the host name.";
        return new TlsCertError
        {
            Engine = Engine.Oracle,
            Host = endpoint,
            Reason = reason,
            CanTrustCert = false,
            StrictMode = false,
            CanSwitchToRequire = false,
            SupportsCaPath = true,
            Message = message,
            Detail = m?.Detail ?? TlsCertificateClassifier.CleanDetail(ex is OracleException oex ? OracleErrors.Clean(oex.Message) : ex.Message),
        };
    }

    /// <summary>ODP.NET gives no SQLSTATE: the ORA code says whether the server answered (codes from 50000 are the driver's own, the TNS ranges the network's).</summary>
    public bool OutcomeKnown(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is OracleException o && OracleErrors.Code(o) is var code)
                return code is 28 or 1012 or 2396 || (code is > 0 and < 50_000 and not (>= 12150 and <= 12285) and not (>= 12500 and <= 12699) && !OracleErrors.IsConnectionLost(code));
        return false;
    }

    public IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null) =>
        ex is OracleException o ? OracleErrors.Translate(o, commandText) : [new ProviderMessage(Severity.Error, ex.Message)];

    public (string? Before, string? After) SessionOptionsSql(ExecuteOptions options) => (null, null);

    /// <summary>
    /// A <c>:name</c> / <c>:1</c> bind (the name with or without its colon; a quoted name keeps its quotes), its value as
    /// VARCHAR2 text that the server converts where the statement needs another type (a CLOB past 32,767 characters).
    /// The type name is not used: Oracle converts from text by the column or expression it is compared with.
    /// </summary>
    public void AddParameter(DbCommand command, QueryParameter parameter)
    {
        var name = parameter.Name.Trim();
        if (name.StartsWith(':')) name = name[1..];
        if (name.Length == 0 || name.Length > OracleIdentifiers.MaxBytes + 2) throw new ArgumentException($"\"{parameter.Name}\" is not an Oracle bind variable name.");
        var value = parameter.IsNull || parameter.Value == null ? null : parameter.Value;
        var type = value is { Length: > 32767 } ? OracleDbType.Clob : OracleDbType.Varchar2;
        command.Parameters.Add(new OracleParameter(name, type, (object?)value ?? DBNull.Value, System.Data.ParameterDirection.Input));
    }

    /// <summary>Fetch buffer per round trip, chosen by measurement (ARCHITECTURE §14 metric 11b): 200,000 rows × 5 columns read in 176–192 ms at 1 MB against 422–674 ms at the driver's 128 KB default, 153–166 ms at 4 MB.</summary>
    public const long FetchSizeBytes = 1024 * 1024;
    /// <summary>LOB bytes sent with each row (measured, 5,000 × 200-character CLOBs read whole: 44–63 ms at 4 KB, 3.5–3.8 s at 0, 169–195 ms at 32 KB; in chunks to their length, as the encoder reads them: 80–90 ms at 4 KB).</summary>
    public const int InitialLobFetchSize = 4096;

    /// <summary>
    /// Binds by name (ODP.NET binds by position by default), the fetch sizes above, LONG / LONG RAW fetched inline (−1: the
    /// driver otherwise needs the row's ROWID in the select list to read them), and only the parameters the statement
    /// names — a <c>CREATE TRIGGER</c>'s <c>:NEW</c> is no bind, so the run's parameters never reach DDL.
    /// </summary>
    public void PrepareCommand(DbCommand command)
    {
        if (command is not OracleCommand c) return;
        if (c.Connection != null) OracleSessionSchema.BeforeBatch(c.Connection, c.CommandText ?? "");
        c.BindByName = true;
        c.FetchSize = FetchSizeBytes;
        c.InitialLOBFetchSize = InitialLobFetchSize;
        c.InitialLONGFetchSize = -1;
        if (c.Parameters.Count == 0) return;
        var used = new HashSet<string>(OracleLanguageService.Binds(c.CommandText ?? ""), StringComparer.Ordinal);
        for (var i = c.Parameters.Count - 1; i >= 0; i--)
            if (!used.Contains(OracleIdentifiers.Identity(c.Parameters[i].ParameterName))) c.Parameters.RemoveAt(i);
    }

    /// <summary>Oracle types from the reader's schema table (<see cref="OracleTypes.Map"/>): DbColumn carries no Oracle type, precision or scale.</summary>
    public IReadOnlyList<ColumnShape?>? DescribeColumns(DbDataReader reader) => OracleTypes.Describe(reader);

    /// <summary>Only reached for a column <see cref="DescribeColumns"/> did not describe.</summary>
    public ColumnHint GetColumnHint(DbColumn column) => ColumnHint.ProviderString;

    public string? ReadAsString(DbDataReader reader, int ordinal) => OracleTypes.ReadAsString(reader, ordinal);

    public bool IsPlanResultSet(DbDataReader reader) => false;

    public Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(new Capabilities
    {
        Trace = CapabilityInfo.No("Querithm does not implement tracing for Oracle."),
        Debugger = CapabilityInfo.No("Querithm does not implement a PL/SQL debugger."),
        // Grants are checked when a plan is asked for (PLAN_TABLE, V$SESSION + V$SQL_PLAN_STATISTICS_ALL): the refusal names them.
        EstimatedPlan = CapabilityInfo.Yes,
        ActualPlan = CapabilityInfo.Yes,
        CreateOrAlter = false,
        EncryptStrict = false,
        MajorVersion = MajorOf(connection.ServerVersion),
        EngineEdition = Product(connection).Name,
        CompletionTier = "tier1+tier2",
        Namespaces = NamespaceModel.Schemas,
        Product = Product(connection),
    });

    /// <summary>One connection reaches one service (or PDB): that service is the only "database".</summary>
    public Task<DatabaseInfo[]> ListDatabasesAsync(DbConnection connection, CancellationToken ct) =>
        Task.FromResult(CurrentDatabase(connection) is { } name ? new[] { new DatabaseInfo { Name = name, State = "ONLINE" } } : []);

    public async Task ValidateAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM DUAL";
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) == null) throw new InvalidOperationException("The server did not answer.");
    }

    /// <summary>
    /// OracleCommand.Cancel sends a break on the command's own connection; the server answers ORA-01013 and the connection
    /// stays usable. <see cref="IDbProvider.CloseAbortsCommand"/> stays false: measured on the fixture, Close() under a
    /// running <c>DBMS_SESSION.SLEEP(30)</c> returned only when the block ended (28.5 s, 3 of 3), so a run whose break is
    /// never acknowledged is reported to the user instead (§7 step 4, ARCHITECTURE §16).
    /// </summary>
    public void Cancel(DbCommand command) => command.Cancel();

    /// <summary>The driver assembly's version, for the trimmed Host self-test (proves the untrimmed assembly loads).</summary>
    public static string DriverVersion => typeof(OracleConnection).Assembly.GetName().Version?.ToString() ?? "";

    sealed class Nop : IDisposable
    {
        public static readonly Nop Instance = new();
        public void Dispose() { }
    }
}
