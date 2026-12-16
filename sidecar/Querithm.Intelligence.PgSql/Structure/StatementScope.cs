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
    /// <summary>The schema a caller gave an unqualified target (<see cref="StatementScope.AddTarget"/>: SQLite's REFERENCES p in <c>CREATE TABLE aux.c</c>).</summary>
    internal string? SchemaGiven { get; init; }

    /// <summary>The last name part's index (-1 for a derived table).</summary>
    public int NameIndex => Chain.Count > 0 ? Chain[^1] : -1;
    public string? Name => Chain.Count > 0 ? _owner.NameOf(Chain[^1]) : null;
    /// <summary>The qualifier before the name (schema, or database for MySQL), or null.</summary>
    public string? Schema => Chain.Count >= 2 ? _owner.NameOf(Chain[^2]) : SchemaGiven;
    /// <summary>The name's third part from the end (DuckDB's catalog, SQL's database), or null.</summary>
    public string? Catalog => Chain.Count >= 3 ? _owner.NameOf(Chain[^3]) : null;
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
    readonly bool _recursiveForward;
    readonly bool _stringAliases;
    readonly Func<string, bool> _isReserved;
    readonly PgCompletionRules _rules;
    readonly List<ScopeItem> _items = [];
    /// <summary>The item of each source, by <see cref="Source.Id"/>.</summary>
    readonly ScopeItem?[] _bySource;
    /// <summary>The names read so far (PostgreSQL folds each one with a new string): Qualifier compares every visible alias.</summary>
    readonly string?[] _names;
    readonly Dictionary<int, ScopeItem> _byName;
    readonly HashSet<int> _sourceNames;
    readonly List<(Cte Cte, int Index)> _ctes = [];
    Dictionary<string, List<(Cte Cte, int Index)>>? _cteByName;

    StatementScope(List<Tok> toks, int start, Scope scope, Func<int, string> nameOf, StringComparer aliases, StringComparer tables, PgCompletionRules rules)
    {
        _toks = toks;
        _base = start;
        _scope = scope;
        _nameOf = nameOf;
        _rules = rules;
        _aliases = aliases;
        _tables = tables;
        _implicitLateral = rules.ImplicitLateral;
        _cteSelfReference = rules.CteSelfReference;
        _recursiveForward = rules.RecursiveForwardReference;
        _stringAliases = rules.StringAliases;
        _isReserved = rules.IsReserved;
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

    // What StatementStructure reads (Phase 2 slice 1c / 1d): the tokens and the facts this scope was built from.
    internal int First => _base;
    internal int Last => End;
    internal Tok TokenAt(int index) => T(index);
    internal PgCompletionRules Rules => _rules;
    internal StringComparer AliasNames => _aliases;
    internal StringComparer TableNames => _tables;

    StatementStructure? _structure;

    /// <summary>
    /// The statement's query levels, set operands, clauses and select items, read on first use: a reference search or a
    /// completion request, which needs the FROM items alone, never pays for them.
    /// </summary>
    public StatementStructure Structure => _structure ??= new StatementStructure(this);

    /// <summary>Tests: <see cref="Structure"/> was read.</summary>
    internal bool StructureRead => _structure != null;

    /// <summary>The derived table whose '(' is token <paramref name="open"/>.</summary>
    internal ScopeItem? DerivedAt(int open)
    {
        if (_byOpen == null)
        {
            _byOpen = [];
            foreach (var i in _items)
                if (i.Kind == ScopeItemKind.Derived) _byOpen.TryAdd(i.Inner.Start - 1, i);
        }
        return _byOpen.GetValueOrDefault(open);
    }

    Dictionary<int, ScopeItem>? _byOpen;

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
    /// One statement's code tokens (no whitespace or comments) read under <paramref name="rules"/> alone: names as the
    /// dialect reads them, compared as it compares them.
    /// </summary>
    public static StatementScope Read(IReadOnlyList<PgToken> code, PgCompletionRules rules) =>
        Read(code, 0, code.Count, rules, i => Name(code[i], rules), rules.Names, rules.RelationNames);

    static string Name(PgToken t, PgCompletionRules rules) =>
        t.Kind == PgTokenKind.QuotedIdent ? rules.Unquote(t.Text) : rules.FoldsUnquoted ? rules.Fold(t.Text) : t.Text;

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
            if (TryIndexAt(c.Offset, out var at))
            {
                _ctes.Add((c, at));
                // WITH w (a, b) AS …: the list declares w's columns, it reads none (OPEN-ITEMS 2026-12-06).
                if (c.ColumnNames != null) Declare(at + 1);
            }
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
            // JOIN (…) x (a, b) / f() AS x (a int): the list after the alias declares the item's columns (OPEN-ITEMS 2026-12-06:
            // each name there was a possible reference to a table of the same level).
            if ((s.ColumnAliases != null || s.ColumnDefs != null) && alias >= 0) Declare(alias + 1, definitions: s.ColumnDefs != null);
        }
    }

    readonly HashSet<int> _declared = [];

    /// <summary>The first token of each type a function's column definition list names (<c>AS x (a int, b app.money)</c>).</summary>
    readonly HashSet<int> _definitionTypes = [];

    /// <summary>
    /// Marks the identifiers of the parenthesized list at <paramref name="open"/> as declared names. In a column definition
    /// list (<paramref name="definitions"/>) only each element's first word is a name; the words after it are its type, a
    /// reference to a type (OPEN-ITEMS 2026-12-07: they were declared names, so F2 on a type there did nothing).
    /// </summary>
    void Declare(int open, bool definitions = false)
    {
        if (open >= End || !T(open).IsP("(")) return;
        var close = Match(open);
        if (!definitions)
        {
            for (var k = open + 1; k < close; k++)
                if (T(k).IsIdent) _declared.Add(k);
            return;
        }
        var expect = 0; // 0: the element's name, 1: its type's first word, 2: the rest of the element
        var depth = 0;
        for (var k = open + 1; k < close; k++)
        {
            if (T(k).IsP("(")) { depth++; continue; }
            if (T(k).IsP(")")) { depth--; continue; }
            if (depth > 0) continue;
            if (T(k).IsP(",")) { expect = 0; continue; }
            if (!T(k).IsIdent) continue;
            if (expect == 0) { _declared.Add(k); expect = 1; }
            else if (expect == 1) { _definitionTypes.Add(k); expect = 2; }
        }
    }

    /// <summary>The token starts a type in a function's column definition list (a type reference, not a column).</summary>
    public bool IsDefinitionType(int index) => _definitionTypes.Contains(index);

    /// <summary>
    /// The token is a name a column alias list or a CTE column list declares (<c>JOIN (…) x (a, b)</c>,
    /// <c>WITH w (a) AS …</c>): no reference to a table's column.
    /// </summary>
    public bool Declares(int index) => _declared.Contains(index);

    int[]? _match;

    /// <summary>The index of the ')' matching the '(' at <paramref name="open"/> (<see cref="End"/> while it is open): one pass over the statement, then a lookup.</summary>
    int Match(int open)
    {
        if (_match == null)
        {
            _match = new int[_toks.Count];
            var stack = new Stack<int>();
            for (var k = 0; k < _toks.Count; k++)
            {
                _match[k] = -1;
                if (_toks[k].IsP("(")) stack.Push(k);
                else if (_toks[k].IsP(")") && stack.Count > 0) _match[stack.Pop()] = _base + k;
            }
            while (stack.Count > 0) _match[stack.Pop()] = End;
        }
        return _match[open - _base] is var m and >= 0 ? m : End;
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
        // By name: thousands of CTEs that each read another cost a lookup, not a scan, each (review 2026-12-16: 3.5 s at 4,000).
        if (_cteByName == null)
        {
            _cteByName = new(_aliases);
            foreach (var cte in _ctes)
            {
                if (!_cteByName.TryGetValue(NameOf(cte.Index), out var same)) _cteByName[NameOf(cte.Index)] = same = [];
                same.Add(cte);
            }
        }
        if (!_cteByName.TryGetValue(name, out var named)) return null;
        foreach (var (c, idx) in named)
        {
            if (offset < c.ScopeStart || offset > c.ScopeEnd) continue;
            // PostgreSQL's WITH RECURSIVE also sees a CTE defined later in the list (OPEN-ITEMS 2026-12-06: it read the table),
            // SQLite with or without the keyword (measured, review 2026-12-16).
            var visible = offset > c.BodyEnd || ((c.Recursive || _cteSelfReference) && offset > c.Offset) || ((c.Recursive || _cteSelfReference) && _recursiveForward && c.With >= 0 && offset > c.With);
            if (!visible) continue;
            if (best is not { } b || (long)c.ScopeEnd - c.ScopeStart < (long)b.Item1.ScopeEnd - b.Item1.ScopeStart) best = (c, idx);
        }
        return best;
    }

    /// <summary>
    /// A table, view or CTE target the reader does not see as a FROM item (DDL <c>ALTER TABLE t</c>, <c>REFERENCES t</c>,
    /// Oracle <c>DELETE t</c>, MySQL <c>INSERT t</c>): visible in the whole statement. Ignored when the name already is an item.
    /// <paramref name="insertTarget"/>: it owns only the column list after it (INSERT, REFERENCES p (a)).
    /// <paramref name="schema"/>: the schema of an unqualified name when it is not the search path's.
    /// </summary>
    public void AddTarget(int nameIndex, bool insertTarget = false, int aliasIndex = -1, string? schema = null)
    {
        if (nameIndex < _base || nameIndex >= End || _byName.ContainsKey(nameIndex)) return;
        var chain = ChainEndingAt(nameIndex);
        var item = new ScopeItem(this)
        {
            Kind = ScopeItemKind.Table, Chain = chain, AliasIndex = aliasIndex, InsertTarget = insertTarget, Level = (int.MinValue, int.MaxValue), StatementWide = true,
            SchemaGiven = chain.Count == 1 ? schema : null,
        };
        _spans = null;
        _items.Add(item);
        _hasInsertTarget |= insertTarget;
        _statementWide.Add(item);
        _byName[nameIndex] = item;
        foreach (var k in chain) _sourceNames.Add(k);
    }

    /// <summary>The token is part of a FROM item's or target's name (a table, view or CTE reference): no column.</summary>
    public bool IsSourceName(int index) => _sourceNames.Contains(index);

    readonly HashSet<int> _references = [];

    /// <summary>
    /// A bare name that refers to a visible item by its alias or table name, not a column: MySQL's multi-table
    /// <c>DELETE a, b FROM t a JOIN u b …</c> (OPEN-ITEMS 2026-12-06: the a was read as a column and left out of the alias's
    /// highlight). <see cref="Qualifier"/> resolves it.
    /// </summary>
    public void AddReference(int index)
    {
        if (index >= _base && index < End && T(index).IsIdent) _references.Add(index);
    }

    /// <summary>The token is a reference <see cref="AddReference"/> added.</summary>
    public bool IsItemReference(int index) => _references.Contains(index);

    /// <summary>The item whose last name part is token <paramref name="index"/>.</summary>
    public ScopeItem? ItemAt(int index) => _byName.GetValueOrDefault(index);

    /// <summary>The item whose alias is token <paramref name="index"/>.</summary>
    public ScopeItem? AliasAt(int index) => _items.FirstOrDefault(i => i.AliasIndex == index);

    /// <summary>The items visible at token <paramref name="index"/>, innermost query level first; statement-wide targets last.</summary>
    public IReadOnlyList<ScopeItem> VisibleAt(int index) => Visible(index, Levels());

    /// <summary><see cref="VisibleAt"/> by a scan of every source, as before the level tree (tests compare the two).</summary>
    internal IReadOnlyList<ScopeItem> VisibleAtByScan(int index) => Visible(index, null);

    List<ScopeItem> Visible(int index, Level[]? levels)
    {
        var list = new List<ScopeItem>();
        var offset = T(index).Offset;
        if (levels != null) VisibleFromTree(levels, offset, list);
        else
            foreach (var s in _scope.VisibleAt(offset, _implicitLateral))
                if (_bySource[s.Id] is { } item) list.Add(item);
        list.AddRange(_statementWide);
        HideOwnLevelFromCteBodies(offset, list);
        return list;
    }

    /// <summary>
    /// The level tree was built: false when the statement has <see cref="TreeFrom"/> sources or fewer (a scan is cheaper)
    /// or when two levels overlap without nesting; then every lookup scans.
    /// </summary>
    internal bool UsesLevelTree => Levels() != null;

    /// <summary>A CTE body (the offsets of its first token and of its closing ')') and the body around it (-1: none).</summary>
    readonly record struct Body(int Start, int End, Cte Cte, int Parent);

    Body[]? _bodies;

    /// <summary>
    /// Inside a CTE's body the FROM items of the query its WITH belongs to are not visible: that query reads the CTE, the
    /// body cannot read its tables (OPEN-ITEMS 2026-12-06: the main query's FROM items spanned the whole statement, so a
    /// name the body's tables lack fell to the outer table). Levels around the WITH's own level stay visible (a WITH
    /// inside a correlated subquery). The bodies nest, so the walk goes up from the last one starting at or before the
    /// offset, as <see cref="VisibleFromTree"/> does.
    /// </summary>
    void HideOwnLevelFromCteBodies(int offset, List<ScopeItem> list)
    {
        if (_ctes.Count == 0 || list.Count == 0) return;
        var bodies = _bodies ??= BodyTree();
        int lo = 0, hi = bodies.Length - 1, at = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (bodies[mid].Start <= offset) { at = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        for (; at >= 0; at = bodies[at].Parent)
        {
            var b = bodies[at];
            if (offset > b.End) continue;
            var c = b.Cte;
            var kept = 0;
            for (var k = 0; k < list.Count; k++)
            {
                var item = list[k];
                if (!(item.Level.Start <= c.Offset && item.Level.End >= c.BodyEnd && item.Level.Start >= c.ScopeStart && item.Level.End <= c.ScopeEnd))
                    list[kept++] = item;
            }
            list.RemoveRange(kept, list.Count - kept);
        }
    }

    Body[] BodyTree()
    {
        var raw = new List<(int Start, int End, Cte Cte)>(_ctes.Count);
        foreach (var (c, _) in _ctes)
            if (c.Body.Count > 0) raw.Add((c.Body[0].Offset, c.BodyEnd, c));
        raw.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        var bodies = new Body[raw.Count];
        var stack = new List<int>();
        for (var i = 0; i < raw.Count; i++)
        {
            while (stack.Count > 0 && bodies[stack[^1]].End < raw[i].Start) stack.RemoveAt(stack.Count - 1);
            bodies[i] = new Body(raw[i].Start, raw[i].End, raw[i].Cte, stack.Count > 0 ? stack[^1] : -1);
            stack.Add(i);
        }
        return bodies;
    }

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
    /// The query levels as a tree, sorted by start (null when the statement has <see cref="TreeFrom"/> sources or fewer,
    /// or when two levels overlap without nesting: then each lookup scans every source). <see cref="Scope.VisibleAt(int, bool)"/> scans all sources per lookup, so a statement of thousands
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
        // ON CONFLICT … DO UPDATE SET c = excluded.c: the row proposed for insertion, shaped as the INSERT target.
        // A subquery in the clause sees it too (it is cut out of the clause's span, so the whole clause is kept apart).
        if (!string.Equals(name, "excluded", StringComparison.OrdinalIgnoreCase) || !_hasInsertTarget) return null;
        if (_spans == null) BuildSpans();
        foreach (var (start, end, owner) in _upserts)
            if (index >= start && index < end) return owner;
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
        // MySQL's ON DUPLICATE KEY UPDATE reads the INSERT target's columns beside those of the SELECT feeding it.
        var shared = _hasInsertTarget ? SharedOwnerAt(index) : null;
        foreach (var item in VisibleAt(index))
        {
            if (item.InsertTarget && !ReferenceEquals(item, shared)) continue;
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
                // x.from names a column; IS [NOT] DISTINCT FROM compares (OPEN-ITEMS 2026-12-06: both ended the list).
                else if (t.IsP(";") || (t.Kind == PgTokenKind.Word && SelectListEnd.Contains(t.Text) && i > at && !T(i - 1).IsP(".") && !DistinctFrom(i))) stop = true;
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

    bool DistinctFrom(int i) =>
        T(i).Is("FROM") && i - 2 >= _base && T(i - 1).Is("DISTINCT") && (T(i - 2).Is("IS") || (T(i - 2).Is("NOT") && i - 3 >= _base && T(i - 3).Is("IS")));

    /// <summary>
    /// Words before a string that make it an operand, a typed literal or a collation, not an alias: <c>DATE '2024-01-01'</c>,
    /// <c>name LIKE 'x'</c>, <c>a BETWEEN 'p' AND 'q'</c> (besides the dialect's reserved words; review 2026-12-07: a string
    /// after LIKE was read as the item's name).
    /// </summary>
    static readonly HashSet<string> LiteralPrefixes = new(
        ["DATE", "TIME", "TIMESTAMP", "INTERVAL", "COLLATE", "BINARY", "AS", "LIKE", "ILIKE", "REGEXP", "RLIKE", "GLOB", "MATCH", "ESCAPE",
         "AND", "OR", "XOR", "NOT", "IS", "IN", "BETWEEN", "DIV", "MOD", "SOUNDS", "THEN", "ELSE", "WHEN", "CASE", "MEMBER", "OF"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>A select-list item [a, b): true when it is named <paramref name="column"/> (<c>… AS column</c>, a column reference <c>[q.]column</c>), null for <c>*</c> or an expression that reads such a column under no alias (engines name those differently), else false.</summary>
    bool? ItemName(int a, int b, string column, StringComparer names)
    {
        var last = T(b - 1);
        if (last.IsP("*") || last.IsP(".*")) return null;
        if (b - a >= 2 && T(b - 2).Is("AS") && last.IsIdent) return names.Equals(NameOf(b - 1), column);
        if (_stringAliases && last.Kind == PgTokenKind.String && last.Text.Length >= 2)
        {
            // MySQL / SQLite: x AS 'n' and x 'n' name the item n (OPEN-ITEMS 2026-12-06: d had no column n, so an outer n
            // was an exact hit). Not after another string ('a' 'b' is one literal) or an operator, nor DATE '…'.
            var text = last.Text;
            var named = names.Equals(text[1..^1].Replace(new string(text[0], 2), text[0].ToString()), column);
            if (b - a >= 2)
            {
                var before = T(b - 2);
                if (before.Is("AS")) return named;
                if (before.IsP(")") || before.Kind == PgTokenKind.Number || before.Kind == PgTokenKind.QuotedIdent
                    || (before.Kind == PgTokenKind.Word && !LiteralPrefixes.Contains(before.Text) && !_isReserved(before.Text))) return named;
            }
            // A lone string: MySQL names the item by its text, SQLite by the literal as written; unsure when they match.
            else return named ? null : false;
        }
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
        // Cached per range: each unqualified name beside a derived table asks again, and every reference to one CTE reads
        // the same body (review 2026-12-06 round 3: quadratic on thousands of UNION ALL branches over derived tables).
        if (item.Inner.Start < 0) return [];
        _through ??= [];
        if (!_through.TryGetValue(item.Inner, out var list))
        {
            list = [];
            TablesThrough(item.Inner, [], list);
            _through[item.Inner] = list;
        }
        return list;
    }

    Dictionary<(int, int), List<ScopeItem>>? _through;
    /// <summary>An item is an INSERT target (set as items are added).</summary>
    bool _hasInsertTarget;
    /// <summary>The FROM items (not statement-wide) by the index they start at, sorted: <see cref="TablesThrough(ScopeItem)"/> binary-searches a range.</summary>
    ScopeItem[]? _byPosition;
    int[]? _positions;

    static int StartOf(ScopeItem item) => item.Chain.Count > 0 ? item.Chain[0] : item.Inner.Start - 1;

    /// <summary>
    /// The table items of <paramref name="range"/> in text order, nested ranges in place, each once. Iterative, with its own
    /// stack (OPEN-ITEMS 2026-12-07: one recursion per nested derived table, so 100,000 levels could overflow the stack and
    /// end the sidecar; and each level read the items of the levels inside it again).
    /// </summary>
    void TablesThrough((int Start, int End) range, HashSet<(int, int)> seen, List<ScopeItem> into)
    {
        if (!seen.Add(range)) return;
        if (_byPosition == null)
        {
            // Review 2026-12-06 round 4: each derived table or CTE reference scanned every item of the statement (O(n²) on
            // thousands of them); the items are indexed once and each range is found by binary search.
            var items = _items.Where(i => !i.StatementWide).ToArray();
            var keys = items.Select(StartOf).ToArray();
            Array.Sort(keys, items);
            (_byPosition, _positions) = (items, keys);
        }
        // Each frame: a range and the next position to read in it.
        var stack = new Stack<(int End, int At)>();
        stack.Push((range.End, LowerBound(_positions!, range.Start)));
        while (stack.Count > 0)
        {
            var (end, at) = stack.Pop();
            for (; at < _positions!.Length && _positions[at] < end; at++)
            {
                var inner = _byPosition[at];
                if (inner.Kind == ScopeItemKind.Table && !inner.InsertTarget) into.Add(inner);
                else if (inner.Kind is ScopeItemKind.CteReference or ScopeItemKind.Derived && inner.Inner.Start >= 0 && seen.Add(inner.Inner))
                {
                    // The rest of this range: past a derived table's body, which follows it; a CTE reference's body is elsewhere
                    // in the text (before it, or after under WITH RECURSIVE), so the range goes on right after the reference.
                    var resume = inner.Inner.Start > _positions[at] ? Math.Max(at + 1, LowerBound(_positions, inner.Inner.End)) : at + 1;
                    stack.Push((end, resume));
                    stack.Push((inner.Inner.End, LowerBound(_positions, inner.Inner.Start)));
                    break;
                }
            }
        }
    }

    /// <summary>The first position in <paramref name="sorted"/> holding a value at or above <paramref name="value"/>.</summary>
    static int LowerBound(int[] sorted, int value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (sorted[mid] < value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>The CTE definitions (their name's index) of the statement.</summary>
    public IEnumerable<int> CteDefinitions => _ctes.Select(c => c.Index);

    /// <summary>Token <paramref name="i"/> qualifies a name: <c>q.</c>, not itself after a dot.</summary>
    public bool IsQualifier(int i) => i >= _base && i + 1 < End && T(i).IsIdent && T(i + 1).IsP(".") && (i == _base || !T(i - 1).IsP("."));

    /// <summary>
    /// The INSERT target that owns token <paramref name="i"/> alone: in its column list (<c>INSERT INTO t [alias] (a, b, …)</c>,
    /// <c>REFERENCES p (a)</c>), or in an <c>ON CONFLICT … DO UPDATE SET …</c> outside a subquery. Null otherwise.
    /// </summary>
    public ScopeItem? InsertColumnListAt(int i) => _hasInsertTarget && SpanAt(i) is { Shared: false } span ? span.Owner : null;

    /// <summary>
    /// A token range a target owns: <paramref name="Shared"/> when the names there may also be the visible items' (MySQL's
    /// ON DUPLICATE KEY UPDATE).
    /// </summary>
    readonly record struct Span(int Start, int End, ScopeItem Owner, bool Shared);

    Span[]? _spans;
    int[]? _spanStarts;
    /// <summary>Each ON CONFLICT clause whole, subqueries included: where <c>excluded</c> names its INSERT target's row.</summary>
    readonly List<(int Start, int End, ScopeItem Owner)> _upserts = [];

    /// <summary>The span holding token <paramref name="i"/>, by binary search (they never overlap).</summary>
    Span? SpanAt(int i)
    {
        if (!_hasInsertTarget) return null;
        if (_spans == null) BuildSpans();
        var at = Array.BinarySearch(_spanStarts!, i);
        if (at < 0) at = ~at - 1;
        return at >= 0 && i < _spans![at].End ? _spans[at] : null;
    }

    ScopeItem? SharedOwnerAt(int i) => SpanAt(i) is { Shared: true } span ? span.Owner : null;

    /// <summary>
    /// Every INSERT target's owned ranges, read once per statement. Review 2026-12-06 round 4: the old lookup walked back to
    /// the statement's start for every bare name (O(n²): 2.7–3.6 s on 4000 UNION ALL branches under one INSERT).
    /// </summary>
    void BuildSpans()
    {
        var spans = new List<Span>();
        var targets = new List<ScopeItem>();
        _upserts.Clear();
        foreach (var item in _items)
        {
            if (!item.InsertTarget) continue;
            targets.Add(item);
            var open = (item.AliasIndex >= 0 ? item.AliasIndex : item.NameIndex) + 1;
            // INSERT INTO t (SELECT …): a parenthesized query, no column list (review 2026-12-07: its names were t's).
            if (open > _base && open < End && T(open).IsP("(") && !(open + 1 < End && (T(open + 1).Is("SELECT") || T(open + 1).Is("WITH") || T(open + 1).Is("VALUES") || T(open + 1).Is("TABLE") || T(open + 1).IsP("("))))
                spans.Add(new Span(open + 1, Match(open), item, false));
        }
        targets.Sort(static (a, b) => a.NameIndex.CompareTo(b.NameIndex));
        // INSERT … ON CONFLICT [(…)] DO UPDATE SET … (PostgreSQL, SQLite, DuckDB) and MySQL's ON DUPLICATE KEY UPDATE: the
        // INSERT target before it owns the clause (OPEN-ITEMS 2026-12-06: no level owned those names). SQLite's DDL
        // ON CONFLICT REPLACE is followed by none of '(', DO, ON CONSTRAINT.
        var parens = new Stack<int>();
        for (var i = _base; i + 1 < End; i++)
        {
            var t = T(i);
            if (t.IsP("(")) { parens.Push(i); continue; }
            if (t.IsP(")")) { if (parens.Count > 0) parens.Pop(); continue; }
            if (!t.Is("ON")) continue;
            int start;
            bool shared;
            if (T(i + 1).Is("CONFLICT") && i + 2 < End && (T(i + 2).IsP("(") || T(i + 2).Is("DO") || T(i + 2).Is("ON")))
            {
                start = i + 2;
                // ON CONFLICT ON CONSTRAINT name: a constraint's name, no column.
                if (T(start).Is("ON") && start + 2 < End && T(start + 1).Is("CONSTRAINT")) start += 3;
                shared = false;
            }
            else if (i + 3 < End && T(i + 1).Is("DUPLICATE") && T(i + 2).Is("KEY") && T(i + 3).Is("UPDATE"))
            {
                start = i + 4;
                shared = true;
            }
            else continue;
            var owner = LastBefore(targets, i);
            if (owner == null) continue;
            var end = parens.Count > 0 ? Match(parens.Peek()) : End;
            if (shared)
            {
                // The name before '=' at the top of the list is the target's alone (MySQL sets the inserted table's column
                // there); the values may read the SELECT's tables too (review 2026-12-07: both sides were shared).
                var from = start;
                var atItem = true;
                for (var k = start; k < end; k++)
                {
                    var tk = T(k);
                    if (tk.IsP("(")) { k = Match(k); atItem = false; continue; }
                    if (tk.IsP(",")) { atItem = true; continue; }
                    if (atItem && tk.IsIdent && k + 1 < end && T(k + 1).IsP("="))
                    {
                        if (k > from) spans.Add(new Span(from, k, owner, true));
                        spans.Add(new Span(k, k + 1, owner, false));
                        from = k + 1;
                    }
                    atItem = false;
                }
                if (end > from) spans.Add(new Span(from, end, owner, true));
            }
            else
            {
                // A subquery in the SET list or the WHERE is a level of its own: cut it out.
                _upserts.Add((start, end, owner));
                var from = start;
                for (var k = start; k < end; k++)
                {
                    if (!T(k).IsP("(") || k + 1 >= end || !(T(k + 1).Is("SELECT") || T(k + 1).Is("WITH"))) continue;
                    if (k > from) spans.Add(new Span(from, k, owner, false));
                    k = Match(k);
                    from = k + 1;
                }
                if (end > from) spans.Add(new Span(from, end, owner, false));
            }
            i = end - 1;
        }
        spans.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        _spans = [.. spans];
        _spanStarts = [.. spans.Select(s => s.Start)];
    }

    /// <summary>The target whose name comes last before token <paramref name="i"/> (targets sorted by name index).</summary>
    static ScopeItem? LastBefore(List<ScopeItem> targets, int i)
    {
        ScopeItem? last = null;
        foreach (var t in targets)
        {
            if (t.NameIndex >= i) break;
            last = t;
        }
        return last;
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
        var item = AliasAt(at) ?? ((IsQualifier(at) || _references.Contains(at)) && Qualifier(at) is { AliasIndex: >= 0 } q && _aliases.Equals(q.Alias, NameOf(at)) ? q : null);
        if (item != null)
        {
            var list = new List<int> { item.AliasIndex };
            for (var i = _base; i < End; i++)
                if ((IsQualifier(i) || _references.Contains(i)) && _aliases.Equals(NameOf(i), item.Alias) && ReferenceEquals(Qualifier(i), item)) list.Add(i);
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
