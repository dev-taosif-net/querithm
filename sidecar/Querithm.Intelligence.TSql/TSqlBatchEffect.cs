using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// What a T-SQL batch does to data (<see cref="IDialectService.ReadEffect"/>), on the ScriptDom AST. A batch holds many
/// statements, each its own transaction outside BEGIN TRANSACTION, so they are walked in order, into IF, WHILE and TRY.
/// After a branch that may not have run (IF, WHILE, CATCH) both states count: <c>IF @@TRANCOUNT = 0 BEGIN TRAN</c>, <c>IF
/// @@ERROR &lt;&gt; 0 ROLLBACK</c>.
/// </summary>
static class TSqlBatchEffect
{
    public static void Read(ParsedScript parsed, BatchEffect effect)
    {
        var savepoints = new HashSet<string>(StringComparer.Ordinal); // the server compares these names case-sensitively
        effect.AutocommitMayBeOff(); // IMPLICIT_TRANSACTIONS
        foreach (var batch in parsed.Script?.Batches ?? [])
        {
            var reading = new Reading(savepoints);
            All(batch.Statements, effect, reading);
            if (reading.GoesBack) Branch(batch.Statements, effect, reading);
        }
        // A syntax this parser does not know: the server may.
        if (parsed.Errors.Count > 0) effect.Call();
    }

    /// <summary>What reading one batch keeps beside the transaction.</summary>
    sealed class Reading(HashSet<string> savepoints)
    {
        public readonly HashSet<string> Savepoints = savepoints;
        /// <summary>The state at each GOTO, for its label.</summary>
        public readonly List<(string Label, BatchEffect.Before State)> Jumps = [];
        public readonly HashSet<string> Labels = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>A GOTO to a label before it: a loop.</summary>
        public bool GoesBack;
        public bool InLoop;
    }

    static void All(IEnumerable<TSqlStatement?>? statements, BatchEffect effect, Reading reading)
    {
        foreach (var s in statements ?? []) One(s, effect, reading);
    }

    static void Branch(IEnumerable<TSqlStatement?>? statements, BatchEffect effect, Reading reading)
    {
        var before = effect.StartBranch();
        All(statements, effect, reading);
        effect.EndBranch(before);
    }

    static void One(TSqlStatement? statement, BatchEffect effect, Reading reading)
    {
        switch (statement)
        {
            case null: break;
            case BeginEndBlockStatement block: All(block.StatementList?.Statements, effect, reading); break;
            case WhileStatement loop:
                Branch([loop.Statement], effect, reading);
                // Again, for a COMMIT at the top and what the turn before it wrote; a loop inside is repeated by this one's turns.
                if (reading.InLoop) break;
                reading.InLoop = true;
                Branch([loop.Statement], effect, reading);
                reading.InLoop = false;
                break;
            case GoToStatement { LabelName.Value: { } jump }:
                if (reading.Labels.Contains(jump)) reading.GoesBack = true;
                else reading.Jumps.Add((jump, effect.StartBranch()));
                break;
            case LabelStatement { Value: { } label }:
                label = label.TrimEnd(':').TrimEnd();
                reading.Labels.Add(label);
                foreach (var (target, state) in reading.Jumps)
                    if (string.Equals(target, label, StringComparison.OrdinalIgnoreCase)) effect.EndBranch(state);
                break;
            case IfStatement choice:
                Branch([choice.ThenStatement], effect, reading);
                Branch([choice.ElseStatement], effect, reading);
                break;
            case TryCatchStatement attempt:
                All(attempt.TryStatements?.Statements, effect, reading);
                Branch(attempt.CatchStatements?.Statements, effect, reading);
                break;
            case BeginTransactionStatement: effect.Begin(nests: true); break;
            case CommitTransactionStatement: effect.Commit(); break;
            case SaveTransactionStatement { Name.Value: { } name }: reading.Savepoints.Add(name); break;
            case RollbackTransactionStatement { Name: null }: effect.Rollback(); break;
            // Back to a savepoint of this text, or by a name that may be the transaction's own.
            case RollbackTransactionStatement named:
                if (named.Name.Value is not { } to || !reading.Savepoints.Contains(to)) effect.RollbackOrNot();
                break;
            case PredicateSetStatement set when (set.Options & (SetOptions.ImplicitTransactions | SetOptions.AnsiDefaults)) != 0: effect.Autocommit(!set.IsOn); break;
            case ExecuteStatement: effect.Call(); break;
            default: effect.Statement(Of(statement)); break;
        }
    }

    static WriteEffect Of(TSqlStatement statement) => statement switch
    {
        InsertStatement { InsertSpecification.InsertSource: ExecuteInsertSource } i => Own(i.InsertSpecification) ? WriteEffect.Possible : WriteEffect.Write,
        InsertStatement i => Nested(i.InsertSpecification) ? WriteEffect.Write : Rows(i.InsertSpecification),
        UpdateStatement u => Rows(u.UpdateSpecification),
        DeleteStatement d => Rows(d.DeleteSpecification),
        MergeStatement m => Rows(m.MergeSpecification),
        SelectStatement s => s.Into != null && !Temporary(s.Into) ? WriteEffect.Write : WriteEffect.None,
        TruncateTableStatement t => On(t.TableName),
        CreateTableStatement t => On(t.SchemaObjectName),
        AlterTableStatement t => On(t.SchemaObjectName),
        IndexStatement i => On(i.OnName),
        DropTableStatement d => d.Objects.All(Temporary) ? WriteEffect.None : WriteEffect.Write,
        DbccStatement => WriteEffect.Possible,
        WaitForStatement { Statement: { } waited } => Of(waited),
        RestoreStatement or BulkInsertBase or ReceiveStatement or SendStatement or TextModificationStatement or EnableDisableTriggerStatement => WriteEffect.Write,
        // Every other CREATE, ALTER, DROP, GRANT, DENY and REVOKE: the AST has a class for each object kind.
        _ => Verbs.Any(v => statement.GetType().Name.StartsWith(v, StringComparison.Ordinal)) ? WriteEffect.Write : WriteEffect.None,
    };

    static readonly string[] Verbs = ["Create", "Alter", "Drop", "Grant", "Deny", "Revoke", "Rename"];

    static WriteEffect Rows(DataModificationSpecification? s) => Own(s) ? WriteEffect.None : WriteEffect.Write;

    static WriteEffect On(SchemaObjectName? name) => Temporary(name) ? WriteEffect.None : WriteEffect.Write;

    /// <summary>It writes only into the session's own tables: a table variable or a <c>#temp</c> table.</summary>
    static bool Own(DataModificationSpecification? s) =>
        s != null && (Own(s.Target) || Own(Aliased(s))) && (s.OutputIntoClause == null || Own(s.OutputIntoClause.IntoTable));

    /// <summary>The table behind an alias target: <c>UPDATE x SET … FROM #t AS x</c>.</summary>
    static TableReference? Aliased(DataModificationSpecification s)
    {
        if ((s as UpdateDeleteSpecificationBase)?.FromClause is not { } from || s.Target is not NamedTableReference { SchemaObject.Identifiers: [{ Value: var name }] }) return null;
        var tables = new Aliases();
        from.Accept(tables);
        return tables.Found.Find(t => string.Equals(t.Alias?.Value, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary><c>INSERT #t SELECT … FROM (DELETE dbo.t OUTPUT …) AS d</c>: the inner statement writes a table that stays.</summary>
    static bool Nested(InsertSpecification s)
    {
        var tables = new Tables();
        s.InsertSource?.Accept(tables);
        return tables.Written.Exists(w => !Own(w));
    }

    /// <summary>The FROM clause's own tables: a name inside a subquery is another one.</summary>
    sealed class Aliases : TSqlFragmentVisitor
    {
        public List<TableReferenceWithAlias> Found { get; } = [];
        public override void Visit(TableReferenceWithAlias node) => Found.Add(node);
        public override void ExplicitVisit(QuerySpecification node) { }
    }

    sealed class Tables : TSqlFragmentVisitor
    {
        public List<DataModificationSpecification> Written { get; } = [];
        public override void Visit(DataModificationTableReference node) => Written.Add(node.DataModificationSpecification);
    }

    static bool Own(TableReference? t) => t is VariableTableReference || (t is NamedTableReference n && Temporary(n.SchemaObject));

    static bool Temporary(SchemaObjectName? name) => name?.BaseIdentifier?.Value is ['#', not '#', ..];
}
