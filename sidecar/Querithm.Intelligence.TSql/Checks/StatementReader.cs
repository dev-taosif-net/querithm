using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract;
using Querithm.Intelligence.Checks;

namespace Querithm.Intelligence.TSql.Checks;

/// <summary>One statement's syntax tree read into the shared rules' queries (<see cref="TSqlChecks"/>).</summary>
/// <param name="at">Where the parsed text starts in the document.</param>
sealed class StatementReader(string text, int at, SqlRelations relations, NameChecks checks, CancellationToken ct)
{
    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    static bool Same(string? a, string? b) => a != null && b != null && Names.Equals(a, b);

    /// <summary>The WITH list a name may reach: the first <paramref name="Count"/> of it.</summary>
    readonly record struct Ctes(IList<CommonTableExpression> List, int Count)
    {
        public static readonly Ctes None = new([], 0);
        public int Find(string name)
        {
            for (var i = Count - 1; i >= 0; i--) if (Same(List[i].ExpressionName?.Value, name)) return i;
            return -1;
        }
    }

    /// <summary>The statement changes rows: a table joined inside it would change which, and what is written.</summary>
    bool _changes;
    /// <summary>The same, or it adds rows.</summary>
    bool _writes;

    public void Run(TSqlScript script)
    {
        foreach (var batch in script.Batches)
            foreach (var s in batch.Statements) Statement(s);
    }

    void Statement(TSqlStatement statement)
    {
        var list = (statement as StatementWithCtesAndXmlNamespaces)?.WithCtesAndXmlNamespaces?.CommonTableExpressions;
        var ctes = list is { Count: > 0 } ? new Ctes(list, list.Count) : Ctes.None;
        _changes = statement is UpdateStatement or DeleteStatement or MergeStatement;
        _writes = _changes || statement is InsertStatement;
        // A CTE sees the ones before it and itself.
        for (var i = 0; i < ctes.Count; i++) Query(list![i].QueryExpression, null, new Ctes(list, i + 1));
        switch (statement)
        {
            case SelectStatement s: Query(s.QueryExpression, null, ctes); break;
            case InsertStatement { InsertSpecification: { } i }: Insert(i, ctes); break;
            case UpdateStatement { UpdateSpecification: { } u }: Update(u, ctes); break;
            case DeleteStatement { DeleteSpecification: { } d }: Delete(d, ctes); break;
            case MergeStatement { MergeSpecification: { } m }:
                Merge(m, ctes);
                break;
            case IfStatement i: Alone(i.Predicate); break;
            case WhileStatement w: Alone(w.Predicate); break;
        }

        // The subqueries of a condition outside any query.
        void Alone(TSqlFragment? predicate)
        {
            var reader = new Expressions();
            predicate?.Accept(reader);
            foreach (var q in reader.Queries) Query(q, null, ctes);
        }
    }

    // ------------------------------------------------------------------------------------------------ queries

    void Query(QueryExpression? q, CheckScope? outer, Ctes ctes)
    {
        ct.ThrowIfCancellationRequested();
        // A chain of UNIONs is a tree as deep as it is long: walked with a stack.
        var rest = new Stack<QueryExpression?>();
        rest.Push(q);
        while (rest.TryPop(out var one))
            switch (one)
            {
                case BinaryQueryExpression b: rest.Push(b.SecondQueryExpression); rest.Push(b.FirstQueryExpression); break;
                case QueryParenthesisExpression p: rest.Push(p.QueryExpression); break;
                case QuerySpecification s: Select(s, outer, ctes); break;
            }
    }

    void Select(QuerySpecification q, CheckScope? outer, Ctes ctes)
    {
        var tables = Sources(q.FromClause?.TableReferences ?? [], outer, ctes);
        var scope = new CheckScope { Sources = tables.Sources, Outer = outer, Open = tables.Open };
        var refs = new List<CheckRef>();
        var (aliases, outputs) = (new HashSet<string>(Names), new HashSet<string>(Names));
        var (aggregates, grouped) = (false, new HashSet<int>());
        for (var i = 0; i < q.SelectElements.Count; i++)
        {
            switch (q.SelectElements[i])
            {
                case SelectScalarExpression e:
                    if (e.ColumnName?.Value is { } alias) { aliases.Add(alias); outputs.Add(alias); }
                    else if (e.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } ids }) outputs.Add(ids[^1].Value);
                    break;
                case SelectStarExpression { Qualifier.Identifiers: { Count: > 0 } ids }: refs.Add(Star(ids)); continue;
            }
            aggregates |= Read(q.SelectElements[i], CheckClause.Select, refs, scope, ctes, i);
        }
        foreach (var (on, offset, element) in tables.Conditions) Read(on, CheckClause.On, refs, scope, ctes, onOffset: offset, onElement: element);
        Read(q.WhereClause?.SearchCondition, CheckClause.Where, refs, scope, ctes);
        Read(q.GroupByClause, CheckClause.GroupBy, refs, scope, ctes);
        aggregates |= Read(q.HavingClause?.SearchCondition, CheckClause.Having, refs, scope, ctes);
        if (q.OrderByClause != null)
            foreach (var o in q.OrderByClause.OrderByElements)
                Read(o.Expression, CheckClause.OrderBy, refs, scope, ctes, output: o.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [var one] } && aliases.Contains(one.Value));
        var plain = q.GroupByClause is { GroupByOption: GroupByOption.None, All: false } g && g.GroupingSpecifications.All(x => x is ExpressionGroupingSpecification);
        var end = q.WhereClause != null ? End(q.WhereClause) : q.FromClause != null ? End(q.FromClause) : -1;
        checks.Check(new CheckQuery
        {
            Scope = scope, Refs = refs, Aliases = aliases, Outputs = outputs,
            TakesJoins = q.FromClause != null && !_changes, Writes = _writes,
            Grouping = q.GroupByClause != null || aggregates ? new CheckGrouping
            {
                Written = q.GroupByClause != null, Items = grouped, InsertAt = q.GroupByClause == null ? end : plain ? End(q.GroupByClause) : -1,
                Lead = q.FromClause != null ? Layout.Lead(text, Start(q.FromClause)) : " ", Expressions = [.. q.SelectElements.Select(Whole)],
            } : null,
        });
    }

    /// <summary>The expression of a select item that can stand in GROUP BY; null for one that holds an aggregate, a window or a query.</summary>
    string? Whole(SelectElement item)
    {
        if (item is not SelectScalarExpression { Expression: { } e } || e is ColumnReferenceExpression) return null;
        var reader = new Expressions();
        e.Accept(reader);
        return reader.Aggregates || reader.Windows || reader.Queries.Count > 0 ? null : Text(e);
    }

    void Insert(InsertSpecification i, Ctes ctes)
    {
        var target = Sources([i.Target], null, ctes);
        if (target.Sources is [{ } into])
            checks.Check(new CheckQuery
            {
                Scope = new CheckScope { Sources = [], Open = true }, Targets = [into], Writes = true,
                Refs = [.. i.Columns.Select(c => Ref(c, CheckClause.Insert, target: true)).OfType<CheckRef>()],
            });
        if (i.InsertSource is SelectInsertSource s) Query(s.Select, null, ctes);
        else if (i.InsertSource is ValuesInsertSource v)
            foreach (var row in v.RowValues) Read(row, CheckClause.Other, [], new CheckScope { Sources = [] }, ctes);
    }

    /// <summary>MERGE: which of its two tables a bare name means depends on the branch; one neither has is missing all the same.</summary>
    void Merge(MergeSpecification m, Ctes ctes)
    {
        var target = Sources([m.Target], null, ctes);
        var from = Sources([m.TableReference], null, ctes);
        if (target.Sources is not [var into]) return;
        if (m.TableAlias is { } alias)
            into = new CheckSource { Label = alias.Value, LabelText = Text(alias), Aliased = true, TableName = into.TableName, TableSchema = into.TableSchema, Table = into.Table, Columns = into.Columns, Several = into.Several };
        var scope = new CheckScope { Sources = [into, .. from.Sources], Open = target.Open || from.Open };
        var refs = new List<CheckRef>();
        Read(m.SearchCondition, CheckClause.Other, refs, scope, ctes);
        foreach (var branch in m.ActionClauses)
        {
            Read(branch.SearchCondition, CheckClause.Other, refs, scope, ctes);
            if (branch.Action is UpdateMergeAction u) Assignments(u.SetClauses, refs, scope, ctes);
            else if (branch.Action is InsertMergeAction i)
            {
                refs.AddRange(i.Columns.Select(c => Ref(c, CheckClause.Insert, target: true)).OfType<CheckRef>());
                foreach (var row in i.Source?.RowValues ?? []) Read(row, CheckClause.Other, refs, scope, ctes);
            }
        }
        checks.Check(new CheckQuery { Scope = scope, Refs = refs, Merges = true, Targets = [into], Writes = true });
    }

    void Assignments(IList<SetClause> clauses, List<CheckRef> refs, CheckScope scope, Ctes ctes)
    {
        foreach (var set in clauses)
        {
            if (set is AssignmentSetClause a)
            {
                if (a.Column != null && Ref(a.Column, CheckClause.Set, target: true) is { } written) refs.Add(written);
                Read(a.NewValue, CheckClause.Other, refs, scope, ctes);
            }
            else Read(set, CheckClause.Other, refs, scope, ctes);
        }
    }

    void Update(UpdateSpecification u, Ctes ctes)
    {
        var (scope, target, tables) = Changed(u.Target, u.FromClause, ctes);
        var refs = new List<CheckRef>();
        Assignments(u.SetClauses, refs, scope, ctes);
        foreach (var (on, offset, element) in tables.Conditions) Read(on, CheckClause.On, refs, scope, ctes, onOffset: offset, onElement: element);
        Read(u.WhereClause?.SearchCondition, CheckClause.Where, refs, scope, ctes);
        checks.Check(new CheckQuery { Scope = scope, Refs = refs, Targets = target != null ? [target] : null, Writes = true });
    }

    void Delete(DeleteSpecification d, Ctes ctes)
    {
        var (scope, _, tables) = Changed(d.Target, d.FromClause, ctes);
        var refs = new List<CheckRef>();
        foreach (var (on, offset, element) in tables.Conditions) Read(on, CheckClause.On, refs, scope, ctes, onOffset: offset, onElement: element);
        Read(d.WhereClause?.SearchCondition, CheckClause.Where, refs, scope, ctes);
        checks.Check(new CheckQuery { Scope = scope, Refs = refs, Writes = true });
    }

    /// <summary>The sources of UPDATE / DELETE and which of them is changed: <c>UPDATE o … FROM Orders o</c> names one of FROM's.</summary>
    (CheckScope, CheckSource?, Tables) Changed(TableReference target, FromClause? from, Ctes ctes)
    {
        if (from == null)
        {
            var only = Sources([target], null, ctes);
            return (new CheckScope { Sources = only.Sources, Open = only.Open }, only.Sources.Count == 1 ? only.Sources[0] : null, only);
        }
        var tables = Sources(from.TableReferences, null, ctes);
        CheckSource? changed = null;
        var open = tables.Open;
        if (target is NamedTableReference { SchemaObject: { } n })
        {
            var named = tables.Sources.Where(s => n.Identifiers.Count == 1 && Same(s.Label, n.BaseIdentifier.Value)).ToList();
            if (named.Count == 0) named = [.. tables.Sources.Where(s => Same(s.TableName, n.BaseIdentifier?.Value))];
            if (named.Count == 1) changed = named[0];
            // Its table stands beside FROM's: which name reaches it is not judged.
            else open = true;
        }
        else open = true;
        return (new CheckScope { Sources = tables.Sources, Open = open }, changed, tables);
    }

    // ------------------------------------------------------------------------------------------------ sources

    sealed class Tables
    {
        public readonly List<CheckSource> Sources = [];
        public readonly List<(BooleanExpression On, int Offset, int Element)> Conditions = [];
        public bool Open;
    }

    Tables Sources(IEnumerable<TableReference?> list, CheckScope? outer, Ctes ctes)
    {
        var tables = new Tables();
        var element = 0;
        foreach (var t in list) Source(t, tables, outer, ctes, element++);
        return tables;
    }

    /// <param name="outer">What a derived table's query sees around it; the right side of an APPLY sees the left side too.</param>
    void Source(TableReference? tr, Tables into, CheckScope? outer, Ctes ctes, int element)
    {
        switch (tr)
        {
            case null: return;
            case JoinParenthesisTableReference p: Source(p.Join, into, outer, ctes, element); return;
            case QualifiedJoin j:
                Source(j.FirstTableReference, into, outer, ctes, element);
                Source(j.SecondTableReference, into, outer, ctes, element);
                // The ON stands after both sides: its offset says which sources it sees.
                if (j.SearchCondition != null) into.Conditions.Add((j.SearchCondition, Start(j.SearchCondition), element));
                return;
            case UnqualifiedJoin j:
                Source(j.FirstTableReference, into, outer, ctes, element);
                var apply = j.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply;
                Source(j.SecondTableReference, into, apply ? new CheckScope { Sources = [.. into.Sources], Outer = outer, Open = into.Open } : outer, ctes, element);
                return;
            case TableReferenceWithAlias a: into.Sources.Add(Leaf(a, into, outer, ctes, element)); return;
            default: into.Open = true; return;
        }
    }

    CheckSource Leaf(TableReferenceWithAlias a, Tables into, CheckScope? outer, Ctes ctes, int element)
    {
        var alias = a.Alias;
        CheckSource Of(IReadOnlyCollection<string>? columns, string? name = null, Identifier? written = null, string? schema = null, SnapObject? table = null, bool several = false) => new()
        {
            Label = alias?.Value ?? name, LabelText = (alias ?? written) is { } id ? Text(id) : "", Aliased = alias != null, TableName = name, TableSchema = schema, Table = table,
            Columns = columns == null ? null : new HashSet<string>(columns, Names), Offset = Start(a), Element = element, Several = several,
        };
        switch (a)
        {
            case NamedTableReference { SchemaObject: { BaseIdentifier: { } id } n }:
                if (n.Identifiers.Count == 1 && ctes.Find(id.Value) is var cte and >= 0) return Of(CteColumns(ctes, cte), written: id) is var s && alias == null ? Labelled(s, id) : s;
                var answer = relations.Find(n);
                if (answer.Missing) checks.Check(new MissingTable(text[Start(n)..End(n)], id.Value, Span(id)));
                return Of(answer.Columns, id.Value, id, n.SchemaIdentifier?.Value ?? answer.Table?.Schema, answer.Table, answer.Several);
            case QueryDerivedTable d:
                Query(d.QueryExpression, outer, ctes);
                return Of(Renamed(Projection(d.QueryExpression, ctes, 0), d.Columns));
            case InlineDerivedTable v:
                foreach (var row in v.RowValues) Read(row, CheckClause.Other, [], outer ?? new CheckScope { Sources = [] }, ctes);
                return Of([.. v.Columns.Select(c => c.Value)]);
            case SchemaObjectFunctionTableReference f:
                return Of(f.Columns.Count > 0 ? [.. f.Columns.Select(c => c.Value)] : relations.Function(f.SchemaObject), f.SchemaObject.BaseIdentifier?.Value, f.SchemaObject.BaseIdentifier);
            default:
                // PIVOT, OPENJSON, a table variable …: its columns are not known, nor, without an alias, what it goes by.
                if (alias == null) into.Open = true;
                if (a is PivotedTableReference or UnpivotedTableReference) into.Open = true;
                return Of(null);
        }
    }

    CheckSource Labelled(CheckSource s, Identifier name) => new()
    {
        Label = name.Value, LabelText = Text(name), Columns = s.Columns, Offset = s.Offset, Element = s.Element,
    };

    readonly Dictionary<CommonTableExpression, IReadOnlyList<string>?> _cteColumns = new(ReferenceEqualityComparer.Instance);

    IReadOnlyList<string>? CteColumns(Ctes ctes, int index)
    {
        var cte = ctes.List[index];
        if (_cteColumns.TryGetValue(cte, out var known)) return known;
        _cteColumns[cte] = null; // a recursive CTE's own name, while its first query is read
        return _cteColumns[cte] = Renamed(Projection(cte.QueryExpression, new Ctes(ctes.List, index + 1), 0), cte.Columns);
    }

    /// <summary>A column list renames every column: it is the names. Without one, every column must have a name of its own.</summary>
    static IReadOnlyList<string>? Renamed(IReadOnlyList<string?>? columns, IList<Identifier>? names) =>
        names is { Count: > 0 } ? [.. names.Select(n => n.Value)] : columns == null || columns.Contains(null) ? null : [.. columns.Select(c => c!)];

    const int MaxDepth = 24;

    /// <summary>A query's output columns, null for one without a name; null when they are not all known.</summary>
    List<string?>? Projection(QueryExpression? q, Ctes ctes, int depth)
    {
        while (q is BinaryQueryExpression or QueryParenthesisExpression) q = q is BinaryQueryExpression b ? b.FirstQueryExpression : ((QueryParenthesisExpression)q).QueryExpression;
        if (q is not QuerySpecification s || depth > MaxDepth) return null;
        var result = new List<string?>();
        foreach (var e in s.SelectElements)
            switch (e)
            {
                case SelectScalarExpression x:
                    result.Add(x.ColumnName?.Value ?? (x.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } ids } ? ids[^1].Value : null));
                    break;
                case SelectStarExpression star:
                    var of = new List<(string? Label, IReadOnlyList<string>? Columns)>();
                    foreach (var t in s.FromClause?.TableReferences ?? []) Outputs(t, ctes, depth + 1, of);
                    if (star.Qualifier?.Identifiers is { Count: > 0 } q1) of = [.. of.Where(o => q1.Count == 1 && Same(o.Label, q1[0].Value)).Take(1)];
                    if (of.Count == 0 || of.Any(o => o.Columns == null)) return null;
                    result.AddRange(of.SelectMany(o => o.Columns!));
                    break;
                default: return null;
            }
        return result;
    }

    /// <summary>What <c>*</c> takes from a table reference.</summary>
    void Outputs(TableReference? tr, Ctes ctes, int depth, List<(string?, IReadOnlyList<string>?)> into)
    {
        switch (tr)
        {
            case JoinParenthesisTableReference p: Outputs(p.Join, ctes, depth, into); return;
            case JoinTableReference j: Outputs(j.FirstTableReference, ctes, depth, into); Outputs(j.SecondTableReference, ctes, depth, into); return;
            case NamedTableReference { SchemaObject: { BaseIdentifier: { } id } n } a:
                into.Add((a.Alias?.Value ?? id.Value, n.Identifiers.Count == 1 && ctes.Find(id.Value) is var cte and >= 0 ? CteColumns(ctes, cte) : relations.Find(n) is { Several: false } found ? found.Columns : null));
                return;
            case QueryDerivedTable d: into.Add((d.Alias?.Value, Renamed(Projection(d.QueryExpression, ctes, depth), d.Columns))); return;
            case InlineDerivedTable v: into.Add((v.Alias?.Value, [.. v.Columns.Select(c => c.Value)])); return;
            default: into.Add((null, null)); return;
        }
    }

    // ------------------------------------------------------------------------------------------------ references

    /// <summary>The column references of an expression, and the queries in it, which are read with <paramref name="scope"/> around them.</summary>
    /// <returns>Whether it calls an aggregate.</returns>
    bool Read(TSqlFragment? fragment, CheckClause clause, List<CheckRef> refs, CheckScope scope, Ctes ctes, int item = -1, bool output = false, int onOffset = -1, int onElement = 0)
    {
        if (fragment == null) return false;
        var reader = new Expressions();
        fragment.Accept(reader);
        foreach (var (c, aggregate, shielded) in reader.Columns)
            if (Ref(c, clause, false, aggregate, shielded, item, output, onOffset, onElement) is { } r) refs.Add(r);
        foreach (var q in reader.Queries) Query(q, scope, ctes);
        return reader.Aggregates;
    }

    CheckRef? Ref(ColumnReferenceExpression c, CheckClause clause, bool target, bool aggregate = false, bool shielded = false, int item = -1, bool output = false, int onOffset = -1, int onElement = 0)
    {
        if (c.ColumnType != ColumnType.Regular || c.MultiPartIdentifier?.Identifiers is not { Count: > 0 } ids || ids.Any(i => string.IsNullOrEmpty(i.Value))) return null;
        // A trigger's inserted and deleted, MERGE's and OUTPUT's $action.
        if (ids.Count > 1 && (Same(ids[0].Value, "inserted") || Same(ids[0].Value, "deleted")) || ids[0].Value[0] == '$') return null;
        return new CheckRef
        {
            Parts = [.. ids.Select(i => i.Value)], Spans = [.. ids.Select(Span)], Clause = clause, Target = target, InAggregate = aggregate, Shielded = shielded, Item = item, NamesOutput = output,
            OnOffset = onOffset, OnElement = onElement,
        };
    }

    CheckRef Star(IList<Identifier> ids) => new() { Parts = [.. ids.Select(i => i.Value)], Spans = [.. ids.Select(Span)], Clause = CheckClause.Select, Star = true };

    int Start(TSqlFragment f) => at + f.StartOffset;
    int End(TSqlFragment f) => at + f.StartOffset + f.FragmentLength;
    (int, int) Span(TSqlFragment f) => (Start(f), End(f));
    string Text(TSqlFragment f) => text[Start(f)..End(f)];

    /// <summary>
    /// The columns an expression names and the queries it holds, which have their own. Column references stand elsewhere too
    /// (the date part of DATEADD): those are left out.
    /// </summary>
    sealed class Expressions : TSqlConcreteFragmentVisitor
    {
        public readonly List<(ColumnReferenceExpression Column, bool Aggregate, bool Shielded)> Columns = [];
        public readonly List<QueryExpression> Queries = [];
        public bool Aggregates, Windows;
        int _aggregate, _shield;

        static readonly HashSet<string> AggregateNames = new(
        [
            "SUM", "MIN", "MAX", "AVG", "COUNT", "COUNT_BIG", "STDEV", "STDEVP", "VAR", "VARP", "STRING_AGG", "CHECKSUM_AGG", "APPROX_COUNT_DISTINCT", "GROUPING", "GROUPING_ID",
            "APPROX_PERCENTILE_CONT", "APPROX_PERCENTILE_DISC", "JSON_ARRAYAGG", "JSON_OBJECTAGG", "PRODUCT", "ANY_VALUE",
        ], StringComparer.OrdinalIgnoreCase);

        static readonly HashSet<string> DateParts = new(
            ["DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATEPART", "DATENAME", "DATETRUNC", "DATE_BUCKET"], StringComparer.OrdinalIgnoreCase);

        public override void ExplicitVisit(ColumnReferenceExpression node) => Columns.Add((node, _aggregate > 0, _shield > 0));
        public override void ExplicitVisit(ScalarSubquery node) => Queries.Add(node.QueryExpression);

        public override void ExplicitVisit(FunctionCall node)
        {
            var name = node.FunctionName?.Value ?? "";
            var own = node.CallTarget != null; // dbo.f(…), x.value(…): a user's function, or a method
            var aggregate = !own && node.OverClause == null && AggregateNames.Contains(name);
            Aggregates |= aggregate;
            node.CallTarget?.Accept(this);
            if (aggregate) _aggregate++;
            // dbo.f(x) may be a CLR aggregate.
            if (own) _shield++;
            for (var i = 0; i < node.Parameters.Count; i++)
                if (!(i == 0 && !own && DateParts.Contains(name) && node.Parameters[0] is ColumnReferenceExpression)) node.Parameters[i].Accept(this);
            if (node.WithinGroupClause != null) node.WithinGroupClause.Accept(this);
            if (aggregate) _aggregate--;
            if (own) _shield--;
            node.OverClause?.Accept(this);
        }

        public override void ExplicitVisit(OverClause node)
        {
            Windows = true;
            _shield++;
            base.ExplicitVisit(node);
            _shield--;
        }
    }
}
