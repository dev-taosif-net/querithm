using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// Apache Cassandra (Phase D8) over its own protocol client: one pooled connection is one socket to the profile's one node,
/// TLS with the certificate checked by default, one statement or whole batch per request, nothing sent twice. A keyspace is
/// both database and schema. The server has no transactions, no EXPLAIN and no cancel message, so those are refused or said
/// as such; grid edits, import, compare, find usages and the monitor are refused with their reasons (<see cref="CassandraUnavailable"/>).
/// </summary>
public sealed class CassandraProvider : IDbProvider
{
    readonly CassandraMetadata _metadata = new();

    public CassandraProvider() => Scripter = new CassandraScripter(_metadata);

    public Engine Engine => Engine.Cassandra;
    public Dialect Dialect => Dialect.Cql;
    /// <summary>A keyspace is chosen with <c>USE</c> on the same connection.</summary>
    public bool DatabaseScopedConnections => false;
    public IDialectService Language { get; } = new CassandraLanguageService();
    /// <summary>One request each; the first error stops the script (later statements may depend on it).</summary>
    public bool StopOnBatchError => true;
    /// <summary>Close ends our own socket: a read the server never answers ends at once (measured in CassandraFailureTests).</summary>
    public bool CloseAbortsCommand => true;
    public IMetadataProvider Metadata => _metadata;
    public IPlanProvider Plans => CassandraUnavailable.Instance;
    public IObjectScripter Scripter { get; }
    public ITraceProvider? Trace => null;
    public IDebugProvider? Debugger => null;
    public IDataEditDialect DataEdit => CassandraUnavailable.Instance;
    public IImportDialect Import => CassandraUnavailable.Instance;
    public ISchemaCompareDialect? SchemaCompare => null;
    public IDataCompareDialect? DataCompare => null;
    public IReferenceFinder? References => null;
    public IActivityProvider? Activity => null;
    public ITransactionControl Transactions => CassandraUnavailable.Instance;

    public EngineTraits Traits { get; } = new()
    {
        Name = "Cassandra", DefaultDatabase = null, DefaultSchema = null, DefaultPort = CassandraConnections.DefaultPort, DefaultAuth = AuthKind.Password,
        AuthKinds = [AuthKind.Password, AuthKind.None], Locations = [LocationKind.Server],
        // An unquoted name is folded to lower case by the server; "Orders" and orders are two tables.
        NameMatch = StringComparer.Ordinal,
        // Rows are asked for page by page: a result that is not read to its end costs no more than the page in hand.
        ReadsRemainingRows = false,
        // One request each, and the reader comes with its answer: nothing after that leaves a write in doubt.
        AnswerSettlesStatement = true,
        // A run may choose its level (RunOptionRules checks the names) and ask for a trace.
        ConsistencyAndTracing = true,
    };

    public string? FeatureRefusal(Feature feature) => feature switch
    {
        Feature.ChangeDatabase => null,
        Feature.Transactions => CqlRefusals.Transactions,
        Feature.DataEdit => CassandraUnavailable.DataEditReason,
        Feature.Import => CassandraUnavailable.ImportReason,
        Feature.SchemaCompare or Feature.SchemaCompareApply => CassandraUnavailable.SchemaCompareReason,
        Feature.DataCompare or Feature.DataCompareApply => CassandraUnavailable.DataCompareReason,
        Feature.References => CassandraUnavailable.ReferencesReason,
        Feature.Monitor => CassandraUnavailable.MonitorReason,
        _ => "Not available for Cassandra.",
    };

    // ---------------------------------------------------------------- profile

    public string? ValidateProfile(Profile p) => CassandraConnections.Validate(p);
    public ConnectionLifetime LifetimeFor(Profile profile) => ConnectionLifetime.Pooled;
    public (string Host, int Port, string? Refusal) TunnelTarget(Profile p) => CassandraConnections.TunnelTarget(p);
    /// <summary>Only the socket goes to the forward: the certificate is still checked against the server's own name, so nothing is lost.</summary>
    public (Profile Profile, string? Note) RouteThrough(Profile p, string host, int port) => (CassandraConnections.RouteThrough(p, host, port), null);
    public string BuildConnectionString(Profile profile, string? secret, string? database) => CassandraConnections.ConnectionString(profile, secret, database);
    public ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis) =>
        CassandraConnections.ParseConnectionString(connectionString, basis with { Engine = Engine.Cassandra });
    public ConnectionStringAffinity ConnectionStringAffinity(IReadOnlyDictionary<string, string> keywords) => CassandraConnections.Affinity(keywords);

    // ---------------------------------------------------------------- connection

    public async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        var c = CassandraConnections.Create(profile, secret, database);
        try
        {
            await c.OpenAsync(ct).ConfigureAwait(false);
            return c;
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct) => connection.ChangeDatabaseAsync(database, ct);
    /// <summary>What the server last confirmed, also after the connection closed (D5): the tab's next connection opens there.</summary>
    public string? CurrentDatabase(DbConnection connection) => string.IsNullOrEmpty(connection.Database) ? null : connection.Database;
    /// <summary>Nothing but the keyspace, which Core follows as the database: consistency, paging and tracing go with each request.</summary>
    public SessionTrace LeavesOnSession(string text) => SessionTrace.None;
    public Task ValidateAsync(DbConnection connection, CancellationToken ct) => ((CassandraConnection)connection).ValidateAsync(ct);
    /// <summary>The server names no session that a statement could be found by.</summary>
    public Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<int?>(null);

    public ProductInfo Product(DbConnection connection) =>
        connection is CassandraConnection c ? new() { Name = c.Product.Name, Version = c.Product.Version } : new() { Name = CassandraProduct.Cassandra };
    public string ServerVersion(DbConnection connection) => Product(connection) is var p ? $"{p.Name} {p.Version}".TrimEnd() : "";

    public Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(new Capabilities
    {
        Trace = CapabilityInfo.No("Querithm has no server-wide trace for Cassandra. Turn on Tracing in Messages to see what a query of yours did."),
        Debugger = CapabilityInfo.No("Cassandra has no stored procedures to debug."),
        EstimatedPlan = CapabilityInfo.No(CassandraUnavailable.PlanReason),
        ActualPlan = CapabilityInfo.No(CassandraUnavailable.PlanReason),
        CreateOrAlter = false,
        EncryptStrict = false,
        MajorVersion = (connection as CassandraConnection)?.Product.Number?.Major,
        EngineEdition = Product(connection).Name,
        CompletionTier = "tier1+tier2",
        Namespaces = NamespaceModel.Databases,
        Product = Product(connection),
    });

    public Task<DatabaseInfo[]> ListDatabasesAsync(DbConnection connection, CancellationToken ct) => _metadata.KeyspacesAsync((CassandraConnection)connection, ct);

    // ---------------------------------------------------------------- a run

    public (string? Before, string? After) SessionOptionsSql(ExecuteOptions options) => (null, null);

    /// <summary>The value travels as the text the user typed; the client converts it to the marker's type, which only the server knows.</summary>
    public void AddParameter(DbCommand command, QueryParameter parameter)
    {
        var p = command.CreateParameter();
        p.ParameterName = parameter.Name;
        p.Value = parameter.IsNull ? null : parameter.Value;
        command.Parameters.Add(p);
    }

    /// <summary>
    /// What the client cannot know, since it reads no CQL: the row limit, whether the text writes, and how its pages and markers go;
    /// and what this run asked for. Set on the command, never on the pooled connection. No level: the profile's, which the command has.
    /// </summary>
    public void PrepareCommand(DbCommand command, ExecuteOptions options, int maxRows)
    {
        if (command is not CassandraCommand c) return;
        // An aggregate a user made is known from the last read of the catalog; no request is sent for it.
        var request = CqlRequest.Read(c.CommandText, (keyspace, name) => _metadata.IsAggregate(c.Connection!, keyspace, name));
        c.MaxRows = maxRows;
        c.Writes = request.Writes;
        c.Batch = request.Batch;
        c.AggregateOf = request.Aggregate;
        c.HasQuestionMarks = request.HasQuestionMarks;
        c.HasMarkers = request.HasMarkers;
        if (CqlConsistencies.Parse(options.Consistency) is { } level) c.Consistency = level;
        c.SerialConsistency = CqlConsistencies.Parse(options.SerialConsistency);
        c.Tracing = options.Tracing == true;
        c.HoldsSecret = c.Tracing && CassandraLanguageService.MayCarrySecret(c.CommandText, c.Parameters.Cast<DbParameter>().Select(p => p.Value as string));
    }

    /// <summary>The server's warnings and what a stopped request may still do. A product no fixture proves says so once per connection.</summary>
    public IDisposable SubscribeMessages(DbConnection connection, Action<ProviderMessage> onMessage)
    {
        if (connection is not CassandraConnection c) return Nop.Instance;
        if (c.TakeNotice() is { } notice) onMessage(new ProviderMessage(Severity.Info, notice));
        return c.Listen(onMessage);
    }

    /// <summary>What the server traced of the run (<see cref="CassandraTraces"/>): nothing unless the run asked for it.</summary>
    public Task<IReadOnlyList<ProviderMessage>> AfterRunMessagesAsync(DbConnection connection, CancellationToken ct) =>
        connection is CassandraConnection c ? c.Traces.ReadAsync(ct) : Task.FromResult<IReadOnlyList<ProviderMessage>>([]);

    public void Cancel(DbCommand command) => command.Cancel();
    public bool IsCancelError(Exception error) => CassandraErrors.IsCancel(error);
    public bool OutcomeUnknown(Exception ex) => CassandraErrors.OutcomeUnknown(ex);
    public bool OutcomeKnown(Exception ex) => CassandraErrors.OutcomeKnown(ex);
    /// <summary>Its client sees whether a byte came back, and says the same itself (<see cref="CassandraTls.NoAnswerThroughTunnel"/>).</summary>
    public bool ServerAnswered(Exception ex) => true;
    public void RunsThroughTunnel(DbConnection connection, Func<bool> tunnelAlive) => ((CassandraConnection)connection).TunnelAlive = tunnelAlive;
    public IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null) => CassandraErrors.Translate(ex);
    public TlsCertError? ClassifyTlsCertificateError(Exception ex, Profile profile) => CassandraErrors.CertificateError(ex, profile, Engine.Cassandra);

    // ---------------------------------------------------------------- results

    /// <summary>None until grid edits exist: nothing asks for a row's own table.</summary>
    public TracedOrigins ResultOrigins(IReadOnlyList<DbColumn> columns, string batchText, int resultInBatch, SchemaSnapshot? snapshot, string? scope) => TracedOrigins.None;
    public IReadOnlyList<DbColumn> ColumnSchema(DbDataReader reader) => reader is CassandraDataReader r ? r.Schema : reader.GetColumnSchema();
    public IReadOnlyList<ColumnShape?>? DescribeColumns(DbDataReader reader) => (reader as CassandraDataReader)?.Shapes();
    public ColumnHint GetColumnHint(DbColumn column) => ColumnHint.Default; // DescribeColumns answers for every column
    public string? ReadAsString(DbDataReader reader, int ordinal) => ((CassandraDataReader)reader).Text(ordinal);
    public bool IsPlanResultSet(DbDataReader reader) => false;

    sealed class Nop : IDisposable
    {
        public static readonly Nop Instance = new();
        public void Dispose() { }
    }
}
