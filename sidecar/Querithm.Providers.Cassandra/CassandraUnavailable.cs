using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// What Cassandra or this version of Querithm does not have (Phase D8), each with its reason: query plans, grid edits, import
/// and transactions. <see cref="CassandraProvider.FeatureRefusal"/> refuses the features before any of these is reached; a
/// call that gets here anyway throws the same reason.
/// </summary>
internal sealed class CassandraUnavailable : IPlanProvider, IDataEditDialect, IImportDialect, ITransactionControl
{
    public static readonly CassandraUnavailable Instance = new();

    /// <summary>The webview says the same words before anything is sent (<c>NO_PLANS</c> in <c>src/app/runRefusal.ts</c>); a test on each side holds the text.</summary>
    public const string PlanReason = "Cassandra has no EXPLAIN, so there is no query plan to show. Turn on Tracing in Messages to see what a query did.";
    public const string DataEditReason =
        "Grid edits are not available for Cassandra yet: UPDATE and INSERT create a row when none exists, the server does not say how many rows changed, and a failed set of edits cannot be undone.";
    public const string ImportReason =
        "Import into Cassandra is not available yet: rows with an existing key are overwritten without a warning, and a failed import cannot be undone.";
    public const string SchemaCompareReason = "Schema compare is not available for Cassandra yet.";
    public const string DataCompareReason =
        "Data compare is not available for Cassandra yet: rows are stored in token order, so two tables cannot be read side by side in key order.";
    public const string ReferencesReason =
        "Find usages and rename are not available for Cassandra yet. Cassandra itself can rename only primary key columns and the fields of a type.";
    public const string MonitorReason = "The activity monitor is not available for Cassandra yet: each node reports only its own activity.";

    static NotSupportedException Refused(string reason) => new(reason);
    static Task<T> RefusedTask<T>(string reason) => Task.FromException<T>(Refused(reason));

    // ---- plans: Core asks Refusal before anything runs ----
    public string? Refusal(string sql, PlanMode mode) => PlanReason;
    public Task<PlanResult> GetPlanAsync(DbConnection connection, string sql, PlanMode mode, CancellationToken ct) => RefusedTask<PlanResult>(PlanReason);
    public PlanTree Parse(string raw) => throw Refused(PlanReason);

    // ---- grid edit (Feature.DataEdit refused) ----
    public string Quote(string identifier) => throw Refused(DataEditReason);
    public string Placeholder(int index) => throw Refused(DataEditReason);
    public string TypedPlaceholder(int index, string? columnType) => throw Refused(DataEditReason);
    public void AddValue(DbCommand command, int index, string? columnType, GridValue value) => throw Refused(DataEditReason);
    public (string? Kind, string? Column) Token(SnapObject table) => (null, null);
    public string TokenText(string alias, string column) => throw Refused(DataEditReason);
    public string TokenMatch(string alias, string column, string valueExpr) => throw Refused(DataEditReason);
    public string? TokenType => null;
    public string NullSafeEquals(string left, string right) => throw Refused(DataEditReason);
    public string ValueText(string expr, string? columnType) => throw Refused(DataEditReason);
    public string? LockReason(SnapColumn column) => DataEditReason;
    public bool Comparable(string? columnType) => false;
    public bool ExactKey(string? columnType) => false;
    public Task<long> ExecuteCountedAsync(DbCommand command, CancellationToken ct) => RefusedTask<long>(DataEditReason);
    public string InsertReturningKey(string table, IReadOnlyList<(string Column, string ValueExpr)> columns, IReadOnlyList<(string Column, string? Type, bool Generated)> key) =>
        throw Refused(DataEditReason);
    public string PreviewLiteral(string? columnType, GridValue value) => throw Refused(DataEditReason);
    public string PreviewTerminator => ";";
    public string? ConcurrencyNote(string? tokenKind) => null;

    // ---- import (Feature.Import refused) ----
    public string TypeFor(ImportColumnProfile column) => throw Refused(ImportReason);
    public ImportFit Check(ImportColumnProfile column, SnapColumn target) => throw Refused(ImportReason);
    public bool NullUsesDefault => false;
    public bool BlankIsNull(string? type) => throw Refused(ImportReason);
    public string CreateTable(string schema, string table, IReadOnlyList<(string Name, string Type, bool NotNull)> columns, IReadOnlyList<string> primaryKey) => throw Refused(ImportReason);
    public string AlterColumnType(string schema, string table, SnapColumn column, string newType) => throw Refused(ImportReason);
    public string AddColumn(string schema, string table, string column, string type) => throw Refused(ImportReason);
    public IBulkLoader? Loader => null;

    // ---- transactions (Feature.Transactions refused) ----
    /// <summary>Every statement, and every batch, takes effect when it runs.</summary>
    public TransactionTraits Traits { get; } = new()
    {
        AutocommitDefault = true, DdlCommitsImplicitly = true, Savepoints = false, ReleaseSavepoint = false, ReadOnlyTransactions = false,
        FailedStatementAbortsTransaction = false, UserStatements = ["BEGIN", "COMMIT", "ROLLBACK"],
    };
    public Task BeginAsync(DbConnection connection, CancellationToken ct) => Task.FromException(Refused(CqlRefusals.Transactions));
    public Task<bool> BeginReadOnlyAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(false);
    public Task CommitAsync(DbConnection connection, CancellationToken ct) => Task.FromException(Refused(CqlRefusals.Transactions));
    public Task RollbackAsync(DbConnection connection, CancellationToken ct) => Task.FromException(Refused(CqlRefusals.Transactions));
    public Task SavepointAsync(DbConnection connection, string name, CancellationToken ct) => Task.FromException(Refused(CqlRefusals.Transactions));
    public Task RollbackToSavepointAsync(DbConnection connection, string name, CancellationToken ct) => Task.FromException(Refused(CqlRefusals.Transactions));
    public Task ReleaseSavepointAsync(DbConnection connection, string name, CancellationToken ct) => Task.FromException(Refused(CqlRefusals.Transactions));
    /// <summary>Never open: anything else would make the pool drop the connection.</summary>
    public Task<TxState> StateAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(TxState.None);
}
