using System.Data.Common;

namespace Querithm.Contract.Providers;

// Schema compare: an engine-neutral model each provider reads from its catalog, normalisation on the
// dialect's own tokens (never regex, §15 rule 6), and the DDL each migration step needs.

public sealed record ModelColumn
{
    public required string Name { get; init; }
    /// <summary>Display type as the engine prints it (nvarchar(50), numeric(10,2), [dbo].[Phone]).</summary>
    public required string Type { get; init; }
    public bool Nullable { get; init; }
    public string? Default { get; init; }
    /// <summary>SQL Server default constraint name (null on PostgreSQL).</summary>
    public string? DefaultName { get; init; }
    /// <summary>The server generated <see cref="DefaultName"/>: a new default is created without a name.</summary>
    public bool DefaultSystemNamed { get; init; }
    /// <summary>Computed / generated expression.</summary>
    public string? Computed { get; init; }
    public bool Persisted { get; init; }
    /// <summary>Columns a computed expression reads: altering one of them needs this column dropped and re-added.</summary>
    public string[]? Uses { get; init; }
    /// <summary>SQL Server "seed,increment"; PostgreSQL "always" or "by default".</summary>
    public string? Identity { get; init; }
    /// <summary>Only when it differs from the database (SQL Server) or type (PostgreSQL) default.</summary>
    public string? Collation { get; init; }
    /// <summary>
    /// CockroachDB: a user's NOT VISIBLE column (left out of SELECT *); CockroachDB's own hidden columns (rowid, hash-shard
    /// and expression-index columns) are not in the model. False everywhere else, and in files saved before it.
    /// </summary>
    public bool Hidden { get; init; }
}

public sealed record ModelKey
{
    public required string Name { get; init; }
    public bool SystemNamed { get; init; }
    public required string[] Columns { get; init; }
    public bool[]? Descending { get; init; }
    /// <summary>SQL Server CLUSTERED / NONCLUSTERED.</summary>
    public string? Kind { get; init; }
    /// <summary>CockroachDB: USING HASH. Not compared; a computed column of the key's own depends on its columns.</summary>
    public bool HashSharded { get; init; }
}

public sealed record ModelCheck
{
    public required string Name { get; init; }
    public bool SystemNamed { get; init; }
    /// <summary>SQL Server: the expression; PostgreSQL: pg_get_constraintdef (CHECK (…) [NOT VALID]).</summary>
    public required string Expression { get; init; }
    /// <summary>Columns the expression reads (best effort), for dependency ordering.</summary>
    public string[]? Columns { get; init; }
}

public sealed record ModelIndex
{
    public required string Name { get; init; }
    public bool Unique { get; init; }
    public required string[] Columns { get; init; }
    public bool[]? Descending { get; init; }
    public string[]? Include { get; init; }
    public string? Filter { get; init; }
    /// <summary>SQL Server CLUSTERED / NONCLUSTERED; PostgreSQL access method.</summary>
    public string? Kind { get; init; }
    /// <summary>PostgreSQL pg_get_indexdef (used as the DDL and, without the name, as the shape).</summary>
    public string? Definition { get; init; }
}

public sealed record ModelFk
{
    public required string Name { get; init; }
    public bool SystemNamed { get; init; }
    public required string[] Columns { get; init; }
    public required string RefSchema { get; init; }
    public required string RefTable { get; init; }
    public required string[] RefColumns { get; init; }
    /// <summary>NO ACTION, CASCADE, SET NULL, SET DEFAULT, RESTRICT.</summary>
    public string OnDelete { get; init; } = "NO ACTION";
    public string OnUpdate { get; init; } = "NO ACTION";
    public bool Deferrable { get; init; }
}

public sealed record ModelTable
{
    public required string Schema { get; init; }
    public required string Name { get; init; }
    public required ModelColumn[] Columns { get; init; }
    public ModelKey? PrimaryKey { get; init; }
    public ModelKey[] Uniques { get; init; } = [];
    public ModelCheck[] Checks { get; init; } = [];
    public ModelIndex[] Indexes { get; init; } = [];
    public ModelFk[] Fks { get; init; } = [];
    /// <summary>
    /// Phase D1 (SQLite): the CREATE TABLE as the engine stores it. Its keys, checks, foreign keys and options live only
    /// there, so two tables also compare on it (without the name, on tokens), and a rebuild creates the table from it.
    /// Null on the server engines.
    /// </summary>
    public string? Definition { get; init; }
    /// <summary>
    /// Phase D7: the table options the dialect compares, in its own canonical text (TiDB: collation, SHARD_ROW_ID_BITS,
    /// placement policy); null where it compares none. Older saved models have none.
    /// </summary>
    public string? Options { get; init; }
}

/// <summary>Package and PackageBody (Phase D4 S11, Oracle): a rename rewrites a package that uses the target; schema compare does not model them.</summary>
public enum ModuleKind { View, MaterializedView, Function, Procedure, Trigger, Package, PackageBody }

public sealed record ModelRef(string Schema, string Name);

public sealed record ModelModule
{
    public required string Schema { get; init; }
    public required string Name { get; init; }
    public ModuleKind Kind { get; init; }
    /// <summary>PostgreSQL identity arguments of a routine (overloads are separate objects).</summary>
    public string? Signature { get; init; }
    /// <summary>PostgreSQL routine result type: CREATE OR REPLACE cannot change it.</summary>
    public string? Returns { get; init; }
    /// <summary>Null when the server does not reveal it (WITH ENCRYPTION).</summary>
    public string? Definition { get; init; }
    public bool SchemaBound { get; init; }
    /// <summary>The table of a trigger.</summary>
    public string? Table { get; init; }
    /// <summary>View output columns "name type" (PostgreSQL: CREATE OR REPLACE VIEW may only append columns).</summary>
    public string[]? Columns { get; init; }
    /// <summary>Objects the module uses, from the server's dependency catalog.</summary>
    public ModelRef[] References { get; init; } = [];
}

public sealed record ModelSequence
{
    public required string Schema { get; init; }
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required string Start { get; init; }
    public required string Increment { get; init; }
    public string? Min { get; init; }
    public string? Max { get; init; }
    public bool Cycle { get; init; }
}

public sealed record ModelType
{
    public required string Schema { get; init; }
    public required string Name { get; init; }
    /// <summary>alias (SQL Server), enum or domain (PostgreSQL).</summary>
    public required string Kind { get; init; }
    /// <summary>Enum labels in order.</summary>
    public string[]? Values { get; init; }
    /// <summary>The rest of the definition (alias/domain base type, NULL-ability, default, checks), engine syntax.</summary>
    public string? Definition { get; init; }
}

public sealed record SchemaModel
{
    public const int CurrentFormat = 1;
    public int Format { get; init; } = CurrentFormat;
    public Engine Engine { get; init; }
    public string? ServerVersion { get; init; }
    public int MajorVersion { get; init; }
    public required string Database { get; init; }
    public long CapturedAt { get; init; }
    public required string[] Schemas { get; init; }
    public string[] Extensions { get; init; } = [];
    public required ModelTable[] Tables { get; init; }
    public required ModelModule[] Modules { get; init; }
    public ModelSequence[] Sequences { get; init; } = [];
    public ModelType[] Types { get; init; } = [];
    /// <summary>What this reader does not compare, with the count ("2 table types are not compared").</summary>
    public string[] NotCompared { get; init; } = [];
}

public enum MigrationPhase
{
    /// <summary>Statements that must commit before the script's transaction uses them (PostgreSQL enum values).</summary>
    BeforeTransaction = 0,
    /// <summary>1. FKs and triggers that are removed or touch altered columns.</summary>
    DropFks = 1,
    /// <summary>2. Removed modules, and dependents of altered columns (dependents first).</summary>
    DropModules = 2,
    /// <summary>3. Schemas, extensions, types, sequences.</summary>
    Prerequisites = 3,
    /// <summary>4. CREATE / ALTER / DROP TABLE.</summary>
    Tables = 4,
    /// <summary>5. Primary keys, unique keys, checks, indexes.</summary>
    Keys = 5,
    /// <summary>6. Foreign keys.</summary>
    Fks = 6,
    /// <summary>7. Views, routines, triggers in dependency order.</summary>
    Modules = 7,
}

public sealed record MigrationStep(MigrationPhase Phase, string Sql, string Comment);

/// <summary>
/// What a piece of text from a saved schema file stands for (it is checked before it goes into a script): a column or
/// sequence type, an expression (default, computed), a check, an index filter, a type's definition (SQL Server: what
/// follows CREATE TYPE name), a routine's argument list (PostgreSQL), an index or key kind (SQL Server: CLUSTERED …), a
/// module's script as the migration holds it, or a CREATE INDEX statement as the migration holds it.
/// </summary>
public enum ExpressionPart { Type, Expression, Check, Filter, TypeDefinition, Signature, Kind, Module, Index }

/// <summary>
/// The statements a rename script is made of (refactor.previewRename): the rename itself, the modules that are rewritten,
/// and the wrapper. Part of every <see cref="ISchemaCompareDialect"/>; on its own where an engine has no schema compare.
/// </summary>
public interface IRenameScripts
{
    /// <summary>DDL is transactional (both engines today; MySQL commits implicitly).</summary>
    bool TransactionalDdl { get; }

    /// <summary>Module text without whitespace, comments and the CREATE / CREATE OR ALTER / OR REPLACE / ALTER header.</summary>
    string NormalizeBody(string definition);

    string RenameColumn(ModelTable t, string from, string to);

    /// <summary>CREATE OR ALTER / CREATE OR REPLACE where the target version supports it, else CREATE (after a drop).</summary>
    string CreateModule(ModelModule m, int targetMajor);
    /// <summary>The module must be dropped before <see cref="CreateModule"/> (no OR REPLACE for it, or the change needs it).</summary>
    bool NeedsDropBeforeCreate(ModelModule? existing, ModelModule wanted, int targetMajor);
    string DropModule(ModelModule m);

    /// <summary>
    /// Whether a routine's text is all of it, so a script may create the routine again from it. DuckDB: not where a macro's
    /// parameter defaults could not be read; such a macro is left out of the script, with a warning.
    /// </summary>
    bool IsWhole(string definition) => true;
    /// <summary>What to check about a routine that is created again from its text, or null. DuckDB: a macro whose parameters have defaults.</summary>
    string? CreateAgainNote(string definition) => null;

    /// <summary>Renames a table, view, routine, type or sequence; <see cref="NotSupportedException"/> with the reason where the engine cannot.</summary>
    string RenameObject(RefKind kind, string schema, string name, string newName);

    /// <summary>
    /// <see cref="RenameObject(RefKind, string, string, string)"/> for the snapshot's object with its explorer note
    /// (<c>SnapObject.Note</c>: "materialized view", …), for an engine whose statement depends on it (CockroachDB:
    /// ALTER MATERIALIZED VIEW, OPEN-ITEMS 2026-12-09). Default: the note is not needed.
    /// </summary>
    string RenameObject(RefKind kind, string schema, string name, string newName, string? note) => RenameObject(kind, schema, name, newName);

    /// <summary>The finished script: one transaction with the engine's guards; BeforeTransaction steps ahead of it.</summary>
    string Wrap(IReadOnlyList<MigrationStep> steps, string header);
}

/// <summary>A provider's schema-compare support. Null on <see cref="IDbProvider.SchemaCompare"/> degrades with a reason.</summary>
public interface ISchemaCompareDialect : IRenameScripts
{
    /// <summary>Whole-database model (all user schemas); Core filters to one schema when asked.</summary>
    Task<SchemaModel> ReadModelAsync(DbConnection connection, CancellationToken ct);

    /// <summary>How the engine compares unquoted names (SQL Server: case-insensitive; PostgreSQL: exact).</summary>
    StringComparer Names { get; }

    /// <summary>How the engine compares column names, where that is not as it compares the others (MySQL: never by case).</summary>
    StringComparer ColumnNames => Names;

    /// <summary>
    /// Phase D2: a database is one schema (MySQL / MariaDB), so two models of different databases compare object by object
    /// across their single schemas without the user naming them. False elsewhere: a model there holds many schemas.
    /// </summary>
    bool DatabaseIsSchema => false;

    /// <summary>Token text without whitespace or comments, keywords and plain names case-folded, redundant outer parentheses removed: ((0)) = (0).</summary>
    string NormalizeExpression(string expression);

    /// <summary>
    /// The exact text after the CREATE / CREATE OR ALTER / OR REPLACE / ALTER header: SQL Server stores the header as it
    /// was typed, so a module created by a migration differs from its source only there.
    /// </summary>
    string WithoutHeader(string definition);

    /// <summary>Rewrites qualified references <c>from.x</c> to <c>to.x</c> on the token stream (schema-to-schema compares).</summary>
    string RenameSchema(string sql, string from, string to);

    // ---------------------------------------------------------------- DDL (names are quoted by the dialect)

    string CreateSchema(string schema);
    string DropSchema(string schema);
    string CreateExtension(string name);
    string DropExtension(string name);
    string CreateType(ModelType type);
    string DropType(ModelType type);
    /// <summary>Adds an enum value (PostgreSQL); runs before the transaction, since a value added in one cannot be used in it.</summary>
    string? AddEnumValue(ModelType type, string value, string? after);
    string CreateSequence(ModelSequence s);
    string AlterSequence(ModelSequence from, ModelSequence to);
    string DropSequence(ModelSequence s);

    /// <summary>CREATE TABLE with columns, defaults, primary and unique keys and checks; no indexes or FKs.</summary>
    string CreateTable(ModelTable t);
    string DropTable(ModelTable t);
    string AddColumn(ModelTable t, ModelColumn c);
    string DropColumn(ModelTable t, ModelColumn c);
    /// <summary>Type, NULL-ability and collation; defaults are handled separately. Empty when nothing of that changed.</summary>
    string[] AlterColumn(ModelTable t, ModelColumn from, ModelColumn to);
    /// <summary>Why the change from → to cannot be scripted as ALTER COLUMN (identity on SQL Server), or null.</summary>
    string? AlterColumnRefusal(ModelColumn from, ModelColumn to);

    /// <summary>
    /// <see cref="AlterColumnRefusal(ModelColumn, ModelColumn)"/> where the table matters too (CockroachDB rewrites no key
    /// column): what Core asks. <paramref name="from"/> and the target's key already have a confirmed rename's new names.
    /// </summary>
    string? AlterColumnRefusal(ModelTable target, ModelColumn from, ModelColumn to) => AlterColumnRefusal(from, to);
    string? DropDefault(ModelTable t, ModelColumn c);
    string? AddDefault(ModelTable t, ModelColumn c);
    /// <summary>SQL Server cannot change a column's type under an index, key, check or default; PostgreSQL rebuilds them itself.</summary>
    bool AlterTypeNeedsDependentsDropped { get; }
    /// <summary>
    /// SQL Server refuses to rename a column while computed columns, checks, filtered indexes or schema-bound modules
    /// use it (measured on 2022, §16): they go first and come back after. PostgreSQL follows the rename itself.
    /// </summary>
    bool RenameColumnNeedsDependentsDropped { get; }

    string AddKey(ModelTable t, ModelKey k, bool primary);
    string DropConstraint(ModelTable t, string name);
    string AddCheck(ModelTable t, ModelCheck c);
    string CreateIndex(ModelTable t, ModelIndex i);
    string DropIndex(ModelTable t, ModelIndex i);
    string AddFk(ModelTable t, ModelFk f);

    /// <summary>Phase D7: why a primary key cannot change from <paramref name="from"/> to <paramref name="to"/> in place (TiDB clustered keys), or null.</summary>
    string? KeyChangeRefusal(ModelKey? from, ModelKey? to) => null;

    /// <summary>
    /// A primary key changes by one statement (<see cref="ReplacePrimaryKey"/>), never by DROP CONSTRAINT then ADD: a key that
    /// stays on its columns is left alone when one of them is retyped or renamed. CockroachDB, which refuses a DROP of a
    /// primary key without the matching ADD in the same transaction (OPEN-ITEMS 2026-12-09).
    /// </summary>
    bool ReplacesPrimaryKeyInPlace => false;

    /// <summary>
    /// A computed column whose expression stays takes a rename (its own, or of a column it reads: the server rewrites the
    /// expression), a nullability and a visibility change in place, so it is not dropped and added again for one. CockroachDB.
    /// </summary>
    bool AltersComputedInPlace => false;

    /// <summary>The statement that makes <paramref name="to"/> the primary key of <paramref name="t"/>, and what it leaves behind of an explicit old key.</summary>
    (string Sql, string OldKeyNote) ReplacePrimaryKey(ModelTable t, ModelKey to) => throw new NotSupportedException("This engine drops and adds a primary key.");

    /// <summary>Phase D7: the statement that changes the target table's <see cref="ModelTable.Options"/> to the source's, or null.</summary>
    string? AlterTableOptions(ModelTable target, ModelTable source) => null;

    /// <summary>
    /// Why a saved file's <see cref="ModelTable.Options"/> cannot be used, or null: a dialect that compares no table options
    /// refuses any (a hand-edited file would show a difference whose script step is empty); TiDB accepts its own canonical
    /// form only (OPEN-ITEMS 2026-12-09).
    /// </summary>
    string? TableOptionsRefusal(string options) => "this engine compares no table options";

    /// <summary>
    /// The script quotes a column's collation as a name (SQLite: <c>COLLATE "en-US"</c>), so a saved file's collation may hold
    /// any printable text; elsewhere it is written as it is and must read as a name (compare minor 2, OPEN-ITEMS 2026-12-09).
    /// </summary>
    bool QuotesCollationName => false;

    /// <summary>
    /// The dependent stops its dependencies from being dropped or their columns from being altered (SQL Server:
    /// schema-bound modules; PostgreSQL: anything the server records a dependency for).
    /// </summary>
    bool DependencyBlocks(ModelModule dependent);
    /// <summary>Re-binds a non-schema-bound module after the tables it reads changed (SQL Server sp_refreshsqlmodule), or null.</summary>
    string? RefreshModule(ModelModule m);

    /// <summary>Renames identifier <paramref name="from"/> wherever it appears in an expression (a computed column, check or filter of one table), on tokens.</summary>
    string RenameIdentifier(string expression, string from, string to);

    // ---------------------------------------------------------------- table rebuilds (Phase D1, SQLite)

    /// <summary>
    /// Phase D1: ALTER TABLE cannot change a column, key, check or foreign key (SQLite), so a table that changes in any way
    /// but its indexes is rebuilt (<see cref="RebuildTable"/>), and constraints are never added or dropped on their own:
    /// they are part of <see cref="CreateTable"/>. False on the server engines.
    /// </summary>
    bool RebuildsTables => false;

    /// <summary>
    /// The statements that rebuild <paramref name="from"/> (the target's table) as <paramref name="to"/> (the source's):
    /// a new table under a free name, the rows copied for the column pairs given (target name → source name), the old table
    /// dropped and the new one renamed to its name. Indexes, triggers and views come back in their own steps.
    /// </summary>
    IReadOnlyList<string> RebuildTable(ModelTable from, ModelTable to, IReadOnlyList<(string From, string To)> copy, ISet<string> takenNames) =>
        throw new NotSupportedException("This engine alters tables in place.");

    /// <summary>
    /// Phase D1: the statements that add <paramref name="added"/> to <paramref name="from"/> in place (SQLite's ALTER TABLE
    /// … ADD COLUMN) when that gives exactly <paramref name="to"/>, else null (the table is rebuilt).
    /// </summary>
    IReadOnlyList<string>? AddColumnsInPlace(ModelTable from, ModelTable to, IReadOnlyList<ModelColumn> added) => null;

    /// <summary>
    /// Why a piece of text read from a saved schema file is not one <paramref name="part"/> on this engine's own parser,
    /// beyond the shared check (no ';' token, one batch), or null. SQL Server needs no ';' between statements, so it
    /// parses the text in a one-statement probe.
    /// </summary>
    string? ExpressionRefusal(string text, ExpressionPart part) => null;

    /// <summary>
    /// The text's tokens without whitespace and comments, each as written (a string literal or quoted name keeps its
    /// quotes, so it never reads as punctuation), on this engine's own lexer: the saved-file checks read these.
    /// </summary>
    IReadOnlyList<string> CodeTokens(string text);

    /// <summary>
    /// Whether this argument of a function (counted from 0) is a unit or a type, never a column: DATEPART(year, x) and CONVERT(date, x) on
    /// SQL Server, CONVERT(x, date) and TIMESTAMPDIFF(DAY, x, y) on MySQL, where INTERVAL x DAY counts as INTERVAL(x, DAY) too.
    /// EXTRACT(year FROM x) is known without it.
    /// </summary>
    bool IsWordArgument(string function, int argument) => false;

    /// <summary>
    /// A saved module's script that the engine's classifier splits but that is one statement of the engine's own (a
    /// PostgreSQL 14+ SQL-standard body, BEGIN ATOMIC … END, whose ';' the classifier splits at). Only the saved-file check
    /// asks; in the editor and the migration's run each piece is still classified and guarded on its own.
    /// </summary>
    bool ModuleIsOneStatement(string script) => false;

    /// <summary>
    /// The migration script ends each step on a line of its own (SQL Server: GO), so a step's text need not end in its own
    /// terminator; elsewhere a step's statement ends in the ';' (Oracle units: the '/') the dialect wrote after it.
    /// </summary>
    bool EndsStepsOnOwnLine => false;

    /// <summary>
    /// Phase D1: what makes two tables' <see cref="ModelTable.Definition"/>s differ beyond the parts compared (options,
    /// column order, clauses, constraints as written), one line each; empty when the dialect cannot say.
    /// </summary>
    IReadOnlyList<string> DescribeDefinitionChange(ModelTable from, ModelTable to) => [];

    /// <summary>
    /// Runs before the transaction of a script that rebuilds or drops tables (SQLite: foreign keys off, so dropping a
    /// table neither cascades into nor is refused by the tables that reference it), or null. The dialect's
    /// <see cref="IRenameScripts.Wrap"/> turns it back on after the commit, and the provider once no transaction is open
    /// after a run that did not get that far.
    /// </summary>
    string? RebuildGuard => null;

    /// <summary>
    /// The check the guard put off, for the tables given (<paramref name="existing"/>: those that exist before the
    /// script): <c>Before</c> opens the transaction and counts each table's foreign keys that do not match; <c>After</c>
    /// ends it and fails the script when a count went up — violations the file already had do not fail it. Null: none.
    /// </summary>
    (string Before, string After)? ForeignKeyCheck(IReadOnlyList<string> tables, ISet<string> existing) => null;
}
