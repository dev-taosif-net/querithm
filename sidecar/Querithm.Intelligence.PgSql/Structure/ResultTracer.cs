using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>
/// What a FROM item is to <see cref="ResultTracer"/>: the snapshot object it reads, with the columns <c>*</c> gives in
/// order (<see cref="Star"/>) and every column a name may reach (<see cref="Named"/>), or why there is none.
/// </summary>
/// <param name="Why">Why the item traces to no table, in words for the user (null: a CTE, a subquery or a function).</param>
/// <param name="Stale">Newer metadata may trace it.</param>
public sealed record TraceSource(SnapObject? Object, IReadOnlyList<SnapColumn>? Star = null, IReadOnlyList<SnapColumn>? Named = null, string? Why = null, bool Stale = false)
{
    /// <summary>A CTE, derived table or function: its columns have no origin, and it may hold any name.</summary>
    public static readonly TraceSource Opaque = new((SnapObject?)null);
}

/// <summary>The engine facts of <see cref="ResultTracer.Trace"/>.</summary>
public sealed class TraceRules
{
    /// <summary>What the user is told when the statement is not a shape the tracer reads.</summary>
    public required string NotRead { get; init; }
    /// <summary>The snapshot object a table item names.</summary>
    public required Func<ScopeItem, TraceSource> Resolve { get; init; }
    /// <summary>A column of every table the snapshot does not list (Oracle ROWID), or null.</summary>
    public string? RowAddress { get; init; }
}

/// <summary>
/// The table column behind each column of a SELECT's result, predicted from the statement's structure and the snapshot
/// (completion audit Phase 2 slice 1c), for the engines whose driver reports none that can be trusted: Oracle and DuckDB.
/// SQL Server's <c>ResultSources</c> does the same from the AST.
/// <para>
/// Read: one SELECT (a WITH list before it allowed) from tables, joined or listed, with WHERE, ORDER BY, LIMIT / FETCH and
/// FOR UPDATE. An item is a star, a column with an optional alias, or computed (no origin). CTEs, derived tables and
/// functions are sources whose columns have no origin. Exact or nothing, because a wrong origin edits a wrong row:
/// an unqualified name has an origin only when every source's columns are known and one source holds it (so a column that
/// USING or NATURAL merges has none), <c>*</c> over merged columns is not predicted, and the result must have the predicted
/// number of columns under the predicted names — another number or name means the cached metadata is out of date.
/// </para>
/// </summary>
public static class ResultTracer
{
    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    /// <summary>The operand whose rows are the statement's result: its only one, a plain SELECT whose every clause is read; null otherwise.</summary>
    static QueryOperand? Plain(StatementStructure structure)
    {
        var level = structure.Levels[0];
        if (level.Ops.Count != 1 || level.Ops[0] is not { Verb: QueryVerb.Select, Distinct: false, Unread: < 0, TableModifier: < 0 } op) return null;
        foreach (var c in op.List)
            if (c.Kind is not (ClauseKind.SelectList or ClauseKind.From or ClauseKind.On or ClauseKind.Using or ClauseKind.Where or ClauseKind.OrderBy or ClauseKind.Limit or ClauseKind.Other)) return null;
        return op;
    }

    /// <param name="scope">The statement, without a trailing ';'.</param>
    public static TracedOrigins Trace(StatementScope scope, TraceRules rules, IReadOnlyList<string> resultNames)
    {
        var shape = new TracedOrigins(null, rules.NotRead);
        if (scope.Last == scope.First || !(scope.TokenAt(scope.First) is var first && (first.Is("SELECT") || first.Is("WITH") || first.Is("FROM")))) return shape;
        var structure = scope.Structure;
        if (Plain(structure) is not { } op || op.Clause(ClauseKind.From) is not { } from || op.Sources.Count == 0) return shape;
        // FOR UPDATE / FOR SHARE locks the rows shown; any other clause (INTO …) makes another result.
        if (op.List.Any(c => c.Kind == ClauseKind.Other && !scope.TokenAt(c.Keyword).Is("FOR"))) return shape;
        var list = op.Clause(ClauseKind.SelectList);
        // DuckDB: FROM t alone is SELECT * FROM t (list is null); FROM t SELECT … is not read.
        if (list != null && list.Start > from.Start) return shape;

        // Each source, and why no table could be traced when none was.
        var sources = new List<(ScopeItem Item, TraceSource Source)>(op.Sources.Count);
        foreach (var item in op.Sources)
            sources.Add((item, item.Kind == ScopeItemKind.Table ? item.ColumnNames == null ? rules.Resolve(item) : TraceSource.Opaque : TraceSource.Opaque));
        var missing = sources.Select(s => s.Source).FirstOrDefault(s => s.Stale);
        if (sources.All(s => s.Source.Object == null))
            return missing != null ? new TracedOrigins(null, missing.Why, Stale: true)
                : new TracedOrigins(null, sources.Select(s => s.Source.Why).FirstOrDefault(w => w != null) ?? "the query reads a CTE, a subquery or a function, whose rows are not a table's rows");

        var predicted = new List<(string? Name, ColumnOrigin? Origin, ScopeItem? Source)>();
        var star = false;
        var untraced = false; // a column by its name that no source is known to hold
        // USING and NATURAL give their columns once, SEMI and ANTI joins hide a side: which columns * has is not known here.
        var mergedStar = op.MergesColumns || op.HidesJoinSide ? new TracedOrigins(null, "which columns * gives over a USING, NATURAL, SEMI or ANTI join is not traced: name the columns instead of *") : null;
        TracedOrigins? Expand(IEnumerable<(ScopeItem Item, TraceSource Source)> picked)
        {
            star = true;
            foreach (var (item, s) in picked)
            {
                // The number of columns is unknown: nothing after it has a known position.
                if (s.Star == null) return new TracedOrigins(null, s.Why ?? "SELECT * reads a source whose columns are not traced to a table (a CTE, a subquery or a function)", s.Stale);
                foreach (var c in s.Star) predicted.Add((c.Name, new ColumnOrigin(s.Object!.Id, c.Name), item));
            }
            return null;
        }
        if (list == null)
        {
            if ((mergedStar ?? Expand(sources)) is { } none) return none;
        }
        else
        {
            var items = structure.ItemsOf(list);
            if (items.Count == 0) return shape;
            foreach (var item in items)
            {
                switch (item.Kind)
                {
                    case SelectItemKind.Star:
                        if ((mergedStar ?? Expand(sources)) is { } none) return none;
                        break;
                    case SelectItemKind.QualifiedStar:
                    {
                        var picked = sources.Where(s => Exposes(scope, s.Item, item.Chain, item.Chain.Count)).ToList();
                        if (picked.Count != 1) return shape;
                        if (Expand(picked) is { } unknown) return unknown;
                        break;
                    }
                    case SelectItemKind.StarExpression:
                        return new TracedOrigins(null, "a * with EXCLUDE, REPLACE or COLUMNS(…) is not traced to table columns: name the columns");
                    default:
                    {
                        var (name, origin, source) = item.Kind == SelectItemKind.Column ? Column(scope, rules, sources, item.Chain) : default;
                        untraced |= item.Kind == SelectItemKind.Column && origin == null;
                        predicted.Add((item.AliasIndex >= 0 ? scope.NameOf(item.AliasIndex) : name, origin, source));
                        break;
                    }
                }
            }
        }

        var tables = string.Join(", ", sources.Where(s => s.Source.Object != null).Select(s => $"{s.Source.Object!.Schema}.{s.Source.Object.Name}").Distinct(StringComparer.Ordinal));
        // Another number of columns, or another name: the table changed since its metadata was read. Without a star, another
        // number is an item that gave several columns, which no metadata changes.
        var same = predicted.Count == resultNames.Count;
        if (!same && !star) return shape;
        for (var i = 0; same && i < predicted.Count; i++) same = predicted[i].Name is not { } name || Names.Equals(name, resultNames[i]);
        if (!same) return new TracedOrigins(null, $"the columns this query returned are not the ones cached for {tables}", Stale: true);

        // One table under two aliases (two synonyms of it included) that both give columns: the key names one of the two rows.
        foreach (var table in predicted.Where(p => p.Origin != null).GroupBy(p => p.Origin!.ObjectId))
            if (table.Select(p => p.Source).Distinct().Count() > 1)
            {
                var twice = sources.First(s => s.Source.Object?.Id == table.Key).Source.Object!;
                return new TracedOrigins(null, $"the same table ({twice.Schema}.{twice.Name}) appears more than once in the query");
            }
        // Not one column is a table's although some are named: the table that was not found is the reason.
        var why = missing?.Why ?? (untraced && predicted.TrueForAll(p => p.Origin == null) ? sources.Select(s => s.Source.Why).FirstOrDefault(w => w != null) : null);
        return new TracedOrigins(predicted.Select(p => p.Origin).ToArray(), why, missing != null);
    }

    /// <summary>
    /// The result name and the origin of the column reference <paramref name="chain"/>: none when the qualifier names no
    /// table here (a struct field, an object attribute), or when an unqualified name is not surely one source's.
    /// </summary>
    static (string? Name, ColumnOrigin? Origin, ScopeItem? Source) Column(StatementScope scope, TraceRules rules, List<(ScopeItem Item, TraceSource Source)> sources, IReadOnlyList<int> chain)
    {
        var name = scope.NameOf(chain[^1]);
        var candidates = chain.Count == 1 ? sources : sources.Where(s => Exposes(scope, s.Item, chain, chain.Count - 1)).ToList();
        if (chain.Count > 1 && candidates.Count != 1) return default;
        if (candidates.Any(c => c.Source.Named == null)) return default; // it may hold the name, so the answer would be a guess
        if (rules.RowAddress is { } address && scope.TokenAt(chain[^1]).Is(address))
            return candidates.Count == 1 && candidates[0].Source.Object is { Kind: ObjectKind.Table } table ? (address, new ColumnOrigin(table.Id, address), candidates[0].Item) : default;
        (string?, ColumnOrigin?, ScopeItem?) found = default;
        foreach (var (item, source) in candidates)
        {
            if (source.Named!.FirstOrDefault(c => scope.Rules.Names.Equals(c.Name, name)) is not { } column) continue;
            if (found.Item2 != null) return default; // in two sources: merged by USING, or ambiguous
            found = (column.Name, new ColumnOrigin(source.Object!.Id, column.Name), item);
        }
        return found;
    }

    /// <summary>
    /// The first <paramref name="parts"/> names of <paramref name="chain"/> qualify <paramref name="item"/>: its alias when
    /// it has one (which hides the table's name), else the table's name, with the schema and catalog it was written with.
    /// </summary>
    internal static bool Exposes(StatementScope scope, ScopeItem item, IReadOnlyList<int> chain, int parts)
    {
        if (parts == 0) return false;
        if (item.AliasIndex >= 0) return parts == 1 && scope.AliasNames.Equals(item.Alias, scope.NameOf(chain[0]));
        if (item.Chain.Count < parts) return false;
        for (var k = 1; k <= parts; k++)
            if (!(k == 1 && item.Kind == ScopeItemKind.CteReference ? scope.AliasNames : scope.TableNames).Equals(scope.NameOf(item.Chain[^k]), scope.NameOf(chain[parts - k]))) return false;
        return true;
    }
}
