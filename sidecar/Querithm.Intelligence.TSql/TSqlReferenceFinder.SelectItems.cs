using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract.Providers;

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
            // A column anywhere in the item (ORDER BY lower(col) too, OPEN-ITEMS 2026-12-07), not only a bare one.
            foreach (var e in orders.SelectMany(o => o.OrderByElements))
                foreach (var r in ColumnsIn(e.Expression))
                    if (r.MultiPartIdentifier?.Identifiers is { Count: > 0 } ids && wanted.Contains(ids[^1].StartOffset))
                        found.Add(ids[^1].StartOffset);
        }
        return found;
    });

    /// <summary>The column references inside an expression (not inside a subquery's own query).</summary>
    static List<ColumnReferenceExpression> ColumnsIn(TSqlFragment? e)
    {
        var v = new ColumnRefs();
        e?.Accept(v);
        return v.Found;
    }

    sealed class ColumnRefs : TSqlFragmentVisitor
    {
        public readonly List<ColumnReferenceExpression> Found = [];
        public override void ExplicitVisit(ColumnReferenceExpression node) => Found.Add(node);
        public override void ExplicitVisit(ScalarSubquery node) { }
    }

    /// <summary>
    /// The select-list facts of a view's text (OPEN-ITEMS 2026-12-07, see <see cref="SelectListFacts"/>), on the ScriptDom AST:
    /// the hits that are a bare unaliased item of any query's select list (but a subquery's in an expression), those of the first branch of the view's own query,
    /// whether the view lists its columns, and the set operation ORDER BY hits whose name the first branch gives with an alias.
    /// </summary>
    public SelectListFacts? SelectList(string text, IReadOnlyCollection<int> offsets) => offsets.Count == 0
        ? new SelectListFacts(new HashSet<int>(), new HashSet<int>(), false, new HashSet<int>())
        : DeepStack.Run<SelectListFacts?>(() =>
        {
            var wanted = offsets as IReadOnlySet<int> ?? offsets.ToHashSet();
            var fragment = Parse(text, out _);
            if (fragment == null) return null;
            static int? Bare(SelectElement e) =>
                e is SelectScalarExpression { ColumnName: null, Expression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } ids } } ? ids[^1].StartOffset : null;
            var all = new Specifications();
            fragment.Accept(all);
            var items = new HashSet<int>();
            foreach (var q in all.Found)
                foreach (var e in q.SelectElements)
                    if (Bare(e) is { } at && wanted.Contains(at)) items.Add(at);
            var naming = new HashSet<int>();
            var aliases = new HashSet<string>(Names);
            var v = new Views();
            fragment.Accept(v);
            foreach (var q in v.Queries)
            {
                var first = q;
                while (first is BinaryQueryExpression or QueryParenthesisExpression)
                    first = first is BinaryQueryExpression b ? b.FirstQueryExpression : ((QueryParenthesisExpression)first).QueryExpression;
                if (first is not QuerySpecification s) continue;
                foreach (var e in s.SelectElements)
                {
                    if (Bare(e) is { } at && wanted.Contains(at)) naming.Add(at);
                    if (e is SelectScalarExpression { ColumnName: { } name }) aliases.Add(name.Value);
                }
            }
            var orderByAlias = new HashSet<int>();
            foreach (var at in SetOperationOrderItems(text, offsets))
                if (Identifier(fragment, at) is { } id && aliases.Contains(id)) orderByAlias.Add(at);
            return new SelectListFacts(items, naming, v.ColumnList, orderByAlias);
        });

    /// <summary>The identifier that starts at <paramref name="offset"/> in the tree's tokens, unquoted.</summary>
    static string? Identifier(TSqlFragment fragment, int offset)
    {
        foreach (var t in fragment.ScriptTokenStream ?? [])
            if (t.Offset == offset && t.TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier)
                return t.TokenType == TSqlTokenType.QuotedIdentifier && t.Text.Length >= 2
                    ? t.Text[1..^1].Replace(t.Text[^1] == ']' ? "]]" : "\"\"", t.Text[^1] == ']' ? "]" : "\"", StringComparison.Ordinal)
                    : t.Text;
        return null;
    }

    sealed class Specifications : TSqlFragmentVisitor
    {
        public readonly List<QuerySpecification> Found = [];
        public override void ExplicitVisit(QuerySpecification node)
        {
            Found.Add(node);
            base.ExplicitVisit(node);
        }

        /// <summary>Also IN (…), EXISTS (…) and ANY (…): what it selects is a value, and names no column of the query around it.</summary>
        public override void ExplicitVisit(ScalarSubquery node) { }
    }

    /// <summary>
    /// The select elements whose names are the query's output columns, in branch order. Iterative, into one list
    /// (OPEN-ITEMS 2026-12-08: nested Concats over a long UNION chain cost a step per level for every element).
    /// </summary>
    static List<SelectElement> Outputs(QueryExpression? root)
    {
        var list = new List<SelectElement>();
        var stack = new Stack<QueryExpression?>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            switch (stack.Pop())
            {
                case QuerySpecification s: list.AddRange(s.SelectElements); break;
                case BinaryQueryExpression b:
                    stack.Push(b.SecondQueryExpression);
                    stack.Push(b.FirstQueryExpression);
                    break;
                case QueryParenthesisExpression p: stack.Push(p.QueryExpression); break;
            }
        }
        return list;
    }

    sealed class Views : TSqlFragmentVisitor
    {
        public readonly List<QueryExpression> Queries = [];
        /// <summary>A view's header lists its columns.</summary>
        public bool ColumnList;

        public override void ExplicitVisit(CreateViewStatement node) => Add(node);
        public override void ExplicitVisit(AlterViewStatement node) => Add(node);
        public override void ExplicitVisit(CreateOrAlterViewStatement node) => Add(node);

        void Add(ViewStatementBody v)
        {
            if (v.Columns.Count > 0) ColumnList = true;
            if (v.SelectStatement?.QueryExpression is { } q) Queries.Add(q);
        }
    }
}
