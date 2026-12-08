using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// Importing files into CockroachDB (Phase D6): PostgreSQL's types for new tables, compatibility check and DDL, with rows
/// loaded by multi-row INSERTs (<see cref="BatchInsertLoader"/>) rather than COPY. The import itself runs no DDL: a new
/// table is created first by the wizard's own guarded statement, which commits on CockroachDB (<c>autocommit_before_ddl</c>),
/// so it stays if the load then fails (the wizard says so). In one transaction the INSERTs run between BEGIN and COMMIT:
/// all rows or none; in batches mode each INSERT commits on its own. A value a common type cannot take rejects its row
/// before anything is sent (as PostgreSQL's COPY loader checks), so one bad cell never fails the whole statement. A 40001
/// ends the import with nothing of the open transaction kept and is never sent again; a 40003 is reported as an unknown
/// outcome (<see cref="CockroachDbProvider.OutcomeUnknown"/>).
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

    public IBulkLoader? Loader { get; } = new BatchInsertLoader(new CockroachDbDataEdit(validateInput: true), CockroachDbTransactions.Instance);
}
