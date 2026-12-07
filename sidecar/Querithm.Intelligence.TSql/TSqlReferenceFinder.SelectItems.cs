using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Querithm.Intelligence.TSql;

public sealed partial class TSqlReferenceFinder
{
    /// <summary>
    /// On the ScriptDom AST: a select element of a view's own query (each UNION branch, a parenthesised query; not a
    /// derived table's, a CTE's or a subquery's, whose references the rename follows) that is a column reference ending at
    /// one of <paramref name="offsets"/>, with neither <c>AS alias</c> nor <c>alias = </c>. One parse for all of them.
    /// </summary>
    public IReadOnlySet<int> UnaliasedSelectItems(string text, IReadOnlyCollection<int> offsets) => offsets.Count == 0 ? new HashSet<int>() : DeepStack.Run<IReadOnlySet<int>>(() =>
    {
        var found = new HashSet<int>();
        var wanted = offsets as IReadOnlySet<int> ?? offsets.ToHashSet();
        var fragment = Parse(text, out _);
        if (fragment == null) return found;
        var v = new Views();
        fragment.Accept(v);
        foreach (var e in v.Queries.SelectMany(Outputs))
            if (e is SelectScalarExpression { ColumnName: null, Expression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } ids } }
                && wanted.Contains(ids[^1].StartOffset))
                found.Add(ids[^1].StartOffset);
        return found;
    });

    /// <summary>
    /// On the ScriptDom AST: a column reference ending at one of <paramref name="offsets"/> in the ORDER BY of a view's own
    /// set operation (<c>SELECT TOP … UNION SELECT … ORDER BY col</c>, parenthesised or not), which names output columns only.
    /// </summary>
    public IReadOnlySet<int> SetOperationOrderItems(string text, IReadOnlyCollection<int> offsets) => offsets.Count == 0 ? new HashSet<int>() : DeepStack.Run<IReadOnlySet<int>>(() =>
    {
        var found = new HashSet<int>();
        var wanted = offsets as IReadOnlySet<int> ?? offsets.ToHashSet();
        var fragment = Parse(text, out _);
        if (fragment == null) return found;
        var v = new Views();
        fragment.Accept(v);
        // Every ORDER BY on the way down to the view's set operation: (… UNION …) ORDER BY as well; qualified names too.
        foreach (var q in v.Queries)
        {
            var orders = new List<OrderByClause>();
            var top = q;
            while (top is QueryParenthesisExpression p)
            {
                if (p.OrderByClause != null) orders.Add(p.OrderByClause);
                top = p.QueryExpression;
            }
            if (top is not BinaryQueryExpression b) continue;
            if (b.OrderByClause != null) orders.Add(b.OrderByClause);
            // ScriptDom hangs a union's ORDER BY on its last branch's query (measured: SELECT … UNION SELECT … ORDER BY x
            // OFFSET 0 ROWS); a parenthesised last branch keeps its own.
            QueryExpression last = b;
            while (last is BinaryQueryExpression lb) last = lb.SecondQueryExpression;
            if (last is QuerySpecification { OrderByClause: { } trailing }) orders.Add(trailing);
            foreach (var e in orders.SelectMany(o => o.OrderByElements))
                if (e.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } ids } && wanted.Contains(ids[^1].StartOffset))
                    found.Add(ids[^1].StartOffset);
        }
        return found;
    });

    /// <summary>The select elements whose names are the query's output columns.</summary>
    static IEnumerable<SelectElement> Outputs(QueryExpression? q) => q switch
    {
        QuerySpecification s => s.SelectElements,
        BinaryQueryExpression b => Outputs(b.FirstQueryExpression).Concat(Outputs(b.SecondQueryExpression)),
        QueryParenthesisExpression p => Outputs(p.QueryExpression),
        _ => [],
    };

    sealed class Views : TSqlFragmentVisitor
    {
        public readonly List<QueryExpression> Queries = [];

        public override void ExplicitVisit(CreateViewStatement node) => Add(node);
        public override void ExplicitVisit(AlterViewStatement node) => Add(node);
        public override void ExplicitVisit(CreateOrAlterViewStatement node) => Add(node);

        void Add(ViewStatementBody v)
        {
            if (v.SelectStatement?.QueryExpression is { } q) Queries.Add(q);
        }
    }
}
