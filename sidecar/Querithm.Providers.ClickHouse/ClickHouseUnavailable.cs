using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// Grid edits, import and transactions for ClickHouse (Phase D5): unavailable, each with the reason, refused in the sidecar
/// (<see cref="ClickHouseProvider.FeatureRefusal"/> refuses the features before any of these is reached; a call that gets here
/// anyway throws the same reason).
/// </summary>
internal sealed class ClickHouseUnavailable : IDataEditDialect, IImportDialect, ITransactionControl
{
    public static readonly ClickHouseUnavailable Instance = new();

    /// <summary>
    /// No row key: a MergeTree table's ORDER BY / PRIMARY KEY orders and indexes rows but never makes one unique (two rows may
    /// share every key column), and ClickHouse has no row address. An UPDATE or DELETE by the shown values could change other
    /// rows, and it runs as a mutation no transaction can undo.
    /// </summary>
    public const string DataEditReason =
        "Grid edits are not available for ClickHouse: a table's sorting key (ORDER BY / PRIMARY KEY) does not make a row unique, so Querithm cannot be sure an edit changes only the row you see, and ClickHouse has no transaction to undo it. Use ALTER TABLE … UPDATE / DELETE or INSERT in a query instead.";

    /// <summary>
    /// Measured on the fixture (<c>ClickHouseImportRefusalIntegrationTests</c>): an INSERT that fails part-way leaves the blocks it
    /// already wrote, and when the connection drops the client cannot learn how many — a retry would duplicate them.
    /// </summary>
    public const string ImportReason =
        "Import into ClickHouse is not available yet: ClickHouse stores an INSERT block by block with no transaction, so when an import fails or the connection drops part-way, some rows may already be stored and Querithm cannot tell how many (retrying would duplicate them). Use INSERT … SELECT from a table function (file, url, s3) on the server instead.";

    public const string TransactionsReason =
        "Transactions are not available for ClickHouse in Querithm: the HTTP interface keeps no session to hold one, and the server's transactions are experimental. Each statement takes effect when it runs.";

    static NotSupportedException Refused(string reason) => new(reason);
    static Task<T> RefusedTask<T>(string reason) => Task.FromException<T>(Refused(reason));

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
    /// <summary>Every statement commits when it runs (measured: BEGIN TRANSACTION answers NOT_IMPLEMENTED on the fixture).</summary>
    public TransactionTraits Traits { get; } = new()
    {
        AutocommitDefault = true, DdlCommitsImplicitly = true, Savepoints = false, ReleaseSavepoint = false, ReadOnlyTransactions = false,
        FailedStatementAbortsTransaction = false, UserStatements = ["BEGIN", "COMMIT", "ROLLBACK"],
    };
    public Task BeginAsync(DbConnection connection, CancellationToken ct) => Task.FromException(Refused(TransactionsReason));
    public Task<bool> BeginReadOnlyAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(false);
    public Task CommitAsync(DbConnection connection, CancellationToken ct) => Task.FromException(Refused(TransactionsReason));
    public Task RollbackAsync(DbConnection connection, CancellationToken ct) => Task.FromException(Refused(TransactionsReason));
    public Task SavepointAsync(DbConnection connection, string name, CancellationToken ct) => Task.FromException(Refused(TransactionsReason));
    public Task RollbackToSavepointAsync(DbConnection connection, string name, CancellationToken ct) => Task.FromException(Refused(TransactionsReason));
    public Task ReleaseSavepointAsync(DbConnection connection, string name, CancellationToken ct) => Task.FromException(Refused(TransactionsReason));
    public Task<TxState> StateAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(TxState.None);
}
