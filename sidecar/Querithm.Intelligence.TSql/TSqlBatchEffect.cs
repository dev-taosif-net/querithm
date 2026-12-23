using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// What a T-SQL batch does to data (<see cref="IDialectService.ReadEffect"/>), on the ScriptDom AST. A batch holds many
/// statements, each its own transaction outside BEGIN TRANSACTION, so they are walked in order, into IF, WHILE and TRY.
/// A ROLLBACK that only a branch may reach (IF, CATCH) does not count: the COMMIT after it may have run. A BEGIN
/// TRANSACTION there counts for its branch alone (<c>IF @@TRANCOUNT = 0 BEGIN TRAN</c>).
/// </summary>
static class TSqlBatchEffect
{
    public static void Read(ParsedScript parsed, BatchEffect effect)
    {
        if (parsed.Script is { } script)
            foreach (var batch in script.Batches)
                All(batch.Statements, effect, branch: false);
        // A syntax this parser does not know: the server may.
        if (parsed.Errors.Count > 0) effect.Statement(WriteEffect.Possible);
    }

    static void All(IEnumerable<TSqlStatement?>? statements, BatchEffect effect, bool branch)
    {
        foreach (var s in statements ?? []) One(s, effect, branch);
    }

    static void Branch(IEnumerable<TSqlStatement?>? statements, BatchEffect effect)
    {
        var before = effect.StartBranch();
        All(statements, effect, branch: true);
        effect.EndBranch(before);
    }

    static void One(TSqlStatement? statement, BatchEffect effect, bool branch)
    {
        switch (statement)
        {
            case null: break;
            case BeginEndBlockStatement block: All(block.StatementList?.Statements, effect, branch); break;
            case WhileStatement loop: Branch([loop.Statement], effect); break;
            case IfStatement choice:
                Branch([choice.ThenStatement], effect);
                Branch([choice.ElseStatement], effect);
                break;
            case TryCatchStatement attempt:
                All(attempt.TryStatements?.Statements, effect, branch);
                Branch(attempt.CatchStatements?.Statements, effect);
                break;
            case BeginTransactionStatement: effect.Begin(nests: true); break;
            case CommitTransactionStatement: effect.Commit(); break;
            // With a name it may go back to a savepoint only.
            case RollbackTransactionStatement { Name: null } when !branch: effect.Rollback(); break;
            default: effect.Statement(Of(statement)); break;
        }
    }

    static WriteEffect Of(TSqlStatement statement) => statement switch
    {
        InsertStatement { InsertSpecification.InsertSource: ExecuteInsertSource } i => Own(i.InsertSpecification) ? WriteEffect.Possible : WriteEffect.Write,
        InsertStatement i => Rows(i.InsertSpecification),
        UpdateStatement u => Rows(u.UpdateSpecification),
        DeleteStatement d => Rows(d.DeleteSpecification),
        MergeStatement m => Rows(m.MergeSpecification),
        SelectStatement s => s.Into != null && !Temporary(s.Into) ? WriteEffect.Write : WriteEffect.None,
        TruncateTableStatement t => On(t.TableName),
        CreateTableStatement t => On(t.SchemaObjectName),
        AlterTableStatement t => On(t.SchemaObjectName),
        IndexStatement i => On(i.OnName),
        DropTableStatement d => d.Objects.All(Temporary) ? WriteEffect.None : WriteEffect.Write,
        ExecuteStatement or DbccStatement => WriteEffect.Possible,
        WaitForStatement { Statement: { } waited } => Of(waited),
        RestoreStatement or BulkInsertBase or ReceiveStatement or SendStatement or TextModificationStatement or EnableDisableTriggerStatement => WriteEffect.Write,
        // Every other CREATE, ALTER, DROP, GRANT, DENY and REVOKE: the AST has a class for each object kind.
        _ => Verbs.Any(v => statement.GetType().Name.StartsWith(v, StringComparison.Ordinal)) ? WriteEffect.Write : WriteEffect.None,
    };

    static readonly string[] Verbs = ["Create", "Alter", "Drop", "Grant", "Deny", "Revoke", "Rename"];

    static WriteEffect Rows(DataModificationSpecification? s) => Own(s) ? WriteEffect.None : WriteEffect.Write;

    static WriteEffect On(SchemaObjectName? name) => Temporary(name) ? WriteEffect.None : WriteEffect.Write;

    /// <summary>It writes only into the session's own tables: a table variable or a <c>#temp</c> table.</summary>
    static bool Own(DataModificationSpecification? s) => s != null && Own(s.Target) && (s.OutputIntoClause == null || Own(s.OutputIntoClause.IntoTable));

    static bool Own(TableReference? t) => t is VariableTableReference || (t is NamedTableReference n && Temporary(n.SchemaObject));

    static bool Temporary(SchemaObjectName? name) => name?.BaseIdentifier?.Value is ['#', not '#', ..];
}
