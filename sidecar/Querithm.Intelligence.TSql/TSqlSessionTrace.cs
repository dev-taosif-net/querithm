using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// What a T-SQL run leaves on its connection (<see cref="IDbProvider.LeavesOnSession"/>), on the ScriptDom AST: SET options,
/// <c>#temp</c> tables, cursors, session locks, another login. SqlClient has no reset for a connection it does not pool itself, so
/// one with something left on it is closed instead of going to anybody else: "nothing" is said only of statements known to
/// leave nothing. What a trigger puts into the session's context is not seen.
/// </summary>
public static class TSqlSessionTrace
{
    /// <summary>The options SqlClient turns on when it signs in: turning them on again, as every generated script does, changes nothing.</summary>
    const SetOptions OnAtLogin = SetOptions.AnsiNulls | SetOptions.QuotedIdentifier | SetOptions.AnsiPadding | SetOptions.AnsiWarnings
        | SetOptions.ConcatNullYieldsNull | SetOptions.AnsiNullDfltOn;

    public static SessionTrace Read(string text)
    {
        var parsed = TSqlParsing.ParseTransient(text, null); // the run's classification parsed it a moment ago
        // A syntax this parser does not know: the server may.
        return parsed.Errors.Count > 0 || (parsed.Script?.Batches ?? []).Any(b => Any(b.Statements)) ? SessionTrace.Kept : SessionTrace.None;
    }

    /// <summary>One pass with its own stack: a script may nest deeper than a recursion can go. A module's body is not entered: it runs when it is called.</summary>
    static bool Any(IList<TSqlStatement> batch)
    {
        var left = new Stack<TSqlStatement>(batch);
        void Push(StatementList? list) { foreach (var s in list?.Statements ?? []) left.Push(s); }
        void PushOne(TSqlStatement? s) { if (s != null) left.Push(s); }
        while (left.TryPop(out var next))
            switch (next)
            {
                case BeginEndBlockStatement block: Push(block.StatementList); break;
                case IfStatement choice: PushOne(choice.ThenStatement); PushOne(choice.ElseStatement); break;
                case WhileStatement loop: PushOne(loop.Statement); break;
                case TryCatchStatement attempt: Push(attempt.TryStatements); Push(attempt.CatchStatements); break;
                case WaitForStatement wait: PushOne(wait.Statement); break;
                default:
                    if (!LeavesNothing(next)) return true;
                    break;
            }
        return false;
    }

    static bool LeavesNothing(TSqlStatement statement) => statement switch
    {
        SelectStatement s => !Temporary(s.Into),
        InsertStatement i => i.InsertSpecification?.InsertSource is not ExecuteInsertSource,
        UpdateStatement or DeleteStatement or MergeStatement or TruncateTableStatement or BulkInsertBase or TextModificationStatement or ReadTextStatement => true,
        // A batch's own: gone when it ends.
        DeclareVariableStatement or DeclareTableVariableStatement or SetVariableStatement or PrintStatement or RaiseErrorStatement or ThrowStatement or ReturnStatement
            or GoToStatement or LabelStatement or BreakStatement or ContinueStatement => true,
        // A cursor that outlives its batch was declared by a DECLARE CURSOR, which counts.
        OpenCursorStatement or FetchCursorStatement or CloseCursorStatement or DeallocateCursorStatement => true,
        TransactionStatement => true, // what is open stays with its tab
        UseStatement => true,         // the pool follows the database itself
        PredicateSetStatement set => set.IsOn && (set.Options & ~OnAtLogin) == 0,
        SetTransactionIsolationLevelStatement level => level.Level == IsolationLevel.ReadCommitted,
        KillStatement or CheckpointStatement or BackupStatement or RestoreStatement or UpdateStatisticsStatement or EnableDisableTriggerStatement => true,
        CreateTableStatement t => !Temporary(t.SchemaObjectName),
        ProcedureStatementBody p => !Temporary(p.ProcedureReference?.Name),
        _ => Array.Exists(Objects, v => statement.GetType().Name.StartsWith(v, StringComparison.Ordinal)),
    };

    /// <summary>Every other CREATE, ALTER, DROP, GRANT, DENY and REVOKE: they change objects, not the session. The AST has a class for each kind.</summary>
    static readonly string[] Objects = ["Create", "Alter", "Drop", "Grant", "Deny", "Revoke"];

    /// <summary><c>#t</c>, and <c>##t</c>, which goes with the connection that made it.</summary>
    static bool Temporary(SchemaObjectName? name) => name?.BaseIdentifier?.Value is ['#', ..];
}
