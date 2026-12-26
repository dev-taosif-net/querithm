using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Feature = Querithm.Contract.Providers.Feature;
using ClickHouse.Driver.ADO.Parameters;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// ClickHouse (Phase D5) through the official ClickHouse.Driver over HTTP(S), exposed on 2026-12-14 after
/// its release gates (owner decision). Pooled connections (each with an HTTP client of its own); HTTPS with the
/// certificate checked by default; one statement per request, each under an explicit query id that Cancel stops on the
/// server (<c>KILL QUERY WHERE query_id = …</c>) while the read is cut here at once. HTTP keeps no session, so transactions,
/// SET / USE and temporary tables are refused with the reason, and so are grid edits (a sorting key is no row key), import
/// (an INSERT that fails part-way leaves an unknown part of it stored) and compare.
/// </summary>
public sealed class ClickHouseProvider : IDbProvider
{
    readonly ClickHouseMetadata _metadata = new();

    public ClickHouseProvider()
    {
        Scripter = new ClickHouseScripter(_metadata);
    }

    public Engine Engine => Engine.ClickHouse;
    public Dialect Dialect => Dialect.ClickHouse;
    /// <summary>A database is a per-request setting on the same connection (the <c>database</c> URL parameter).</summary>
    public bool DatabaseScopedConnections => false;
    public IDialectService Language { get; } = new ClickHouseLanguageService();
    /// <summary>One statement per request; the first error stops the script (later statements may depend on it).</summary>
    public bool StopOnBatchError => true;
    /// <summary>Close cuts the connection's sockets: a read the server stopped answering ends at once (measured in ClickHouseFailureTests).</summary>
    public bool CloseAbortsCommand => true;
    public IMetadataProvider Metadata => _metadata;
    public IPlanProvider Plans { get; } = new ClickHousePlans();
    public IObjectScripter Scripter { get; }
    public ITraceProvider? Trace => null;
    public IDebugProvider? Debugger => null;
    public IDataEditDialect DataEdit => ClickHouseUnavailable.Instance;
    public IImportDialect Import => ClickHouseUnavailable.Instance;
    public ISchemaCompareDialect? SchemaCompare => null;
    public IDataCompareDialect? DataCompare => null;
    /// <summary>Find usages and rename on tokens (Phase D5): queries, materialized views' TO tables, dictionaries' sources, dictGet names.</summary>
    public IReferenceFinder? References => ClickHouseReferenceFinder.Instance;
    /// <summary>RENAME TABLE / RENAME COLUMN, views created again, materialized views changed with MODIFY QUERY; not atomic.</summary>
    public IRenameScripts? RenameScripts => ClickHouseRenameScripts.Instance;
    public IActivityProvider? Activity { get; } = new ClickHouseActivity();
    public ITransactionControl Transactions => ClickHouseUnavailable.Instance;

    public EngineTraits Traits { get; } = new()
    {
        Name = "ClickHouse", DefaultDatabase = null, DefaultSchema = null, DefaultPort = ClickHouseConnections.HttpsPort, DefaultAuth = AuthKind.Password,
        AuthKinds = [AuthKind.Password], Locations = [LocationKind.Server],
        // Database, table and column names are case-sensitive.
        NameMatch = StringComparer.Ordinal,
        // Closing the reader closes the HTTP response, and the server stops the query when its next write fails (measured:
        // gone from system.processes at the next look).
        ReadsRemainingRows = false,
    };

    public const string SchemaCompareReason = "Schema compare is not available for ClickHouse yet.";
    public const string DataCompareReason = "Data compare is not available for ClickHouse yet: a table's sorting key does not make a row unique, so rows cannot be paired safely.";

    public string? FeatureRefusal(Feature feature) => feature switch
    {
        Feature.ChangeDatabase => null,
        Feature.Transactions => ClickHouseUnavailable.TransactionsReason,
        Feature.DataEdit => ClickHouseUnavailable.DataEditReason,
        Feature.Import => ClickHouseUnavailable.ImportReason,
        Feature.SchemaCompare or Feature.SchemaCompareApply => SchemaCompareReason,
        Feature.DataCompare or Feature.DataCompareApply => DataCompareReason,
        Feature.References => null,
        Feature.Monitor => null,
        _ => "Not available for ClickHouse.",
    };

    public string? ValidateProfile(Profile p)
    {
        if ((p.Location ?? LocationKind.Server) != LocationKind.Server) return "A ClickHouse profile connects to a server.";
        if (p.Auth is not (AuthKind.Password or AuthKind.Sql)) return "ClickHouse signs in with a user name and password.";
        if (p.TlsMode == TlsMode.Mandatory || p.TrustCert)
            return "For ClickHouse, encryption without checking the certificate is the Require mode: choose it under Encryption (Mandatory and Trust server certificate are SQL Server settings).";
        if (p.TlsMode is TlsMode.Prefer or TlsMode.Optional)
            return "ClickHouse serves HTTPS and HTTP on different ports, so there is no \"prefer TLS\": choose Verify full (the default), Verify CA, Require or Disable.";
        // macOS cannot say which process opened a loopback connection, so the SSH forward admits only the connections made while
        // a connection opens; HTTP opens new ones later (after an idle pause, for a cancel), which it would refuse.
        return SshRefusal(p, OperatingSystem.IsMacOS());
    }

    internal static string? SshRefusal(Profile p, bool macOS) => p.Ssh != null && macOS ? MacSshRefusal : null;

    internal const string MacSshRefusal =
        "ClickHouse through an SSH tunnel is not available on macOS yet: the tunnel accepts only the connection made while connecting, and ClickHouse over HTTP opens new ones later.";

    public ProductInfo Product(DbConnection connection) => new() { Name = "ClickHouse", Version = (connection as ClickHouseHttpConnection)?.Version };
    public ConnectionLifetime LifetimeFor(Profile profile) => ConnectionLifetime.Pooled;

    public (string Host, int Port, string? Refusal) TunnelTarget(Profile p) =>
        ((string.IsNullOrWhiteSpace(p.Host) ? "localhost" : p.Host.Trim()), ClickHouseConnections.PortOf(p), null);

    /// <summary>
    /// The sockets go to the forward on <paramref name="host"/>:<paramref name="port"/>; the URL keeps the real server name and
    /// port, so TLS sends that name and checks the certificate against it (Verify full through a tunnel, as directly).
    /// </summary>
    public (Profile Profile, string? Note) RouteThrough(Profile p, string host, int port)
    {
        var (realHost, realPort, _) = TunnelTarget(p);
        var options = new Dictionary<string, string>(p.Options ?? [])
        {
            [ClickHouseConnections.TunnelHostOption] = realHost,
            [ClickHouseConnections.TunnelPortOption] = realPort.ToString(CultureInfo.InvariantCulture),
        };
        return (p with { Host = host, Port = port, Options = options }, null);
    }

    public string BuildConnectionString(Profile profile, string? secret, string? database) => ClickHouseConnections.ConnectionString(profile, secret, database);

    static readonly HashSet<string> Mapped = new(StringComparer.OrdinalIgnoreCase) { "Host", "Port", "Protocol", "Username", "Password", "Database" };
    static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Port", "Protocol", "Username", "Password", "Database", "Compression", "UseSession", "SessionId", "Path", "Timeout", "UseCustomDecimals",
        "ReadStringsAsByteArrays", "UseFormDataParameters", "Roles", "BearerToken", "JsonReadMode", "JsonWriteMode", "MapReadMode", "ReadBufferSize",
        "AllowDuplicateJsonKeys", "JsonNullPathMode", "AcceptEncoding",
    };

    public ConnectionStringAffinity ConnectionStringAffinity(IReadOnlyDictionary<string, string> keywords) => new(
        ConnectionStringKeywords.CountKeys(keywords, new HashSet<string>(["Protocol", "Username", "Compression", "UseSession"], StringComparer.OrdinalIgnoreCase))
            + (ConnectionStringKeywords.HasPort(keywords, ClickHouseConnections.HttpPort) || ConnectionStringKeywords.HasPort(keywords, ClickHouseConnections.HttpsPort) ? 1 : 0),
        ConnectionStringKeywords.CountKeys(keywords, new HashSet<string>(["Host", "Port", "Password", "Database"], StringComparer.OrdinalIgnoreCase)));

    /// <summary>The driver's keywords (Host, Port, Protocol, Username, Password, Database); anything else is reported as not applied.</summary>
    public ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis)
    {
        var k = ConnectionStringKeywords.Apply(connectionString, () => new ClickHouseConnectionStringBuilder(), Known.Contains);
        var b = k.Builder;
        var notes = new List<string>();
        var tls = basis.TlsMode;
        if (k.Has("Protocol"))
        {
            var https = string.Equals(b.Protocol, "https", StringComparison.OrdinalIgnoreCase);
            if (!https && !string.Equals(b.Protocol, "http", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Protocol={b.Protocol}: ClickHouse is reached over http or https.");
            tls = https ? (basis.TlsMode == TlsMode.Disable ? TlsMode.Default : basis.TlsMode) : TlsMode.Disable;
            if (!https) notes.Add(WeakTls.NotEncrypted("Protocol=http"));
        }
        var p = basis with
        {
            Engine = Engine.ClickHouse, Auth = AuthKind.Password, TlsMode = tls,
            Host = k.Has("Host") && !string.IsNullOrEmpty(b.Host) ? b.Host : basis.Host,
            Port = k.Has("Port") ? b.Port : basis.Port,
            Username = k.Has("Username") && !string.IsNullOrEmpty(b.Username) ? b.Username : basis.Username,
            DatabaseDefault = k.Has("Database") && !string.IsNullOrEmpty(b.Database) ? b.Database : basis.DatabaseDefault,
        };
        return new ParseConnectionStringResult
        {
            Profile = p, Secret = k.Has("Password") && !string.IsNullOrEmpty(b.Password) ? b.Password : null,
            Unknown = [.. k.Unknown], NotApplied = [.. k.Named.Where(n => !Mapped.Contains(n))], Notes = [.. notes],
        };
    }

    public TracedOrigins ResultOrigins(IReadOnlyList<DbColumn> columns, string batchText, int resultInBatch, SchemaSnapshot? snapshot, string? scope) => TracedOrigins.None;

    /// <summary>
    /// A connection whose sign-in, server and database are checked with one query (the driver sends nothing until asked): the
    /// version, the user's readonly level and time zone are kept on it.
    /// </summary>
    public async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        var c = ClickHouseConnections.Create(profile, secret, database);
        try
        {
            await c.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT version(), currentDatabase(), timezone(), toInt64(getSetting('readonly'))";
            cmd.QueryId = "querithm-open-" + Guid.NewGuid().ToString("N");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, (profile.TimeoutS ?? 15) * 2)));
            await using var cut = c.CutOnCancel(limit.Token);
            try
            {
                await using var r = await cmd.ExecuteReaderAsync(limit.Token).ConfigureAwait(false);
                if (!r.Read()) throw new InvalidOperationException("The server did not answer.");
                c.Version = CleanVersion(r.GetString(0));
                if (string.IsNullOrEmpty(database ?? profile.DatabaseDefault)) c.ChangeDatabase(r.GetString(1));
                c.ServerTimeZone = r.GetString(2);
                c.ReadOnlyLevel = (int)r.GetInt64(3);
                await r.DisposeAsync().ConfigureAwait(false);
                // Lead review 2: may this user stop its statements on the server? A KILL that matches nothing tells, without
                // touching any query: the server checks the grant (SELECT ON system.processes) before it looks for a match.
                c.CanKill = await ProbeKillAsync(c, limit.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (c.Endpoint.Failure is { } reason)
            {
                throw new ClickHouseTlsException(reason, ex);
            }
            // The limit or the caller's token cut the sockets: whatever the driver threw then (I/O, disposed stream, cancel) is
            // the timeout or the cancel, said as such.
            catch (Exception ex) when (ex is not ClickHouseServerException && ct.IsCancellationRequested)
            {
                throw new OperationCanceledException("The connection attempt was cancelled.", ex, ct);
            }
            catch (Exception ex) when (ex is not ClickHouseServerException && limit.IsCancellationRequested)
            {
                throw new TimeoutException($"The server did not answer within {Math.Max(5, (profile.TimeoutS ?? 15) * 2)} s.", ex);
            }
            return c;
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    static async Task<bool?> ProbeKillAsync(ClickHouseHttpConnection c, CancellationToken ct)
    {
        try
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "KILL QUERY WHERE query_id = {qid:String} ASYNC";
            cmd.QueryId = "querithm-probe-" + Guid.NewGuid().ToString("N");
            cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "qid", Value = "querithm-none-" + Guid.NewGuid().ToString("N"), ClickHouseType = "String" });
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) { /* nothing matches */ }
            return true;
        }
        catch (ClickHouseServerException ex) when (ex.ErrorCode is 497 or 164) { return false; } // ACCESS_DENIED, READONLY
        // Advisory only (review): any other answer — another server error, a proxy, an I/O error — leaves it unknown and never
        // fails the open; the caller's cancel and the open's limit still end it as before.
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <summary>The version's leading token only ("26.8.58.3"): it is shown in the status bar.</summary>
    internal static string CleanVersion(string? raw)
    {
        var text = raw ?? "";
        var n = 0;
        while (n < text.Length && n < 64 && (char.IsAsciiLetterOrDigit(text[n]) || text[n] is '.' or '-' or '+' or '_')) n++;
        return n == 0 ? "unknown" : text[..n];
    }

    /// <summary>A database that exists becomes the connection's (sent with every request); another is refused with the server's reason.</summary>
    public async Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        await using var cmd = (ClickHouseCommand)connection.CreateCommand();
        cmd.CommandText = "SELECT count() FROM system.databases WHERE name = {db:String}";
        cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "db", Value = database, ClickHouseType = "String" });
        var found = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (found == 0) throw new InvalidOperationException($"Database {database} does not exist on this server, or this user cannot see it.");
        connection.ChangeDatabase(database);
    }

    public string? CurrentDatabase(DbConnection connection) => string.IsNullOrEmpty(connection.Database) ? null : connection.Database;
    /// <summary>Nothing: each statement is a request of its own, without a session id (<c>UseSession</c> is off), so a SET ends with it.</summary>
    public SessionTrace LeavesOnSession(string text) => SessionTrace.None;
    public string ServerVersion(DbConnection connection) => "ClickHouse " + ((connection as ClickHouseHttpConnection)?.Version ?? "");
    /// <summary>HTTP has no session id: each statement is identified by its query id instead.</summary>
    public Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<int?>(null);

    /// <summary>The run's messages: a cancel or timeout on a connection whose user cannot kill says the server may still run it.</summary>
    public IDisposable SubscribeMessages(DbConnection connection, Action<ProviderMessage> onMessage) =>
        connection is ClickHouseHttpConnection c ? c.Listen(onMessage) : Nop.Instance;

    public TlsCertError? ClassifyTlsCertificateError(Exception ex, Profile profile)
    {
        if (FindTls(ex) is not { } tls) return null;
        var endpoint = TlsCertificateClassifier.FormatEndpoint(profile.Host, profile.Port, ClickHouseConnections.HttpsPort);
        return new TlsCertError
        {
            Engine = Engine.ClickHouse, Host = endpoint, Reason = tls.Reason, CanTrustCert = false, StrictMode = false, CanSwitchToRequire = true, SupportsCaPath = true,
            Message = $"Connected to ClickHouse at {endpoint}, but its TLS certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(tls.Reason)}). Provide the server's CA certificate file under Encryption, or switch Encryption to Require to encrypt without checking the certificate.",
            Detail = TlsCertificateClassifier.CleanDetail(TlsCertificateClassifier.DeepestInnerMessage(ex)),
        };
    }

    static T? Find<T>(Exception? ex) where T : Exception
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is T t) return t;
        return null;
    }

    static ClickHouseTlsException? FindTls(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is ClickHouseTlsException t) return t;
        return null;
    }

    /// <summary>
    /// Codes after which a write may stand, or go on, whatever the count of written rows says: TIMEOUT_EXCEEDED (an ON CLUSTER
    /// statement goes on in the background), SOCKET_TIMEOUT, NETWORK_ERROR, ABORTED, UNKNOWN_STATUS_OF_INSERT, UNFINISHED (a
    /// mutation), QUERY_WAS_CANCELLED, KEEPER_EXCEPTION.
    /// </summary>
    static readonly HashSet<int> StoppedPartWay = [159, 209, 210, 236, 319, 341, 394, 999];

    /// <summary>
    /// ClickHouse has no transaction to roll a stopped write back: the blocks an INSERT … SELECT wrote before its error stay
    /// (measured on 26.8). A request that never reached the server, or an error before any row was written, is a known outcome.
    /// </summary>
    public bool OutcomeUnknown(Exception ex)
    {
        if (Find<ClickHouseServerException>(ex) is { } server) return StoppedPartWay.Contains(server.ErrorCode) || server.Data.Contains(ClickHouseHttpConnection.WroteKey);
        if (NeverSent(ex)) return false;
        return Find<OperationCanceledException>(ex) != null || Find<IOException>(ex) != null || Find<HttpRequestException>(ex) != null;
    }

    public bool OutcomeKnown(Exception ex) => !OutcomeUnknown(ex) && (Find<ClickHouseServerException>(ex) != null || NeverSent(ex));

    public bool ServerAnswered(Exception ex) => Find<ClickHouseServerException>(ex) != null;

    static bool NeverSent(Exception ex) =>
        Find<ClickHouseConnectException>(ex) != null || FindTls(ex) != null
        || Find<HttpRequestException>(ex) is { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError };

    public IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null)
    {
        if (FindTls(ex) is { } tls)
            return [new ProviderMessage(Severity.Error, $"Connected to ClickHouse, but its TLS certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(tls.Reason)}). Provide the server's CA certificate file under Encryption, or switch Encryption to Require.")];
        var server = ex as ClickHouseServerException ?? ex.InnerException as ClickHouseServerException;
        if (server != null)
        {
            var (text, position) = ServerMessage(server.Message);
            var line = position is { } pos && commandText != null ? LineAt(commandText, pos) : (int?)null;
            text = server.ErrorCode switch
            {
                394 => "The statement was cancelled.",
                159 => $"The statement ran longer than the command timeout and was stopped by the server. ({text})",
                164 => $"This ClickHouse user is read-only (readonly = 1): it may only read, and may change no setting. ({text})",
                516 => $"Sign-in failed: check the user name and password. ({text})",
                _ => text,
            };
            return [new ProviderMessage(Severity.Error, text, Line: line, Number: server.ErrorCode)];
        }
        if (Find<ClickHouseTimeoutException>(ex) is { } timeout) return [new ProviderMessage(Severity.Error, timeout.Message)];
        if (Find<ClickHouseConnectException>(ex) is { } connect) return [new ProviderMessage(Severity.Error, "Could not reach the ClickHouse server: " + connect.Message)];
        var message = ex switch
        {
            ArgumentException a when a.Message.StartsWith("Unknown type", StringComparison.Ordinal) =>
                $"The ClickHouse driver cannot read a column of this result ({a.Message}). Convert it to text in the query (toString(column)) to see it.",
            HttpRequestException h when h.InnerException is AuthenticationException =>
                $"The TLS connection to ClickHouse could not be set up: {TlsCertificateClassifier.CleanDetail(TlsCertificateClassifier.DeepestInnerMessage(h))}",
            HttpRequestException h => $"Could not reach the ClickHouse server: {TlsCertificateClassifier.CleanDetail(TlsCertificateClassifier.DeepestInnerMessage(h)) ?? h.Message}",
            IOException => "The connection to the ClickHouse server was closed while the result was being read; the statement may have run in part.",
            _ => ex.Message,
        };
        return [new ProviderMessage(Severity.Error, message)];
    }

    /// <summary>
    /// The server's message without its framing ("Code: 62. DB::Exception: … (SYNTAX_ERROR) (version …)") and the 1-based
    /// character position a syntax error names ("failed at position 17"), read from the message text, never from SQL.
    /// </summary>
    internal static (string Text, int? Position) ServerMessage(string message)
    {
        var text = message.Trim();
        const string exception = "DB::Exception: ";
        var at = text.IndexOf(exception, StringComparison.Ordinal);
        if (at >= 0 && at < 40) text = text[(at + exception.Length)..];
        var version = text.LastIndexOf(" (version ", StringComparison.Ordinal);
        if (version > 0 && text.EndsWith(')')) text = text[..version];
        int? position = null;
        const string marker = "failed at position ";
        var p = text.IndexOf(marker, StringComparison.Ordinal);
        if (p >= 0)
        {
            var start = p + marker.Length;
            var end = start;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            if (int.TryParse(text.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out var pos)) position = pos;
        }
        return (text, position);
    }

    /// <summary>The 1-based line of a 1-based character position the server counts in UTF-8 bytes of the statement.</summary>
    internal static int LineAt(string text, int position)
    {
        var bytes = 0;
        var line = 1;
        for (var i = 0; i < text.Length && bytes < position - 1; i++)
        {
            var c = text[i];
            if (c == '\n') line++;
            bytes += c < 0x80 ? 1 : c < 0x800 ? 2 : char.IsHighSurrogate(c) ? 4 : char.IsLowSurrogate(c) ? 0 : 3;
        }
        return line;
    }

    public (string? Before, string? After) SessionOptionsSql(ExecuteOptions options) => (null, null);

    /// <summary>
    /// A run's parameter: the server substitutes <c>{name:Type}</c> placeholders from the request, typed by the placeholder (never
    /// string substitution). The value travels as text and the server parses it as the placeholder's type.
    /// </summary>
    public void AddParameter(DbCommand command, QueryParameter parameter)
    {
        var name = parameter.Name.Trim().TrimStart('{', '@', ':', '$').TrimEnd('}');
        var colon = name.IndexOf(':');
        if (colon >= 0) name = name[..colon];
        name = name.Trim();
        // The driver writes the name into the request URL as param_<name> without encoding it, and the server runs a URL
        // query= ahead of the body: anything but a plain identifier could add a statement or a setting the guard never read
        // (QA 2026-12-09). ClickHouse's own placeholder names are identifiers.
        if (!IsPlainIdentifier(name))
            throw new ArgumentException($"Parameter name \"{(name.Length > 40 ? name[..40] + "…" : name)}\" is not valid for ClickHouse: use letters, digits and _ only, starting with a letter or _.");
        command.Parameters.Add(new ClickHouseDbParameter
        {
            ParameterName = name, Value = parameter.IsNull ? DBNull.Value : (object?)parameter.Value ?? DBNull.Value,
            ClickHouseType = parameter.IsNull ? "Nullable(Nothing)" : "String",
        });
    }

    /// <summary>ASCII letters, digits and _, not starting with a digit (what a <c>{name:Type}</c> placeholder may be called).</summary>
    internal static bool IsPlainIdentifier(string name)
    {
        if (name.Length == 0 || name.Length > 256 || char.IsAsciiDigit(name[0])) return false;
        foreach (var c in name)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        return true;
    }

    /// <summary>Every statement Querithm sends runs under a query id of its own, the handle Cancel stops it by on the server.</summary>
    public void PrepareCommand(DbCommand command)
    {
        if (command is not ClickHouseCommand c) return;
        if (string.IsNullOrEmpty(c.QueryId)) c.QueryId = NewQueryId();
        // A statement whose rows the user sees: String as bytes, DateTime64(8–9) as ClickHouse's own text (lead review of D5).
        if (command is ClickHouseQueryCommand q) q.ExactResults = true;
        QueryIds.AddOrUpdate(command, c.QueryId);
    }

    /// <summary>The query id Querithm sent the command under (the driver replaces its QueryId with the response's).</summary>
    internal static string? QueryIdOf(DbCommand command) => QueryIds.TryGetValue(command, out var id) ? id : (command as ClickHouseCommand)?.QueryId;

    /// <summary>The command runs again under a new query id (<see cref="ClickHouseQueryCommand"/>): Cancel kills that one.</summary>
    internal static void Track(ClickHouseCommand command)
    {
        if (!string.IsNullOrEmpty(command.QueryId)) QueryIds.AddOrUpdate(command, command.QueryId);
    }

    /// <summary>
    /// The query id each command was sent under, as Querithm chose it: the driver replaces the command's own with what the
    /// response's X-ClickHouse-Query-Id header says, which a proxy may drop (then none at all).
    /// </summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbCommand, string> QueryIds = new();

    internal static string NewQueryId() => "querithm-" + Guid.NewGuid().ToString("N");

    public IReadOnlyList<ColumnShape?>? DescribeColumns(DbDataReader reader) => ClickHouseValues.Describe(reader);
    public ColumnHint GetColumnHint(DbColumn column) => ColumnHint.Default;
    public string? ReadAsString(DbDataReader reader, int ordinal) => ClickHouseValues.Text(reader, ordinal);
    public bool IsPlanResultSet(DbDataReader reader) => false;

    public Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(new Capabilities
    {
        Trace = CapabilityInfo.No("Querithm does not implement tracing for ClickHouse."),
        Debugger = CapabilityInfo.No("ClickHouse has no stored procedures to debug."),
        EstimatedPlan = CapabilityInfo.Yes,
        ActualPlan = CapabilityInfo.No(ClickHousePlans.NoActualPlan),
        CreateOrAlter = false,
        EncryptStrict = false,
        MajorVersion = int.TryParse(((connection as ClickHouseHttpConnection)?.Version ?? "").Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? major : null,
        EngineEdition = "ClickHouse",
        CompletionTier = "tier1+tier2",
        Namespaces = NamespaceModel.Databases,
        Product = Product(connection),
    });

    public async Task<DatabaseInfo[]> ListDatabasesAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM system.databases ORDER BY name";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<DatabaseInfo>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = r.GetString(0);
            list.Add(new DatabaseInfo { Name = name, IsSystem = name is "system" or "INFORMATION_SCHEMA" or "information_schema", State = "ONLINE" });
        }
        return list.OrderBy(d => d.IsSystem).ThenBy(d => d.Name, StringComparer.Ordinal).ToArray();
    }

    public async Task ValidateAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1";
        // A cancel cuts the sockets; the pool must read it as the cancel it is, not as a broken connection.
        try { await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException && ct.IsCancellationRequested) { throw new OperationCanceledException("Cancelled.", ex, ct); }
    }

    /// <summary>How long the server-side KILL QUERY may take before it is given up (the read here has ended already).</summary>
    internal static readonly TimeSpan KillLimit = TimeSpan.FromSeconds(10);

    /// <summary>The commands Cancel already sent a KILL QUERY for.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbCommand, object> Killed = new();
    /// <summary>The commands whose run was told it may still run on the server (once per command: cancel, the timer).</summary>
    internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbCommand, object> Noted = new();

    /// <summary>The KILL QUERY requests Cancel sent and that have not ended yet (tests wait on them).</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> PendingKills = new();

    /// <summary>
    /// Cancel ends the run here at once — the command's request is cancelled and the connection's sockets are cut, so a read
    /// blocked on a server that stopped sending ends with an I/O error — and stops the statement on the server by its query id
    /// (<c>KILL QUERY … ASYNC</c> on a connection of its own, bounded by <see cref="KillLimit"/>), never another statement.
    /// </summary>
    public void Cancel(DbCommand command)
    {
        // While a prepared command runs on its exact twin, Connection is the twin: the sockets to cut are the owner's.
        var connection = (command as ClickHouseQueryCommand)?.Owner ?? command.Connection as ClickHouseHttpConnection;
        var queryId = QueryIds.TryGetValue(command, out var sent) ? sent : (command as ClickHouseCommand)?.QueryId;
        try { command.Cancel(); } catch (ObjectDisposedException) { /* the command ended */ }
        connection?.AbortStreams();
        // Once per command (review: Core calls Cancel twice, and a command without a query id never reaches the kill table).
        if (connection != null && Noted.TryAdd(command, true)) connection.NoteStop();
        if (connection == null || string.IsNullOrEmpty(queryId)) return;
        // Core calls Cancel twice for one user cancel (directly, then through the run's token): one KILL is enough.
        if (!Killed.TryAdd(command, true)) return;
        SendKill(connection, queryId);
    }

    /// <summary><c>KILL QUERY</c> for <paramref name="queryId"/> on a sibling connection, in the background, bounded by <see cref="KillLimit"/>.</summary>
    internal static void SendKill(ClickHouseHttpConnection connection, string queryId)
    {
        ClickHouseHttpConnection sibling;
        try { sibling = connection.Sibling(); }
        catch (ObjectDisposedException) { return; }
        var kill = Task.Run(async () =>
        {
            await using (sibling) return await sibling.KillQueryAsync(queryId, KillLimit).ConfigureAwait(false);
        });
        PendingKills[kill] = 0;
        _ = kill.ContinueWith(t => { _ = t.Exception; PendingKills.TryRemove(t, out _); }, TaskScheduler.Default);
    }

    /// <summary>A statement a cancel stopped: the server's QUERY_WAS_CANCELLED (394), or the request this side ended.</summary>
    public bool IsCancelError(Exception error) =>
        error is ClickHouseServerException { ErrorCode: 394 } || error is OperationCanceledException || error.InnerException is ClickHouseServerException { ErrorCode: 394 };

    sealed class Nop : IDisposable
    {
        public static readonly Nop Instance = new();
        public void Dispose() { }
    }
}

/// <summary>The server's TLS certificate failed the profile's check (<see cref="TlsCertReason"/> says why).</summary>
public sealed class ClickHouseTlsException(TlsCertReason reason, Exception inner)
    : AuthenticationException($"The server's TLS certificate was refused ({reason}).", inner)
{
    public TlsCertReason Reason { get; } = reason;
}
