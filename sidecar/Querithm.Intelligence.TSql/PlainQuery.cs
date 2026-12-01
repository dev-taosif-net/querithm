using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// Performance stress 2026-11-30 P2 (<see cref="Contract.Providers.IDialectService.IsPlainQuery"/>), on the ScriptDom AST:
/// a batch that parses without errors into exactly one <see cref="SelectStatement"/> without <c>INTO</c>, reading no
/// remote or external source (OPENQUERY, OPENROWSET, OPENDATASOURCE and a four-part linked-server name run work elsewhere,
/// which a cancel would cut). A
/// SQL Server function cannot change data (T-SQL user functions may not; CLR ones get no write access), so calls stay
/// plain. A sequence's NEXT VALUE FOR only hands out fewer values when stopped.
/// </summary>
public static class PlainQuery
{
    /// <summary>
    /// A batch longer than this is not parsed for the check (round-2 audit 2026-11-30): a full ScriptDom parse of a large
    /// script would run while the server waits, and a plain SELECT is rarely that long. It reads on, as before.
    /// </summary>
    public const int MaxText = 64 * 1024;

    public static bool Is(ParsedScript parsed)
    {
        if (parsed.Errors.Count > 0 || parsed.Script is not { Batches.Count: 1 } script) return false;
        var statements = script.Batches[0].Statements;
        if (statements.Count != 1 || statements[0] is not SelectStatement select || select.GetType() != typeof(SelectStatement)) return false;
        if (select.Into != null) return false;
        var v = new Visitor();
        select.Accept(v);
        return !v.Elsewhere;
    }

    sealed class Visitor : TSqlFragmentVisitor
    {
        public bool Elsewhere;
        public override void Visit(OpenQueryTableReference node) => Elsewhere = true;
        public override void Visit(OpenRowsetTableReference node) => Elsewhere = true;
        public override void Visit(InternalOpenRowset node) => Elsewhere = true;
        public override void Visit(BulkOpenRowset node) => Elsewhere = true;
        public override void Visit(AdHocTableReference node) => Elsewhere = true;
        public override void Visit(SchemaObjectName node)
        {
            if (node.ServerIdentifier != null) Elsewhere = true;
        }
    }
}
