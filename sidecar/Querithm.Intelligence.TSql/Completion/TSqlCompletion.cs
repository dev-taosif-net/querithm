using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.TSql.Completion;

enum Ctx { None, Expression, Qualified, Object, ObjectQualified, ExecTarget, ExecArgs, ExecValue, Types, Cursors, Databases, InsertColumns, Variables }

/// <summary>
/// Tier-2 completion (§9). Per request: lex the document (cached per docId+text), split it into batches and statements,
/// parse only the statement around the cursor (with a placeholder identifier at the cursor and progressively stronger
/// repairs) plus the declaration statements above it (each cached by text), then resolve the cursor context against
/// the AST, the declarations and the schema snapshot. The whole document is never parsed here, so cost does not grow
/// with the size of a 12k-line procedure beyond the lexer pass.
/// </summary>
public static class TSqlCompletion
{
    /// <summary>
    /// An empty answer leaves tier 1 alone. A cancelled request (<paramref name="ct"/>: a newer one for the document, or
    /// its deadline) throws instead, so the webview never caches an empty answer for a word it still shows.
    /// </summary>
    public static CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct)
    {
        try { return Run(p, schema, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { return []; }
    }

    static CompletionItem[] Run(CompleteParams p, ISchemaSource schemaSource, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(p.Text)) return [];
        ct.ThrowIfCancellationRequested();
        var doc = DocModel.Get(p.Text, p.DocId);
        var offset = Math.Clamp(p.Offset, 0, p.Text.Length);
        if (doc.InOpaque(offset)) return [];
        var cur = CursorInfo.Compute(doc, offset);
        // M6: a USE above the cursor switches the database names resolve in (its snapshot, when one was read).
        var scope = SchemaScope.For(schemaSource, p.ProfileId, doc.UseDatabaseAt(offset), p.Database);
        var env = Declarations.Build(doc, cur.Batch, cur.StmtStart, scope, ct);
        var resolver = new Resolver(env);
        var ast = StatementAnalysis.Parse(doc, cur, ct);
        ct.ThrowIfCancellationRequested();
        var ctx = Classify(doc, cur, out var extra);
        var b = new ItemBuilder(doc, cur, env, resolver, ast, extra, CompletionMatch.WordBefore(p.Text, offset), ct);
        return b.Build(ctx);
    }

    /// <summary>Token-level classification of the cursor position (the AST supplies scope, not position).</summary>
    internal static Ctx Classify(DocModel doc, CursorInfo cur, out int extra)
    {
        extra = -1;
        var seg = cur.Seg;
        if (seg == null) return Ctx.None;
        var t = doc.Toks;
        var prev = cur.Prev;
        var pk = doc.Kw(prev);
        var prevIsVar = prev >= 0 && t[prev].Kind == TK.Variable;
        if (seg.Kind == SegKind.Header)
        {
            if (prevIsVar && (doc.IsP(prev - 1, ',') || doc.IsP(prev - 1, '(') || t[prev - 1].IsName())) return Ctx.Types;
            if (pk == "AS" && prev > 0 && t[prev - 1].Kind == TK.Variable) return Ctx.Types;
            if (pk == "RETURNS") return Ctx.Types;
            return Ctx.None;
        }
        if (pk == "USE") return Ctx.Databases;
        if (pk is "OPEN" or "CLOSE" or "DEALLOCATE") return Ctx.Cursors;
        if (seg.Kw == "FETCH")
        {
            if (pk is "FROM" or "GLOBAL") return Ctx.Cursors;
            if (pk == "INTO" || doc.IsP(prev, ',')) return Ctx.Variables;
            return Ctx.None;
        }
        var open = InnermostOpen(doc, seg.First, prev, out var commaAtLevel);
        if (seg.Kw == "DECLARE" && open < 0)
        {
            if (prevIsVar && (doc.Kw(prev - 1) == "DECLARE" || doc.IsP(prev - 1, ','))) return Ctx.Types;
            if (pk == "AS" && prev > 0 && t[prev - 1].Kind == TK.Variable) return Ctx.Types;
        }
        if (open >= 0)
        {
            var kb = doc.Kw(open - 1);
            if (kb is "CAST" or "TRY_CAST" && pk == "AS") return Ctx.Types;
            if (kb is "CONVERT" or "TRY_CONVERT" && !commaAtLevel) return Ctx.Types;
            // Column definitions: CREATE TABLE #t ( / DECLARE @t TABLE ( / RETURNS @t TABLE (
            var isTableDef = kb == "TABLE" || (open >= 2 && t[open - 1].IsName() && doc.Kw(open - 2) == "TABLE" && seg.Kw == "CREATE");
            if (isTableDef)
            {
                if (prev >= 0 && t[prev].IsName() && (prev - 1 == open || doc.IsP(prev - 1, ','))) return Ctx.Types;
                return Ctx.None;
            }
            // INSERT [INTO] target ( | ...  / MERGE ... THEN INSERT ( |
            if (doc.Kw(open - 1) == "INSERT" && doc.Kw(open - 2) == "THEN") { extra = open; return Ctx.InsertColumns; }
            var k = open - 1;
            if (k >= 0 && (t[k].IsName() || t[k].Kind == TK.Variable))
            {
                k = NameStart(doc, k, seg.First);
                if (doc.Kw(k - 1) is "INTO" or "INSERT" && (doc.Kw(k - 1) == "INSERT" || doc.Kw(k - 2) == "INSERT"))
                {
                    if (prev == open || doc.IsP(prev, ',')) { extra = open; return Ctx.InsertColumns; }
                    return Ctx.None;
                }
            }
        }
        var exec = FindExec(doc, seg, prev);
        if (exec >= 0)
        {
            var j = exec + 1;
            if (j + 1 < t.Count && t[j].Kind == TK.Variable && doc.IsP(j + 1, '=')) j += 2;
            if (prev == j - 1) return cur.Qualifier.Count > 0 ? Ctx.ExecTarget : Ctx.ExecTarget;
            var nameEnd = NameEnd(doc, j, seg.Last);
            if (nameEnd >= 0 && prev >= nameEnd)
            {
                extra = exec;
                if (doc.IsP(prev, '=') && prev > 0 && t[prev - 1].Kind == TK.Variable) return Ctx.ExecValue;
                if (prev == nameEnd || doc.IsP(prev, ',') || pk is "OUTPUT" or "OUT") return Ctx.ExecArgs;
                return Ctx.None;
            }
        }
        if (cur.Qualifier.Count > 0) return ObjectPosition(doc, seg, prev) ? Ctx.ObjectQualified : Ctx.Qualified;
        if (ObjectPosition(doc, seg, prev)) return Ctx.Object;
        if (pk == "INTO") return Ctx.None; // SELECT ... INTO new_table
        if (pk == "AS") return Ctx.None;   // naming an alias
        var clause = ClauseAt(doc, seg.First, prev);
        if (clause is "FROM" or "JOIN" or "APPLY" or "USING" or "INTO" or "TABLE" || (clause is "UPDATE" or "DELETE" or "MERGE" && pk != "ON"))
            return prev >= 0 && (t[prev].IsName() || doc.IsP(prev, ')')) ? Ctx.None : Ctx.Expression;
        return Ctx.Expression;
    }

    /// <summary>The '(' left open at the cursor's nesting level within the statement, or -1.</summary>
    static int InnermostOpen(DocModel doc, int first, int prev, out bool commaAtLevel)
    {
        commaAtLevel = false;
        var depth = 0;
        for (var i = prev; i >= first; i--)
        {
            if (doc.IsP(i, ')')) depth++;
            else if (doc.IsP(i, '('))
            {
                if (depth == 0) return i;
                depth--;
            }
            else if (depth == 0 && doc.IsP(i, ',')) commaAtLevel = true;
        }
        return -1;
    }

    static readonly HashSet<string> ClauseKw =
    [
        "SELECT", "FROM", "JOIN", "APPLY", "ON", "WHERE", "GROUP", "HAVING", "ORDER", "SET", "INTO", "VALUES", "OUTPUT", "USING",
        "MERGE", "UPDATE", "DELETE", "INSERT", "WHEN", "THEN", "ELSE", "RETURN", "PRINT", "IF", "WHILE", "DECLARE", "EXEC",
        "EXECUTE", "BY", "AND", "OR", "CASE", "TABLE", "PIVOT", "UNPIVOT",
    ];

    /// <summary>Nearest clause keyword before the cursor at the cursor's nesting level.</summary>
    internal static string? ClauseAt(DocModel doc, int first, int prev)
    {
        var depth = 0;
        for (var i = prev; i >= first; i--)
        {
            if (doc.IsP(i, ')')) { depth++; continue; }
            if (doc.IsP(i, '(')) { if (depth == 0) return "("; depth--; continue; }
            if (depth > 0) continue;
            if (doc.Kw(i) is { } kw && ClauseKw.Contains(kw))
            {
                if (kw is "LEFT" or "RIGHT") continue;
                return kw;
            }
        }
        return null;
    }

    static bool ObjectPosition(DocModel doc, Segment seg, int prev)
    {
        var pk = doc.Kw(prev);
        var before = doc.Kw(prev - 1);
        switch (pk)
        {
            case "FROM" or "JOIN" or "APPLY" or "USING": return true;
            case "TABLE": return before == "TRUNCATE";
            case "MERGE": return true;
            case "INTO":
                if (before is "INSERT" or "MERGE") return true;
                return ClauseAt(doc, seg.First, prev - 1) == "OUTPUT";
            // The statement's own first word is always an object slot: the word before it ends the previous statement
            // (SET NOCOUNT ON, then UPDATE | on the next line). Inside a statement: not after MERGE's THEN or a FK's ON.
            case "UPDATE" or "DELETE" or "INSERT": return prev == seg.First || (before != "THEN" && before != "ON");
        }
        if (doc.IsP(prev, ',')) return ClauseAt(doc, seg.First, prev) == "FROM";
        return false;
    }

    /// <summary>Index of EXEC/EXECUTE at depth 0 between the statement start and the cursor, or -1.</summary>
    internal static int FindExec(DocModel doc, Segment seg, int prev)
    {
        var depth = 0;
        for (var i = seg.First; i <= prev && i <= seg.Last; i++)
        {
            if (doc.IsP(i, '(')) depth++;
            else if (doc.IsP(i, ')')) depth = Math.Max(0, depth - 1);
            else if (depth == 0 && doc.Kw(i) is "EXEC" or "EXECUTE" && doc.Kw(i - 1) != "WITH" && !doc.IsP(i + 1, '(')) return i;
        }
        return -1;
    }

    /// <summary>Last token index of a dotted name starting at j, or -1.</summary>
    internal static int NameEnd(DocModel doc, int j, int last)
    {
        if (j > last || j >= doc.Toks.Count || !doc.Toks[j].IsName()) return -1;
        while (j + 2 <= last && doc.IsP(j + 1, '.'))
        {
            var k = j + 2;
            while (k < last && k < j + 4 && doc.IsP(k, '.')) k++; // Db..t, Server...t
            if (!doc.Toks[k].IsName()) break;
            j = k;
        }
        return j;
    }

    /// <summary>The first token of the dotted name that ends at <paramref name="k"/>, no further back than <paramref name="first"/>.</summary>
    internal static int NameStart(DocModel doc, int k, int first)
    {
        while (k - 2 >= first && doc.IsP(k - 1, '.'))
        {
            var j = k - 2;
            while (j > first && j > k - 4 && doc.IsP(j, '.')) j--; // Db..t, Server...t
            if (!doc.Toks[j].IsName()) break;
            k = j;
        }
        return k;
    }

    internal static List<string> NameParts(DocModel doc, int from, int to)
    {
        var parts = new List<string>();
        for (var i = from; i <= to; i++)
            if (doc.Toks[i].IsName()) parts.Add(SqlLexer.Ident(doc.Text, doc.Toks[i]));
            else if (i > from && doc.IsP(i, '.') && doc.IsP(i - 1, '.')) parts.Add(""); // Db..t: no schema written
        return parts;
    }

    /// <summary>The procedure an EXEC targets with its parameters (snapshot, with defaults filled from a CREATE PROC in the document).</summary>
    internal static (string Label, List<ModuleParam> Params)? ResolveProc(DocModel doc, SchemaScope scope, List<string> parts)
    {
        if (parts.Count == 0) return null;
        var name = parts[^1];
        var schema = parts.Count >= 2 && parts[^2].Length > 0 ? parts[^2] : null;
        var db = parts.Count >= 3 ? parts[^3] : null;
        ModuleInfo? docMod = null;
        foreach (var seg in doc.Segs)
        {
            if (seg.Kind != SegKind.Header || seg.ModuleKind != "PROCEDURE") continue;
            var m = Declarations.ParseModule(doc, seg)?.Info;
            if (m != null && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)
                && (schema == null || m.Schema == null || string.Equals(m.Schema, schema, StringComparison.OrdinalIgnoreCase)))
            { docMod = m; break; }
        }
        var obj = parts.Count >= 4 ? null : scope.Find(db, schema, name, o => o.Kind == ObjectKind.Proc);
        if (obj != null)
        {
            var ps = (obj.Params ?? []).Where(x => x.Ordinal > 0 || !string.IsNullOrEmpty(x.Name)).OrderBy(x => x.Ordinal).Select(x =>
            {
                var pname = x.Name.StartsWith('@') ? x.Name : "@" + x.Name;
                var dp = docMod?.Params.FirstOrDefault(d => string.Equals(d.Name, pname, StringComparison.OrdinalIgnoreCase));
                // The script's own CREATE PROC first, then the default the refresh read from the module (review 2026-12-03).
                return new ModuleParam(pname, x.Type, x.Output, x.HasDefault || (dp?.HasDefault ?? false), dp is { HasDefault: true } ? dp.Default : x.HasDefault ? x.Default : null);
            }).ToList();
            return ($"{obj.Schema}.{obj.Name}", ps);
        }
        if (docMod != null) return ($"{docMod.Schema ?? "dbo"}.{docMod.Name}", docMod.Params);
        return null;
    }

    internal static string ParamLabel(ModuleParam p) =>
        $"{p.Name} {p.Type}" + (p.HasDefault ? " = " + (p.Default is { Length: <= 20 } d ? d : "…") : "") + (p.Output ? " OUTPUT" : "");
}

/// <summary>Builds the item list for a classified context.</summary>
sealed class ItemBuilder(DocModel doc, CursorInfo cur, Env env, Resolver resolver, StmtAst? ast, int extra, string word, CancellationToken ct)
{
    readonly List<CompletionItem> items = [];
    /// <summary>
    /// One item per name and kind family, as the webview merges (providers.ts mergeKey): a column `Year` and the function
    /// YEAR() both stay (completion audit, low item), while a name offered twice as a relation is listed once.
    /// </summary>
    readonly HashSet<(int Family, string Label)> labels = new(LabelKey.Instance);
    SchemaScope Schema => env.Schema;

    internal static int Family(CompletionKind kind) => kind switch
    {
        CompletionKind.Table or CompletionKind.View or CompletionKind.Cte or CompletionKind.TempTable or CompletionKind.Synonym
            or CompletionKind.TableFunction => -1,
        CompletionKind.Proc or CompletionKind.Func => -2,
        _ => (int)kind,
    };

    /// <summary>(family, label) with the label ignoring case: no key string built per item (10,000 objects per request).</summary>
    sealed class LabelKey : IEqualityComparer<(int Family, string Label)>
    {
        public static readonly LabelKey Instance = new();
        public bool Equals((int Family, string Label) x, (int Family, string Label) y) => x.Family == y.Family && StringComparer.OrdinalIgnoreCase.Equals(x.Label, y.Label);
        public int GetHashCode((int Family, string Label) k) => HashCode.Combine(k.Family, StringComparer.OrdinalIgnoreCase.GetHashCode(k.Label));
    }

    /// <param name="lazyDoc">
    /// Documentation built only if the item is kept (<see cref="DeferredDocs"/>): an object's column preview or a function's
    /// signature, which a 10,000-table schema built for every object on every request (audit M4).
    /// </param>
    void Add(string label, CompletionKind kind, string? detail, string sortGroup, string? insert = null, bool snippet = false, string? doc = null, string? sortKey = null,
        Func<string?>? lazyDoc = null, bool pk = false, bool outer = false)
    {
        if (!labels.Add((Family(kind), label))) return;
        var item = new CompletionItem
        {
            Label = label, Kind = kind, Detail = detail, InsertText = insert, IsSnippet = snippet, Documentation = doc,
            SortText = sortGroup + (sortKey ?? label.ToLowerInvariant()), Pk = pk ? true : null, Outer = outer ? true : null,
        };
        items.Add(lazyDoc == null ? item : DeferredDocs.Defer(item, lazyDoc));
    }

    public CompletionItem[] Build(Ctx ctx)
    {
        switch (ctx)
        {
            case Ctx.Expression: Expression(); break;
            case Ctx.Qualified: Qualified(); break;
            case Ctx.Object: Objects(); break;
            case Ctx.ObjectQualified: ObjectsQualified(); break;
            case Ctx.ExecTarget: Procs(); break;
            case Ctx.ExecArgs: ExecArgs(); break;
            case Ctx.ExecValue: Variables("1"); break;
            case Ctx.Variables: Variables("1"); break;
            case Ctx.Types: Types(); break;
            case Ctx.Cursors: Cursors(); break;
            case Ctx.Databases:
                foreach (var d in Schema.Databases()) Add(Quote(d), CompletionKind.Database, "database", "1");
                break;
            case Ctx.InsertColumns: InsertColumns(); break;
        }
        return items.ToArray();
    }

    // ------------------------------------------------------------------ scope from the AST

    sealed class Scopes
    {
        public List<Source> Inner = [];
        public List<Source> Outer = [];
        public CteScope Ctes = CteScope.Empty;
        public bool InOutput;
        public bool IsMerge;
        /// <summary>The table the innermost UPDATE (or MERGE … UPDATE SET) changes: the only columns a SET target can name.</summary>
        public Source? UpdateTarget;
        public QuerySpecification? Spec;
        public bool InOrderBy;
    }

    Scopes? scopes;

    Scopes GetScopes()
    {
        if (scopes != null) return scopes;
        var sc = new Scopes();
        scopes = sc;
        if (ast == null)
        {
            TokenScopes(sc);
            return sc;
        }
        var chain = ast.Chain;
        var root = ast.Stmt;
        if (root is StatementWithCtesAndXmlNamespaces w && w.WithCtesAndXmlNamespaces?.CommonTableExpressions is { Count: > 0 } ctes)
        {
            var limit = ctes.Count;
            foreach (var n in chain)
                if (n is CommonTableExpression c) { var i = ctes.IndexOf(c); if (i >= 0) limit = i + 1; }
            sc.Ctes = new CteScope(ctes, limit);
        }
        var inOutput = false;
        var first = true;
        // A derived table sees no other source of the FROM it sits in, unless it is APPLY's right side (lateral, like a
        // correlated subquery): `JOIN (SELECT | FROM dbo.Orders) d` offered the outer c.* and d's own placeholder column.
        // Only that level is hidden: query levels further out stay visible, as SQL Server resolves them — a derived table
        // inside EXISTS (…) may name the outer query (`… WHERE o.CustomerId = c.|`); before, every outer level went too.
        var skipLevel = false;
        var level = 0;
        // No derived table is visible inside its own definition, however many levels out it is.
        var enclosingDerived = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var node = chain[i];
            List<Source>? found = null;
            switch (node)
            {
                case OutputClause or OutputIntoClause:
                    inOutput = true;
                    break;
                // The query's own ORDER BY sees select-list aliases; OVER (ORDER BY …) and WITHIN GROUP (ORDER BY …) do not.
                case OrderByClause ob when first && i > 0 && chain[i - 1] is QueryExpression { OrderByClause: var own } && ReferenceEquals(own, ob):
                    sc.InOrderBy = true;
                    break;
                case QueryDerivedTable qdt when !first:
                    if (qdt.Alias?.Value is { } alias) enclosingDerived.Add(alias);
                    if (!(i > 0 && chain[i - 1] is UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply } apply
                          && ReferenceEquals(apply.SecondTableReference, qdt)))
                        skipLevel = true;
                    break;
                case QuerySpecification qs:
                    found = resolver.Flatten(qs.FromClause, sc.Ctes);
                    if (first) sc.Spec = qs;
                    break;
                case UpdateDeleteSpecificationBase ud:
                {
                    found = resolver.Flatten(ud.FromClause, sc.Ctes);
                    var target = Target(ud.Target, found);
                    if (target != null && !found.Contains(target)) found.Insert(0, target);
                    if (first && ud is UpdateSpecification) sc.UpdateTarget = target;
                    if (inOutput && target != null)
                    {
                        if (ud is UpdateSpecification) found.Add(Pseudo("inserted", target));
                        found.Add(Pseudo("deleted", target));
                    }
                    break;
                }
                case InsertSpecification ins when first:
                {
                    // Only OUTPUT reads the written row; VALUES and the SELECT never see the target (`INSERT INTO t (a) SELECT
                    // CAST(|` offered t's columns, completion benchmark 2026-12-16).
                    found = inOutput && Target(ins.Target, []) is { } target ? [Pseudo("inserted", target)] : [];
                    break;
                }
                case MergeSpecification ms:
                {
                    found = [];
                    var target = Target(ms.Target, [], ms.TableAlias?.Value);
                    if (target != null) found.Add(target);
                    if (first) sc.UpdateTarget = target;
                    found.AddRange(resolver.Flatten(ms.TableReference, sc.Ctes));
                    if (inOutput && target != null)
                    {
                        found.Add(Pseudo("inserted", target));
                        found.Add(Pseudo("deleted", target));
                    }
                    sc.IsMerge = true;
                    break;
                }
            }
            if (found != null)
            {
                if (first) { sc.Inner = found; sc.InOutput = inOutput; first = false; }
                else if (skipLevel) skipLevel = false; // the FROM holding the derived table: its siblings stay hidden
                else
                {
                    level++;
                    foreach (var f in found)
                    {
                        if (enclosingDerived.Contains(f.Exposed)) continue;
                        f.Level = level;
                        if (!Resolver.Repeats(f, sc.Inner.Concat(sc.Outer), Schema.Database)) sc.Outer.Add(f);
                    }
                }
            }
            if (node is CommonTableExpression && !first) break;
        }
        return sc;
    }

    Source? Target(TableReference? t, List<Source> from, string? alias = null)
    {
        if (t is NamedTableReference n && n.SchemaObject.SchemaIdentifier == null && n.SchemaObject.DatabaseIdentifier == null)
        {
            // The FROM item the target's name means: an alias, or the same table. `UPDATE orders … FROM crm.dbo.orders` writes
            // this database's orders, which its FROM does not name.
            var own = resolver.Named(null, null, n.SchemaObject.BaseIdentifier.Value, null, scopes?.Ctes ?? CteScope.Empty);
            if (from.FirstOrDefault(s => Resolver.IsTarget(s, own, Schema.Database)) is { } hit) return hit;
        }
        if (t is NamedTableReference nn)
        {
            var so = nn.SchemaObject;
            return resolver.Named(so.DatabaseIdentifier?.Value, so.SchemaIdentifier?.Value, so.BaseIdentifier.Value, alias ?? nn.Alias?.Value, scopes?.Ctes ?? CteScope.Empty, so.ServerIdentifier?.Value);
        }
        return t is TableReferenceWithAlias a ? resolver.FromRef(a, scopes?.Ctes ?? CteScope.Empty) : null;
    }

    static Source Pseudo(string name, Source target) => new(name, SourceKind.Pseudo, $"{name} ({target.Display})", () => target.Columns);

    /// <summary>Statement did not parse even after repair: FROM/JOIN/UPDATE/INTO/USING name [AS] alias from tokens.</summary>
    void TokenScopes(Scopes sc)
    {
        var seg = cur.Seg;
        if (seg == null) return;
        var t = doc.Toks;
        for (var i = seg.First; i <= seg.Last; i++)
        {
            var kw = doc.Kw(i);
            var isList = doc.IsP(i, ',') && TSqlCompletion.ClauseAt(doc, seg.First, i) == "FROM";
            if (!isList && kw is not ("FROM" or "JOIN" or "APPLY" or "UPDATE" or "INTO" or "USING" or "MERGE")) continue;
            // An INSERT's target is no source of its SELECT or VALUES (GetScopes says the same from the syntax tree).
            if (kw == "INTO" && doc.Kw(i - 1) == "INSERT" && RowsStart(i)) continue;
            var j = i + 1;
            if (kw == "MERGE" && doc.Kw(j) == "INTO") j++;
            if (j > seg.Last) break;
            if (t[j].Kind == TK.Variable || t[j].IsName())
            {
                var end = t[j].Kind == TK.Variable ? j : TSqlCompletion.NameEnd(doc, j, seg.Last);
                if (end < 0 || (t[j].Kw is { } k2 && k2 is "SELECT" or "WHERE" or "SET")) continue;
                var parts = TSqlCompletion.NameParts(doc, j, end);
                if (t[j].Kind == TK.Variable) parts = [doc.TokText(j)];
                var a = end + 1;
                if (doc.Kw(a) == "AS") a++;
                string? alias = a <= seg.Last && (t[a].Kind == TK.Quoted || (t[a].Kind == TK.Word && t[a].Kw == null)) && a < cur.ChainStart + 1000000 ? SqlLexer.Ident(doc.Text, t[a]) : null;
                if (alias != null && t[a].Start >= cur.PrefixStart && t[a].Start < cur.PrefixEnd) alias = null;
                var src = resolver.Named(parts, alias, CteScope.Empty);
                var existing = Resolver.FindSource(sc.Inner, src.Exposed);
                if (existing == null) sc.Inner.Add(src);
                // `UPDATE o SET … FROM dbo.Orders o`: the UPDATE names the alias before the FROM defines it, so the first
                // source found is an unknown table "o" — the FROM item it stands for replaces it (review 2026-11-26).
                else if (existing.Kind == SourceKind.Unknown && src.Kind != SourceKind.Unknown) sc.Inner[sc.Inner.IndexOf(existing)] = src;
                // Another table of the same name, from another schema or database (FROM dbo.Orders, Archive.dbo.Orders).
                else if (Resolver.Reference(src, [.. sc.Inner, src], Schema.Database) is { Length: > 1 }) sc.Inner.Add(src);
            }
        }
    }

    /// <summary>SELECT or VALUES stands between token <paramref name="i"/> and the cursor, in the same statement.</summary>
    bool RowsStart(int i)
    {
        for (var k = i + 1; k <= cur.Seg!.Last && doc.Toks[k].Start < cur.PrefixStart; k++)
            if (doc.Kw(k) is "SELECT" or "VALUES") return true;
        return false;
    }

    // ------------------------------------------------------------------ contexts

    void Expression()
    {
        var sc = GetScopes();
        // A source the user aliased is referred to through its alias, also when it is the only one (tier 1 does the
        // same, complete.ts expression); not in an UPDATE's SET list, where tier 1 keeps target columns bare.
        var inSet = cur.Seg is { } seg && TSqlCompletion.ClauseAt(doc, seg.First, cur.Prev) == "SET";
        // A SET target (UPDATE … SET |, … SET a = 1, |, MERGE … UPDATE SET |): only the target's columns (audit M9); other
        // sources' columns cannot be set. Bare, which T-SQL accepts as it accepts the target's alias. The value side sees all.
        // SetTargetSlot itself walks back to the SET at this level (over a closed CASE … END, whose THEN ClauseAt stops at).
        if (sc.UpdateTarget is { } target && SetTargetSlot())
        {
            var n = 0;
            foreach (var c in target.Columns) Add(Quote(c.Name), CompletionKind.Column, ColDetail(c, target), "1", doc: ColDoc(c, target), sortKey: (n++).ToString("D5"), pk: c.Pk);
            return;
        }
        var order = 0;
        var all = sc.Inner.Concat(sc.Outer).ToList();
        var names = all.ToDictionary(s => s, s => Resolver.Reference(s, all, Schema.Database) is { } n ? string.Join('.', n.Select(Quote)) : null);
        // Every column is qualified as soon as two names are in scope, an outer query's too (tier 1 does the same).
        var multi = names.Values.Where(n => n != null).Distinct(StringComparer.OrdinalIgnoreCase).Count() + names.Values.Count(n => n == null) > 1;
        foreach (var s in sc.Inner.Where(s => names[s] != null))
            foreach (var c in s.Columns)
            {
                var label = multi || (s.HasAlias && !inSet) ? $"{names[s]}.{Quote(c.Name)}" : Quote(c.Name);
                Add(label, CompletionKind.Column, ColDetail(c, s), "1", doc: ColDoc(c, s), sortKey: (order++).ToString("D5"), pk: c.Pk);
            }
        if (sc.InOrderBy && sc.Spec != null)
            foreach (var c in resolver.Projection(sc.Spec, sc.Ctes))
                Add(Quote(c.Name), CompletionKind.Column, c.Type, "0", doc: "select-list column");
        if (sc.IsMerge && sc.InOutput) Add("$action", CompletionKind.Keyword, "nvarchar(10)", "2", doc: "INSERT / UPDATE / DELETE");
        Variables("2");
        foreach (var s in sc.Outer.Where(s => names[s] != null))
            foreach (var c in s.Columns)
                Add($"{names[s]}.{Quote(c.Name)}", CompletionKind.Column, ColDetail(c, s), "3", doc: ColDoc(c, s) + " (outer query)", sortKey: (order++).ToString("D5"), pk: c.Pk, outer: true);
        foreach (var s in all.Where(s => names[s] != null))
            if (s.HasAlias || s.Kind is SourceKind.Cte or SourceKind.TempTable) Add(s.Exposed, CompletionKind.Alias, s.Display, "4", insert: Inserted(s.Exposed));
        if (Schema.Current is { } idx)
            foreach (var o in Listed(idx, "functions", static o => o.Kind == ObjectKind.Func, static _ => "5", FullName))
                    Add(FullName(o), CompletionKind.Func, o.ReturnType is { } rt ? "returns " + rt : "scalar function", "5",
                        insert: $"{Quote(o.Schema)}.{Quote(o.Name)}(${{1}})", snippet: true, lazyDoc: () => FuncSignature(o));
        foreach (var f in Builtins.Functions.Values)
            Add(f.Name, CompletionKind.Func, f.Label, "6", insert: f.Params.Length == 0 ? f.Name + "()" : f.Name + "(${1})", snippet: f.Params.Length > 0, doc: f.Doc);
        foreach (var (n, ty) in Builtins.GlobalVariables) Add(n, CompletionKind.Variable, ty, "7");
    }

    /// <summary>
    /// The cursor starts an assignment of a SET list: walking back at its nesting level, SET or a comma of the list comes
    /// before any '=' (the value side). A closed CASE … END (an earlier value) is stepped over whole: its WHEN / THEN
    /// stopped the walk, so `SET a = CASE … END, |` offered every source's columns (review 2026-11-25). On tokens.
    /// </summary>
    bool SetTargetSlot()
    {
        if (cur.Seg is not { } seg) return false;
        var depth = 0;
        var cases = 0;
        var pastComma = false;
        for (var i = cur.Prev; i >= seg.First; i--)
        {
            if (doc.IsP(i, ')')) { depth++; continue; }
            if (doc.IsP(i, '(')) { if (depth-- == 0) return false; continue; }
            if (depth > 0) continue;
            if (doc.Kw(i) == "END") { cases++; continue; }
            if (doc.Kw(i) == "CASE") { if (cases-- == 0) return false; continue; } // an open CASE: the cursor is in a value
            if (cases > 0) continue;
            if (doc.IsP(i, ',')) pastComma = true;
            else if (IsAssignment(i) && !pastComma) return false;
            else if (doc.Kw(i) == "SET") return true;
            else if (doc.Kw(i) is "FROM" or "WHERE" or "OUTPUT" or "WHEN" or "THEN" or "SELECT" or "UPDATE") return false;
        }
        return false;
    }

    /// <summary>'=' or a compound assignment (<c>+=</c>, <c>-=</c>, <c>*=</c>, <c>/=</c>, <c>%=</c>, <c>&amp;=</c>, <c>|=</c>, <c>^=</c>: one token).</summary>
    bool IsAssignment(int i)
    {
        if (doc.IsP(i, '=')) return true;
        var t = doc.Toks[i];
        return t.Kind == TK.Punct && t.Length == 2 && doc.Text[t.Start + 1] == '=' && "+-*/%&|^".Contains(doc.Text[t.Start]);
    }

    static string? ColDetail(Col c, Source s) => ColumnDetail.Text(c.Type, c.Nullable, c.Pk, ColumnDetail.Source(s.HasAlias ? s.Exposed : null, s.Display));

    static string ColDoc(Col c, Source s) => (c.Note != null ? c.Note + " — " : "") + (s.Exposed != s.Display ? $"{s.Exposed}: {s.Display}" : s.Display);

    void Variables(string group)
    {
        foreach (var v in env.Vars.Values)
            Add(v.Name, v.IsParam ? CompletionKind.Parameter : CompletionKind.Variable, (v.Type ?? "") + (v.Output ? " OUTPUT" : ""), group,
                doc: v.IsParam ? "parameter" + (v.HasDefault ? " (has default)" : "") : "local variable");
    }

    void Qualified()
    {
        var q = cur.Qualifier;
        var sc = GetScopes();
        var all = sc.Inner.Concat(sc.Outer).ToList();
        Source? src = null;
        if (q.Count == 1)
        {
            src = Resolver.FindSource(all, q[0]);
            if (src == null && (q[0].StartsWith('#') || q[0].StartsWith('@')) && env.Tables.ContainsKey(q[0]))
                src = resolver.Named(null, null, q[0], null, sc.Ctes);
            if (src == null && sc.Ctes.Find(q[0]) != null) src = resolver.Named(null, null, q[0], null, sc.Ctes);
            if (src == null && env.Module?.TriggerTarget != null && q[0] is var n && (n.Equals("inserted", StringComparison.OrdinalIgnoreCase) || n.Equals("deleted", StringComparison.OrdinalIgnoreCase)))
                src = resolver.Named(null, null, q[0], null, sc.Ctes);
        }
        else if (q.Count >= 2)
        {
            src = Resolver.FindSource(all, q, Schema.Database);
            if (src == null && q.Count < 4) // server.db.schema.t: a linked server's, whose columns are unknown
            {
                var obj = Schema.Find(q.Count >= 3 ? q[^3] : null, q[^2].Length == 0 ? null : q[^2], q[^1], SchemaIndex.IsRowset);
                if (obj != null) src = resolver.Named(q.Count >= 3 ? q[^3] : null, q[^2], q[^1], null, sc.Ctes);
            }
        }
        if (src != null)
        {
            var i = 0;
            foreach (var c in src.Columns) Add(Quote(c.Name), CompletionKind.Column, ColDetail(c, src), "0", doc: ColDoc(c, src), sortKey: (i++).ToString("D5"), pk: c.Pk);
            return;
        }
        // schema. in an expression → scalar functions of that schema; database. → its schemas
        var (dbName, schemaName) = q.Count >= 2 ? (q[^2], q[^1]) : ((string?)null, q[0]);
        var idx = Schema.ForDatabase(dbName);
        if (idx != null && idx.HasSchema(schemaName))
        {
            foreach (var o in idx.Snapshot.Objects)
                if (o.Kind == ObjectKind.Func && string.Equals(o.Schema, schemaName, StringComparison.OrdinalIgnoreCase))
                    Add(Quote(o.Name), CompletionKind.Func, o.ReturnType is { } rt ? "returns " + rt : "scalar function", "1", insert: Quote(o.Name) + "(${1})", snippet: true, lazyDoc: () => FuncSignature(o));
            return;
        }
        if (q.Count == 1 && Schema.IsDatabase(q[0]) && Schema.ForDatabase(q[0]) is { } other)
            foreach (var s in other.Schemas) Add(Quote(s), CompletionKind.Schema, "schema in " + q[0], "1");
    }

    bool DmlTarget()
    {
        var pk = doc.Kw(cur.Prev);
        return pk is "INTO" or "UPDATE" or "DELETE" or "MERGE" or "INSERT" or "TABLE" || (pk == "FROM" && doc.Kw(cur.Prev - 1) == "DELETE");
    }

    void Objects()
    {
        var dml = DmlTarget();
        var sc = GetScopes();
        var cteList = sc.Ctes.Limit > 0 ? Enumerable.Range(0, sc.Ctes.Limit).Select(i => sc.Ctes.List[i]).ToList() : [];
        foreach (var c in cteList)
        {
            var cols = resolver.CteColumns(c, sc.Ctes.Upto(sc.Ctes.List.IndexOf(c)));
            Add(Quote(c.ExpressionName.Value), CompletionKind.Cte, "CTE (" + Preview(cols) + ")", "0");
        }
        if (cteList.Count == 0) foreach (var n in TokenCteNames()) Add(Quote(n), CompletionKind.Cte, "CTE", "0");
        foreach (var t in env.Tables.Values)
            Add(t.Name, CompletionKind.TempTable, (t.IsVariable ? "table variable (" : "temp table (") + Preview(t.Columns) + ")", "1", insert: Inserted(t.Name));
        // The tables the script created above the cursor (completion audit M6).
        foreach (var (key, t) in env.ScriptTables)
            if (t != null)
                Add(Env.SchemaOfKey(key) is not { } ks || string.Equals(ks, env.DefaultSchema, StringComparison.OrdinalIgnoreCase) ? Quote(t.Name) : $"{Quote(ks)}.{Quote(t.Name)}",
                    // No column preview: it would parse every CREATE TABLE of the script on each request (review 2026-12-02).
                    CompletionKind.Table, "table created in the script", "1");
        if (Schema.Current is { } idx)
        {
            string Label(SnapObject o) => idx.ReachedUnqualified(o) ? Quote(o.Name) : FullName(o);
            foreach (var o in Listed(idx, "rowsets", SchemaIndex.IsRowset, ObjectGroup, Label, o => Writable(o, dml))) AddObject(o, Label(o));
            foreach (var s in idx.Schemas) Add(Quote(s), CompletionKind.Schema, "schema", "5");
        }
    }

    /// <summary>Tables first, then views, then the rest.</summary>
    static string ObjectGroup(SnapObject o) => o.Kind switch { ObjectKind.View => "3", ObjectKind.Tvf or ObjectKind.Synonym => "4", _ => "2" };

    static string FullName(SnapObject o) => $"{Quote(o.Schema)}.{Quote(o.Name)}";

    /// <summary>Not a table function where a table is written, nor a table the script dropped above the cursor.</summary>
    bool Writable(SnapObject o, bool dml) =>
        !(dml && o.Kind == ObjectKind.Tvf) && !(env.ScriptTables.TryGetValue(env.CreateKey(o.Schema, o.Name), out var dropped) && dropped == null);

    /// <summary>
    /// The objects of a slot to make items of: each of a schema, or the best names of a large one for the typed word
    /// (<see cref="SchemaIndex.Names"/>; <paramref name="group"/> and <paramref name="label"/> are the items' own).
    /// </summary>
    IEnumerable<SnapObject> Listed(SchemaIndex idx, string slot, Func<SnapObject, bool> of, Func<SnapObject, string> group, Func<SnapObject, string> label, Func<SnapObject, bool>? keep = null)
    {
        if (!idx.IsLarge) return idx.Snapshot.Objects.Where(of).Where(keep ?? (static _ => true));
        return idx.Names(slot, of, group, label).Best(word, CompletionNames.Limit, keep ?? (static _ => true), ct);
    }

    void AddObject(SnapObject o, string label)
    {
        var (kind, word) = o.Kind switch
        {
            ObjectKind.View => (CompletionKind.View, "view"),
            ObjectKind.Tvf => (CompletionKind.TableFunction, "table function"),
            ObjectKind.Synonym => (CompletionKind.Synonym, "synonym"),
            _ => (CompletionKind.Table, ""),
        };
        var group = ObjectGroup(o);
        // Shown right of the label, as tier 1 words it (complete.ts objectDetail): the schema, the kind unless a table,
        // the column count. Never the name again: the label already shows it.
        var detail = word.Length == 0 ? o.Schema : $"{o.Schema} · {word}";
        if (o.Kind != ObjectKind.Tvf && o.Columns is { Length: > 0 } cols) detail += cols.Length == 1 ? " · 1 col" : $" · {cols.Length} cols";
        if (o.Kind == ObjectKind.Tvf) Add(label, kind, detail, group, insert: label + "(${1})", snippet: true, lazyDoc: () => FuncSignature(o));
        else Add(label, kind, detail, group, lazyDoc: o.Columns is { Length: > 0 } ? () => Preview(Resolver.SnapCols(o)) : null);
    }

    void ObjectsQualified()
    {
        var q = cur.Qualifier;
        var dml = DmlTarget();
        if (q.Count == 1)
        {
            // The script's own tables in that schema (CREATE TABLE sales.AuditLog …; FROM sales.|), even in a schema the
            // snapshot does not know yet (review 2026-12-03).
            var scripted = false;
            foreach (var (key, t) in env.ScriptTables)
                if (t != null && string.Equals(Env.SchemaOfKey(key), q[0], StringComparison.OrdinalIgnoreCase)) { Add(Quote(t.Name), CompletionKind.Table, "table created in the script", "1"); scripted = true; }
            if (Schema.Current is { } idx && idx.HasSchema(q[0]))
            {
                foreach (var o in InSchema(idx, q[0], o => Writable(o, dml))) AddObject(o, Quote(o.Name));
                // Item 6: sys.* / INFORMATION_SCHEMA.* views and table functions, read-only (never a DML target).
                if (!dml)
                    foreach (var o in SchemaIndex.SystemObjects)
                        if (string.Equals(o.Schema, q[0], StringComparison.OrdinalIgnoreCase)) AddObject(o, Quote(o.Name));
                return;
            }
            if (scripted) return;
            if (Schema.IsDatabase(q[0]) && Schema.ForDatabase(q[0]) is { } other)
                foreach (var s in other.Schemas) Add(Quote(s), CompletionKind.Schema, "schema in " + q[0], "1");
            return;
        }
        // Srv.Db.schema.| names a linked server's object: never this server's catalog (completion audit, T-SQL low item).
        if (q.Count >= 3) return;
        var dbIdx = Schema.ForDatabase(q[^2]);
        if (dbIdx == null) return;
        var schema = q[^1].Length == 0 ? dbIdx.DefaultSchema : q[^1]; // Db..t: the login's default schema there
        foreach (var o in InSchema(dbIdx, schema)) AddObject(o, Quote(o.Name));
    }

    IEnumerable<SnapObject> InSchema(SchemaIndex idx, string schema, Func<SnapObject, bool>? keep = null) =>
        Listed(idx, "in " + schema, o => SchemaIndex.IsRowset(o) && string.Equals(o.Schema, schema, StringComparison.OrdinalIgnoreCase), ObjectGroup, static o => Quote(o.Name), keep);

    IEnumerable<string> TokenCteNames()
    {
        var seg = cur.Seg;
        if (seg == null || seg.Kw != "WITH") yield break;
        var depth = 0;
        for (var i = seg.First; i <= seg.Last; i++)
        {
            if (doc.IsP(i, '(')) { depth++; continue; }
            if (doc.IsP(i, ')')) { depth--; continue; }
            if (depth != 0 || !(i == seg.First || doc.IsP(i, ','))) continue;
            var n = i + 1;
            if (n > seg.Last || !doc.Toks[n].IsName()) continue;
            var k = n + 1;
            if (doc.IsP(k, '('))
            {
                var d = 0;
                for (; k <= seg.Last; k++)
                {
                    if (doc.IsP(k, '(')) d++;
                    else if (doc.IsP(k, ')') && --d == 0) { k++; break; }
                }
            }
            if (doc.Kw(k) == "AS" && doc.IsP(k + 1, '(')) yield return SqlLexer.Ident(doc.Text, doc.Toks[n]);
        }
    }

    void Procs()
    {
        if (Schema.Current is not { } idx) return;
        var q = cur.Qualifier;
        string Label(SnapObject o) => q.Count > 0 || idx.ReachedUnqualified(o) ? Quote(o.Name) : FullName(o);
        bool IsListed(SnapObject o) => o.Kind == ObjectKind.Proc && (q.Count == 0 || string.Equals(o.Schema, q[^1], StringComparison.OrdinalIgnoreCase));
        foreach (var o in Listed(idx, q.Count == 0 ? "procedures" : "procedures in " + q[^1], IsListed, static _ => "1", Label))
        {
            var label = Label(o);
            var ps = (o.Params ?? []).Where(x => x.Ordinal > 0).OrderBy(x => x.Ordinal).Select(x => $"{x.Name} {x.Type}" + (x.Output ? " OUTPUT" : ""));
            Add(label, CompletionKind.Proc, $"{o.Schema} · procedure", "1", doc: "(" + string.Join(", ", ps) + ")");
        }
    }

    void ExecArgs()
    {
        var exec = extra;
        var seg = cur.Seg!;
        var t = doc.Toks;
        var j = exec + 1;
        if (j + 1 < t.Count && t[j].Kind == TK.Variable && doc.IsP(j + 1, '=')) j += 2;
        var nameEnd = TSqlCompletion.NameEnd(doc, j, seg.Last);
        if (nameEnd < 0) return;
        var proc = TSqlCompletion.ResolveProc(doc, Schema, TSqlCompletion.NameParts(doc, j, nameEnd));
        if (proc is not { } pr) { Variables("2"); return; }
        // Arguments already written anywhere in the statement: named (@p =) and positional ones before the first named.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var positional = 0;
        var sawNamed = false;
        var depth = 0;
        var argStart = true;
        for (var k = nameEnd + 1; k <= seg.Last; k++)
        {
            if (doc.IsP(k, '(')) { depth++; continue; }
            if (doc.IsP(k, ')')) { depth--; continue; }
            if (depth > 0) continue;
            if (doc.IsP(k, ',')) { argStart = true; continue; }
            if (t[k].Start >= cur.PrefixStart && t[k].Start < cur.PrefixEnd) { argStart = false; continue; }
            if (!argStart) continue;
            argStart = false;
            if (t[k].Kind == TK.Variable && doc.IsP(k + 1, '=')) { used.Add(doc.TokText(k)); sawNamed = true; }
            else if (!sawNamed && doc.Kw(k) != "WITH") positional++;
        }
        var ps = pr.Params;
        for (var i = 0; i < ps.Count; i++)
        {
            var p = ps[i];
            if (i < positional || used.Contains(p.Name)) continue;
            var insert = p.Output ? $"{p.Name} = ${{1}} OUTPUT" : $"{p.Name} = ${{1}}";
            var detail = p.Type + (p.Output ? " OUTPUT" : "") + (p.HasDefault ? " = default" : "");
            Add(p.Name, CompletionKind.Parameter, detail, "0", insert: insert, snippet: true,
                doc: $"{pr.Label} parameter {i + 1}" + (p.HasDefault ? " (optional)" : " (required)"), sortKey: i.ToString("D4"));
        }
        Variables("2");
    }

    void Types()
    {
        foreach (var (label, insert, detail) in Builtins.Types) Add(label, CompletionKind.Type, detail, "1", insert: insert, snippet: insert != null);
        if (cur.Seg?.Kw == "DECLARE" && cur.Seg.Kind == SegKind.Statement)
        {
            Add("TABLE", CompletionKind.Keyword, "table variable", "0", insert: "TABLE (\n\t$0\n)", snippet: true);
            Add("CURSOR", CompletionKind.Keyword, "cursor variable", "2");
        }
        if (Schema.Current is { } idx)
            foreach (var o in idx.Snapshot.Objects)
                if (o.Kind == ObjectKind.Type)
                    Add(idx.ReachedUnqualified(o) ? Quote(o.Name) : $"{Quote(o.Schema)}.{Quote(o.Name)}", CompletionKind.Type, o.Schema + " · user type", "3");
    }

    void Cursors()
    {
        foreach (var c in env.Cursors) Add(c, CompletionKind.Cursor, "cursor", "0", insert: Inserted(c));
        foreach (var v in env.Vars.Values) if (string.Equals(v.Type, "cursor", StringComparison.OrdinalIgnoreCase)) Add(v.Name, CompletionKind.Cursor, "cursor variable", "1");
    }

    void InsertColumns()
    {
        var open = extra;
        var seg = cur.Seg!;
        var t = doc.Toks;
        Source? target;
        if (doc.Kw(open - 1) == "INSERT" && doc.Kw(open - 2) == "THEN")
        {
            // MERGE [INTO] target ...
            target = null;
            for (var i = seg.First; i < open; i++)
            {
                if (doc.Kw(i) != "MERGE") continue;
                var j = i + 1;
                if (doc.Kw(j) == "INTO") j++;
                var end = TSqlCompletion.NameEnd(doc, j, seg.Last);
                if (end < 0) break;
                var parts = TSqlCompletion.NameParts(doc, j, end);
                target = resolver.Named(parts, null, CteScope.Empty);
                break;
            }
        }
        else
        {
            var k = open - 1;
            var end = k;
            if (t[k].Kind == TK.Variable) target = resolver.Named(null, null, doc.TokText(k), null, CteScope.Empty);
            else
            {
                k = TSqlCompletion.NameStart(doc, k, seg.First);
                var parts = TSqlCompletion.NameParts(doc, k, end);
                target = resolver.Named(parts, null, GetScopes().Ctes);
            }
        }
        if (target == null) return;
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = open + 1; i <= seg.Last && !doc.IsP(i, ')'); i++)
            if (t[i].IsName() && !(t[i].Start >= cur.PrefixStart && t[i].Start < cur.PrefixEnd)) listed.Add(SqlLexer.Ident(doc.Text, t[i]));
        var n = 0;
        foreach (var c in target.Columns)
        {
            if (listed.Contains(c.Name) || (c.Note?.Contains("computed") ?? false)) { n++; continue; }
            Add(Quote(c.Name), CompletionKind.Column, ColDetail(c, target), "0", doc: ColDoc(c, target), sortKey: (n++).ToString("D5"), pk: c.Pk);
        }
    }

    static string Preview(IReadOnlyList<Col> cols)
    {
        var names = cols.Take(6).Select(c => c.Name);
        return string.Join(", ", names) + (cols.Count > 6 ? ", …" : "");
    }

    static string FuncSignature(SnapObject o) =>
        $"{o.Schema}.{o.Name}(" + string.Join(", ", (o.Params ?? []).Where(p => p.Ordinal > 0).OrderBy(p => p.Ordinal).Select(p => $"{p.Name} {p.Type}")) + ")"
        + (o.ReturnType != null ? " → " + o.ReturnType : o.Kind == ObjectKind.Tvf ? " → TABLE" : "");

    /// <summary>
    /// A name as inserted: bracketed unless it is a regular identifier that is not a reserved word. A reserved word
    /// (USER, ORDER, …) must be bracketed even when its characters are plain: bare `SELECT User` calls the USER function
    /// and silently returns the login instead of the column. Tier 1 quotes the same way (complete.ts needsQuote).
    /// </summary>
    internal static string Quote(string name)
    {
        if (name.Length == 0) return name;
        var ok = (char.IsLetter(name[0]) || name[0] is '_' or '#' or '@') && name.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '#' or '@' or '$');
        return ok && !IsReserved(name) ? name : "[" + name.Replace("]", "]]") + "]";
    }

    /// <summary>
    /// The insert text of a name labelled as written (aliases, temp tables, cursors): its bracketed form when it needs one,
    /// else null (the label). Tier 1 labels these the same way, bare, and the webview merges by label (completion audit,
    /// low item: a bare `order` alias was inserted unbracketed).
    /// </summary>
    static string? Inserted(string name) => Quote(name) is var q && q != name ? q : null;

    static readonly ThreadLocal<TSqlParser> QuoteParsers = new(TSqlParsing.NewParser);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ReservedCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ScriptDom's lexer reads a reserved keyword as its own token type and an unreserved word (NAME, COUNT) as an
    /// Identifier (the same test as TSqlReferenceFinder.Bare). Cached per name: schema names repeat on every request.
    /// </summary>
    static bool IsReserved(string name)
    {
        if (!MayBeReserved(name)) return false;
        if (ReservedCache.TryGetValue(name, out var r)) return r;
        var tokens = TSqlParsing.Lex(QuoteParsers.Value!, name, out var errors);
        r = !(tokens != null && errors.Count == 0 && tokens.Count(t => t.TokenType != TSqlTokenType.EndOfFile) == 1 && tokens[0].TokenType == TSqlTokenType.Identifier);
        Keep(name, r);
        return r;
    }

    /// <summary>No reserved word holds a digit or a $, or starts with # or @.</summary>
    static bool MayBeReserved(string name) => name.Length > 0 && name[0] is not ('#' or '@') && name.AsSpan().IndexOfAny("0123456789$") < 0;

    static void Keep(string name, bool reserved)
    {
        if (ReservedCache.Count > 200_000) ReservedCache.Clear(); // bounded: names come from snapshots
        ReservedCache[name] = reserved;
    }

    /// <summary>
    /// <see cref="IsReserved"/> for a large schema's names in one pass of the lexer: starting it for each of 100,000 names
    /// took 8 seconds of the first request, one text of them all 0.2.
    /// </summary>
    internal static void ReadReserved(IEnumerable<string> names)
    {
        var words = names.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => MayBeReserved(n) && (char.IsLetter(n[0]) || n[0] == '_') && n.All(c => char.IsLetter(c) || c is '_' or '#' or '@') && !ReservedCache.ContainsKey(n)).ToList();
        if (words.Count == 0) return;
        var tokens = TSqlParsing.Lex(QuoteParsers.Value!, string.Join('\n', words), out var errors)?
            .Where(t => t.TokenType is not (TSqlTokenType.EndOfFile or TSqlTokenType.WhiteSpace)).ToList();
        // One token a name, spelled as the name: else each is read on its own when it is asked for.
        if (tokens == null || errors.Count > 0 || tokens.Count != words.Count) return;
        for (var i = 0; i < words.Count; i++)
            if (tokens[i].Text == words[i]) Keep(words[i], tokens[i].TokenType != TSqlTokenType.Identifier);
    }
}
