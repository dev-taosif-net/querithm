using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// What a T-SQL batch does to data (<see cref="IDialectService.ReadEffect"/>), on the ScriptDom AST. A batch holds many
/// statements, each its own transaction outside BEGIN TRANSACTION, so they are read in order, into IF, WHILE and TRY. A
/// BEGIN, COMMIT or ROLLBACK the text does not show to run exactly once, there and in that order (in a branch, a loop or a
/// TRY … CATCH, after a label, or after a GOTO, RETURN or THROW that may skip it) leaves the reading uncertain for the rest
/// of the run; reads and plain writes in a branch do not. A write in a TRY does while a transaction is open: a trigger may
/// roll it back, and the CATCH takes the error.
/// </summary>
static class TSqlBatchEffect
{
    /// <summary>While one of these is on the server runs no statement, or only its plan.</summary>
    const SetOptions Skips = SetOptions.NoExec | SetOptions.ParseOnly | SetOptions.FmtOnly | SetOptions.ShowPlanAll | SetOptions.ShowPlanText | SetOptions.ShowPlanXml;

    public static void Read(ParsedScript parsed, BatchEffect effect)
    {
        effect.AutocommitMayBeOff(); // IMPLICIT_TRANSACTIONS
        foreach (var batch in parsed.Script?.Batches ?? [])
        {
            if (NamesParseOnly(batch)) effect.NotCertain();
            Statements(batch.Statements, effect);
        }
        // A syntax this parser does not know: the server may.
        if (parsed.Errors.Count > 0) effect.Call();
    }

    /// <summary>SET PARSEONLY acts while the batch is parsed, wherever it stands: what is before it does not run either (measured).</summary>
    static bool NamesParseOnly(TSqlBatch batch)
    {
        for (var i = Math.Max(0, batch.FirstTokenIndex); i <= batch.LastTokenIndex; i++)
            if (string.Equals(batch.ScriptTokenStream[i].Text, "PARSEONLY", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>One pass with its own stack: a script may nest deeper than a recursion can go.</summary>
    static void Statements(IList<TSqlStatement> batch, BatchEffect effect)
    {
        var left = new Stack<(TSqlStatement Statement, bool Settled, bool Caught, bool Loops)>();
        var jumps = false;
        void Push(IList<TSqlStatement>? statements, bool settled, bool caught, bool loops)
        {
            for (var i = (statements?.Count ?? 0) - 1; i >= 0; i--) PushOne(statements![i], settled, caught, loops);
        }
        void PushOne(TSqlStatement? statement, bool settled, bool caught, bool loops)
        {
            if (statement != null) left.Push((statement, settled, caught, loops));
        }
        Push(batch, settled: true, caught: false, loops: false);
        while (left.TryPop(out var next))
        {
            effect.GoesOn();
            switch (next.Statement)
            {
                case BeginEndBlockStatement block: Push(block.StatementList?.Statements, next.Settled, next.Caught, next.Loops); break;
                case IfStatement choice:
                    PushOne(choice.ElseStatement, false, next.Caught, next.Loops);
                    PushOne(choice.ThenStatement, false, next.Caught, next.Loops);
                    break;
                case WhileStatement loop: PushOne(loop.Statement, false, next.Caught, loops: true); break;
                case TryCatchStatement attempt:
                    Push(attempt.CatchStatements?.Statements, false, next.Caught, next.Loops);
                    Push(attempt.TryStatements?.Statements, false, caught: true, next.Loops);
                    break;
                case LabelStatement or GoToStatement or ReturnStatement or ThrowStatement: jumps = true; break; // BREAK and CONTINUE stay in their loop
                default:
                    One(next.Statement, next.Settled && !jumps, effect);
                    if (next.Loops || jumps) effect.GoesOn(); // a GOTO makes a loop too
                    if (next.Caught && Of(next.Statement) != WriteEffect.None) effect.MayEnd();
                    break;
            }
        }
    }

    static void One(TSqlStatement statement, bool settled, BatchEffect effect)
    {
        if (!settled && statement is BeginTransactionStatement or CommitTransactionStatement or RollbackTransactionStatement) effect.NotCertain();
        switch (statement)
        {
            case BeginTransactionStatement: effect.Begin(counts: true); break;
            case CommitTransactionStatement: effect.Commit(counts: true); break;
            case RollbackTransactionStatement { Name: null }: effect.Rollback(); break;
            case RollbackTransactionStatement: effect.MayEnd(); break; // the name of a savepoint, or of the transaction itself
            case PredicateSetStatement { IsOn: true } set when (set.Options & (SetOptions.ImplicitTransactions | SetOptions.AnsiDefaults)) != 0: effect.NotCertain(mayBegin: true); break;
            case PredicateSetStatement set when (set.Options & Skips) != 0: effect.NotCertain(); break;
            case ExecuteStatement: effect.Call(); break;
            case InsertStatement { InsertSpecification.InsertSource: ExecuteInsertSource }: effect.Call(Of(statement)); break;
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
        _ when Named(statement, Verbs) => WriteEffect.Write,
        _ when Named(statement, Reads) => WriteEffect.None,
        _ => WriteEffect.Possible, // RECONFIGURE, a conversation's statements, and what a later parser adds
    };

    static bool Named(TSqlStatement statement, string[] verbs) => Array.Exists(verbs, v => statement.GetType().Name.StartsWith(v, StringComparison.Ordinal));

    static readonly string[] Verbs = ["Create", "Alter", "Drop", "Grant", "Deny", "Revoke", "Rename", "Add", "Copy", "Restore"];

    /// <summary>Change no data and no object: variables, cursors, settings, messages, keys opened for the session, backups, KILL.</summary>
    static readonly string[] Reads = ["Set", "PredicateSet", "Declare", "Print", "RaiseError", "Open", "Close", "Fetch", "Deallocate", "ReadText", "Use", "Save", "WaitFor", "Break", "Continue",
        "ExecuteAs", "Revert", "LineNo", "Checkpoint", "Backup", "Kill", "UpdateStatistics", "GetConversationGroup", "Shutdown"];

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
