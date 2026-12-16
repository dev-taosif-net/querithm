using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql.Completion;

/// <summary>
/// Columns of sources, CTEs, temp tables and subqueries: the snapshot for real relations, the script for the rest.
/// Projection names follow PostgreSQL (an alias, else the column or function name; casts keep the inner name).
/// </summary>
/// <param name="others">
/// The snapshot of another database of the connection by its name as the server reads it, or null: no such database, or
/// nothing of it read yet (completion Phase 2 C6). Never loads from a server.
/// </param>
sealed class PgResolver(PgSchema? schema, PgDocument doc, int cursor, CancellationToken ct, Func<string, PgSchema?>? others = null)
{
    public PgSchema? Schema => schema;
    public PgDocument Doc => doc;
    readonly Dictionary<ScriptTable, List<Col>> _temps = [];
    readonly Dictionary<(ScriptTable, int), List<Col>> _tempsCut = [];
    readonly HashSet<object> _resolving = [];
    int _depth;

    /// <summary>
    /// Columns already worked out for a CTE or derived table, per scope that asked. Each select-list item's type reads
    /// the columns of the sources below it, so without this a chain of k CTEs (or nested derived tables) of n columns
    /// costs about n^(k-1) projections: 6 CTEs of 10 columns took 1.5 s on 2026-11-25. With it, each level is worked
    /// out once per scope. Callers only read the lists.
    /// </summary>
    readonly Dictionary<(object Key, Scope? Scope), List<Col>> _memo = [];

    /// <summary>
    /// <see cref="Guard"/> and the memo in one: only what <paramref name="work"/> worked out is kept. The guard's answer
    /// for a recursive reference or the depth limit (nothing) is not, so a shallower read of the same object works it out
    /// (Gemini review 2026-11-25; for CTEs and derived tables the per-scope key already kept them apart, for temp tables it
    /// did not).
    /// </summary>
    List<Col> GuardedMemo(object key, Scope? scope, Func<List<Col>> work)
    {
        ct.ThrowIfCancellationRequested();
        if (_memo.TryGetValue((key, scope), out var hit)) return hit;
        if (!Enter(key)) return [];
        try
        {
            var cols = work();
            _memo[(key, scope)] = cols;
            return cols;
        }
        finally { Exit(key); }
    }

    /// <summary>How many reads the depth limit has cut short so far (a recursive reference is not counted: it is the same from anywhere).</summary>
    int _cutoffs;

    bool Enter(object key)
    {
        if (_depth > 8) { _cutoffs++; return false; }
        if (!_resolving.Add(key)) return false;
        _depth++;
        return true;
    }

    void Exit(object key)
    {
        _depth--;
        _resolving.Remove(key);
    }

    /// <summary>
    /// A change of the script to the table <paramref name="schemaName"/>.<paramref name="name"/>: an unqualified name
    /// reaches a table created without a schema, in the default one, or a temporary one (pg_temp is on every search path).
    /// Fourth round (M9): names compare by the dialect's rules (DuckDB, MySQL and SQLite: case-insensitively).
    /// </summary>
    bool Names(ScriptTable t, string? schemaName, string name)
    {
        // The request's rules, not the cached document's: lower_case_table_names = 0 keeps `Sales` and `sales` apart.
        var names = PgCompletionRules.Current.RelationNames;
        if (!names.Equals(t.Name, name) || !Applies(t)) return false;
        if (schemaName == null) return t.Schema == null || t.Temporary || PgCompletionRules.Current.Unqualified(t.Schema);
        // Qualified: a temp table never stands for sales.t (review 2026-12-02); pg_temp.t reaches here unqualified.
        return t.Schema != null ? names.Equals(t.Schema, schemaName)
            : (!t.Temporary || !PgCompletionRules.Current.TempTablesApart) && names.Equals(schemaName, PgCompletionRules.Current.DefaultSchema);
    }

    /// <summary>
    /// A change written in a routine body happens when the routine runs, not where it is written: it counts only for a
    /// cursor inside that body (review 2026-12-02: a function's DROP TABLE hid the table from the rest of the script). A
    /// temporary table a body creates still counts everywhere, as it did before.
    /// </summary>
    bool Applies(ScriptTable t) =>
        t.Body.Start < 0 || (t.Change == TableChange.Create && t.Temporary) || (t.Body.Start < cursor && cursor <= t.Body.End);

    /// <summary>
    /// The script's last CREATE TEMP TABLE of this name before the cursor, or the unqualified DROP TABLE after it (which
    /// drops the temp table first); a permanent table of the same name created or dropped meanwhile does not count
    /// (review 2026-12-02: CREATE TEMP TABLE t; CREATE TABLE t; then pg_temp.t found nothing).
    /// </summary>
    ScriptTable? TempDefined(string name) =>
        doc.ScriptTablesNamed(name).LastOrDefault(t => t.Offset < cursor && Applies(t) && PgCompletionRules.Current.RelationNames.Equals(t.Name, name)
            && (t.Change == TableChange.Create && t.Temporary || t.Change == TableChange.Drop && t.Schema == null));

    /// <summary>The script's last CREATE TABLE or DROP TABLE of this table before the cursor; null when it has neither.</summary>
    public ScriptTable? Defined(string? schemaName, string name) =>
        doc.ScriptTablesNamed(name).LastOrDefault(t => t.Change is TableChange.Create or TableChange.Drop && t.Offset < cursor && Names(t, schemaName, name));

    /// <summary>The tables the script has created before the cursor and not dropped since (completion audit M6).</summary>
    public IEnumerable<ScriptTable> ScriptRelations => doc.ScriptTables
        .Where(t => t.Change is TableChange.Create or TableChange.Drop && t.Offset < cursor && Applies(t))
        // The default schema spelled out is the bare name: CREATE TABLE public.t …; DROP TABLE t drops it (review 2026-12-03).
        .GroupBy(t => (t.Schema != null && PgCompletionRules.Current.RelationNames.Equals(t.Schema, PgCompletionRules.Current.DefaultSchema) ? null : t.Schema, t.Name),
            new SchemaNameComparer(PgCompletionRules.Current.RelationNames))
        .Select(g => g.Last()).Where(t => t.Change == TableChange.Create);

    sealed class SchemaNameComparer(StringComparer names) : IEqualityComparer<(string? Schema, string Name)>
    {
        public bool Equals((string? Schema, string Name) a, (string? Schema, string Name) b) =>
            names.Equals(a.Name, b.Name) && (a.Schema == null ? b.Schema == null : b.Schema != null && names.Equals(a.Schema, b.Schema));
        public int GetHashCode((string? Schema, string Name) k) => names.GetHashCode(k.Name);
    }

    /// <summary>The columns the script's ALTER TABLE statements after <paramref name="since"/> (and before the cursor) add and drop.</summary>
    List<Col> Altered(string? schemaName, string name, int since, List<Col> cols)
    {
        foreach (var t in doc.ScriptTablesNamed(name))
        {
            if (t.Offset <= since || t.Offset >= cursor || t.Change is not (TableChange.AddColumns or TableChange.DropColumns) || !Names(t, schemaName, name)) continue;
            if (t.Change == TableChange.AddColumns)
            {
                var added = t.Columns.Select(ColumnDefinition).OfType<Col>().ToList();
                if (added.Count == 0) continue;
                cols = [.. cols.Where(c => !added.Any(a => doc.Rules.Names.Equals(a.Name, c.Name))), .. added];
            }
            else
            {
                var gone = t.Columns.Where(c => c.Count > 0 && c[0].IsIdent).Select(c => c[0].Name).ToHashSet(doc.Rules.Names);
                cols = cols.Where(c => !gone.Contains(c.Name)).ToList();
            }
        }
        return cols;
    }

    /// <summary>
    /// Guards recursion (a recursive CTE reading itself, a temp table AS SELECT from itself). Every nested resolution
    /// passes here, so this is where a cancelled request (a newer keystroke, the deadline) stops.
    /// </summary>
    T Guard<T>(object key, Func<T> work, T fallback)
    {
        ct.ThrowIfCancellationRequested();
        if (!Enter(key)) return fallback;
        try { return work(); }
        finally { Exit(key); }
    }

    public List<Col> Columns(Source src, Scope scope)
    {
        var cols = src.Kind switch
        {
            SourceKind.Derived => GuardedMemo(src, scope, () => Projection(src.Query!, scope)),
            SourceKind.Function => src.ColumnDefs ?? FunctionColumns(src),
            _ when src.Remote => [],
            _ => Relation(src.Schema, src.Name, scope, src.Offset, src.Database) ?? [],
        };
        if (src.ColumnAliases is { Length: > 0 } names)
            cols = cols.Select((c, i) => i < names.Length && names[i].Length > 0 ? c with { Name = names[i] } : c).ToList();
        return cols;
    }

    /// <summary>Where a source's columns come from, as the list says it: <c>o: sales.orders</c>, <c>r: CTE recent</c>.</summary>
    public string SourceText(Source src, Scope scope) => ColumnDetail.Source(src.Alias, src.Kind switch
    {
        SourceKind.Derived => "derived table",
        SourceKind.Function => src.Schema == null ? src.Name : $"{src.Schema}.{src.Name}",
        _ when src.Schema == null && scope.CteAt(src.Name, src.Offset) is { } cte => "CTE " + cte.Name,
        _ when src.Remote => string.Join('.', new[] { src.Schema, src.Name }.Where(x => x != null)),
        _ => PathOf(src.Database, src.Schema, src.Name),
    });

    /// <summary>The table a name means as the schema names it; as it is written for one the script created or nobody knows.</summary>
    public string PathOf(string? database, string? schemaName, string name) =>
        Defined(schemaName, name) == null && Locate(database, schemaName, name) is { } at ? ObjectPath(at.In, at.Object)
        : string.Join('.', new[] { database, schemaName, name }.Where(x => x != null));

    /// <summary><c>schema.name</c>, with the database of another one where the schema does not say it (tier 1: objectPath).</summary>
    string ObjectPath(PgSchema at, SnapObject o) =>
        (ReferenceEquals(at, schema) || o.Schema == at.Snapshot.Database ? "" : at.Snapshot.Database + ".") + o.Schema + "." + o.Name;

    List<Col> FunctionColumns(Source src)
    {
        var routines = src.Database != null && !IsCurrent(src.Database) ? [] : schema?.Routines(src.Schema, src.Name).ToList() ?? [];
        if (routines.FirstOrDefault(o => o.Columns is { Length: > 0 }) is { } tvf) return tvf.Columns!.Select(c => new Col(c.Name, c.Type)).ToList();
        // A scalar function in FROM yields one column named after the alias (or the function).
        var scalar = routines.FirstOrDefault();
        return scalar == null ? [] : [new Col(src.Alias ?? src.Name, TypeOf(scalar))];
    }

    readonly Dictionary<string, PgSchema?> _others = [];

    /// <summary>Another database's names, asked for once per request.</summary>
    PgSchema? Other(string database) => _others.TryGetValue(database, out var hit) ? hit : _others[database] = others?.Invoke(database);

    bool IsCurrent(string database) => schema == null || PgCompletionRules.Current.SchemaNames(database).Equals(database, schema.Snapshot.Database);

    /// <summary>
    /// The relation a name reaches, with the database that holds it: this one's, or the other one of the connection the name
    /// says (<see cref="PgCompletionRules.OtherDatabases"/>) — never this database's table for another one's name.
    /// </summary>
    (PgSchema In, SnapObject Object)? Locate(string? database, string? schemaName, string name)
    {
        static (PgSchema, SnapObject)? Find(PgSchema? s, string? schemaName, string name) => s?.Find(schemaName, name, s.IsRowset) is { } o ? (s, o) : null;
        var names = PgCompletionRules.Current.OtherDatabases;
        if (database != null && !IsCurrent(database)) return names == OtherDatabaseNames.BeforeSchema ? Find(Other(database), schemaName, name) : null;
        if (Find(schema, schemaName, name) is { } here) return here;
        if (database != null || schemaName == null) return null;
        return names switch
        {
            OtherDatabaseNames.AreSchemas => IsCurrent(schemaName) ? null : Find(Other(schemaName), schemaName, name),
            OtherDatabaseNames.BeforeSchema => Find(IsCurrent(schemaName) ? schema : Other(schemaName), "public", name),
            _ => null,
        };
    }

    /// <summary>
    /// How each source the cursor sees is named where its short name (<see cref="Source.Label"/>) does not mean it, because
    /// another source of that name stands at its FROM level (<c>FROM orders, crm.orders</c>: <c>orders.id</c> is ambiguous)
    /// or at one further in, which hides it: its full name in parts (<c>crm.orders.id</c>; each engine takes it), or null
    /// where it has none — an alias, a CTE, a derived table, or a full name that means another source too. A null one's
    /// columns cannot be written, so they are not offered. The same relation in a subquery and around it is one name for one
    /// table: it stays short and is not listed here. Tier 1: scopeNames (schemaIndex.ts).
    /// </summary>
    public Dictionary<Source, string[]?> ScopeNames(List<Source> visible, Scope scope)
    {
        var result = new Dictionary<Source, string[]?>();
        if (visible.Count < 2) return result;
        var rules = PgCompletionRules.Current;
        var names = rules.RelationNames;
        bool IsCte(Source s) => s is { Kind: SourceKind.Relation, Schema: null } && scope.CteAt(s.Name, s.Offset) != null;
        bool Real(Source s) => s is { Kind: SourceKind.Relation, Remote: false } && !IsCte(s);
        static string Written(Source s) => $"{s.Database}.{s.Schema}.{s.Name}{(s.Remote ? "@" : "")}";
        // What answers to each name: every source by its short one, and where the dialect keeps it, an aliased table's own.
        var answers = visible.Where(s => s.Label.Length > 0).Select(s => (Name: s.Label, Source: s))
            .Concat(rules.AliasedKeepsName ? visible.Where(s => s.Alias != null && (Real(s) || IsCte(s)) && !names.Equals(s.Alias, s.Name)).Select(s => (s.Name, Source: s)) : []);
        foreach (var group in answers.GroupBy(x => x.Name, x => x.Source, names))
        {
            var list = group.ToList();
            if (list.Count < 2) continue;
            var found = list.ToDictionary(s => s, s => Real(s) ? Locate(s.Database, s.Schema, s.Name) : null);
            bool Same(Source a, Source b)
            {
                if (a.Kind != SourceKind.Relation || b.Kind != SourceKind.Relation || IsCte(a) != IsCte(b)) return false;
                return (found[a], found[b]) switch
                {
                    ({ } x, { } y) => ReferenceEquals(x.Object, y.Object),
                    (null, null) => names.Equals(Written(a), Written(b)),
                    _ => false, // one of them is not known (a database not read yet): another table
                };
            }
            static bool Within(Source r, Source s) => r.ScopeStart >= s.ScopeStart && r.ScopeEnd <= s.ScopeEnd;
            static bool Beside(Source r, Source s) => r.ScopeStart == s.ScopeStart && r.ScopeEnd == s.ScopeEnd;
            List<Source> Rivals(Source s) => [.. list.Where(r => !ReferenceEquals(r, s) && Within(r, s) && !Same(s, r))];
            // ClickHouse: no name reaches a table whose own name is another one's alias beside it (`orders y, items orders`).
            foreach (var s in list)
                if (!names.Equals(s.Label, group.Key) && list.Any(r => !ReferenceEquals(r, s) && names.Equals(r.Label, group.Key) && Within(r, s) && !Same(s, r))) result[s] = null;
            // The full name of `s` means `r` too.
            bool Answers(Source r, Source s, (PgSchema In, SnapObject Object) at) =>
                rules.QueryHasAnySchema && !r.Remote && (IsCte(r) || r.Kind == SourceKind.Derived)
                || rules.ShorterNameAnswers && r.Alias == null && Real(r) && Beside(r, s) && r.Offset < s.Offset && r.Database == null && (r.Schema == null || names.Equals(r.Schema, at.Object.Schema))
                || rules.AliasHasSchema && r.Alias != null && found[r] is { } f && ReferenceEquals(f.In, at.In) && f.Object.Schema == at.Object.Schema;
            var apart = list.Any(s => s.Alias == null && found[s] is { } f && !ReferenceEquals(f.In, schema));
            foreach (var s in list)
            {
                if (!names.Equals(s.Label, group.Key) || result.ContainsKey(s)) continue;
                var rivals = Rivals(s);
                if (rivals.Count == 0) continue;
                // The same relation further in keeps the short name: its columns are listed there, not under a second name here.
                if (list.Any(r => Within(r, s) && !Within(s, r) && names.Equals(r.Label, group.Key) && Same(s, r) && Rivals(r).Count == 0)) { result[s] = null; continue; }
                if (found[s] is not { } at || s.Alias != null || rivals.Any(r => Answers(r, s, at))) result[s] = null;
                else result[s] = [.. apart && at.Object.Schema != at.In.Snapshot.Database ? new[] { at.In.Snapshot.Database } : [], at.Object.Schema, at.Object.Name];
            }
            // The same relation further in has no name: its full one means something else there, for this one too.
            foreach (var s in list)
                if (names.Equals(s.Label, group.Key) && result.GetValueOrDefault(s) is { } && list.Any(r => Within(r, s) && !Within(s, r) && Same(s, r) && result.TryGetValue(r, out var full) && full == null && (r.Alias == null || rules.AliasedKeepsName)))
                    result[s] = null;
        }
        return result;
    }

    /// <summary>
    /// A name in FROM: a CTE in scope, a table the script created (or dropped) before the cursor, then the snapshot — with
    /// the columns the script's ALTER TABLE statements added or dropped since (completion audit M6).
    /// </summary>
    public List<Col>? Relation(string? schemaName, string name, Scope? scope, int at, string? database = null)
    {
        // The script's own changes are to this database's tables; a three-part name may say another one.
        if (database != null && !IsCurrent(database)) return Locate(database, schemaName, name) is { } far ? Named(far) : null;
        if (schemaName == null && scope?.CteAt(name, at) is { } cte) return CteColumns(cte, scope);
        // pg_temp.t: only a temp table the script created, never the snapshot or a permanent table.
        if (schemaName != null && string.Equals(schemaName, "pg_temp", StringComparison.OrdinalIgnoreCase))
            return TempDefined(name) is { Change: TableChange.Create } temp ? Altered(null, name, temp.Offset, TempColumns(temp)) : null;
        var defined = Defined(schemaName, name);
        if (defined is { Change: TableChange.Drop }) return null;
        var snap = Locate(null, schemaName, name) is { } near ? Named(near) : null;
        if (defined != null)
        {
            // A definition this reader cannot follow (PARTITION OF, OF type, …) reads as no columns: the snapshot's, if any,
            // are nearer the truth than none (review 2026-12-02).
            var created = TempColumns(defined);
            return Altered(schemaName, name, defined.Offset, created.Count == 0 && snap != null ? snap : created);
        }
        return snap == null ? null : Altered(schemaName, name, -1, snap);
    }

    /// <summary>A found relation's columns (a synonym's are its target's); null where the snapshot lists none.</summary>
    static List<Col>? Named((PgSchema In, SnapObject Object) at) =>
        at.In.Resolve(at.Object) is { Columns: { } cols } ? cols.Select(c => new Col(c.Name, c.Type, c.Pk, PgSchema.IsSystem(at.Object) || (at.Object.Kind == ObjectKind.View && PgCompletionRules.Current.ViewNullUnknown) ? null : c.Nullable)).ToList() : null;

    public bool IsRelation(string? schemaName, string name, Scope? scope, int at, string? database = null)
    {
        if (database != null && !IsCurrent(database)) return Locate(database, schemaName, name) != null;
        if (schemaName == null && scope?.CteAt(name, at) != null) return true;
        if (schemaName != null && string.Equals(schemaName, "pg_temp", StringComparison.OrdinalIgnoreCase))
            return TempDefined(name) is { Change: TableChange.Create };
        return Defined(schemaName, name) is { } d ? d.Change == TableChange.Create : Locate(null, schemaName, name) != null;
    }

    /// <summary>A CTE's columns; its body also sees the CTEs of <paramref name="scope"/> (a later CTE reading an earlier one).</summary>
    public List<Col> CteColumns(Cte cte, Scope? scope = null) => GuardedMemo(cte, scope, () =>
    {
        var cols = Projection(cte.Body, scope);
        if (cte.ColumnNames is { Length: > 0 } names)
            cols = names.Select((n, i) => new Col(n, i < cols.Count ? cols[i].Type : null)).Where(c => c.Name.Length > 0).ToList();
        return cols;
    });

    public List<Col> TempColumns(ScriptTable t)
    {
        ct.ThrowIfCancellationRequested();
        if (_temps.TryGetValue(t, out var cached)) return cached;
        var depth = _depth;
        // Fourth round (H10): an answer the depth limit cut short is short for the caller too — counted as a cutoff, so the
        // caller does not keep its own answer as the full one.
        if (_tempsCut.TryGetValue((t, depth), out var cut)) { _cutoffs++; return cut; }
        if (!Enter(t)) return [];
        var cutoffs = _cutoffs;
        List<Col> cols;
        try { cols = TempDefinition(t); }
        finally { Exit(t); }
        // The full answer is kept per table. One the depth limit cut short somewhere below holds only for reads with the
        // same depth left, so it is kept per (table, depth) — before, it was kept per table, and the chain t12 → … → t3
        // left t3 empty for a direct read of t3 later in the same request (Gemini review 2026-11-25). Never recomputing
        // a (table, depth) keeps the cost linear (audit H1).
        if (_cutoffs == cutoffs) _temps[t] = cols;
        else _tempsCut[(t, depth)] = cols;
        return cols;
    }

    List<Col> TempDefinition(ScriptTable t)
    {
        var d = t.Definition;
        if (d.Count == 0) return [];
        // CREATE TABLE t LIKE other (MySQL / MariaDB).
        if (d[0].Is("LIKE") && d.Count >= 2) return LikeColumns(d, 1, t.Offset);
        if (d[0].IsP("("))
        {
            var match = PgScopeBuilder.Matches(d);
            var list = new List<Col>();
            foreach (var item in PgScopeBuilder.Split(d, 1, match[0]))
            {
                if (item.Count == 0 || !item[0].IsIdent) continue;
                // CREATE TABLE t (LIKE other) (PostgreSQL, DuckDB).
                if (item[0].Is("LIKE") && item.Count >= 2) { list.AddRange(LikeColumns(item, 1, t.Offset)); continue; }
                if (ColumnDefinition(item) is { } c) list.Add(c);
            }
            // CREATE TABLE t (a, b) AS SELECT …: the list names the query's columns.
            if (match[0] + 1 < d.Count && AsQuery(d, match[0] + 1) is { Count: > 0 } named && list.All(c => c.Type == null))
            {
                var cols = Projection(named);
                return list.Select((c, i) => new Col(c.Name, i < cols.Count ? cols[i].Type : null)).ToList();
            }
            return list;
        }
        return Projection(AsQuery(d, 0));
    }

    /// <summary>The query after AS (or MySQL's bare SELECT) of a CREATE TABLE definition, from <paramref name="from"/>.</summary>
    static List<Tok> AsQuery(List<Tok> d, int from)
    {
        var depth = 0;
        for (var i = from; i < d.Count; i++)
        {
            if (d[i].IsP("(")) depth++;
            else if (d[i].IsP(")")) depth--;
            else if (depth == 0 && d[i].Is("AS")) return d.GetRange(i + 1, d.Count - i - 1);
            else if (depth == 0 && (d[i].Is("SELECT") || d[i].Is("WITH") || d[i].Is("VALUES"))) return d.GetRange(i, d.Count - i);
        }
        return [];
    }

    List<Col> LikeColumns(List<Tok> item, int at, int offset)
    {
        if (at >= item.Count || !item[at].IsIdent) return [];
        var chain = PgScopeBuilder.Chain(item, at);
        return Relation(chain.Count >= 2 ? item[chain[^2]].Name : null, item[chain[^1]].Name, null, offset) ?? [];
    }

    /// <summary>A column definition (<c>name type [constraints]</c>); null for a table constraint.</summary>
    static Col? ColumnDefinition(List<Tok> item)
    {
        if (item.Count == 0 || !item[0].IsIdent || PgDocument.StartsConstraint(item, alter: false)) return null;
        var end = 1;
        while (end < item.Count && !(item[end].Kind == PgTokenKind.Word && TypeEnd.Contains(item[end].Text))) end++;
        return new Col(item[0].Name, PgScopeBuilder.Join(item, 1, end));
    }

    static readonly HashSet<string> TypeEnd = new(["NOT", "NULL", "DEFAULT", "PRIMARY", "REFERENCES", "CHECK", "UNIQUE", "CONSTRAINT", "GENERATED", "COLLATE",
        "AUTO_INCREMENT", "AUTOINCREMENT", "COMMENT", "AFTER", "FIRST", "IDENTITY", "AS"], StringComparer.OrdinalIgnoreCase);

    static readonly HashSet<string> ListEnd = new(["FROM", "INTO", "WHERE", "GROUP", "ORDER", "LIMIT", "UNION", "EXCEPT", "INTERSECT", "HAVING", "WINDOW", "OFFSET", "FETCH", "FOR", "RETURNING", "ON", "LOOP"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The output columns of a query (SELECT list, VALUES, TABLE, or a DML statement's RETURNING). A nested query also
    /// sees the CTEs of its enclosing <paramref name="outer"/> scope; its own CTEs shadow them.
    /// </summary>
    public List<Col> Projection(List<Tok> q, Scope? outer = null)
    {
        if (q.Count == 0) return [];
        var verb = -1;
        var depth = 0;
        for (var i = 0; i < q.Count && verb < 0; i++)
        {
            if (q[i].IsP("(")) depth++;
            else if (q[i].IsP(")")) depth--;
            else if (depth == 0 && (q[i].Is("SELECT") || q[i].Is("VALUES") || q[i].Is("TABLE") || q[i].Is("INSERT") || q[i].Is("UPDATE") || q[i].Is("DELETE") || q[i].Is("MERGE")))
                verb = i;
        }
        if (verb < 0) return [];
        var scope = PgScopeBuilder.Build(q);
        if (outer is { Ctes.Count: > 0 }) scope = new Scope { Sources = scope.Sources, Ctes = [.. scope.Ctes, .. outer.Ctes] };
        if (q[verb].Is("VALUES"))
        {
            if (verb + 1 >= q.Count || !q[verb + 1].IsP("(")) return [];
            var row = PgScopeBuilder.Split(q, verb + 2, PgScopeBuilder.Matches(q)[verb + 1]);
            return row.Select((item, i) => new Col($"column{i + 1}", Literal(item))).ToList();
        }
        if (q[verb].Is("TABLE"))
        {
            if (verb + 1 >= q.Count || !q[verb + 1].IsIdent) return [];
            var chain = PgScopeBuilder.Chain(q, verb + 1);
            return Relation(chain.Count >= 2 ? q[chain[^2]].Name : null, q[chain[^1]].Name, scope, q[verb].Offset) ?? [];
        }
        var start = verb + 1;
        if (!q[verb].Is("SELECT"))
        {
            // Data-modifying CTE: its RETURNING list.
            start = -1;
            depth = 0;
            for (var i = verb; i < q.Count; i++)
            {
                if (q[i].IsP("(")) depth++;
                else if (q[i].IsP(")")) depth--;
                else if (depth == 0 && q[i].Is("RETURNING")) { start = i + 1; break; }
            }
            if (start < 0) return [];
        }
        if (start < q.Count && (q[start].Is("DISTINCT") || q[start].Is("ALL")))
        {
            start++;
            if (start + 1 < q.Count && q[start].Is("ON") && q[start + 1].IsP("(")) start = PgScopeBuilder.Matches(q)[start + 1] + 1;
        }
        var end = start;
        depth = 0;
        for (; end < q.Count; end++)
        {
            if (q[end].IsP("(")) depth++;
            else if (q[end].IsP(")")) depth--;
            else if (depth == 0 && (q[end].IsP(";") || (q[end].Kind == PgTokenKind.Word && ListEnd.Contains(q[end].Text) && !(q[end].Is("ON") && start == end)))) break;
        }
        var cols = new List<Col>();
        foreach (var item in PgScopeBuilder.Split(q, start, end))
        {
            if (item.Count == 0) continue;
            if (StarColumns(item, scope) is { } star)
            {
                cols.AddRange(star);
                continue;
            }
            if (Item(item, scope) is { } c) cols.Add(c);
        }
        return cols;
    }

    /// <summary>
    /// A select-list item that stands for many columns, or null: `*`, `t.*` (also `s.t.*`), and DuckDB's star modifiers
    /// and COLUMNS expression — `* EXCLUDE (a, b)`, `* REPLACE (expr AS a)`, `* RENAME (a AS b)`, `COLUMNS(*)`,
    /// `COLUMNS('regex')` (completion audit, low item: they gave no columns, or one made-up column named COLUMNS, to a CTE
    /// or derived table read from outside). A form it cannot read (a COLUMNS lambda, an unknown modifier) gives none: an
    /// offered name the result does not have would be a wrong insertion.
    /// </summary>
    List<Col>? StarColumns(List<Tok> item, Scope scope, int depth = 0)
    {
        var duck = PgCompletionRules.Current.StarExpressions;
        if (duck && item.Count >= 3 && item[0].Is("COLUMNS") && item[1].IsP("(") && PgScopeBuilder.Matches(item)[1] == item.Count - 1)
            return depth >= MaxColumnsNesting ? [] : ColumnsExpression(item.GetRange(2, item.Count - 3), scope, depth + 1);
        // The star: `*` first, or `.*` (one operator token, or '.' then '*') after a name chain.
        int k;
        List<Col> all;
        if (item[0].IsP("*"))
        {
            k = 1;
            all = [];
            foreach (var src in scope.VisibleAt(item[0].Offset).Where(s => !s.InsertTarget)) all.AddRange(Columns(src, scope));
        }
        else
        {
            var i = 0;
            while (i < item.Count && (item[i].IsIdent || item[i].IsP("."))) i++;
            int after;
            if (i > 0 && i < item.Count && item[i].IsP(".*")) after = i + 1;
            else if (i > 1 && item[i - 1].IsP(".") && i < item.Count && item[i].IsP("*")) { after = i + 1; i--; }
            // Another form (PostgreSQL `(t).*`, `(f(x)).*`): the caller's Item gives its one unnamed placeholder, which is
            // never offered but holds its place in an alias list `AS d(a, b)` (review 2026-12-08).
            else return null;
            if (!item[i - 1].IsIdent) return null;
            var label = item[i - 1].Name;
            k = after;
            all = scope.VisibleAt(item[0].Offset).FirstOrDefault(s => PgCompletionRules.Current.RelationNames.Equals(s.Label, label)) is { } src ? Columns(src, scope) : [];
        }
        // Not the table's own columns any more: an outer join or a UNION may make them nullable.
        all = all.ConvertAll(c => c.Nullable == null ? c : c with { Nullable = null });
        return k == item.Count ? all : duck ? StarModifiers(all, item, k, scope) ?? [] : null;
    }

    /// <summary>EXCLUDE / REPLACE / RENAME after a star, in order; null when a token is not one of them.</summary>
    List<Col>? StarModifiers(List<Col> cols, List<Tok> item, int k, Scope scope)
    {
        var names = doc.Rules.Names;
        var match = PgScopeBuilder.Matches(item);
        while (k < item.Count)
        {
            var word = item[k];
            if (!(word.Is("EXCLUDE") || word.Is("REPLACE") || word.Is("RENAME")) || k + 1 >= item.Count) return null;
            List<List<Tok>> entries;
            if (item[k + 1].IsP("("))
            {
                var close = match[k + 1];
                if (close <= k + 1 || close >= item.Count) return null;
                entries = PgScopeBuilder.Split(item, k + 2, close).Where(e => e.Count > 0).ToList();
                if (entries.Count == 0) return null; // `EXCLUDE ()` is no DuckDB syntax
                k = close + 1;
            }
            else if (word.Is("EXCLUDE") && item[k + 1].IsIdent)
            {
                var end = k + 1;
                while (end + 2 < item.Count && item[end + 1].IsP(".") && item[end + 2].IsIdent) end += 2;
                entries = [item.GetRange(k + 1, end - k)];
                k = end + 1;
            }
            else return null;
            foreach (var e in entries)
            {
                if (word.Is("EXCLUDE"))
                {
                    if (!e[^1].IsIdent) return null;
                    var name = e[^1].Name;
                    cols = cols.Where(c => !names.Equals(c.Name, name)).ToList();
                    continue;
                }
                // REPLACE (expr AS name), RENAME (old AS new): the name after AS.
                if (e.Count < 3 || !e[^2].Is("AS") || !e[^1].IsIdent) return null;
                var target = e[^1].Name;
                if (word.Is("REPLACE"))
                {
                    var type = Expr(e[..^2], scope, 0).Type;
                    cols = cols.Select(c => names.Equals(c.Name, target) ? c with { Type = type } : c).ToList();
                }
                else
                {
                    // `old AS new` or `t.old AS new` (qualified as EXCLUDE may be).
                    if (!e[^3].IsIdent || PgScopeBuilder.Chain(e, 0) is not { } oldChain || oldChain[^1] != e.Count - 3) return null;
                    var old = e[^3].Name;
                    cols = cols.Select(c => names.Equals(c.Name, old) ? c with { Name = target } : c).ToList();
                }
            }
        }
        return cols;
    }

    /// <summary>
    /// DuckDB COLUMNS(…): `*` (with its modifiers) or a string, a regular expression the column names are matched
    /// against as DuckDB does (a match anywhere in the name). The pattern is the user's: read with the non-backtracking
    /// engine under a time limit, and one it cannot read gives no columns. Anything else (a lambda, a list) gives none.
    /// </summary>
    /// <summary>COLUMNS(COLUMNS(…)) deeper than this gives no columns: each level recursed once, so a few thousand
    /// levels in a document overflowed the stack and ended the sidecar (review 2026-12-08).</summary>
    const int MaxColumnsNesting = 8;

    List<Col>? ColumnsExpression(List<Tok> args, Scope scope, int depth)
    {
        if (args.Count == 0) return [];
        // A star in any spelling (`*`, `t.*`, `t . *`, with modifiers) or a nested COLUMNS: StarColumns reads it; anything
        // else but one string (a lambda, a list) gives none (Gemini review 2026-12-08: `t . *` gave none).
        if (args.Count != 1 || args[0].Kind != PgTokenKind.String || args[0].Text.Length < 2) return StarColumns(args, scope, depth) ?? [];
        var pattern = args[0].Text[1..^1].Replace("''", "'");
        if (ColumnPattern(pattern) is not { } re) return [];
        var all = new List<Col>();
        foreach (var src in scope.VisibleAt(args[0].Offset).Where(s => !s.InsertTarget)) all.AddRange(Columns(src, scope));
        try { return all.Where(c => re.IsMatch(c.Name)).ToList(); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return []; }
    }

    /// <summary>
    /// COLUMNS patterns, built once each (one per keystroke otherwise; the build is not cancellable): at most 64 kept, the
    /// cache emptied when full. Null for a pattern the non-backtracking engine cannot read (invalid, a backreference or a
    /// lookaround) or longer than 1,000 characters.
    /// </summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.RegularExpressions.Regex?> ColumnPatterns = new(StringComparer.Ordinal);

    static System.Text.RegularExpressions.Regex? ColumnPattern(string pattern)
    {
        if (pattern.Length > 1_000) return null;
        if (ColumnPatterns.TryGetValue(pattern, out var hit)) return hit;
        System.Text.RegularExpressions.Regex? re;
        try
        {
            re = new System.Text.RegularExpressions.Regex(pattern,
                System.Text.RegularExpressions.RegexOptions.NonBacktracking | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { re = null; }
        if (ColumnPatterns.Count >= 64) ColumnPatterns.Clear();
        ColumnPatterns[pattern] = re;
        return re;
    }

    static readonly HashSet<string> NotAliasWords = new(["END", "NULL", "TRUE", "FALSE", "ASC", "DESC", "AND", "OR", "NOT", "IS", "THEN", "ELSE"], StringComparer.OrdinalIgnoreCase);

    public const string Unnamed = "?column?";

    /// <summary>One select-list item: its output name (<see cref="Unnamed"/> where PostgreSQL has none) and type.</summary>
    Col? Item(List<Tok> it, Scope scope)
    {
        string? alias = null;
        var expr = it;
        if (it.Count >= 2 && it[^2].Is("AS") && it[^1].IsIdent) { alias = it[^1].Name; expr = it[..^2]; }
        else if (it.Count >= 2 && it[^1].IsIdent && !(it[^1].Kind == PgTokenKind.Word && (NotAliasWords.Contains(it[^1].Text) || PgCompletionRules.Current.IsReserved(it[^1].Text)))
                 && (it[^2].IsIdent || it[^2].IsP(")") || it[^2].Kind is PgTokenKind.Number or PgTokenKind.String))
        { alias = it[^1].Name; expr = it[..^1]; }
        var (name, type) = Expr(expr, scope, 0);
        // Unnamed (?column?) still holds its place for an alias list: (SELECT 1, 2) AS d(a, b).
        return new Col(alias ?? name ?? Unnamed, type);
    }

    /// <summary>The deepest CAST / function argument an expression's name and type are read through.</summary>
    const int MaxExprDepth = 32;

    (string? Name, string? Type) Expr(List<Tok> e, Scope scope, int level)
    {
        if (e.Count == 0 || level > MaxExprDepth) return (null, null);
        ct.ThrowIfCancellationRequested();
        // expr::type — the outermost cast decides the type; the name is the innermost expression's. Fourth round (H5): the
        // casts are peeled in a loop (x::int::int … 10,000 times recursed once per cast and copied the rest each time).
        string? castType = null;
        var end = e.Count;
        while (true)
        {
            var depth = 0;
            var cast = -1;
            for (var i = end - 1; i > 0 && cast < 0; i--)
            {
                if (e[i].IsP(")")) depth++;
                else if (e[i].IsP("(")) depth--;
                else if (depth == 0 && e[i].IsP("::")) cast = i;
            }
            if (cast < 0) break;
            castType ??= PgScopeBuilder.Join(e, cast + 1, end);
            end = cast;
        }
        if (castType != null) return (Expr(e.GetRange(0, end), scope, level + 1).Name, castType);
        if (e[0].IsIdent && PgScopeBuilder.Chain(e, 0) is var chain && chain[^1] == e.Count - 1)
            return (e[^1].Name, ColumnType(chain.Select(k => e[k].Name).ToList(), scope, e[0].Offset));
        if (e[0].Is("CAST") && e.Count > 2 && e[1].IsP("("))
        {
            var close = PgScopeBuilder.Matches(e)[1];
            var asAt = -1;
            var depth = 0;
            for (var i = 2; i < close; i++)
            {
                if (e[i].IsP("(")) depth++;
                else if (e[i].IsP(")")) depth--;
                else if (depth == 0 && e[i].Is("AS")) asAt = i;
            }
            return asAt < 0 ? (null, null) : (Expr(e.GetRange(2, asAt - 2), scope, level + 1).Name, PgScopeBuilder.Join(e, asAt + 1, close));
        }
        if (e[0].Is("CASE")) return ("case", null);
        if (e[0].IsIdent && PgScopeBuilder.Chain(e, 0) is var fn && fn[^1] + 1 < e.Count && e[fn[^1] + 1].IsP("(") && PgScopeBuilder.Matches(e)[fn[^1] + 1] == e.Count - 1)
        {
            var fname = e[fn[^1]].Name;
            var args = PgScopeBuilder.Split(e, fn[^1] + 2, e.Count - 1);
            return (fname, FunctionType(fn.Count >= 2 ? e[fn[^2]].Name : null, fname, args, scope, level));
        }
        return e.Count == 1 ? (null, Literal(e)) : (null, null);
    }

    static string? Literal(List<Tok> e) => e.Count != 1 ? null : e[0] switch
    {
        { Kind: PgTokenKind.Number } n => n.Text.Contains('.') || n.Text.Contains('e') || n.Text.Contains('E') ? "numeric" : "integer",
        { Kind: PgTokenKind.String } => "text",
        var w when w.Is("TRUE") || w.Is("FALSE") => "boolean",
        _ => null,
    };

    /// <summary>
    /// A routine's result type. A built-in's (schema "", PgCompletionRules.BuiltinRoutines) ReturnType is signature help's
    /// description text ("returns ANY[] — Returns a list…"), never a type (review 2026-12-03).
    /// </summary>
    static string? TypeOf(SnapObject o) => o.Schema.Length == 0 ? null : o.ReturnType;

    string? FunctionType(string? schemaName, string name, List<List<Tok>> args, Scope scope, int level)
    {
        // Lower case: Oracle folds names to upper case, and MySQL / SQLite / DuckDB keep them as typed.
        switch (name.ToLowerInvariant())
        {
            case "count" or "row_number" or "rank" or "dense_rank" or "ntile": return "bigint";
            case "sum" or "avg": return "numeric";
            case "now" or "statement_timestamp" or "clock_timestamp" or "transaction_timestamp": return "timestamp with time zone";
            case "lower" or "upper" or "concat" or "concat_ws" or "format" or "string_agg" or "trim" or "substring" or "replace" or "left" or "right" or "md5": return "text";
            case "json_agg" or "json_build_object" or "to_json": return "json";
            case "jsonb_agg" or "jsonb_build_object" or "to_jsonb": return "jsonb";
            case "gen_random_uuid": return "uuid";
            case "length" or "char_length": return "integer";
            case "coalesce" or "max" or "min" or "nullif" or "greatest" or "least" or "abs" or "round":
                return args.Count > 0 ? Expr(args[0], scope, level + 1).Type : null;
        }
        return schema?.Routines(schemaName, name).Select(TypeOf).FirstOrDefault(t => t != null);
    }

    /// <summary>col / q.col / s.t.col against the sources visible at <paramref name="at"/>.</summary>
    public string? ColumnType(List<string> parts, Scope scope, int at)
    {
        var col = parts[^1];
        if (parts.Count == 1)
        {
            foreach (var src in scope.VisibleAt(at).Where(s => !s.InsertTarget))
                if (Columns(src, scope).FirstOrDefault(c => doc.Rules.Names.Equals(c.Name, col)) is { } c) return c.Type;
            return null;
        }
        if (parts.Count == 2 && scope.VisibleAt(at).FirstOrDefault(s => PgCompletionRules.Current.RelationNames.Equals(s.Label, parts[0])) is { } q)
            return Columns(q, scope).FirstOrDefault(c => doc.Rules.Names.Equals(c.Name, col))?.Type;
        var table = parts[^2];
        var sch = parts.Count >= 3 ? parts[^3] : null;
        return Relation(sch, table, scope, at, parts.Count >= 4 ? parts[^4] : null)?.FirstOrDefault(c => doc.Rules.Names.Equals(c.Name, col))?.Type;
    }
}
