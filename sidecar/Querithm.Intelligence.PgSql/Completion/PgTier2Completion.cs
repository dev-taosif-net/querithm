using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql.Completion;

/// <summary>
/// Tier-2 completion and signature help for PostgreSQL (§9): scope-aware on tokens, not a full parse. Columns through
/// aliases, CTEs, derived tables, LATERAL and DML targets; PL/pgSQL variables, parameters and record fields; temp tables
/// the script creates; INSERT column lists; named arguments of CALL / function calls. Anything it cannot place yields
/// nothing, and the webview's tier 1 answers alone.
/// </summary>
public static class PgTier2Completion
{
    /// <summary>
    /// An empty answer leaves tier 1 alone. A cancelled request (<paramref name="ct"/>: a newer one for the document, or
    /// its deadline) throws instead, so the webview never caches an empty answer for a word it still shows.
    /// </summary>
    public static CompletionItem[] Complete(CompleteParams p, ISchemaSource source, CancellationToken ct)
    {
        using var cancel = Tier2Cancellation.Use(ct); // the tokenizers and splitters below stop on it too
        try { return Run(p, source, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { Report(e); return []; }
    }

    public static SignatureHelp Signature(SignatureParams p, ISchemaSource source, CancellationToken ct)
    {
        using var cancel = Tier2Cancellation.Use(ct);
        try { return Sig(p, source, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { Report(e); return new SignatureHelp { Signatures = [] }; }
    }

    /// <summary>
    /// Told about an exception tier 2 swallowed (the answer is then empty and tier 1 answers alone): the host logs it, so a
    /// resolver bug is no longer only a missing list (completion audit 2026-11-25, low). The message may hold document
    /// text — the host scrubs it and logs at Debug. Never throws back into completion.
    /// </summary>
    public static Action<Exception>? OnError { get; set; }

    internal static void Report(Exception e)
    {
        try { OnError?.Invoke(e); }
        catch { /* a logging failure must not change the answer */ }
    }

    static SchemaSnapshot? Snapshot(ISchemaSource source, string? profileId, string? database)
    {
        try { return source.Get(profileId, database); }
        catch (Exception e) when (e is not OperationCanceledException) { Report(e); return null; }
    }

    /// <summary>
    /// Another database of the connection (completion Phase 2 C6): only one whose snapshot the cache holds, so a name that is
    /// no database — or one nothing was read of — never adds an entry, and nothing here asks a server. The webview starts
    /// the read (store/snapshots.ts otherDatabase) and says in the list that it runs.
    /// </summary>
    static PgSchema? OtherDatabase(ISchemaSource source, string? profileId, string name)
    {
        try
        {
            var names = PgCompletionRules.Current.SchemaNames(name);
            return source.Databases(profileId).FirstOrDefault(d => names.Equals(d, name)) is { } known ? PgSchema.For(source.Get(profileId, known)) : null;
        }
        catch (Exception e) when (e is not OperationCanceledException) { Report(e); return null; }
    }

    static readonly SchemaSnapshot NoSnapshot = new() { ProfileId = "", Database = "", Objects = [], Fks = [] };

    /// <summary>The snapshot's names; without one, the dialect's built-in routines alone (SQLite's work before any connection).</summary>
    static PgSchema? SchemaOf(ISchemaSource source, string? profileId, string? database) =>
        PgSchema.For(Snapshot(source, profileId, database) ?? (PgCompletionRules.Current.BuiltinRoutines.Count > 0 ? NoSnapshot : null));

    sealed class Items
    {
        readonly Dictionary<string, CompletionItem> _items = new(StringComparer.Ordinal);
        public void Add(string label, CompletionKind kind, string? detail, string sort, string? insert = null, string? doc = null, bool pk = false, bool outer = false)
        {
            if (label.Length == 0 || label.EndsWith(PgResolver.Unnamed, StringComparison.Ordinal) || _items.ContainsKey(label)) return;
            _items[label] = new CompletionItem
            {
                Label = label, Kind = kind, Detail = detail, SortText = sort + label, InsertText = insert == label ? null : insert, Documentation = doc,
                Pk = pk ? true : null, Outer = outer ? true : null,
            };
        }
        public CompletionItem[] ToArray() => _items.Values.ToArray();
    }

    static CompletionItem[] Run(CompleteParams p, ISchemaSource source, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(p.Text)) return [];
        ct.ThrowIfCancellationRequested();
        var offset = Math.Clamp(p.Offset, 0, p.Text.Length);
        if (PgDocument.At(p.Text, p.DocId, offset) is not { } doc) return []; // in a string or comment that runs on
        var ctx = PgCompletionContext.At(doc, offset);
        if (ctx == null) return [];
        var schema = SchemaOf(source, p.ProfileId, p.Database);
        var r = new PgResolver(schema, doc, ctx.WordStart, ct, name => OtherDatabase(source, p.ProfileId, name));
        var scope = PgScopeBuilder.Build(ctx.Statement);
        // A routine's names: PL/pgSQL's dollar-quoted bodies, a MySQL stored program, an Oracle PL/SQL unit (audit M12).
        var vars = ctx.InBody ? PlpgsqlBlockScanner.Scan(ctx.Header, ctx.Code, ctx.WordStart, r)
            : ctx.Routine.Count > 0 ? RoutineScope.Variables(ctx.Routine, ctx.WordStart, r)
            : ctx.Unit.Count > 0 ? RoutineScope.Variables(ctx.Unit, ctx.WordStart, r) : [];
        var items = new Items();
        var word = CompletionMatch.WordBefore(p.Text, offset); // what the answer is filtered by (CompletionFilter)
        var b = ctx.Before;
        var prev = b.Count > 0 ? b[^1] : default;

        // q.| / s.t.| — and Oracle's :NEW.| / :OLD.| in a trigger body (a bind token).
        if (b.Count >= 2 && prev.IsP(".") && b[^2] is { Kind: PgTokenKind.Param } bind && bind.Text.Length > 1 && bind.Text[0] == ':')
        {
            Qualified([PgCompletionRules.Current.Fold(bind.Text[1..])], ctx, scope, vars, r, items, word, ct);
            return items.ToArray();
        }
        if (b.Count >= 2 && prev.IsP(".") && b[^2].IsIdent)
        {
            var chain = new List<string> { b[^2].Name };
            for (var k = b.Count - 3; k >= 1 && b[k].IsP(".") && b[k - 1].IsIdent; k -= 2) chain.Insert(0, b[k - 1].Name);
            Qualified(chain, ctx, scope, vars, r, items, word, ct);
            return items.ToArray();
        }
        if (TypePosition(ctx, b))
        {
            Types(schema, items);
            return items.ToArray();
        }
        if (prev.Is("AS") || DeclaringName(ctx, b)) return [];

        var match = PgScopeBuilder.Matches(b);
        var open = -1;
        for (var k = b.Count - 1; k >= 0; k--) if (b[k].IsP("(") && match[k] == b.Count) { open = k; break; }
        var argStart = open >= 0 && (prev.IsP("(") || prev.IsP(","));
        if (open >= 1 && argStart && ListColumns(b, open, scope, r) is { } columnList)
        {
            foreach (var c in columnList.Columns) items.Add(c.Name, CompletionKind.Column, Detail(c, columnList.Label), "0", PgIdent.Quote(c.Name), $"{columnList.Label}.{c.Name}", pk: c.Pk);
            return items.ToArray();
        }
        if (open >= 1 && argStart && InsertTarget(b, open) is { } target)
        {
            var listed = new HashSet<string>(b.Skip(open + 1).Where(t => t.IsIdent).Select(t => t.Name), PgCompletionRules.Current.Names);
            foreach (var c in r.Relation(target.Schema, target.Name, scope, b[open].Offset, target.Database) ?? [])
                if (!listed.Contains(c.Name)) items.Add(c.Name, CompletionKind.Column, Detail(c, r.PathOf(target.Database, target.Schema, target.Name)), "0", PgIdent.Quote(c.Name), $"{target.Name}.{c.Name}", pk: c.Pk);
            return items.ToArray();
        }
        if (open >= 1 && argStart && PgCompletionRules.Current.NamedArguments && Call(b, open, schema) is { Count: > 0 } routines)
        {
            var named = new HashSet<string>(Enumerable.Range(open + 1, Math.Max(0, b.Count - open - 2)).Where(k => b[k].IsIdent && b[k + 1].IsP("=>")).Select(k => b[k].Name), PgCompletionRules.Current.Names);
            foreach (var o in routines)
            {
                // A built-in's parameter names are display text ("STR1 VARCHAR2", "[len]"), no names to pass by (review 2026-12-03).
                if (o.Schema.Length == 0) continue;
                foreach (var prm in o.Params ?? [])
                    if (prm.Name.Length > 0 && (o.Kind == ObjectKind.Proc || !prm.Output) && !named.Contains(prm.Name))
                        items.Add($"{prm.Name} =>", CompletionKind.Parameter, prm.Type + (prm.HasDefault ? " (optional)" : ""), "0", $"{PgIdent.Quote(prm.Name)} => ", $"{o.Schema}.{o.Name}");
            }
        }
        if (ObjectPosition(b))
        {
            Relations(ctx, scope, r, schema, items, word, ct);
            return items.ToArray();
        }
        if (b.Count == 0 && !ctx.InBody) return items.ToArray(); // a statement starts: keywords are tier 1's
        Expression(ctx, scope, vars, r, items);
        return items.ToArray();
    }

    static void Qualified(List<string> chain, PgCompletionContext ctx, Scope scope, List<Var> vars, PgResolver r, Items items, string word, CancellationToken ct)
    {
        var visible = scope.VisibleAt(ctx.WordStart);
        if (chain.Count == 1)
        {
            var q = chain[0];
            // An unaliased name that is no relation (FROM sales.| while typing) leaves the schema reading below.
            var names = PgCompletionRules.Current.Names;
            // A FROM item's label (table name or alias) compares as table names do (MySQL lower_case_table_names = 0: `ORDERS.`
            // is not `orders`, Gemini review 2026-12-08).
            var labels = PgCompletionRules.Current.RelationNames;
            if ((visible.FirstOrDefault(s => labels.Equals(s.Label, q) && !s.InsertTarget) ?? visible.FirstOrDefault(s => labels.Equals(s.Label, q))) is { } src &&
                !(src is { Kind: SourceKind.Relation, Alias: null } && !r.IsRelation(src.Schema, src.Name, scope, src.Offset, src.Database)))
            {
                var source = r.SourceText(src, scope);
                foreach (var c in r.Columns(src, scope)) items.Add(c.Name, CompletionKind.Column, Detail(c, source), "0", PgIdent.Quote(c.Name), $"{src.Label}.{c.Name}", pk: c.Pk);
                return;
            }
            if (vars.LastOrDefault(v => names.Equals(v.Name, q)) is { Fields: { } fields } rec) // MySQL / MariaDB names ignore case
            {
                foreach (var c in fields()) items.Add(c.Name, CompletionKind.Column, c.Type, "0", PgIdent.Quote(c.Name), $"{rec.Name}.{c.Name}", pk: c.Pk);
                return;
            }
            // NEW.| / OLD.| in a trigger (SQLite, MySQL / MariaDB, Oracle; audit M12), excluded.| in ON CONFLICT … DO UPDATE
            // (PostgreSQL, SQLite, DuckDB; audit M11), MySQL's row alias (INSERT … VALUES (…) AS new ON DUPLICATE KEY UPDATE
            // x = new.|): the rows of the table the statement writes.
            if (RowOf(q, ctx, scope, r) is { } row)
            {
                foreach (var c in row.Columns) items.Add(c.Name, CompletionKind.Column, Detail(c, row.Label), "0", PgIdent.Quote(c.Name), $"{row.Label}.{c.Name}", pk: c.Pk);
                return;
            }
            if (r.Relation(null, q, scope, ctx.WordStart) is { } cols)
            {
                foreach (var c in cols) items.Add(c.Name, CompletionKind.Column, Detail(c, q), "0", PgIdent.Quote(c.Name), $"{q}.{c.Name}", pk: c.Pk);
                return;
            }
            // A table INSERT / UPDATE / DELETE / MERGE writes is never a system view (INSERT INTO information_schema.|),
            // as T-SQL leaves them out (review 2026-12-03).
            var dml = WriteTarget(ctx.Before, ctx.Before.Count - 2 * chain.Count - 1);
            // lower_case_table_names = 0 (MySQL): `Shop.` lists the database spelled exactly so, `INFORMATION_SCHEMA.` in any
            // case as the server reads it (review 2026-12-08).
            var rules = PgCompletionRules.Current;
            if (r.Schema is { } s && (s.Schemas.Contains(q) || rules.CaseInsensitiveSchemas.Contains(q)))
                foreach (var o in (s.IsLarge ? s.InSchema(q).Best(word, CompletionNames.Limit, static _ => true, ct) : s.Snapshot.Objects.Where(o => PgSchema.IsNamedIn(o, q)))
                             .Concat(dml ? [] : rules.SystemRelations.Where(o => PgSchema.IsNamedIn(o, q))).Where(o => !(dml && PgSchema.IsSystem(o))))
                    items.Add(o.Name, Kind(o), o.ReturnType ?? (PgSchema.IsSystem(o) ? "system " + KindText(o) : KindText(o)), s.IsFromItem(o) ? "1" : "3",
                        PgIdent.Quote(o.Name) + (PgSchema.IsSystem(o) && o.Kind == ObjectKind.Tvf ? "()" : ""));
            return;
        }
        if (chain.Count is 2 or 3)
        {
            var (database, schemaName, name) = chain.Count == 3 ? (chain[0], chain[1], chain[2]) : (null, chain[0], chain[1]);
            // `app.emp.| FROM app.emp@remote`: the remote table, whose columns are unknown (Gemini review 2026-12-08).
            var rel = PgCompletionRules.Current.RelationNames;
            if (visible.Any(s => s.Remote && rel.Equals(s.Name, name) && (s.Schema == null || rel.Equals(s.Schema, schemaName)))) return;
            // A source written so is the one meant: with `FROM other.public.t`, public.t names other's table.
            var written = visible.FirstOrDefault(s => s is { Kind: SourceKind.Relation, Alias: null, Schema: { } sch } && rel.Equals(s.Name, name) && rel.Equals(sch, schemaName)
                && (database == null || s.Database == null || rel.Equals(s.Database, database)));
            foreach (var c in (written != null ? r.Columns(written, scope) : r.Relation(schemaName, name, scope, ctx.WordStart, database)) ?? [])
                items.Add(c.Name, CompletionKind.Column, Detail(c, string.Join('.', chain)), "0", PgIdent.Quote(c.Name), $"{string.Join('.', chain)}.{c.Name}", pk: c.Pk);
        }
    }

    static string? Detail(Col c, string source) => ColumnDetail.Text(c.Type, c.Nullable, c.Pk, source);

    static CompletionKind Kind(SnapObject o) => o.Kind switch
    {
        ObjectKind.Table => CompletionKind.Table, ObjectKind.Synonym => CompletionKind.Synonym, ObjectKind.View => CompletionKind.View,
        ObjectKind.Proc => CompletionKind.Proc, ObjectKind.Type => CompletionKind.Type, ObjectKind.Tvf => CompletionKind.TableFunction, _ => CompletionKind.Func,
    };

    static string KindText(SnapObject o) => o.Kind.ToString().ToLowerInvariant();

    static void Expression(PgCompletionContext ctx, Scope scope, List<Var> vars, PgResolver r, Items items)
    {
        // A SET target (UPDATE … SET |, … SET a = 1, |, MERGE … UPDATE SET |, ON CONFLICT … DO UPDATE SET |, ON DUPLICATE KEY
        // UPDATE |): only the target's columns, bare — PostgreSQL, SQLite and DuckDB reject a qualified target, and no other
        // source's column can be set (audit M9). The value after '=' sees every source, below.
        if ((SetTargetSlot(ctx.Before) ?? ValuesOfUpsert(ctx.Before)) is { } set && SetTarget(ctx.Before, set, scope) is { } target)
        {
            var written = r.SourceText(target, scope);
            foreach (var c in r.Columns(target, scope)) items.Add(c.Name, CompletionKind.Column, Detail(c, written), "0", PgIdent.Quote(c.Name), $"{target.Label}.{c.Name}", pk: c.Pk);
            return;
        }
        var visible = scope.VisibleAt(ctx.WordStart).Where(s => !s.InsertTarget || ctx.Statement.Any(t => t.Is("RETURNING") && t.Offset < ctx.WordStart)).ToList();
        // UPDATE … SET | and INSERT … RETURNING | see the target's columns.
        var full = r.ScopeNames(visible, scope);
        var labels = visible.Select(s => full.TryGetValue(s, out var parts) ? parts == null ? "\u0001" + s.Id : string.Join('\u0001', parts) : s.Label).Distinct(PgCompletionRules.Current.RelationNames).Count();
        // A source the user aliased is referred to through its alias, also when it is the only one (tier 1 does the same,
        // complete.ts expression); never in a SET list, whose target columns cannot be qualified (PostgreSQL, SQLite, DuckDB).
        var aliased = !InSetList(ctx.Before);
        foreach (var src in visible)
        {
            if (full.TryGetValue(src, out var name) && name == null) continue; // hidden by a source further in, and no name reaches it
            // The query the cursor is in first (VisibleAt lists its level first), the ones around it below (C5).
            var outer = src.ScopeStart != visible[0].ScopeStart || src.ScopeEnd != visible[0].ScopeEnd;
            var (source, sort) = (r.SourceText(src, scope), outer ? "3" : "0");
            foreach (var c in r.Columns(src, scope))
            {
                var detail = Detail(c, source);
                if (name != null)
                    items.Add($"{string.Join('.', name)}.{c.Name}", CompletionKind.Column, detail, sort, $"{string.Join('.', name.Select(PgIdent.Quote))}.{PgIdent.Quote(c.Name)}", $"{string.Join('.', name)}.{c.Name}", pk: c.Pk, outer: outer);
                else if (labels > 1 || (aliased && src.Alias != null)) items.Add($"{src.Label}.{c.Name}", CompletionKind.Column, detail, sort, $"{PgIdent.Quote(src.Label)}.{PgIdent.Quote(c.Name)}", $"{src.Label}.{c.Name}", pk: c.Pk, outer: outer);
                else items.Add(c.Name, CompletionKind.Column, detail, sort, PgIdent.Quote(c.Name), $"{src.Label}.{c.Name}", pk: c.Pk, outer: outer);
            }
        }
        foreach (var v in vars)
            items.Add(v.Name, v.Kind, v.Type, v.Kind == CompletionKind.Parameter ? "1" : "2", v.Name.StartsWith('$') ? v.Name : PgIdent.Quote(v.Name), v.Origin);
    }

    static void Relations(PgCompletionContext ctx, Scope scope, PgResolver r, PgSchema? schema, Items items, string word, CancellationToken ct)
    {
        foreach (var cte in scope.Ctes.Where(c => c.ScopeStart <= ctx.WordStart && ctx.WordStart <= c.ScopeEnd && Scope.Sees(c, ctx.WordStart)))
            items.Add(cte.Name, CompletionKind.Cte, "CTE", "0", PgIdent.Quote(cte.Name));
        // The tables the script created before the cursor (completion audit M6), ahead of the snapshot's.
        foreach (var t in r.ScriptRelations)
        {
            var bare = t.Temporary || t.Schema == null || PgCompletionRules.Current.Unqualified(t.Schema);
            items.Add(bare ? t.Name : $"{t.Schema}.{t.Name}", t.Temporary ? CompletionKind.TempTable : CompletionKind.Table, t.Temporary ? "temp table" : "table (created in the script)", "1",
                bare ? PgIdent.Quote(t.Name) : $"{PgIdent.Quote(t.Schema!)}.{PgIdent.Quote(t.Name)}");
        }
        if (schema == null) return;
        var rules = PgCompletionRules.Current;
        var dml = WriteTarget(ctx.Before, ctx.Before.Count - 1);
        // Not a table function or system view where a table is written, nor one the script dropped above the cursor.
        bool Listed(SnapObject o) => !(dml && (o.Kind == ObjectKind.Tvf || PgSchema.IsSystem(o))) && r.Defined(o.Schema, o.Name) is not { Change: TableChange.Drop };
        foreach (var o in schema.IsLarge ? schema.Rowsets.Best(word, CompletionNames.Limit, Listed, ct) : schema.Snapshot.Objects.Where(schema.IsFromItem).Where(Listed))
        {
            var insert = rules.Unqualified(o.Schema) ? PgIdent.Quote(o.Name) : $"{PgIdent.Quote(o.Schema)}.{PgIdent.Quote(o.Name)}";
            items.Add(PgSchema.Label(o), Kind(o), KindText(o), PgSchema.SortGroup(o), insert);
        }
        // System relations reached unqualified (pg_catalog, Oracle V$ / ALL_ / USER_): once two letters are typed, and only
        // those the typed letters start — hundreds of them would bury the user's own tables (item 6).
        if (ctx.Prefix.Length >= 2 && !dml)
            foreach (var o in rules.SystemRelations)
            {
                if (!(rules.UnqualifiedSystemSchemas.Contains(o.Schema) || rules.Unqualified(o.Schema)) || !o.Name.StartsWith(ctx.Prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (schema.ByName.TryGetValue(o.Name, out var same) && same.Any(x => !PgSchema.IsSystem(x) && schema.IsRowset(x))) continue;
                items.Add(o.Name, Kind(o), "system " + KindText(o), "5", PgIdent.Quote(o.Name) + (o.Kind == ObjectKind.Tvf ? "()" : ""));
            }
        foreach (var s in schema.Schemas.Where(s => !rules.Unqualified(s)).Order()) items.Add(s, CompletionKind.Schema, "schema", "4", PgIdent.Quote(s));
    }

    static void Types(PgSchema? schema, Items items)
    {
        foreach (var t in PgCompletionRules.Current.BuiltinTypes) items.Add(t, CompletionKind.Type, "built-in type", "1");
        if (schema == null) return;
        var rules = PgCompletionRules.Current;
        foreach (var o in schema.Snapshot.Objects.Where(o => o.Kind == ObjectKind.Type))
        {
            var bare = rules.Names.Equals(o.Schema, rules.DefaultSchema);
            items.Add(bare ? o.Name : $"{o.Schema}.{o.Name}", CompletionKind.Type, "type", "0", bare ? PgIdent.Quote(o.Name) : $"{PgIdent.Quote(o.Schema)}.{PgIdent.Quote(o.Name)}");
        }
    }

    /// <summary>The name slot of a DECLARE entry (DECLARE | / …; |) — a new name, nothing to offer.</summary>
    static bool DeclaringName(PgCompletionContext ctx, List<Tok> b) =>
        ctx.InBody && InDeclare(ctx, ctx.WordStart) && (b.Count == 0 || b[^1].Is("DECLARE") || b[^1].IsP(";"));

    /// <summary>A DECLARE section is open at the offset: its DECLARE comes after the last BEGIN.</summary>
    static bool InDeclare(PgCompletionContext ctx, int offset)
    {
        var declare = ctx.Code.FindLastIndex(t => t.Offset < offset && t.Is("DECLARE"));
        return declare >= 0 && !ctx.Code.Skip(declare).TakeWhile(t => t.Offset < offset).Any(t => t.Is("BEGIN"));
    }

    static bool TypePosition(PgCompletionContext ctx, List<Tok> b)
    {
        if (b.Count == 0) return false;
        if (b[^1].IsP("::")) return true;
        // DECLARE name | (the statement starts at the name in a DECLARE section).
        if (ctx.InBody && b.Count == 1 && b[0].IsIdent && InDeclare(ctx, ctx.WordStart)) return true;
        if (ctx.InBody && b.Count == 2 && b[1].Is("CONSTANT") && InDeclare(ctx, ctx.WordStart)) return true;
        // CAST(x AS |
        if (b[^1].Is("AS"))
        {
            var depth = 0;
            for (var k = b.Count - 2; k >= 1; k--)
            {
                if (b[k].IsP(")")) depth++;
                else if (b[k].IsP("(") && depth-- == 0) return b[k - 1].Is("CAST");
            }
        }
        return false;
    }

    /// <summary>INSERT INTO t [AS x] ( — the target whose column list holds the cursor.</summary>
    static (string? Database, string? Schema, string Name)? InsertTarget(List<Tok> b, int open)
    {
        var k = open - 1;
        if (k >= 1 && b[k].IsIdent && b[k - 1].Is("AS")) k -= 2;
        if (k < 0 || !b[k].IsIdent) return null;
        var first = k;
        while (first - 2 >= 0 && b[first - 1].IsP(".") && b[first - 2].IsIdent) first -= 2;
        // INSERT IGNORE INTO / INSERT OR REPLACE INTO: the dialect's modifiers stand between the verb and INTO.
        if (first < 2 || !b[first - 1].Is("INTO") || !PgScopeBuilder.IsTargetInto(b, first - 1, out var insert) || !insert) return null;
        return (first < k - 2 ? b[k - 4].Name : null, first < k ? b[k - 2].Name : null, b[k].Name);
    }

    /// <summary>
    /// The routines a call at <paramref name="open"/> may be (CALL name( / name( in an expression), and the dialect's member
    /// routines (<see cref="PgCompletionRules.MemberRoutines"/>: pkg.member( / schema.pkg.member() when the catalog has none.
    /// </summary>
    static List<SnapObject> Call(List<Tok> b, int open, PgSchema? schema)
    {
        if (schema == null || !b[open - 1].IsIdent) return [];
        var k = open - 1;
        var chain = new List<string> { b[k].Name };
        for (var j = k - 1; j >= 1 && chain.Count < 3 && b[j].IsP(".") && b[j - 1].IsIdent; j -= 2) chain.Insert(0, b[j - 1].Name);
        var sch = chain.Count >= 2 ? chain[^2] : null;
        var members = PgCompletionRules.Current.MemberRoutines;
        // db.schema.fn( (PostgreSQL, DuckDB) resolves by schema and name; with member routines a three-part chain is
        // schema.pkg.member( instead, never a schema named after the package.
        var found = chain.Count <= 2 || members == null ? schema.Routines(sch, b[k].Name).ToList() : [];
        if (found.Count == 0 && chain.Count >= 2 && members != null) found = members(schema.Snapshot, chain).ToList();
        return found;
    }

    static readonly HashSet<string> ClauseWords = new(["SELECT", "FROM", "JOIN", "ON", "USING", "WHERE", "GROUP", "HAVING", "WINDOW", "QUALIFY", "ORDER", "LIMIT", "OFFSET", "FETCH", "RETURNING", "VALUES", "SET", "UPDATE", "INTO", "CONNECT", "START"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The cursor is in a SET list: the nearest clause word before it at its own nesting level is SET (UPDATE … SET,
    /// ON CONFLICT … DO UPDATE SET, MERGE … UPDATE SET) or MySQL's ON DUPLICATE KEY UPDATE. On tokens, never on text.
    /// </summary>
    static bool InSetList(List<Tok> b)
    {
        var depth = 0;
        for (var k = b.Count - 1; k >= 0; k--)
        {
            if (b[k].IsP(")")) depth++;
            else if (b[k].IsP("(")) { if (depth-- == 0) return false; }
            else if (depth == 0 && IsClauseWord(b, k))
                return b[k].Is("SET") || (b[k].Is("UPDATE") && k >= 1 && b[k - 1].Is("KEY"));
        }
        return false;
    }

    /// <summary>
    /// A clause word at <paramref name="k"/> — except VALUES called as a function in an expression (MySQL's
    /// <c>ON DUPLICATE KEY UPDATE a = VALUES(a)</c>: after '=', an operator, ',' or '('), which is no VALUES clause.
    /// </summary>
    static bool IsClauseWord(List<Tok> b, int k) =>
        b[k].Kind == PgTokenKind.Word && ClauseWords.Contains(b[k].Text)
        && !(b[k].Is("VALUES") && k >= 1 && k + 1 < b.Count && b[k + 1].IsP("(") && (b[k - 1].Kind == PgTokenKind.Operator || b[k - 1].IsP(",") || b[k - 1].IsP("(")))
        && !PgScopeBuilder.IsDistinctFrom(b, k);

    /// <summary>
    /// The cursor names a SET target: the nearest token before it at its nesting level that is a clause word, ',' or '='
    /// is SET (or MySQL's KEY UPDATE) or a comma of the SET list, never '=' (the value side). Returns the index of that
    /// SET / UPDATE word in <paramref name="b"/>.
    /// </summary>
    static int? SetTargetSlot(List<Tok> b)
    {
        if (!InSetList(b)) return null;
        var depth = 0;
        var pastComma = false; // a comma of the SET list was passed: the cursor starts the next assignment
        for (var k = b.Count - 1; k >= 0; k--)
        {
            // ARRAY[1, |: the comma is the array's, not the SET list's (code audit 2026-11-25, L3).
            if (b[k].IsP(")") || b[k].IsP("]")) { depth++; continue; }
            if (b[k].IsP("(") || b[k].IsP("[")) { if (depth-- == 0) return null; continue; }
            if (depth > 0) continue;
            if (b[k].IsP(",")) pastComma = true;
            // An operator run is one token in some dialects (MySQL's `=-`): an assignment is any run that starts with '='
            // (code audit 2026-11-25, L6), never '=>' (a named argument).
            else if (IsAssignment(b[k]) && !pastComma) return null;
            else if (IsClauseWord(b, k)) return b[k].Is("SET") || b[k].Is("UPDATE") ? k : null;
        }
        return null;
    }

    /// <summary>
    /// MySQL's <c>ON DUPLICATE KEY UPDATE a = VALUES(|</c>: the index of that UPDATE. The argument is a column of the written
    /// table, never one of the query's tables (completion benchmark 2026-12-16).
    /// </summary>
    static int? ValuesOfUpsert(List<Tok> b)
    {
        if (b.Count < 3 || !b[^1].IsP("(") || !b[^2].Is("VALUES")) return null;
        var depth = 0;
        for (var k = b.Count - 3; k > 0; k--)
        {
            if (b[k].IsP(")")) depth++;
            else if (b[k].IsP("(")) { if (depth > 0) depth--; } // VALUES(a) may stand inside a call: IF(a > 0, VALUES(a), a)
            else if (depth == 0 && b[k].Is("UPDATE")) return b[k - 1].Is("KEY") ? k : null;
            else if (depth == 0 && (b[k].Is("SELECT") || b[k].Is("INTO") || b[k].IsP(";"))) return null;
        }
        return null;
    }

    static bool IsAssignment(Tok t) =>
        t.Kind is PgTokenKind.Operator or PgTokenKind.Punct && t.Text.StartsWith('=') && !t.Text.StartsWith("=>", StringComparison.Ordinal);

    /// <summary>
    /// The table a SET list at <paramref name="set"/> updates: the UPDATE target, the MERGE INTO target (… THEN UPDATE SET),
    /// or the INSERT target (ON CONFLICT … DO UPDATE SET, ON DUPLICATE KEY UPDATE). Null for a MySQL multi-table UPDATE,
    /// whose SET list takes every table's columns (<see cref="PgCompletionRules.MultiTableUpdate"/>), and when the target
    /// is not a plain table name.
    /// </summary>
    static Source? SetTarget(List<Tok> b, int set, Scope scope)
    {
        // The UPDATE word of this SET list: SET itself is preceded by its target (UPDATE t [AS] x SET); KEY UPDATE is its own.
        var update = b[set].Is("UPDATE") ? set : -1;
        // At the SET's own level: a subquery's FOR UPDATE before it is not this SET's verb (code audit 2026-11-25, L3).
        for (int k = set - 1, level = 0; k >= 0 && update < 0; k--)
            if (b[k].IsP(")")) level++;
            else if (b[k].IsP("(")) { if (level-- == 0) break; }
            else if (level > 0) continue;
            else if (b[k].Is("UPDATE") && !(k > 0 && b[k - 1].Is("FOR"))) update = k;
            else if (b[k].IsP(";")) break;
        if (update < 0) return null;
        var before = update > 0 ? b[update - 1] : default;
        int intro;
        // INSERT IGNORE INTO / INSERT OR IGNORE INTO: the dialect's modifiers stand between the verb and INTO.
        if (before.Is("KEY") || before.Is("DO"))
            intro = b.FindLastIndex(update, t => t.Is("INTO")) is var i && PgScopeBuilder.IsTargetInto(b, i, out var insert) && insert ? i : -1;
        else if (before.Is("THEN"))
            intro = b.FindLastIndex(update, t => t.Is("INTO")) is var i && PgScopeBuilder.IsTargetInto(b, i, out var insert) && !insert ? i : -1;
        else intro = update;
        if (intro < 0) return null;
        // UPDATE IGNORE t / UPDATE OR REPLACE t: the target follows the modifiers.
        var j = intro == update ? PgScopeBuilder.AfterUpdateModifiers(b, update) : intro + 1;
        while (j < b.Count && b[j].Is("ONLY")) j++;
        if (j >= b.Count || !b[j].IsIdent) return null;
        var chain = PgScopeBuilder.Chain(b, j);
        var target = scope.Sources.FirstOrDefault(s => s.Kind == SourceKind.Relation && s.Offset == b[chain[^1]].Offset);
        if (target == null) return null;
        if (intro == update && PgCompletionRules.Current.MultiTableUpdate)
        {
            // UPDATE a JOIN b … / UPDATE a, b …: more than one table before SET.
            var depth = 0;
            for (var k = chain[^1] + 1; k < set; k++)
            {
                if (b[k].IsP("(")) depth++;
                else if (b[k].IsP(")")) depth--;
                else if (depth == 0 && (b[k].Is("JOIN") || b[k].Is("STRAIGHT_JOIN") || b[k].IsP(","))) return null;
            }
        }
        return target;
    }

    static readonly HashSet<string> ObjectWords = new(["FROM", "JOIN", "STRAIGHT_JOIN", "INTO", "UPDATE", "TABLE", "ONLY", "LATERAL", "USING"], StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> FromEnd = new(["WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "ON", "SET", "RETURNING", "WINDOW", "UNION", "EXCEPT", "INTERSECT", "SELECT", "VALUES"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The cursor names a table: after FROM / JOIN / INTO / UPDATE …, or after a comma in a FROM list.</summary>
    static bool ObjectPosition(List<Tok> b)
    {
        if (b.Count == 0) return false;
        var prev = b[^1];
        if (b.Count == 1 && PgScopeBuilder.PivotStatement(b)) return true;
        if (prev.Kind == PgTokenKind.Word && ObjectWords.Contains(prev.Text))
        {
            if (prev.Is("INTO")) return PgScopeBuilder.IsTargetInto(b, b.Count - 1, out _);
            if (prev.Is("UPDATE")) return StatementUpdate(b, b.Count - 1);
            if (prev.Is("JOIN") && PgScopeBuilder.IsArrayJoin(b, b.Count - 1)) return false;
            if (prev.Is("USING") && PgScopeBuilder.PivotStatement(b)) return false;
            if (prev.Is("FROM")) return !PgScopeBuilder.IsDistinctFrom(b, b.Count - 1) && !PgScopeBuilder.IsCallFrom(b, b.Count - 1, PgScopeBuilder.OpenBefore(b, b.Count - 1));
            return true;
        }
        // UPDATE IGNORE | / UPDATE LOW_PRIORITY | (MySQL), UPDATE OR REPLACE | (SQLite, DuckDB): the dialect's modifiers
        // stand between the verb and the target (code audit 2026-11-25, M9).
        if (prev.Kind == PgTokenKind.Word && PgScopeBuilder.VerbBefore(b, b.Count - 1) is var verb && verb >= 0 && verb < b.Count - 1 && b[verb].Is("UPDATE"))
            return StatementUpdate(b, verb);
        if (!prev.IsP(",")) return false;
        var depth = 0;
        for (var k = b.Count - 2; k >= 0; k--)
        {
            if (b[k].IsP(")")) depth++;
            else if (b[k].IsP("(")) { if (depth-- == 0) return false; }
            else if (depth == 0 && b[k].Is("FROM")) return !PgScopeBuilder.IsDistinctFrom(b, k);
            // UPDATE a, | (MySQL / MariaDB multi-table UPDATE, code audit 2026-11-25, M8).
            else if (depth == 0 && b[k].Is("UPDATE")) return PgCompletionRules.Current.MultiTableUpdate && StatementUpdate(b, k);
            else if (depth == 0 && b[k].Kind == PgTokenKind.Word && FromEnd.Contains(b[k].Text)) return false;
        }
        return false;
    }

    /// <summary>
    /// The name after <c>b[k]</c> is a table the statement writes: INSERT / MERGE INTO |, UPDATE [modifiers] |, DELETE FROM |.
    /// </summary>
    static bool WriteTarget(List<Tok> b, int k)
    {
        if (k < 0 || k >= b.Count) return false;
        var t = b[k];
        if (t.Is("INTO")) return PgScopeBuilder.IsTargetInto(b, k, out _);
        if (t.Is("UPDATE")) return StatementUpdate(b, k);
        if (t.Is("FROM")) return k > 0 && b[k - 1].Is("DELETE");
        return t.Kind == PgTokenKind.Word && PgScopeBuilder.VerbBefore(b, k) is var verb && verb >= 0 && verb < k && b[verb].Is("UPDATE") && StatementUpdate(b, verb);
    }

    /// <summary>UPDATE at <paramref name="k"/> starts an UPDATE statement, not FOR UPDATE / ON DUPLICATE KEY UPDATE / DO UPDATE / THEN UPDATE.</summary>
    static bool StatementUpdate(List<Tok> b, int k) => k == 0 || !(b[k - 1].Is("FOR") || b[k - 1].Is("KEY") || b[k - 1].Is("DO") || b[k - 1].Is("THEN"));

    // ---------------------------------------------------------------------------------------------- Phase 1 slots

    /// <summary>The trigger header of the routine around the cursor: the whole routine statement, the PL/SQL unit, or the statement itself.</summary>
    static List<Tok> TriggerHeader(PgCompletionContext ctx) => ctx.Routine.Count > 0 ? ctx.Routine : ctx.Unit.Count > 0 ? ctx.Unit : ctx.Statement;

    /// <summary>
    /// The row a qualifier stands for that is no source: a trigger's NEW / OLD row (or the names REFERENCING gives them),
    /// excluded in an upsert, MySQL's INSERT row alias. Null for any other qualifier.
    /// </summary>
    static (string Label, List<Col> Columns)? RowOf(string q, PgCompletionContext ctx, Scope scope, PgResolver r)
    {
        if (RoutineScope.Trigger(TriggerHeader(ctx)) is { } trigger
            && (string.Equals(q, trigger.New, StringComparison.OrdinalIgnoreCase) || string.Equals(q, trigger.Old, StringComparison.OrdinalIgnoreCase)))
            return r.Relation(trigger.Schema, trigger.Table, null, ctx.WordStart) is { } cols ? (trigger.Table, cols) : null;
        var target = scope.Sources.FirstOrDefault(x => x.InsertTarget);
        if (target == null) return null;
        var s = ctx.Statement;
        if (string.Equals(q, "excluded", StringComparison.OrdinalIgnoreCase) && s.Any(t => t.Is("CONFLICT")))
            return (target.Label, r.Columns(target, scope));
        if (RowAlias(s) is { } alias && PgCompletionRules.Current.RelationNames.Equals(alias.Name, q))
        {
            var cols = r.Columns(target, scope);
            // AS new (a, b): the names the row's columns go by, in the insert column list's order.
            if (alias.Columns is { Count: > 0 } renamed)
            {
                var listed = InsertColumnList(s, target);
                return (alias.Name, renamed.Select((n, i) => new Col(n, listed != null && i < listed.Count ? cols.FirstOrDefault(c => PgCompletionRules.Current.Names.Equals(c.Name, listed[i]))?.Type : null)).ToList());
            }
            return (alias.Name, cols);
        }
        return null;
    }

    /// <summary>INSERT … VALUES (…)[, (…)] AS alias [(a, b)] (MySQL 8.0.19+): the alias and its column names.</summary>
    static (string Name, List<string>? Columns)? RowAlias(List<Tok> s)
    {
        var match = PgScopeBuilder.Matches(s);
        // The VALUES keyword at the top level: a column named value in INSERT INTO kv (k, value) is none (review 2026-12-03).
        var v = -1;
        for (int i = 0, depth = 0; i < s.Count && v < 0; i++)
        {
            if (s[i].IsP("(")) depth++;
            else if (s[i].IsP(")")) depth = Math.Max(0, depth - 1);
            else if (depth == 0 && (s[i].Is("VALUES") || s[i].Is("VALUE"))) v = i;
        }
        if (v < 0) return null;
        var k = v + 1;
        while (k < s.Count && s[k].IsP("(") && match[k] < s.Count)
        {
            k = match[k] + 1;
            if (k < s.Count && s[k].IsP(",")) k++;
        }
        if (k + 1 >= s.Count || !s[k].Is("AS") || !s[k + 1].IsIdent) return null;
        List<string>? cols = null;
        if (k + 2 < s.Count && s[k + 2].IsP("(")) cols = PgScopeBuilder.Split(s, k + 3, match[k + 2]).Where(x => x.Count > 0 && x[0].IsIdent).Select(x => x[0].Name).ToList();
        return (s[k + 1].Name, cols);
    }

    /// <summary>The names of INSERT INTO t (a, b)'s column list; null without one.</summary>
    static List<string>? InsertColumnList(List<Tok> s, Source target)
    {
        var at = s.FindIndex(t => t.Offset == target.Offset);
        if (at < 0) return null;
        var k = at + 1;
        if (k + 1 < s.Count && s[k].Is("AS") && s[k + 1].IsIdent) k += 2;
        if (k >= s.Count || !s[k].IsP("(")) return null;
        return PgScopeBuilder.Split(s, k + 1, PgScopeBuilder.Matches(s)[k]).Where(x => x.Count > 0 && x[0].IsIdent).Select(x => x[0].Name).ToList();
    }

    /// <summary>
    /// A parenthesized list that names columns of one table, at <paramref name="open"/>: <c>JOIN t USING (|</c> (the columns
    /// both sides have), <c>ON CONFLICT (|</c> (the insert target's), <c>MERGE … THEN INSERT (|</c> (the merge target's),
    /// MySQL's <c>ON DUPLICATE KEY UPDATE a = VALUES(|</c> (the insert target's). Columns already listed are left out.
    /// </summary>
    static (string Label, List<Col> Columns)? ListColumns(List<Tok> b, int open, Scope scope, PgResolver r)
    {
        var before = b[open - 1];
        var names = PgCompletionRules.Current.Names;
        var listed = new HashSet<string>(b.Skip(open + 1).Where(t => t.IsIdent).Select(t => t.Name), names);
        List<Col> Unlisted(List<Col> cols) => cols.Where(c => !listed.Contains(c.Name)).ToList();
        // JOIN t USING (: a join's column list — not MERGE … USING (query) nor DELETE … USING (query), whose parenthesis
        // holds a derived table (review 2026-12-02).
        if (before.Is("USING") && open >= 2 && JoinUsing(b, open - 1))
        {
            // The FROM item before USING, and the items before it at its level.
            // Visible at USING: a derived table's own FROM items (JOIN (SELECT … FROM customers) c USING (|) are not (review 2026-12-03).
            var right = scope.VisibleAt(before.Offset).Where(x => x.Offset < before.Offset && x.Kind != SourceKind.Function && !x.InsertTarget).OrderBy(x => x.Offset).LastOrDefault();
            if (right == null) return null;
            var left = scope.Sources.Where(x => x.Offset < right.Offset && x.ScopeStart == right.ScopeStart && x.ScopeEnd == right.ScopeEnd && !x.InsertTarget).ToList();
            var rightCols = r.Columns(right, scope);
            var leftNames = left.SelectMany(x => r.Columns(x, scope)).Select(c => c.Name).ToHashSet(names);
            var shared = left.Count == 0 ? rightCols : rightCols.Where(c => leftNames.Contains(c.Name)).ToList();
            return (right.Label, Unlisted(shared));
        }
        if (before.Is("CONFLICT") && scope.Sources.FirstOrDefault(x => x.InsertTarget) is { } inserted)
            return (inserted.Label, Unlisted(r.Columns(inserted, scope)));
        if (before.Is("INSERT") && open >= 2 && b[open - 2].Is("THEN") && MergeTarget(b, scope) is { } merged)
            return (merged.Label, Unlisted(r.Columns(merged, scope)));
        // VALUES(col) as a function inside ON DUPLICATE KEY UPDATE (not a VALUES clause): one column of the insert target.
        if (before.Is("VALUES") && open >= 2 && (b[open - 2].Kind == PgTokenKind.Operator || b[open - 2].IsP(",") || b[open - 2].IsP("("))
            && InSetList(b.GetRange(0, open - 1)) && scope.Sources.FirstOrDefault(x => x.InsertTarget) is { } values)
            return (values.Label, r.Columns(values, scope));
        return null;
    }

    /// <summary>USING at <paramref name="at"/> belongs to a JOIN: the nearest clause word before it at its level is JOIN.</summary>
    static bool JoinUsing(List<Tok> b, int at)
    {
        var depth = 0;
        for (var k = at - 1; k >= 0; k--)
        {
            if (b[k].IsP(")")) { depth++; continue; }
            if (b[k].IsP("(")) { if (depth-- == 0) return false; continue; }
            if (depth > 0 || b[k].Kind != PgTokenKind.Word) continue;
            if (b[k].Is("JOIN") || b[k].Is("STRAIGHT_JOIN")) return true;
            if (b[k].Is("MERGE") || b[k].Is("DELETE") || b[k].Is("FROM") || b[k].Is("INTO") || b[k].Is("USING") || b[k].Is("WHERE") || b[k].Is("ON") || b[k].Is("SET")) return false;
        }
        return false;
    }

    /// <summary>MERGE INTO t: the target source.</summary>
    static Source? MergeTarget(List<Tok> b, Scope scope)
    {
        var merge = b.FindIndex(t => t.Is("MERGE"));
        if (merge < 0 || merge + 2 >= b.Count || !b[merge + 1].Is("INTO") || !b[merge + 2].IsIdent) return null;
        var chain = PgScopeBuilder.Chain(b, merge + 2);
        return scope.Sources.FirstOrDefault(x => x.Kind == SourceKind.Relation && x.Offset == b[chain[^1]].Offset);
    }

    // ---------------------------------------------------------------------------------------------- signature help

    static SignatureHelp Sig(SignatureParams p, ISchemaSource source, CancellationToken ct)
    {
        var none = new SignatureHelp { Signatures = [] };
        if (string.IsNullOrEmpty(p.Text)) return none;
        ct.ThrowIfCancellationRequested();
        var offset = Math.Clamp(p.Offset, 0, p.Text.Length);
        if (PgDocument.At(p.Text, p.DocId, offset) is not { } doc) return none; // in a string or comment that runs on
        var ctx = PgCompletionContext.At(doc, offset);
        var schema = SchemaOf(source, p.ProfileId, p.Database);
        if (ctx == null || schema == null) return none;
        var b = ctx.Before;
        var match = PgScopeBuilder.Matches(b);
        for (var open = b.Count - 1; open >= 1; open--)
        {
            if (!b[open].IsP("(") || match[open] != b.Count) continue;
            // A system table function whose parameters the catalog does not list (SQLite's pragma_*) has no signature to
            // show: "pragma_table_info()" would claim it takes none (review 2026-12-03).
            var routines = Call(b, open, schema).Where(o => !(PgSchema.IsSystem(o) && o.Params == null)).ToList();
            if (routines.Count == 0) continue;
            var args = PgScopeBuilder.Split(b, open + 1, b.Count);
            var current = args[^1];
            var active = args.Count - 1;
            var sigs = routines.Select(o =>
            {
                var builtin = o.Schema.Length == 0; // PgCompletionRules.BuiltinRoutines: names as written, a description
                var ps = (o.Params ?? []).Where(x => o.Kind == ObjectKind.Proc || !x.Output).OrderBy(x => x.Ordinal).ToArray();
                var labels = ps.Select(x => builtin ? x.Name : $"{(x.Name.Length > 0 ? PgIdent.Quote(x.Name) + " " : "")}{x.Type}{(x.HasDefault ? " DEFAULT …" : "")}".TrimEnd()).ToArray();
                return (Info: new SignatureInfo
                {
                    Label = builtin ? $"{o.Name}({string.Join(", ", labels)})"
                        : $"{PgCompletionRules.Current.RoutineLabel?.Invoke(o) ?? $"{PgIdent.Quote(o.Schema)}.{PgIdent.Quote(o.Name)}"}({string.Join(", ", labels)})",
                    Documentation = builtin ? o.ReturnType : o.Kind == ObjectKind.Proc ? "procedure" : o.ReturnType is { } rt ? "returns " + rt : null,
                    Parameters = labels.Select(l => new ParameterInfo { Label = l }).ToArray(),
                }, Params: ps);
            }).ToList();
            // name => value: the parameter by name.
            if (current.Count >= 2 && current[0].IsIdent && current[1].IsP("=>"))
            {
                var name = current[0].Name;
                var hit = sigs.FindIndex(s => s.Params.Any(x => PgCompletionRules.Current.Names.Equals(x.Name, name)));
                if (hit >= 0) return new SignatureHelp { Signatures = sigs.Select(s => s.Info).ToArray(), ActiveSignature = hit, ActiveParameter = Array.FindIndex(sigs[hit].Params, x => PgCompletionRules.Current.Names.Equals(x.Name, name)) };
            }
            var best = sigs.FindIndex(s => s.Params.Length > active);
            return new SignatureHelp { Signatures = sigs.Select(s => s.Info).ToArray(), ActiveSignature = Math.Max(0, best), ActiveParameter = active };
        }
        return none;
    }
}
