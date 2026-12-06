using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>What a FROM item (or DML target) of a <see cref="StatementScope"/> is.</summary>
public enum ScopeItemKind
{
    /// <summary>A table or view: a schema object.</summary>
    Table,
    /// <summary>A parenthesized query with an alias.</summary>
    Derived,
    /// <summary>A set-returning / table function.</summary>
    Function,
    /// <summary>A name that is a CTE visible where it stands, not a schema object.</summary>
    CteReference,
}

/// <summary>
/// One FROM item or DML target of a statement, as token indices into the list given to <see cref="StatementScope.Read"/>.
/// Names are read through the caller's <c>nameOf</c>, so every engine keeps its own identifier rules.
/// </summary>
public sealed class ScopeItem
{
    internal ScopeItem(StatementScope owner) => _owner = owner;
    readonly StatementScope _owner;

    public required ScopeItemKind Kind { get; init; }
    /// <summary>The dotted name's identifier indices (empty for a derived table).</summary>
    public required IReadOnlyList<int> Chain { get; init; }
    /// <summary>The alias token's index, or -1.</summary>
    public int AliasIndex { get; init; } = -1;
    /// <summary>The target of INSERT [INTO] t (cols): owns its column list, not the columns of the query feeding it.</summary>
    public bool InsertTarget { get; init; }
    /// <summary>The CTE a <see cref="ScopeItemKind.CteReference"/> names (its name's index).</summary>
    public int CteIndex { get; init; } = -1;
    /// <summary>The token range of a derived table's query or a referenced CTE's body (start inclusive, end exclusive).</summary>
    internal (int Start, int End) Inner { get; init; } = (-1, -1);
    internal (int Start, int End) Level { get; init; }
    /// <summary>A target the caller added for the whole statement (<see cref="StatementScope.AddTarget"/>).</summary>
    internal bool StatementWide { get; init; }
    /// <summary>A function's column definition list or a derived table's column aliases, when written.</summary>
    internal IReadOnlyList<string>? ColumnNames { get; init; }

    /// <summary>The last name part's index (-1 for a derived table).</summary>
    public int NameIndex => Chain.Count > 0 ? Chain[^1] : -1;
    public string? Name => Chain.Count > 0 ? _owner.NameOf(Chain[^1]) : null;
    /// <summary>The qualifier before the name (schema, or database for MySQL), or null.</summary>
    public string? Schema => Chain.Count >= 2 ? _owner.NameOf(Chain[^2]) : null;
    public string? Alias => AliasIndex >= 0 ? _owner.NameOf(AliasIndex) : null;
}

/// <summary>
/// The query structure of one statement for the non-T-SQL engines (completion audit Phase 2 item 1, slice 1a): its FROM
/// items and DML targets with their aliases and query levels, and its CTEs, from the completion engine's own reader
/// (<see cref="PgScopeBuilder"/>, dialect facts from <see cref="PgCompletionRules"/>). Find usages, Rename and the name
/// under the cursor resolve names through it, as completion does: before, each reference finder read a statement as one
/// flat list of tables, so an inner alias resolved to the outer table and a CTE named like a table was the table.
/// </summary>
public sealed class StatementScope
{
    readonly List<Tok> _toks;
    /// <summary>The index of the statement's first token in the caller's list: every index in and out is the caller's.</summary>
    readonly int _base;
    readonly Scope _scope;
    readonly Func<int, string> _nameOf;
    readonly StringComparer _aliases;
    readonly StringComparer _tables;
    readonly bool _implicitLateral;
    readonly bool _cteSelfReference;
    readonly List<ScopeItem> _items = [];
    /// <summary>The item of each source, by <see cref="Source.Id"/>.</summary>
    readonly ScopeItem?[] _bySource;
    /// <summary>The names read so far (PostgreSQL folds each one with a new string): Qualifier compares every visible alias.</summary>
    readonly string?[] _names;
    readonly Dictionary<int, ScopeItem> _byName;
    readonly HashSet<int> _sourceNames;
    readonly List<(Cte Cte, int Index)> _ctes = [];

    StatementScope(List<Tok> toks, int start, Scope scope, Func<int, string> nameOf, StringComparer aliases, StringComparer tables, PgCompletionRules rules)
    {
        _toks = toks;
        _base = start;
        _scope = scope;
        _nameOf = nameOf;
        _aliases = aliases;
        _tables = tables;
        _implicitLateral = rules.ImplicitLateral;
        _cteSelfReference = rules.CteSelfReference;
        _bySource = new ScopeItem?[scope.Sources.Count];
        _byName = new(scope.Sources.Count + 4);
        _sourceNames = new(scope.Sources.Count * 2 + 4);
        _names = new string?[toks.Count];
    }

    /// <summary>The index of the token at <paramref name="offset"/> (the tokens are in text order), or -1.</summary>
    int IndexAt(int offset)
    {
        int lo = 0, hi = _toks.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var at = _toks[mid].Offset;
            if (at == offset) return _base + mid;
            if (at < offset) lo = mid + 1;
            else hi = mid - 1;
        }
        return -1;
    }

    bool TryIndexAt(int offset, out int index) => (index = IndexAt(offset)) >= 0;

    Tok T(int index) => _toks[index - _base];

    /// <summary>One past the statement's last token index.</summary>
    int End => _base + _toks.Count;

    internal string NameOf(int index) => _names[index - _base] ??= _nameOf(index);

    public IReadOnlyList<ScopeItem> Items => _items;

    /// <summary>
    /// Reads the statement <paramref name="tokens"/>[<paramref name="start"/>..<paramref name="end"/>): code tokens in the
    /// PostgreSQL family's kinds (comments may stay: they are never names). Every index in and out is an index into
    /// <paramref name="tokens"/>. <paramref name="nameOf"/> gives the name an identifier token stands for,
    /// <paramref name="aliases"/> compares aliases and CTE names, <paramref name="tables"/> compares table names.
    /// </summary>
    public static StatementScope Read(IReadOnlyList<PgToken> tokens, int start, int end, PgCompletionRules rules, Func<int, string> nameOf, StringComparer aliases, StringComparer tables) =>
        Read(tokens, static t => t, start, end, rules, nameOf, aliases, tables);

    /// <summary>
    /// <see cref="Read(IReadOnlyList{PgToken}, int, int, PgCompletionRules, Func{int, string}, StringComparer, StringComparer)"/>
    /// on an engine's own tokens, each mapped to the family's kinds as it is read: no copy of the whole document.
    /// </summary>
    public static StatementScope Read<T>(IReadOnlyList<T> tokens, Func<T, PgToken> toPg, int start, int end, PgCompletionRules rules, Func<int, string> nameOf, StringComparer aliases, StringComparer tables)
    {
        var toks = new List<Tok>(Math.Max(0, end - start));
        for (var i = start; i < end; i++)
        {
            var t = toPg(tokens[i]);
            toks.Add(new Tok(t.Kind, t.Offset, t.Length, t.Text));
        }
        Scope scope;
        using (PgCompletionRules.Use(rules)) scope = PgScopeBuilder.Build(toks);
        var result = new StatementScope(toks, start, scope, nameOf, aliases, tables, rules);
        result.Index();
        return result;
    }

    void Index()
    {
        foreach (var c in _scope.Ctes)
            if (TryIndexAt(c.Offset, out var at)) _ctes.Add((c, at));
        foreach (var s in _scope.Sources)
        {
            var level = (s.ScopeStart, s.ScopeEnd);
            var alias = s.AliasOffset >= 0 && TryIndexAt(s.AliasOffset, out var a) ? a : -1;
            ScopeItem item;
            if (s.Kind == SourceKind.Derived)
            {
                if (!TryIndexAt(s.Offset, out var open)) continue;
                var close = s.QueryEnd != int.MaxValue && TryIndexAt(s.QueryEnd, out var c) ? c : End;
                item = new ScopeItem(this)
                {
                    Kind = ScopeItemKind.Derived, Chain = [], AliasIndex = alias, Inner = (open + 1, close), Level = level,
                    ColumnNames = s.ColumnAliases,
                };
            }
            else
            {
                if (!TryIndexAt(s.Offset, out var last)) continue;
                var chain = ChainEndingAt(last);
                var kind = s.Kind == SourceKind.Function ? ScopeItemKind.Function : ScopeItemKind.Table;
                var cte = -1;
                var inner = (-1, -1);
                if (kind == ScopeItemKind.Table && chain.Count == 1 && !s.InsertTarget && _ctes.Count > 0 && CteVisible(NameOf(last), last) is var (def, defAt))
                {
                    kind = ScopeItemKind.CteReference;
                    cte = defAt;
                    inner = BodyOf(def);
                }
                item = new ScopeItem(this)
                {
                    Kind = kind, Chain = chain, AliasIndex = alias, InsertTarget = s.InsertTarget, CteIndex = cte, Inner = inner, Level = level,
                    ColumnNames = s.ColumnDefs?.Select(d => d.Name).ToList() ?? (IReadOnlyList<string>?)s.ColumnAliases,
                };
                if (kind != ScopeItemKind.Function) foreach (var k in chain) _sourceNames.Add(k);
                _byName.TryAdd(last, item);
            }
            _items.Add(item);
            _hasInsertTarget |= item.InsertTarget;
            _bySource[s.Id] = item;
        }
    }

    /// <summary>The token range of a CTE's body: after its '(' up to its ')'.</summary>
    (int, int) BodyOf(Cte cte)
    {
        var end = cte.BodyEnd != int.MaxValue && TryIndexAt(cte.BodyEnd, out var e) ? e : End;
        var start = cte.Body.Count > 0 && TryIndexAt(cte.Body[0].Offset, out var f) ? f : end;
        return (start, end);
    }

    List<int> ChainEndingAt(int last)
    {
        var first = last;
        while (first - 2 >= _base && T(first - 1).IsP(".") && T(first - 2).IsIdent) first -= 2;
        var chain = new List<int>();
        for (var k = first; k <= last; k += 2) chain.Add(k);
        return chain;
    }

    /// <summary>
    /// The CTE <paramref name="name"/> names at token <paramref name="at"/>: one of a WITH whose level holds it, defined
    /// before it — after its own body, or inside it under WITH RECURSIVE (or where the dialect needs no keyword,
    /// <see cref="PgCompletionRules.CteSelfReference"/>). Innermost WITH first.
    /// </summary>
    (Cte, int)? CteVisible(string name, int at)
    {
        var offset = T(at).Offset;
        (Cte, int)? best = null;
        foreach (var (c, idx) in _ctes)
        {
            if (!_aliases.Equals(NameOf(idx), name) || offset < c.ScopeStart || offset > c.ScopeEnd) continue;
            var visible = offset > c.BodyEnd || ((c.Recursive || _cteSelfReference) && offset > c.Offset);
            if (!visible) continue;
            if (best is not { } b || (long)c.ScopeEnd - c.ScopeStart < (long)b.Item1.ScopeEnd - b.Item1.ScopeStart) best = (c, idx);
        }
        return best;
    }

    /// <summary>
    /// A table, view or CTE target the reader does not see as a FROM item (DDL <c>ALTER TABLE t</c>, <c>REFERENCES t</c>,
    /// Oracle <c>DELETE t</c>, MySQL <c>INSERT t</c>): visible in the whole statement. Ignored when the name already is an item.
    /// </summary>
    public void AddTarget(int nameIndex, bool insertTarget = false, int aliasIndex = -1)
    {
        if (nameIndex < _base || nameIndex >= End || _byName.ContainsKey(nameIndex)) return;
        var chain = ChainEndingAt(nameIndex);
        var item = new ScopeItem(this)
        {
            Kind = ScopeItemKind.Table, Chain = chain, AliasIndex = aliasIndex, InsertTarget = insertTarget, Level = (int.MinValue, int.MaxValue), StatementWide = true,
        };
        _items.Add(item);
        _hasInsertTarget |= insertTarget;
        _statementWide.Add(item);
        _byName[nameIndex] = item;
        foreach (var k in chain) _sourceNames.Add(k);
    }

    /// <summary>The token is part of a FROM item's or target's name (a table, view or CTE reference): no column.</summary>
    public bool IsSourceName(int index) => _sourceNames.Contains(index);

    /// <summary>The item whose last name part is token <paramref name="index"/>.</summary>
    public ScopeItem? ItemAt(int index) => _byName.GetValueOrDefault(index);

    /// <summary>The item whose alias is token <paramref name="index"/>.</summary>
    public ScopeItem? AliasAt(int index) => _items.FirstOrDefault(i => i.AliasIndex == index);

    /// <summary>The items visible at token <paramref name="index"/>, innermost query level first; statement-wide targets last.</summary>
    public IReadOnlyList<ScopeItem> VisibleAt(int index)
    {
        var list = new List<ScopeItem>();
        var offset = T(index).Offset;
        if (Levels() is not { } levels) return VisibleAtByScan(index);
        VisibleFromTree(levels, offset, list);
        list.AddRange(_statementWide);
        return list;
    }

    /// <summary><see cref="VisibleAt"/> by a scan of every source, as before the level tree (tests compare the two).</summary>
    internal IReadOnlyList<ScopeItem> VisibleAtByScan(int index)
    {
        var list = new List<ScopeItem>();
        foreach (var s in _scope.VisibleAt(T(index).Offset, _implicitLateral))
            if (_bySource[s.Id] is { } item) list.Add(item);
        list.AddRange(_statementWide);
        return list;
    }

    /// <summary>The level tree was built (false: overlapping levels, every lookup scans).</summary>
    internal bool UsesLevelTree => Levels() != null;

    readonly List<ScopeItem> _statementWide = [];

    /// <summary>One query level: the sources that share a span, and the level around it (-1: none).</summary>
    sealed class Level(int start, int end)
    {
        public readonly int Start = start, End = end;
        public int Parent = -1;
        public readonly List<Source> Sources = [];
    }

    Level[]? _levels;
    /// <summary>The sources above which <see cref="VisibleAt"/> walks the level tree instead of scanning.</summary>
    internal const int TreeFrom = 32;
    /// <summary>Tests: walk the tree whatever the statement's size (set before the first lookup).</summary>
    internal bool ForceLevelTree { get; set; }
    int[]? _levelStarts;
    bool _levelsRead;

    /// <summary>
    /// The query levels as a tree, sorted by start (null when two levels overlap without nesting: then each lookup scans
    /// every source). <see cref="Scope.VisibleAt(int, bool)"/> scans all sources per lookup, so a statement of thousands
    /// of UNION ALL branches cost O(sources) per name: review 2026-12-06 measured Find 8× and LocalOccurrences 13× HEAD's
    /// time on 4000 branches. Levels that only touch (set operands share their operator's offset) count as apart: no
    /// name stands on an operator or a parenthesis.
    /// </summary>
    Level[]? Levels()
    {
        if (_levelsRead) return _levels;
        _levelsRead = true;
        // A few sources scan faster than a tree is built (the tree's sort and dictionary were 6 % of Find on 550 views).
        if (_scope.Sources.Count <= TreeFrom && !ForceLevelTree) return null;
        var bySpan = new Dictionary<(int, int), Level>();
        foreach (var s in _scope.Sources)
        {
            if (!bySpan.TryGetValue((s.ScopeStart, s.ScopeEnd), out var l)) bySpan[(s.ScopeStart, s.ScopeEnd)] = l = new Level(s.ScopeStart, s.ScopeEnd);
            l.Sources.Add(s);
        }
        var levels = bySpan.Values.ToArray();
        Array.Sort(levels, static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        var stack = new List<int>();
        for (var i = 0; i < levels.Length; i++)
        {
            var l = levels[i];
            while (stack.Count > 0 && levels[stack[^1]].End <= l.Start) stack.RemoveAt(stack.Count - 1);
            if (stack.Count > 0 && levels[stack[^1]].End < l.End) return null;
            l.Parent = stack.Count > 0 ? stack[^1] : -1;
            stack.Add(i);
        }
        _levelStarts = levels.Select(l => l.Start).ToArray();
        return _levels = levels;
    }

    /// <summary><see cref="Scope.VisibleAt(int, bool)"/> through the level tree: only the levels around <paramref name="offset"/> are read.</summary>
    void VisibleFromTree(Level[] levels, int offset, List<ScopeItem> list)
    {
        // The innermost level holding the offset is the last one starting at or before it, or one of its ancestors.
        var at = Array.BinarySearch(_levelStarts!, offset);
        if (at < 0) at = ~at - 1;
        else while (at + 1 < levels.Length && levels[at + 1].Start == offset) at++;
        while (at >= 0 && !(levels[at].Start <= offset && offset <= levels[at].End)) at = levels[at].Parent;
        if (at < 0) return;
        // As Scope.VisibleAt: a derived table around the offset is not visible, nor (without LATERAL) its whole level.
        List<Source>? around = null;
        for (var l = at; l >= 0; l = levels[l].Parent)
            foreach (var s in levels[l].Sources)
                if (s.Kind == SourceKind.Derived && s.Offset < offset && offset <= s.QueryEnd) (around ??= []).Add(s);
        for (var l = at; l >= 0; l = levels[l].Parent)
        {
            var level = levels[l];
            if (around != null && !_implicitLateral && around.Exists(d => !d.Lateral && d.ScopeStart == level.Start && d.ScopeEnd == level.End)) continue;
            foreach (var s in level.Sources)
                if ((around == null || !around.Contains(s)) && _bySource[s.Id] is { } item) list.Add(item);
        }
    }

    /// <summary>
    /// The item the qualifier at <paramref name="index"/> (<c>q.col</c>) names: the innermost visible alias, else an
    /// unaliased item with that name (a table or a CTE reference). Null when nothing visible has it.
    /// </summary>
    public ScopeItem? Qualifier(int index)
    {
        // One pass, innermost level first: an inner unaliased table hides an outer alias of the same name (review 2026-12-06).
        var name = NameOf(index);
        foreach (var item in VisibleAt(index))
        {
            if (item.AliasIndex >= 0) { if (_aliases.Equals(item.Alias, name)) return item; }
            else if (item.Chain.Count > 0 && (item.Kind == ScopeItemKind.CteReference ? _aliases : _tables).Equals(item.Name, name)) return item;
        }
        return null;
    }

    /// <summary>
    /// The items an unqualified column at <paramref name="index"/> may belong to: those of the innermost query level with
    /// at least one item that may have it (<paramref name="has"/>: true, or null when unknown — a derived table, a table
    /// the snapshot lacks). INSERT targets never own a bare name outside their column list. Empty when no level does.
    /// </summary>
    public IReadOnlyList<ScopeItem> Owners(int index, Func<ScopeItem, bool?> has)
    {
        foreach (var (owners, _) in OwnerLevels(index, has)) return owners;
        return [];
    }

    /// <summary>
    /// Each query level visible at <paramref name="index"/> with items that may have the column, innermost first; Known is
    /// true when one of them surely has it (<paramref name="has"/> true), false when all of them are unknown.
    /// </summary>
    IEnumerable<(List<ScopeItem> Owners, bool Known)> OwnerLevels(int index, Func<ScopeItem, bool?> has)
    {
        List<ScopeItem>? owners = null;
        var known = false;
        (int, int)? level = null;
        foreach (var item in VisibleAt(index))
        {
            if (item.InsertTarget) continue;
            if (level is { } l && item.Level != l && owners != null)
            {
                yield return (owners, known);
                owners = null;
                known = false;
            }
            level = item.Level;
            var h = has(item);
            if (h == false) continue;
            (owners ??= []).Add(item);
            known |= h == true;
        }
        if (owners != null) yield return (owners, known);
    }

    readonly Dictionary<(ScopeItem, string), bool?> _projects = [];

    /// <summary>
    /// Whether a derived table, CTE reference or function has a column <paramref name="column"/> (compared with
    /// <paramref name="names"/>): by the names it declares, else a derived table or CTE by its select list; null when that
    /// cannot tell (<c>*</c>, an unnamed expression that reads a column of that name). Review 2026-12-06: counting every
    /// derived table as unknown turned <c>SELECT status FROM orders JOIN (SELECT id …) d</c> into a possible hit, which
    /// Rename leaves unticked. A function without a column list has one column named by its alias (or itself) when it is
    /// scalar, and columns this reader cannot see when it returns a row type: those are not counted, as before slice 1a.
    /// </summary>
    public bool? Projects(ScopeItem item, string column, StringComparer names)
    {
        if (item.ColumnNames is { } declared) return declared.Contains(column, names);
        if (item.Kind == ScopeItemKind.Function) return names.Equals(column, item.Alias) || names.Equals(column, item.Name) ? null : false;
        if (item.Kind == ScopeItemKind.CteReference && _ctes.Find(c => c.Index == item.CteIndex).Cte?.ColumnNames is { } cteColumns)
            return cteColumns.Contains(column, names);
        if (item.Kind is not (ScopeItemKind.Derived or ScopeItemKind.CteReference)) return null;
        if (_projects.TryGetValue((item, column), out var known)) return known;
        return _projects[(item, column)] = SelectListHas(item.Inner.Start, item.Inner.End, column, names);
    }

    static readonly HashSet<string> SelectListEnd = new(["FROM", "INTO", "WHERE", "GROUP", "ORDER", "LIMIT", "UNION", "EXCEPT", "INTERSECT", "MINUS", "HAVING", "WINDOW", "OFFSET", "FETCH", "FOR", "BULK", "QUALIFY"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The first SELECT's list in tokens [start, end): true when an item is named <paramref name="column"/>, false when none is, null when unsure.</summary>
    bool? SelectListHas(int start, int end, string column, StringComparer names)
    {
        if (start < _base || end > End || start >= end) return null;
        var depth = 0;
        var at = -1;
        var with = false;
        for (var i = start; i < end && at < 0; i++)
        {
            var t = T(i);
            if (t.IsP("("))
            {
                // A parenthesized first operand, `(SELECT a …) UNION SELECT b …`, names the columns: the first SELECT at
                // depth 0 would be the second operand's (review 2026-12-06 round 2). Inside a WITH list a '(' after AS /
                // MATERIALIZED is a CTE body and one after the CTE name its column list.
                if (depth == 0 && !(with && i > start && (T(i - 1).Is("AS") || T(i - 1).Is("MATERIALIZED") || T(i - 1).IsIdent))) return null;
                depth++;
            }
            else if (t.IsP(")")) depth--;
            else if (depth == 0 && t.Kind == PgTokenKind.Word)
            {
                if (t.Is("SELECT")) at = i + 1;
                else if (t.Is("WITH")) with = true;
                // VALUES / TABLE name columns otherwise; a data-modifying CTE's columns are its RETURNING list.
                else if (t.Is("VALUES") || t.Is("TABLE") || t.Is("INSERT") || t.Is("UPDATE") || t.Is("DELETE") || t.Is("MERGE")) return null;
            }
        }
        if (at < 0) return null;
        if (at < end && (T(at).Is("DISTINCT") || T(at).Is("ALL") || T(at).Is("UNIQUE"))) at++;
        var itemStart = at;
        depth = 0;
        var unsure = false;
        for (var i = at; ; i++)
        {
            var stop = i >= end;
            if (!stop)
            {
                var t = T(i);
                if (t.IsP("(")) { depth++; continue; }
                if (t.IsP(")")) { if (--depth < 0) stop = true; else continue; }
                else if (depth > 0) continue;
                else if (t.IsP(";") || (t.Kind == PgTokenKind.Word && SelectListEnd.Contains(t.Text) && i > at)) stop = true;
                else if (!t.IsP(",")) continue;
            }
            // One item: [itemStart, i).
            if (i > itemStart)
            {
                switch (ItemName(itemStart, i, column, names))
                {
                    case true: return true;
                    case null: unsure = true; break;
                }
            }
            if (stop) break;
            itemStart = i + 1;
        }
        return unsure ? null : false;
    }

    /// <summary>A select-list item [a, b): true when it is named <paramref name="column"/> (<c>… AS column</c>, a column reference <c>[q.]column</c>), null for <c>*</c> or an expression that reads such a column under no alias (engines name those differently), else false.</summary>
    bool? ItemName(int a, int b, string column, StringComparer names)
    {
        var last = T(b - 1);
        if (last.IsP("*") || last.IsP(".*")) return null;
        if (b - a >= 2 && T(b - 2).Is("AS") && last.IsIdent) return names.Equals(NameOf(b - 1), column);
        var chain = last.IsIdent;
        for (var k = b - 2; chain && k >= a; k -= 2) chain = T(k).IsP(".") && k - 1 >= a && T(k - 1).IsIdent;
        if (chain && (b - a) % 2 == 1) return names.Equals(NameOf(b - 1), column);
        for (var k = a; k < b; k++)
            if (T(k).IsIdent && names.Equals(NameOf(k), column)) return null;
        return false;
    }

    /// <summary>The table items inside a derived table's query or a referenced CTE's body, at any depth (nested CTE references followed once).</summary>
    public IReadOnlyList<ScopeItem> TablesThrough(ScopeItem item)
    {
        // Cached per item: each unqualified name beside a derived table asks again, and the walk reads every item of the
        // statement (review 2026-12-06 round 3: quadratic on thousands of UNION ALL branches over derived tables).
        _through ??= new(ReferenceEqualityComparer.Instance);
        if (!_through.TryGetValue(item, out var list))
            _through[item] = list = TablesThrough(item, new HashSet<ScopeItem>(ReferenceEqualityComparer.Instance)).ToList();
        return list;
    }

    Dictionary<ScopeItem, List<ScopeItem>>? _through;
    /// <summary>An item is an INSERT target (set as items are added).</summary>
    bool _hasInsertTarget;

    IEnumerable<ScopeItem> TablesThrough(ScopeItem item, HashSet<ScopeItem> seen)
    {
        if (!seen.Add(item) || item.Inner.Start < 0) yield break;
        foreach (var inner in _items)
        {
            if (inner.StatementWide) continue;
            var at = inner.Chain.Count > 0 ? inner.Chain[0] : inner.Inner.Start - 1;
            if (at < item.Inner.Start || at >= item.Inner.End) continue;
            if (inner.Kind == ScopeItemKind.Table && !inner.InsertTarget) yield return inner;
            else if (inner.Kind is ScopeItemKind.CteReference or ScopeItemKind.Derived)
                foreach (var t in TablesThrough(inner, seen)) yield return t;
        }
    }

    /// <summary>The CTE definitions (their name's index) of the statement.</summary>
    public IEnumerable<int> CteDefinitions => _ctes.Select(c => c.Index);

    /// <summary>Token <paramref name="i"/> qualifies a name: <c>q.</c>, not itself after a dot.</summary>
    public bool IsQualifier(int i) => i >= _base && i + 1 < End && T(i).IsIdent && T(i + 1).IsP(".") && (i == _base || !T(i - 1).IsP("."));

    /// <summary>The INSERT target whose column list (<c>INSERT INTO t [alias] (a, b, …)</c>) holds token <paramref name="i"/>, or null.</summary>
    public ScopeItem? InsertColumnListAt(int i)
    {
        // Without an INSERT target the walk back to the statement's start finds nothing (it was O(statement) per name).
        if (!_hasInsertTarget) return null;
        var depth = 0;
        for (var j = i - 1; j >= _base; j--)
        {
            if (T(j).IsP(")")) depth++;
            else if (T(j).IsP("("))
            {
                if (depth > 0) { depth--; continue; }
                if (j - 1 < _base) return null;
                var item = ItemAt(j - 1) ?? AliasAt(j - 1);
                return item is { InsertTarget: true } ? item : null;
            }
        }
        return null;
    }

    /// <summary>
    /// How an unqualified column at <paramref name="index"/> refers to the target table (<paramref name="isTarget"/>):
    /// exact when the target is the only item of the innermost level that may have it, possible when other items of that
    /// level may have it too or when it comes through a derived table or CTE that reads the target; null when it does not.
    /// <paramref name="has"/>: whether an item has the column (null: unknown). <paramref name="lonelyTarget"/>: when no
    /// level has it, a statement's single item still owns it (<c>UPDATE t SET col</c> with a stale snapshot).
    /// </summary>
    public (RefConfidence Confidence, string? Reason)? Unqualified(int index, string column, Func<ScopeItem, bool> isTarget, Func<ScopeItem, bool?> has, bool lonelyTarget = false)
    {
        // An inner level whose items are all unknown (a table the snapshot lacks, a derived table that selects *) does not
        // hide an outer target: the hit is possible (review 2026-12-06; before, the search stopped there and lost it).
        string? shadowed = null;
        var any = false;
        foreach (var (owners, known) in OwnerLevels(index, has))
        {
            any = true;
            if (Decide(owners) is { } hit) return shadowed != null ? (RefConfidence.Possible, shadowed) : hit;
            if (known) return null;
            shadowed ??= $"{Label(owners[0])} in an inner query may have a column {column} too";
        }
        if (!any && lonelyTarget)
        {
            // Only a table: a lone derived table or CTE was read by its select list already (review 2026-12-06 round 2).
            var all = VisibleAt(index).Where(x => !x.InsertTarget).ToList();
            if (all.Count == 1 && all[0].Kind == ScopeItemKind.Table) return Decide(all);
        }
        return null;

        (RefConfidence, string?)? Decide(List<ScopeItem> owners)
        {
            if (owners.Any(o => o.Kind == ScopeItemKind.Table && isTarget(o)))
                return owners.Count == 1 ? (RefConfidence.Exact, null) : (RefConfidence.Possible, $"{owners.Count} tables in scope may have a column {column}");
            foreach (var o in owners)
                if (Through(o, isTarget) is { } reason) return (RefConfidence.Possible, reason);
            return null;
        }
    }

    string Label(ScopeItem item) => item.Alias ?? item.Name ?? "a derived table";

    /// <summary>
    /// How <c>q.col</c> (the qualifier at <paramref name="qualifier"/>) refers to the target table: Found is false when no
    /// visible item has that name or alias (the caller may know other qualifiers: a record, NEW / OLD, a package).
    /// </summary>
    public (bool Found, (RefConfidence Confidence, string? Reason)? Hit) Qualified(int qualifier, Func<ScopeItem, bool> isTarget)
    {
        if (Qualifier(qualifier) is not { } item) return (false, null);
        if (item.Kind == ScopeItemKind.Table) return (true, isTarget(item) ? (RefConfidence.Exact, null) : null);
        return (true, Through(item, isTarget) is { } reason ? (RefConfidence.Possible, reason) : null);
    }

    /// <summary>Why a column of a derived table or CTE may be the target's: its query reads the target table.</summary>
    string? Through(ScopeItem item, Func<ScopeItem, bool> isTarget)
    {
        if (item.Kind is not (ScopeItemKind.Derived or ScopeItemKind.CteReference) || !TablesThrough(item).Any(isTarget)) return null;
        return item.Kind == ScopeItemKind.Derived
            ? $"comes through the derived table {item.Alias ?? "(unnamed)"}: renaming the column there changes its name in the outer query"
            : $"comes through the CTE {NameOf(item.CteIndex)}: renaming the column there changes its name in the outer query";
    }

    /// <summary>
    /// The occurrences of the alias or CTE name at token <paramref name="at"/> (its definition or a use): the definition
    /// and every use that resolves to the same item or CTE, inner ones with the same name left out. Null when the token
    /// is neither.
    /// </summary>
    public IReadOnlyList<int>? LocalOccurrences(int at)
    {
        var item = AliasAt(at) ?? (IsQualifier(at) && Qualifier(at) is { AliasIndex: >= 0 } q ? q : null);
        if (item != null)
        {
            var list = new List<int> { item.AliasIndex };
            for (var i = _base; i < End; i++)
                if (IsQualifier(i) && _aliases.Equals(NameOf(i), item.Alias) && ReferenceEquals(Qualifier(i), item)) list.Add(i);
            return list.Distinct().Order().ToList();
        }
        var def = _ctes.Any(c => c.Index == at) ? at
            : ItemAt(at) is { Kind: ScopeItemKind.CteReference } r ? r.CteIndex
            : IsQualifier(at) && Qualifier(at) is { Kind: ScopeItemKind.CteReference, AliasIndex: < 0 } cq ? cq.CteIndex : -1;
        if (def < 0) return null;
        var uses = new List<int> { def };
        foreach (var x in _items)
            if (x.Kind == ScopeItemKind.CteReference && x.CteIndex == def) uses.Add(x.NameIndex);
        var name = NameOf(def);
        for (var i = _base; i < End; i++)
            if (IsQualifier(i) && _aliases.Equals(NameOf(i), name) && Qualifier(i) is { Kind: ScopeItemKind.CteReference, AliasIndex: < 0 } c && c.CteIndex == def) uses.Add(i);
        return uses.Distinct().Order().ToList();
    }
}
