using Querithm.Contract;

namespace Querithm.Intelligence.Checks;

/// <summary>
/// The rules of <c>lang.check</c> (completion Phase 2 slice 5), one implementation for every engine: each engine's front end
/// hands over its statements as <see cref="CheckQuery"/>s. One rule stands above the others: a warning is only given for
/// what the snapshot proves. Where a source's columns, a qualifier or a clause is not known for certain, nothing is said.
/// </summary>
public sealed class NameChecks(CheckFacts facts)
{
    /// <summary>Warnings of one request; a script with more has a cause the first ones already show.</summary>
    public const int MaxDiagnostics = 200;
    /// <summary>Quick fixes of one warning.</summary>
    const int MaxFixes = 4;
    /// <summary>
    /// Statements with missing tables whose nearest names are looked for, and such names of one statement: a script opened against
    /// another database misses them all, and the first ones show it.
    /// </summary>
    public const int MaxNearest = 20;

    List<(int Start, int End, Diagnostic Diagnostic)> _found = [];
    readonly LineIndex _lines = new(facts.Text);

    public bool Full => _found.Count >= MaxDiagnostics;

    /// <summary>The warnings so far, in text order.</summary>
    public Diagnostic[] Result() => [.. _found.OrderBy(f => f.Start).Select(f => f.Diagnostic)];

    /// <summary>The warnings of the statement at <paramref name="start"/>: <paramref name="check"/>'s (true: the statement is closed), or the ones kept of the same text.</summary>
    /// <param name="atCursor">Whether the cursor is in it, asked once it is known whether it is closed.</param>
    /// <param name="under">What else its answer depends on: the same text under another USE is another statement (CQL). Null where the text alone decides.</param>
    public void Statement(CheckCache cache, int start, int end, Func<bool> check, Func<bool, bool> atCursor, string? under = null)
    {
        _near = _nearUsed < MaxNearest;
        _nearHere = 0;
        // With nearest names or without: the same text has another answer past the limit.
        var kept = cache.Get(facts.Text.AsSpan(start, end - start), _near, () =>
        {
            var all = _found;
            _found = []; // its own, however many the script has already
            try
            {
                var closed = check();
                return new CheckCache.Kept([.. _found.Select(f => (f.Start - start, f.End - start, Moved(f.Diagnostic, -start)))], closed, _nearHere > 0);
            }
            finally { _found = all; }
        }, under);
        if (kept.Nearest) _nearUsed++;
        if (kept.Found.Count == 0) return;
        bool? here = atCursor(kept.Closed) ? true : null;
        foreach (var (from, to, d) in kept.Found)
        {
            if (Full) return;
            var (line, column) = _lines.At(start + from);
            var (endLine, endColumn) = _lines.At(start + to);
            _found.Add((start + from, start + to, Moved(d, start) with { Line = line, Column = column, EndLine = endLine, EndColumn = endColumn, AtCursor = here }));
        }
    }

    static Diagnostic Moved(Diagnostic d, int by) =>
        d.Fixes == null ? d : d with { Fixes = [.. d.Fixes.Select(f => f with { Edits = [.. f.Edits.Select(e => e with { Offset = e.Offset + by })] })] };

    /// <param name="atCursor">The statement holds the cursor (<see cref="Diagnostic.AtCursor"/>).</param>
    public void Check(CheckQuery q, bool atCursor = false)
    {
        _atCursor = atCursor;
        _missing.Clear();
        var resolved = new Dictionary<CheckRef, CheckSource>(ReferenceEqualityComparer.Instance);
        foreach (var r in q.Refs)
        {
            if (Full) return;
            if (r.Target) Target(q, r);
            else if (r.Star) Qualifier(q, r);
            else if (r.Parts.Length > 1) { if (Qualified(q, r) is { } s) resolved[r] = s; }
            else if (Bare(q, r) is { } s) resolved[r] = s;
        }
        if (q.Grouping != null) Grouped(q, q.Grouping, resolved);
    }

    public void Check(MissingTable t, bool atCursor = false)
    {
        if (Full) return;
        _atCursor = atCursor;
        Add(CheckCodes.UnknownTable, t.Span, $"The cached schema has no table or view {t.Written}.",
            _near && _nearHere++ < MaxNearest ? NearestNames.Of(t.In ?? facts.Snapshot, t.Names ?? facts.TableNames).To(t.Name).Select(n => Change(t.Span, facts.Quote(n))) : []);
    }

    /// <summary>A warning of a rule only one engine has, which its front end worked out itself.</summary>
    public void Say(string code, (int Start, int End) span, string message)
    {
        if (!Full) Add(code, span, message, []);
    }

    bool _near = true;
    int _nearUsed, _nearHere;

    bool _atCursor;
    /// <summary>One warning per name and query: a missing column written five times is one mistake.</summary>
    readonly HashSet<(string, string)> _missing = [];

    // ------------------------------------------------------------------------------------------------ names

    bool Same(string a, string b) => facts.Names.Equals(a, b);
    bool SameLabel(string? a, string b) => a != null && facts.Labels.Equals(a, b);

    /// <summary>A bare name: the innermost level that has it. Returns its source when there is exactly one.</summary>
    CheckSource? Bare(CheckQuery q, CheckRef r)
    {
        // GROUP BY customer_id with an output column of the name: what a table has by it is grouped all the same.
        if (r.NamesOutput)
            return r.Clause == CheckClause.GroupBy && q.Scope.Sources.Where(s => s.Has(r.Name, facts.Names)).ToList() is [{ Several: false } one] && q.Scope.Sources.All(s => s.Columns != null) ? one : null;
        var any = false;
        for (var level = q.Scope; level != null; level = level.Outer)
        {
            any |= level.Sources.Count > 0;
            var hits = level.Sources.Where(s => s.Has(r.Name, facts.Names)).ToList();
            if (hits.Count > 0)
            {
                if (hits.Count == 1) return hits[0].Several || level.Sources.Any(s => s.Columns == null) ? null : hits[0];
                // A join's ON sees the tables joined so far in its own element of the list.
                hits = [.. hits.Where(s => !s.Several)];
                if (r.OnOffset >= 0 && ReferenceEquals(level, q.Scope)) hits = [.. hits.Where(s => s.Offset < r.OnOffset && s.Element == r.OnElement)];
                // ORDER BY id, with an output column id: that one, whatever the tables have.
                var output = r.Clause is CheckClause.OrderBy or CheckClause.GroupBy or CheckClause.Having && q.Outputs.Contains(r.Name);
                if (hits.Count > 1 && facts.RefusesAmbiguous && !(facts.AmbiguousAmongTablesOnly && hits.Any(s => s.TableName == null)) && !(r.Shielded && facts.WindowsReadSelectList) && !output && !r.Doubtful && !level.Open && !(q.Merges && ReferenceEquals(level, q.Scope)) && ReferenceEquals(level, q.Scope)) Ambiguous(r, hits);
                return null;
            }
            if (level.Open || level.Sources.Any(s => s.Columns == null)) return null;
        }
        if (any && !r.Doubtful && !facts.IsRoutine(r.Name)) UnknownBare(q, r);
        return null;
    }

    void Ambiguous(CheckRef r, List<CheckSource> hits)
    {
        // Two sources that go by one name, or by none: no qualifier tells them apart.
        if (hits.Any(h => h.Label == null) || hits.Select(h => h.Label!).Distinct(facts.Labels).Count() < hits.Count) return;
        var labels = hits.Select(h => h.LabelText).ToList();
        Add(CheckCodes.AmbiguousColumn, r.Span, $"{Text(r.Span)} is a column of {List(labels, "and")}. Write which one you mean.",
            labels.Select(l => Change(r.Span, $"{l}.{Text(r.NameSpan)}", $"Use {l}.{Text(r.NameSpan)}")));
    }

    void UnknownBare(CheckQuery q, CheckRef r)
    {
        if (!_missing.Add(("", r.Name))) return;
        var sources = Levels(q.Scope).SelectMany(s => s.Sources).ToList();
        var name = Text(r.NameSpan);
        if (q.Aliases.Contains(r.Name))
        {
            Add(CheckCodes.UnknownColumn, r.Span, $"{name} is an alias of the select list, and {ClauseName(r.Clause)} cannot use one here. No table of this query has a column {name}.", []);
            return;
        }
        var fixes = Nearest(r.Name, sources.SelectMany(s => s.Columns ?? [])).Select(n => Change(r.NameSpan, facts.Quote(n))).ToList();
        var joins = Ungrouped(q, r) ? [] : Joins(q, t => t.Columns?.Any(c => Same(c.Name, r.Name)) == true);
        var message = sources.Count == 1
            ? $"{Named(sources[0])} has no column {name} in the cached schema."
            : $"No table of this query has a column {name} in the cached schema.";
        // One key away from exactly one table that has it: the join is what is missing, not the name.
        if (joins.Count == 1)
        {
            Add(CheckCodes.MissingJoin, r.Span, $"{message} {facts.Written(joins[0])} has one, and is not in FROM.", fixes);
            return;
        }
        Add(CheckCodes.UnknownColumn, r.Span, message, fixes);
    }

    /// <summary><c>q.c</c> (and <c>s.t.c</c>): the innermost source q names. Returns it when it has the column.</summary>
    CheckSource? Qualified(CheckQuery q, CheckRef r)
    {
        if (r.Parts.Length > 2)
        {
            // s.t.c of an unaliased table; anything else (a field, three parts of another kind) is not judged.
            var known = Levels(q.Scope).SelectMany(l => l.Sources)
                .Where(s => !s.Aliased && s.TableName != null && SameLabel(s.TableName, r.Parts[^2]) && r.Parts.Length == 3 && s.TableSchema is { } w && SameLabel(w, r.Parts[0])).ToList();
            return known is [{ Columns: not null } one] ? HasColumn(q, r, one) : null;
        }
        var label = r.Parts[0];
        var found = Find(q.Scope, label, out var certain);
        if (found != null)
        {
            if (found.Columns == null) return null;
            // A source further out of the same name: TiDB looks there for a column the inner one lacks.
            if (!found.Has(r.Name, facts.Names) && Levels(q.Scope).SelectMany(l => l.Sources).Count(s => SameLabel(s.Label, label)) > 1) return null;
            return HasColumn(q, r, found);
        }
        if (certain && !r.Doubtful) UnknownQualifier(q, r, label, r.Name);
        return null;
    }

    CheckSource? HasColumn(CheckQuery q, CheckRef r, CheckSource s)
    {
        if (s.Has(r.Name, facts.Names)) return s.Several ? null : s;
        if (r.Doubtful || facts.IsRoutine(r.Name) || facts.DottedColumns && s.Columns!.Any(c => c.StartsWith(r.Name + ".", StringComparison.OrdinalIgnoreCase))) return null;
        if (!_missing.Add((s.Label ?? "", r.Name))) return null;
        Add(CheckCodes.UnknownColumn, r.NameSpan, $"{Named(s)} has no column {Text(r.NameSpan)} in the cached schema.",
            Nearest(r.Name, s.Columns!).Select(n => Change(r.NameSpan, facts.Quote(n))));
        return null;
    }

    /// <summary><c>q.*</c>.</summary>
    void Qualifier(CheckQuery q, CheckRef r)
    {
        if (r.Parts.Length != 1 || r.Doubtful) return;
        if (Find(q.Scope, r.Parts[0], out var certain) == null && certain) UnknownQualifier(q, r, r.Parts[0], null);
    }

    /// <summary>The source a qualifier names. <paramref name="certain"/>: none does, and it can be nothing else either.</summary>
    CheckSource? Find(CheckScope scope, string label, out bool certain)
    {
        certain = false;
        var any = false;
        for (var level = scope; level != null; level = level.Outer)
        {
            any |= level.Sources.Count > 0;
            var hits = level.Sources.Where(s => SameLabel(s.Label, label)).ToList();
            if (hits.Count > 0) return hits[0];
            if (level.Open) return null;
            if (facts.TableNameBesideAlias && level.Sources.Any(s => SameLabel(s.TableName, label))) return null;
            // A struct's, an object's or a tuple's field.
            if (facts.DottedColumns && level.Sources.Any(s => s.Columns == null || s.Has(label, facts.Names) || s.Columns.Any(c => c.StartsWith(label + ".", StringComparison.OrdinalIgnoreCase)))) return null;
        }
        certain = any;
        return null;
    }

    void UnknownQualifier(CheckQuery q, CheckRef r, string label, string? column)
    {
        if (!_missing.Add((label, column ?? "*"))) return;
        var at = r.Spans[0];
        var written = Text(at);
        var visible = Levels(q.Scope).SelectMany(l => l.Sources).Where(s => s.Label != null).ToList();
        // FROM orders o … orders.total: the alias is the table's only name.
        if (visible.Where(s => s.Aliased && SameLabel(s.TableName, label)).ToList() is { Count: > 0 } renamed)
        {
            Add(CheckCodes.UnknownAlias, at, $"{written} is called {List(renamed.Select(s => s.LabelText), "and")} in this query.", q.Writes && renamed.Count > 1 ? [] : renamed.Select(s => Change(at, s.LabelText)));
            return;
        }
        // The tables that have the column, the likeliest first: one whose name or alias begins as the written one, then a slip of it.
        bool Begins(string? name) => name != null && (name.StartsWith(label, StringComparison.OrdinalIgnoreCase) || label.StartsWith(name, StringComparison.OrdinalIgnoreCase));
        bool Slip(CheckSource s) => Begins(s.Label) || Near(label, s.Label!, column == null || s.Label!.Length < 3 ? 1 : 2);
        var candidates = visible.Where(s => column != null ? s.Has(column, facts.Names) : Slip(s)).OrderBy(s => Begins(s.Label) ? 0 : Begins(s.TableName) ? 1 : Slip(s) ? 2 : 3).ToList();
        // Oracle writes a package's function and constant like a column of it (DBMS_RANDOM.VALUE), and no list has every package: only a
        // table of the query that is called nearly so is meant for certain, and not where a package has that very name.
        if (facts.PackagesQualify) candidates = facts.IsRoutine(label) ? [] : [.. candidates.Where(Slip)];
        // One of several tables: each runs and gives other values, so the fix says whose they are; where rows are changed there is none.
        var fixes = candidates.Count == 1 ? [Change(at, candidates[0].LabelText)]
            : q.Writes ? [] : candidates.Select(s => Change(at, s.LabelText, $"Change to {s.LabelText}{(s.TableName != null && !SameLabel(s.TableName, s.Label!) ? $" ({s.TableName})" : "")}")).ToList();
        if (facts.FindTable(null, label) is { } table && (column == null || table.Columns?.Any(c => Same(c.Name, column)) == true))
        {
            // That table's column is meant: another one's of the same name (id) would run and give other values, so none is offered here.
            // Beside an aggregate the column would have to be grouped as well: the join alone gives a query the engine refuses.
            Add(Ungrouped(q, r) ? CheckCodes.UnknownAlias : CheckCodes.MissingJoin, at, $"{written} is not in FROM.", []);
            return;
        }
        if (facts.PackagesQualify && candidates.Count == 0) return;
        Add(CheckCodes.UnknownAlias, at, $"No table of this query is called {written}.", fixes);
    }

    /// <summary>A column of the select list of a grouped query that neither an aggregate nor GROUP BY holds.</summary>
    bool Ungrouped(CheckQuery q, CheckRef r) => facts.GroupBy != GroupByRule.None && q.Grouping != null && r.Clause == CheckClause.Select && !r.InAggregate && !r.Shielded
        && !q.Grouping.Items.Contains(r.Item) && !q.Refs.Any(g => g.Clause == CheckClause.GroupBy && facts.Names.Equals(g.Name, r.Name));

    // ------------------------------------------------------------------------------------------------ SET and INSERT targets

    void Target(CheckQuery q, CheckRef r)
    {
        if (q.Targets is not { Count: > 0 } targets || r.Doubtful) return;
        var of = targets;
        if (r.Parts.Length == 2)
        {
            of = [.. targets.Where(t => SameLabel(t.Label, r.Parts[0]) || SameLabel(t.TableName, r.Parts[0]))];
            if (of.Count != 1) return;
            if (facts.BareSetTarget is { } engine && r.Clause == CheckClause.Set)
            {
                // comp.field = … writes a field of a composite column (PostgreSQL, DuckDB).
                if (of[0].Columns == null || of[0].Has(r.Parts[0], facts.Names)) return;
                (int, int) prefix = (r.Spans[0].Start, r.Spans[1].Start);
                Add(CheckCodes.QualifiedSetTarget, r.Span, $"{engine} takes the column alone before =, without {Text(r.Spans[0])}.",
                    [new QuickFix { Title = $"Change to {Text(r.NameSpan)}", Edits = [Edit(prefix, "")] }]);
                return;
            }
        }
        else if (r.Parts.Length > 2) return;
        if (of.Any(t => t.Columns == null || t.Has(r.Name, facts.Names))) return;
        if (!_missing.Add(("=", r.Name))) return;
        Add(CheckCodes.UnknownColumn, r.NameSpan, of.Count == 1 ? $"{Named(of[0])} has no column {Text(r.NameSpan)} in the cached schema." : $"No table of this statement has a column {Text(r.NameSpan)} in the cached schema.",
            Nearest(r.Name, of.SelectMany(t => t.Columns!)).Select(n => Change(r.NameSpan, facts.Quote(n))));
    }

    // ------------------------------------------------------------------------------------------------ GROUP BY

    void Grouped(CheckQuery q, CheckGrouping g, Dictionary<CheckRef, CheckSource> resolved)
    {
        if (facts.GroupBy == GroupByRule.None || q.Scope.Open) return;
        // An aggregate over an outer query's columns is the outer query's: this one may not be grouped at all. And where an
        // aggregate's argument is not known, neither is whose it is.
        foreach (var r in q.Refs)
            if (r.InAggregate && !r.Star && !(resolved.TryGetValue(r, out var of) && q.Scope.Sources.Contains(of))) return;

        var grouped = new HashSet<(CheckSource, string)>(new ColumnComparer(facts.Names));
        foreach (var r in q.Refs)
            if (r.Clause == CheckClause.GroupBy || (r.Item >= 0 && g.Items.Contains(r.Item)))
            {
                if (resolved.TryGetValue(r, out var s)) grouped.Add((s, r.Name));
                else if (!r.NamesOutput) return; // what is grouped is not known
                // SELECT n AS g, sum(n) AS n … GROUP BY 1: the grouped n is the table's, though an output has the name as well.
                else
                    foreach (var of in q.Scope.Sources)
                        if (of.Columns == null) return;
                        else if (of.Has(r.Name, facts.Names)) grouped.Add((of, r.Name));
            }
        if (facts.GroupBy == GroupByRule.Dependent) Depend(g, grouped, resolved);

        var asked = new List<(CheckRef Ref, CheckSource Source)>();
        foreach (var r in q.Refs)
        {
            if (r.InAggregate || r.Shielded || r.Star || r.NamesOutput || r.Clause is not (CheckClause.Select or CheckClause.Having or CheckClause.OrderBy)) continue;
            if (r.Item >= 0 && g.Items.Contains(r.Item)) continue;
            if (r.Clause != CheckClause.Select && r.Parts.Length == 1 && q.Outputs.Contains(r.Name)) continue;
            if (!resolved.TryGetValue(r, out var s) || !q.Scope.Sources.Contains(s) || grouped.Contains((s, r.Name))) continue;
            if (facts.GroupBy == GroupByRule.PrimaryKey && HoldsKey(s, grouped, primaryOnly: true)) continue;
            // MySQL sees through views and derived tables to the keys below them; what it finds there is not known here.
            if (facts.SeesThroughSubqueries && s.Table is not { Kind: ObjectKind.Table }) continue;
            // Nor is it known what a generated column is made from.
            if (facts.GroupBy == GroupByRule.Dependent && (s.Table is not { Kind: ObjectKind.Table } || s.Table.Columns?.Any(c => c.Computed && Same(c.Name, r.Name)) == true || HoldsKey(s, grouped, primaryOnly: false))) continue;
            // TiDB takes the key of one of two uses of a table for the other's as well (measured on 8.5).
            if (facts.GroupBy == GroupByRule.Dependent && q.Scope.Sources.Any(o => o != s && o.Table?.Id == s.Table!.Id)) continue;
            asked.Add((r, s));
        }
        if (asked.Count == 0) return;
        // Every column that is missing, in one step too: adding one at a time would show the next warning each time.
        // Not for a column of ORDER BY or HAVING: grouping by it makes more groups, where an aggregate of it may be meant.
        var missing = asked.Where(a => a.Ref.Clause == CheckClause.Select).Select(a => Grouping(a.Ref)).Distinct(facts.Names).ToList();
        string Grouping(CheckRef r) => r.Item >= 0 && r.Item < g.Expressions.Count && g.Expressions[r.Item] is { } whole ? whole : Text(r.Span);
        QuickFix Group(IEnumerable<string> names, string title) => new()
        {
            Title = title, Edits = [Edit((g.InsertAt, g.InsertAt), g.Written ? string.Concat(names.Select(n => ", " + n)) : $"{g.Lead}GROUP BY {string.Join(", ", names)}")],
        };
        var said = new HashSet<(CheckSource, string)>(new ColumnComparer(facts.Names));
        foreach (var (r, s) in asked)
        {
            if (Full) return;
            if (!said.Add((s, r.Name))) continue;
            var name = Text(r.Span);
            var fixes = new List<QuickFix>();
            var offered = g.InsertAt >= 0 && r.Clause == CheckClause.Select;
            if (offered && (g.Written || missing.Count <= 1)) fixes.Add(Group([Grouping(r)], $"Add {Short(Grouping(r))} to GROUP BY"));
            if (offered && missing.Count > 1) fixes.Add(Group(missing, missing.Count <= 3 ? $"Add {List(missing.Select(Short), "and")} to GROUP BY" : $"Add all {missing.Count} to GROUP BY: {string.Join(", ", missing.Select(Short))}"));
            Add(CheckCodes.NotGrouped, r.Span, g.Written
                ? $"{name} is neither in GROUP BY nor inside an aggregate such as MAX or SUM."
                : $"{name} stands beside an aggregate, and the query has no GROUP BY.", fixes);
        }
    }

    /// <summary>GROUP BY holds every column of a key of the source, so the source's other columns have one value per group.</summary>
    bool HoldsKey(CheckSource s, HashSet<(CheckSource, string)> grouped, bool primaryOnly)
    {
        if (s.Table is not { Kind: ObjectKind.Table, Columns: { } columns } t) return false;
        var key = columns.Where(c => c.Pk).ToList();
        if (key.Count > 0 && key.All(c => grouped.Contains((s, c.Name)))) return true;
        if (primaryOnly) return false;
        foreach (var i in t.Indexes ?? [])
            if (i.IsUnique && i.Columns.Length > 0 && i.Columns.All(c => grouped.Contains((s, c)))) return true; // NULLs or not: MySQL is strict there, this is not
        return false;
    }

    /// <summary>MySQL: what follows from the grouped columns through keys, equalities and constants.</summary>
    void Depend(CheckGrouping g, HashSet<(CheckSource, string)> grouped, Dictionary<CheckRef, CheckSource> resolved)
    {
        for (var again = true; again;)
        {
            again = false;
            foreach (var (column, on) in g.Follows)
                if (resolved.TryGetValue(column, out var s) && !Determined(s, column.Name) && on.All(r => resolved.TryGetValue(r, out var of) && Determined(of, r.Name))) again |= grouped.Add((s, column.Name));
        }
        bool Determined(CheckSource s, string column) => grouped.Contains((s, column)) || HoldsKey(s, grouped, primaryOnly: false);
    }

    sealed class ColumnComparer(StringComparer names) : IEqualityComparer<(CheckSource, string)>
    {
        public bool Equals((CheckSource, string) a, (CheckSource, string) b) => ReferenceEquals(a.Item1, b.Item1) && names.Equals(a.Item2, b.Item2);
        public int GetHashCode((CheckSource, string) k) => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(k.Item1), names.GetHashCode(k.Item2));
    }

    // ------------------------------------------------------------------------------------------------ joins

    /// <summary>
    /// The tables <paramref name="wanted"/> takes that are one foreign key away from exactly one source of the query. Two keys to
    /// one, or keys from two sources, and the statement does not say which is meant. (The join itself is written by the webview,
    /// where the query's own names are told apart from the new table's: src/editor/nameChecks.ts.)
    /// </summary>
    List<SnapObject> Joins(CheckQuery q, Func<SnapObject, bool> wanted)
    {
        if (!q.TakesJoins) return [];
        var keys = facts.Keys;
        var found = new Dictionary<long, (SnapObject Table, int Ways)>();
        foreach (var s in q.Scope.Sources)
        {
            if (s.Table is not { } from || s.Label == null) continue;
            foreach (var key in keys.ByTable[from.Id])
                if (key.Parent != key.Referenced && key.Columns.Length > 0 && keys.ById.TryGetValue(key.Parent == from.Id ? key.Referenced : key.Parent, out var other) && wanted(other))
                    found[other.Id] = (other, found.GetValueOrDefault(other.Id).Ways + 1);
        }
        return [.. found.Values.Where(f => f.Ways == 1 && !q.Scope.Sources.Any(s => ReferenceEquals(s.Table, f.Table) || SameLabel(s.Label, f.Table.Name))).Select(f => f.Table)];
    }

    // ------------------------------------------------------------------------------------------------ words

    static IEnumerable<CheckScope> Levels(CheckScope? scope)
    {
        for (; scope != null; scope = scope.Outer) yield return scope;
    }

    string Text((int Start, int End) span) => facts.Text[span.Start..span.End];

    static string Named(CheckSource s) => s.TableName != null ? (s.Table?.Name ?? s.TableName) : s.LabelText.Length > 0 ? s.LabelText : "The subquery";

    static string ClauseName(CheckClause c) => c switch
    {
        CheckClause.Where => "WHERE", CheckClause.On => "ON", CheckClause.GroupBy => "GROUP BY", CheckClause.Having => "HAVING", CheckClause.OrderBy => "ORDER BY", CheckClause.Select => "SELECT", _ => "this clause",
    };

    /// <summary>An expression on one line of a menu.</summary>
    static string Short(string expression)
    {
        var line = string.Join(' ', expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 60 ? line : line[..59] + "…";
    }

    static string List(IEnumerable<string> names, string word)
    {
        var l = names.ToList();
        return l.Count switch { 0 => "", 1 => l[0], _ => string.Join(", ", l[..^1]) + $" {word} " + l[^1] };
    }

    QuickFix Change((int Start, int End) span, string text, string? title = null) => new() { Title = title ?? $"Change to {text}", Edits = [Edit(span, text)] };

    static TextEdit Edit((int Start, int End) span, string text) => new() { Offset = span.Start, Length = span.End - span.Start, Text = text };

    void Add(string code, (int Start, int End) span, string message, IEnumerable<QuickFix> fixes)
    {
        var (line, column) = _lines.At(span.Start);
        var (endLine, endColumn) = _lines.At(span.End);
        var offered = fixes.DistinctBy(f => (f.Edits[0].Offset, f.Edits[0].Text)).Take(MaxFixes).ToArray();
        _found.Add((span.Start, span.End, new Diagnostic
        {
            Line = line, Column = column, EndLine = endLine, EndColumn = endColumn, Message = message, Severity = Severity.Warning, Code = code,
            Fixes = offered.Length > 0 ? offered : null, AtCursor = _atCursor ? true : null,
        }));
    }

    // ------------------------------------------------------------------------------------------------ nearest names

    /// <summary>The names at most two changes away (one for a short name; none for one of two letters), the nearest first.</summary>
    IEnumerable<string> Nearest(string name, IEnumerable<string> among)
    {
        var limit = Limit(name);
        return among.Distinct(StringComparer.Ordinal).Select(n => (Name: n, Distance: Distance(name, n, limit))).Where(x => x.Distance <= limit)
            .OrderBy(x => x.Distance).ThenBy(x => x.Name, StringComparer.Ordinal).Take(3).Select(x => x.Name);
    }

    /// <summary>Changes at which a name still counts as a slip of another.</summary>
    internal static int Limit(string name) => name.Length switch { < 3 => 0, < 6 => 1, _ => 2 };

    /// <summary>Whether <paramref name="other"/> is near enough to <paramref name="name"/> to be offered for it.</summary>
    public static bool Near(string name, string other) => Near(name, other, Limit(name));

    static bool Near(string a, string b, int limit) => Distance(a, b, limit) <= limit;

    /// <summary>
    /// Letters changed, added, left out or swapped with their neighbour between two names, whatever their case; past
    /// <paramref name="limit"/> only that it is more.
    /// </summary>
    internal static int Distance(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int limit)
    {
        if (Math.Abs(a.Length - b.Length) > limit) return limit + 1;
        var width = b.Length + 1;
        var buffer = width <= 256 ? stackalloc int[width * 3] : new int[width * 3];
        Span<int> before = buffer[..width], last = buffer[width..(2 * width)], row = buffer[(2 * width)..];
        for (var j = 0; j < width; j++) last[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            row[0] = i;
            var least = i;
            var x = char.ToLowerInvariant(a[i - 1]);
            for (var j = 1; j < width; j++)
            {
                var y = char.ToLowerInvariant(b[j - 1]);
                var d = Math.Min(Math.Min(row[j - 1], last[j]) + 1, last[j - 1] + (x == y ? 0 : 1));
                if (i > 1 && j > 1 && x == char.ToLowerInvariant(b[j - 2]) && y == char.ToLowerInvariant(a[i - 2])) d = Math.Min(d, before[j - 2] + 1);
                row[j] = d;
                least = Math.Min(least, d);
            }
            if (least > limit) return limit + 1;
            var spare = before; before = last; last = row; row = spare;
        }
        return last[b.Length];
    }

    /// <summary>1-based line and column of an offset, counted forward as the offsets are asked for.</summary>
    sealed class LineIndex(string text)
    {
        readonly List<int> _starts = [0];
        int _read;

        public (int Line, int Column) At(int offset)
        {
            while (_read < offset)
            {
                var next = text.AsSpan(_read, offset - _read).IndexOf('\n');
                if (next < 0) { _read = offset; break; }
                _read += next + 1;
                _starts.Add(_read);
            }
            var i = _starts.BinarySearch(offset);
            if (i < 0) i = ~i - 1;
            return (i + 1, offset - _starts[i] + 1);
        }
    }
}

/// <summary>How a quick fix lays out a clause it adds.</summary>
public static class Layout
{
    /// <summary>What goes before a new clause: the line break and indentation of the clause at <paramref name="offset"/> when that starts its line, else a space.</summary>
    public static string Lead(string text, int offset)
    {
        var start = offset;
        while (start > 0 && text[start - 1] is (' ' or '\t')) start--;
        if (start == 0 || text[start - 1] != '\n') return " ";
        return (start > 1 && text[start - 2] == '\r' ? "\r\n" : "\n") + text[start..offset];
    }
}
