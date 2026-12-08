using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// Grid edits on CockroachDB (Phase D6): PostgreSQL's text parameters cast to the catalog type, keys from the table's
/// primary key, and INSERT … RETURNING for the new row's key. CockroachDB has no <c>xmin</c>; the row version is its
/// hidden <c>crdb_internal_mvcc_timestamp</c> column (DECIMAL, the HLC time of the row's last write; measured v26.2.13):
/// read as text with the row, matched exactly as DECIMAL in the UPDATE / DELETE, so a row written by someone else since
/// it was read matches nothing and is reported as a conflict. A row the user's own open transaction wrote reads that
/// transaction's write time, which the same transaction matches. A write that fails with 40001 is rolled back with the
/// patch and never sent again (Core's all-or-nothing apply; the error carries <see cref="CockroachDbErrors.RetryExplanation"/>).
/// </summary>
public sealed class CockroachDbDataEdit : IDataEditDialect
{
    public const string TokenColumnName = "crdb_internal_mvcc_timestamp";

    readonly PostgresDataEdit _pg = new();
    readonly bool _validate;

    /// <param name="validateInput">
    /// Check common types (numbers, booleans, dates, UUIDs, lengths) before sending, as PostgreSQL's COPY loader does, so a
    /// bad value is a <see cref="FormatException"/> for its row (an import rejects the row) rather than a server error that
    /// fails the whole multi-row INSERT.
    /// </param>
    public CockroachDbDataEdit(bool validateInput = false) => _validate = validateInput;

    public string Quote(string identifier) => _pg.Quote(identifier);
    public string Placeholder(int index) => _pg.Placeholder(index);
    public string TypedPlaceholder(int index, string? columnType) => _pg.TypedPlaceholder(index, columnType);
    public void AddValue(DbCommand command, int index, string? columnType, GridValue value)
    {
        if (_validate && !value.IsNull && value.Text is { } text && PostgresImport.Validate(columnType, text) is { } why) throw new FormatException(why);
        _pg.AddValue(command, index, columnType, value);
    }

    public (string? Kind, string? Column) Token(SnapObject table) => ("mvcc", TokenColumnName);

    static string Prefix(string alias) => alias.Length > 0 ? alias + "." : "";

    public string TokenText(string alias, string column) => $"{Prefix(alias)}{TokenColumnName}::STRING";

    public string TokenMatch(string alias, string column, string valueExpr) => $"{Prefix(alias)}{TokenColumnName} = {valueExpr}::DECIMAL";

    public string? TokenType => null;

    public string NullSafeEquals(string left, string right) => _pg.NullSafeEquals(left, right);
    public string ValueText(string expr, string? columnType) => _pg.ValueText(expr, columnType);
    public string? LockReason(SnapColumn column) => _pg.LockReason(column);

    /// <summary>PostgreSQL's list plus CockroachDB's spatial and vector types, whose text form does not round-trip exactly.</summary>
    static readonly HashSet<string> NotComparable = ["geometry", "geography", "box2d", "vector", "tsvector", "tsquery"];

    public bool Comparable(string? columnType) => _pg.Comparable(columnType) && !NotComparable.Contains(PostgresDataEdit.BaseName(columnType));

    public bool ExactKey(string? columnType) => _pg.ExactKey(columnType) && !NotComparable.Contains(PostgresDataEdit.BaseName(columnType));

    public Task<long> ExecuteCountedAsync(DbCommand command, CancellationToken ct) => _pg.ExecuteCountedAsync(command, ct);

    public string InsertReturningKey(string table, IReadOnlyList<(string Column, string ValueExpr)> columns, IReadOnlyList<(string Column, string? Type, bool Generated)> key) =>
        _pg.InsertReturningKey(table, columns, key);

    public string PreviewLiteral(string? columnType, GridValue value) => _pg.PreviewLiteral(columnType, value);
    public string PreviewTerminator => _pg.PreviewTerminator;

    public string? ConcurrencyNote(string? tokenKind) =>
        "Rows are matched on their key and the time CockroachDB last wrote them (crdb_internal_mvcc_timestamp): a row someone else changed since it was read is reported as a conflict, not overwritten. If CockroachDB stops the changes to keep transactions apart (40001), nothing is written and Querithm does not send them again: apply them again.";
}
