using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// Importing files into CockroachDB (Phase D6): PostgreSQL's types for new tables, compatibility check and DDL, with rows
/// loaded by PostgreSQL's COPY … FROM STDIN (CSV) loader under CockroachDB's transaction control. Profiled on the #23 CSV
/// (100k × 10, one transaction, v26.2.13): multi-row INSERTs took 131 s (500 statements of 2,000 parameters, 81.5 ms each
/// on the server, 19.5 ms of it planning), COPY 3.7 s, against an INSERT … SELECT of the same rows inside the server of
/// 3.9–4.8 s (the node's own floor). The import itself runs no DDL: a new
/// table is created first by the wizard's own guarded statement, which commits on CockroachDB (<c>autocommit_before_ddl</c>),
/// so it stays if the load then fails (the wizard says so). In one transaction the COPY runs between BEGIN and COMMIT:
/// all rows or none; in batches mode each batch is a COPY that commits on its own. A value a common type cannot take rejects
/// its row before it is sent (the COPY loader checks common types), so one bad cell never fails the whole COPY. A 40001
/// ends the import with nothing of the open transaction kept and is never sent again; a 40003 is reported as an unknown
/// outcome (<see cref="CockroachDbProvider.OutcomeUnknown"/>). An aborted COPY (Cancel, a reject limit, an error) inside
/// a transaction is ended normally and rolled back, or taken back to the service's savepoint (the user's transaction stays);
/// in batches mode it is a CopyFail, which CockroachDB does not answer mid-stream. Either end is waited for at most
/// <see cref="AbortAnswerLimit"/>, then the connection is broken: the server rolls back and the import's undo abandons it.
/// Batches are atomic per COPY while <c>copy_from_atomic_enabled</c> is on (CockroachDB's default).
/// </summary>
public sealed class CockroachDbImport : IImportDialect
{
    readonly PostgresImport _pg = new();

    public string TypeFor(ImportColumnProfile column) => _pg.TypeFor(column);
    public ImportFit Check(ImportColumnProfile column, SnapColumn target) => _pg.Check(column, target);
    public bool NullUsesDefault => _pg.NullUsesDefault;
    public bool BlankIsNull(string? type) => _pg.BlankIsNull(type);
    public string CreateTable(string schema, string table, IReadOnlyList<(string Name, string Type, bool NotNull)> columns, IReadOnlyList<string> primaryKey) =>
        _pg.CreateTable(schema, table, columns, primaryKey);
    public string AlterColumnType(string schema, string table, SnapColumn column, string newType) => _pg.AlterColumnType(schema, table, column, newType);
    public string AddColumn(string schema, string table, string column, string type) => _pg.AddColumn(schema, table, column, type);

    /// <summary>How long an aborted COPY waits for CockroachDB's answer to CopyFail before its connection is broken.</summary>
    internal static readonly TimeSpan AbortAnswerLimit = TimeSpan.FromSeconds(5);

    public IBulkLoader? Loader { get; } = new PostgresBulkLoader(CockroachDbTransactions.Instance, AbortAnswerLimit);
}
