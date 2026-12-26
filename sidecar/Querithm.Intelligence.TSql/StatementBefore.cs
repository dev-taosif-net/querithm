using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// What a batch reads of the statement before it, before any statement of its own: @@ROWCOUNT, ROWCOUNT_BIG() or @@ERROR in the
/// first statement that runs (a DECLARE without a value leaves them as they are). At the start of a run they are the count and
/// the error of Querithm's own question, never of the run before.
/// </summary>
public static class StatementBefore
{
    static readonly string[] Names = ["@@ROWCOUNT", "ROWCOUNT_BIG", "@@ERROR"];

    public static string? Read(string batch)
    {
        if (!Names.Any(n => batch.Contains(n, StringComparison.OrdinalIgnoreCase))) return null;
        return DeepStack.Run(() =>
        {
            if (TSqlParsing.Parse(batch).Script is not { Batches: [var only, ..] } || First(only.Statements) is not { } first) return null;
            var found = new Finder();
            first.Accept(found);
            return found.Name;
        });
    }

    /// <summary>What is evaluated first; null for a routine's body, which runs later, and an empty block.</summary>
    static TSqlFragment? First(IList<TSqlStatement> statements) =>
        statements.FirstOrDefault(s => s is not DeclareVariableStatement d || d.Declarations.Any(v => v.Value != null)) switch
        {
            null or ProcedureStatementBodyBase or TriggerStatementBody or ViewStatementBody => null,
            BeginEndBlockStatement b => First(b.StatementList.Statements),
            TryCatchStatement t => First(t.TryStatements.Statements),
            IfStatement i => i.Predicate,
            WhileStatement w => w.Predicate,
            var other => other,
        };

    sealed class Finder : TSqlFragmentVisitor
    {
        public string? Name { get; private set; }
        public override void Visit(GlobalVariableExpression node)
        {
            if (Names.Contains(node.Name, StringComparer.OrdinalIgnoreCase)) Name ??= node.Name.ToUpperInvariant();
        }
        public override void Visit(FunctionCall node)
        {
            if (string.Equals(node.FunctionName?.Value, "ROWCOUNT_BIG", StringComparison.OrdinalIgnoreCase)) Name ??= "ROWCOUNT_BIG()";
        }
    }
}
