using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.ClickHouse;

/// <summary>
/// Find usages and rename for ClickHouse (Phase D5) on <see cref="ClickHouseTokenizer"/> tokens. Queries are read by the
/// SQLite / DuckDB finder (<see cref="FileEngineReferenceFinder"/>) under ClickHouse's rules — names compare exactly
/// (<c>T</c> is not <c>t</c>), backticks and double quotes quote them — and this class adds what only ClickHouse writes:
/// <list type="bullet">
/// <item>A view's header between its name and <c>AS</c> (the column list the server stores, a materialized view's ENGINE and
/// keys) is no query: the base finder reads the text with it blanked out (offsets unchanged), so a column of the view's own
/// list or of its inner table is never taken for a column of the table it reads.</item>
/// <item>A materialized view's <c>TO db.target</c> is a reference to that table, and the column list after it names the
/// target's columns the view writes by name.</item>
/// <item>A dictionary (<c>CREATE DICTIONARY</c>) reads its source table from string arguments:
/// <c>SOURCE(CLICKHOUSE(TABLE 'x' DB 'y'))</c> is an exact hit on 'x' with DB given (the literal is the name, nothing resolves
/// it), a possible one without DB (which database the server reads is not written in the definition). Its attributes are
/// read from source columns of the same name, so a source column's rename makes them possible hits.</item>
/// <item><c>dictGet('db.dict', …)</c> and the other <c>dict*</c> / <c>joinGet</c> functions name a dictionary (or Join
/// table) in their first argument: a string is read as the name — qualified, or in the current database like an unqualified
/// table name (the server qualifies it in a stored view: measured) — so it is an exact hit, and a rename writes the new name
/// into the string. An identifier there is the dictionary's name too. joinGet's second argument is the Join table's column.</item>
/// </list>
/// Strings other than those, and comments, are never matched.
/// </summary>
public sealed class ClickHouseReferenceFinder : IReferenceFinder
{
    public static readonly ClickHouseReferenceFinder Instance = new();

    static readonly StringComparer N = StringComparer.Ordinal;
    readonly FileEngineReferenceFinder _base = new(ClickHouseLanguageService.RulesFor("default"), static (_, _) => false, LambdaSyntax.Arrow);

    /// <summary>Functions whose first argument names a dictionary (or, for joinGet, a Join table).</summary>
    static readonly HashSet<string> NamingFunctions = new(StringComparer.Ordinal)
    {
        "dictGet", "dictGetOrDefault", "dictGetOrNull", "dictHas", "dictGetHierarchy", "dictIsIn", "dictGetChildren", "dictGetDescendants", "dictGetAll",
        "dictGetString", "dictGetStringOrDefault", "dictGetUInt8", "dictGetUInt16", "dictGetUInt32", "dictGetUInt64", "dictGetInt8", "dictGetInt16",
        "dictGetInt32", "dictGetInt64", "dictGetFloat32", "dictGetFloat64", "dictGetDate", "dictGetDateTime", "dictGetUUID", "dictGetIPv4", "dictGetIPv6",
        "dictGetUInt8OrDefault", "dictGetUInt16OrDefault", "dictGetUInt32OrDefault", "dictGetUInt64OrDefault", "dictGetInt8OrDefault", "dictGetInt16OrDefault",
        "dictGetInt32OrDefault", "dictGetInt64OrDefault", "dictGetFloat32OrDefault", "dictGetFloat64OrDefault", "dictGetDateOrDefault",
        "dictGetDateTimeOrDefault", "dictGetUUIDOrDefault", "dictGetIPv4OrDefault", "dictGetIPv6OrDefault", "joinGet", "joinGetOrNull",
        // The table function: FROM dictionary('db.d').
        "dictionary",
    };

    const string NoDatabaseReason = "the dictionary's SOURCE names no DB: which database the server reads the table in is not written in the definition";
    const string AttributeReason = "a dictionary reads each attribute from the source column of the same name: renaming it here renames the dictionary's attribute too";

    static bool Ident(PgToken t) => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;
    static bool P(List<PgToken> c, int i, string p) => i >= 0 && i < c.Count && c[i].Kind is PgTokenKind.Punct or PgTokenKind.Operator && c[i].Text == p;
    static string Name(PgToken t) => t.Kind == PgTokenKind.QuotedIdent ? ClickHouseTokenizer.UnquoteText(t.Text) : t.Text;

    /// <summary>A text read once: its code tokens, the CREATE headers in it, and the text the base finder reads (headers blanked).</summary>
    sealed class Doc
    {
        public required List<PgToken> Code { get; init; }
        public required List<ClickHouseCreateHeader> Headers { get; init; }
        /// <summary>Token index ranges [from, to] blanked for the base finder.</summary>
        public required List<(int From, int To)> Blanked { get; init; }
        public required string Masked { get; init; }

        public bool InBlank(int offset) => Blanked.Any(b => Code[b.From].Offset <= offset && offset < Code[b.To].Offset + Code[b.To].Length);
    }

    static Doc Read(string text)
    {
        var (code, statements) = ClickHouseCreateHeader.Read(text);
        var headers = new List<ClickHouseCreateHeader>();
        var blanked = new List<(int, int)>();
        foreach (var (start, end) in statements)
        {
            if (ClickHouseCreateHeader.Read(code, start, end) is not { } h) continue;
            headers.Add(h);
            if (h.Kind == ClickHouseCreateKind.Dictionary)
            {
                // No query in it: everything is read here.
                blanked.Add((start, end - 1));
                continue;
            }
            // MATERIALIZED / LIVE / WINDOW: the base finder reads a CREATE VIEW (its name is then the view's own).
            if (h.Kind != ClickHouseCreateKind.View) blanked.Add((h.KindWord, h.KindWord));
            var last = h.As >= 0 ? h.As - 1 : end - 1;
            if (last > h.Name[^1]) blanked.Add((h.Name[^1] + 1, last));
        }
        string masked;
        if (blanked.Count == 0) masked = text;
        else
        {
            var chars = text.ToCharArray();
            foreach (var (from, to) in blanked)
                for (var k = code[from].Offset; k < code[to].Offset + code[to].Length; k++)
                    if (chars[k] is not ('\n' or '\r')) chars[k] = ' ';
            masked = new string(chars);
        }
        return new Doc { Code = code, Headers = headers, Blanked = blanked, Masked = masked };
    }

    static string Resolve(string? schema, string name, RefContext ctx)
    {
        if (schema != null) return schema;
        var schemas = ctx.SchemasOf(name);
        if (schemas.Contains(ctx.DefaultSchema, N)) return ctx.DefaultSchema;
        return schemas.Count == 1 ? schemas.First() : ctx.DefaultSchema;
    }

    static (string Schema, string Name) Resolve(List<PgToken> c, IReadOnlyList<int> chain, RefContext ctx)
    {
        var name = Name(c[chain[^1]]);
        return (Resolve(chain.Count >= 2 ? Name(c[chain[^2]]) : null, name, ctx), name);
    }

    static bool IsTable(RefTarget t, string schema, string name) => N.Equals(t.Name, name) && N.Equals(t.Schema, schema);

    /// <summary>A dictionary's SOURCE(CLICKHOUSE(TABLE … DB … | QUERY '…')): the value tokens, -1 where not given.</summary>
    static (int Table, int Db) Source(List<PgToken> c, ClickHouseCreateHeader h) => SourceParts(c, h) is var (t, d, _, _, _) ? (t, d) : (-1, -1);

    /// <summary>The SOURCE(CLICKHOUSE(…)) value tokens (-1 where not given) and the token range of its arguments.</summary>
    static (int Table, int Db, int Query, int From, int To) SourceParts(List<PgToken> c, ClickHouseCreateHeader h)
    {
        for (var k = h.Start; k + 3 < h.End; k++)
        {
            if (!(c[k].Is("SOURCE") && P(c, k + 1, "(") && c[k + 2].Is("CLICKHOUSE") && P(c, k + 3, "("))) continue;
            var close = ClickHouseCreateHeader.Close(c, k + 3, h.End);
            int table = -1, db = -1, query = -1;
            for (var m = k + 4; m + 1 < close; m++)
            {
                if (c[m].Kind != PgTokenKind.Word || !(c[m + 1].Kind == PgTokenKind.String || Ident(c[m + 1]))) continue;
                if (c[m].Is("TABLE")) table = m + 1;
                else if (c[m].Is("DB")) db = m + 1;
                else if (c[m].Is("QUERY") && c[m + 1].Kind == PgTokenKind.String) query = m + 1;
                m++;
            }
            return (table, db, query, k, close);
        }
        return (-1, -1, -1, -1, -1);
    }

    const string SourceQueryReason = "The dictionary's source query or condition names it, so after the rename its next load fails. That text is not rewritten by a rename: untick this reference to rename the rest, and change the dictionary's SOURCE by hand";

    /// <summary>SOURCE(CLICKHOUSE(…)) keys whose string value is SQL text, not a name.</summary>
    static readonly HashSet<string> SourceTextKeys = new(StringComparer.OrdinalIgnoreCase) { "QUERY", "WHERE", "UPDATE_FIELD", "INVALIDATE_QUERY" };

    /// <summary>
    /// The tokens of a dictionary's definition that can name a source column (review round 3 of lead review 2): each attribute's
    /// name and its EXPRESSION / DEFAULT expression (not its type, nor HIERARCHICAL / INJECTIVE / IS_OBJECT_ID), the PRIMARY KEY
    /// list and RANGE(MIN … MAX …). Type names, LAYOUT, LIFETIME, SETTINGS, COMMENT and ON CLUSTER are never columns.
    /// </summary>
    static IEnumerable<int> ColumnPlaces(List<PgToken> c, ClickHouseCreateHeader h)
    {
        if (h.Columns is { } cols)
        {
            var depth = 0;
            var expectName = true;
            var inExpression = false;
            for (var k = cols.Open + 1; k < cols.Close; k++)
            {
                if (P(c, k, "(") || P(c, k, "[")) { depth++; continue; }
                if (P(c, k, ")") || P(c, k, "]")) { depth--; continue; }
                if (depth == 0 && P(c, k, ",")) { expectName = true; inExpression = false; continue; }
                if (expectName && Ident(c[k])) { expectName = false; yield return k; continue; }
                if (depth == 0 && c[k].Kind == PgTokenKind.Word)
                {
                    if (c[k].Is("EXPRESSION") || c[k].Is("DEFAULT")) { inExpression = true; continue; }
                    if (c[k].Is("HIERARCHICAL") || c[k].Is("BIDIRECTIONAL") || c[k].Is("INJECTIVE") || c[k].Is("IS_OBJECT_ID")) { inExpression = false; continue; }
                }
                if (inExpression && Ident(c[k]) && !P(c, k + 1, "(")) yield return k;
            }
        }
        for (var k = (h.Columns?.Close ?? h.Name[^1]) + 1; k + 1 < h.End; k++)
        {
            if (c[k].Is("PRIMARY") && c[k + 1].Is("KEY"))
            {
                // PRIMARY KEY a, b or PRIMARY KEY (a, b) (verification review: the server takes both).
                var first = k + 2 < h.End && P(c, k + 2, "(") ? k + 3 : k + 2;
                for (var m = first; m < h.End && Ident(c[m]); m += 2)
                {
                    yield return m;
                    if (!P(c, m + 1, ",")) break;
                }
            }
            if (c[k].Is("RANGE") && P(c, k + 1, "("))
                for (var m = k + 2; m + 1 < h.End && !P(c, m, ")"); m++)
                    if ((c[m].Is("MIN") || c[m].Is("MAX")) && Ident(c[m + 1])) yield return m + 1;
        }
    }

    /// <summary>Whether a dictionary's source query (a string) names <paramref name="name"/> as a name, on its own tokens.</summary>
    static bool QueryNames(PgToken query, string name)
    {
        foreach (var t in ClickHouseTokenizer.Tokenize(ClickHouseTokenizer.UnquoteText(query.Text)))
            if (Ident(t) && N.Equals(Name(t), name)) return true;
        return false;
    }

    static string Value(PgToken t) => t.Kind == PgTokenKind.String ? ClickHouseTokenizer.UnquoteText(t.Text) : Name(t);

    /// <summary>The table a dictionary reads, and whether its database is written (else the dictionary's own or the default one).</summary>
    static (string Schema, string Name, bool Exact)? SourceTable(List<PgToken> c, ClickHouseCreateHeader h, RefContext ctx)
    {
        var (table, db) = Source(c, h);
        if (table < 0) return null;
        var name = Value(c[table]);
        if (db >= 0) return (Value(c[db]), name, true);
        var own = h.Name.Count >= 2 ? Name(c[h.Name[^2]]) : ctx.DefaultSchema;
        return (own, name, false);
    }

    /// <summary>The first argument of a dictionary function call at <paramref name="i"/> (the function's name), or -1.</summary>
    static int NamingArgument(List<PgToken> c, int i) =>
        c[i].Kind == PgTokenKind.Word && NamingFunctions.Contains(c[i].Text) && P(c, i + 1, "(") && i + 2 < c.Count && (c[i + 2].Kind == PgTokenKind.String || Ident(c[i + 2]))
        && !(i > 0 && P(c, i - 1, ".")) ? i + 2 : -1;

    /// <summary>'db.name' or 'name' in a string: split at the first dot, as the server reads it (measured).</summary>
    static (string? Schema, string Name) Split(string value)
    {
        var dot = value.IndexOf('.');
        return dot > 0 ? (value[..dot], value[(dot + 1)..]) : (null, value);
    }

    // ---------------------------------------------------------------------------------------------- find

    public RefScan Find(string text, RefTarget target, RefContext ctx)
    {
        var d = Read(text);
        var c = d.Code;
        var hits = new Dictionary<int, RefHit>();
        void Hit(int i, RefConfidence confidence, string? reason = null, bool definition = false) =>
            hits.TryAdd(c[i].Offset, new RefHit(c[i].Offset, c[i].Length, confidence, reason, definition));

        // Dictionary function arguments: names of dictionaries, never columns.
        var naming = new HashSet<int>();
        var blanked = new HashSet<int>();
        foreach (var (from, to) in d.Blanked) for (var k = from; k <= to; k++) blanked.Add(k);
        for (var i = 0; i < c.Count; i++)
        {
            if (blanked.Contains(i)) continue;
            var arg = NamingArgument(c, i);
            if (arg < 0) continue;
            if (c[arg].Kind == PgTokenKind.String)
            {
                var (schema, name) = Split(ClickHouseTokenizer.UnquoteText(c[arg].Text));
                if (target.Kind is RefKind.Table or RefKind.View && name.Length > 0 && N.Equals(name, target.Name) && N.Equals(Resolve(schema, name, ctx), target.Schema))
                    Hit(arg, RefConfidence.Exact);
                // A column with a dot (a Nested part) is not written into the string: Rename reads what stands before the dot as a database.
                if (target.Kind == RefKind.Column && c[i].Text is "joinGet" or "joinGetOrNull" && P(c, arg + 1, ",") && arg + 2 < c.Count && c[arg + 2].Kind == PgTokenKind.String
                    && IsTable(target, Resolve(schema, name, ctx), name) && N.Equals(ClickHouseTokenizer.UnquoteText(c[arg + 2].Text), target.Column) && !target.Column!.Contains('.'))
                    Hit(arg + 2, RefConfidence.Exact);
                continue;
            }
            var chain = ClickHouseCreateHeader.Chain(c, arg, c.Count);
            foreach (var k in chain) naming.Add(c[k].Offset);
            if (target.Kind is RefKind.Table or RefKind.View && chain.Count <= 2)
            {
                var (schema, name) = Resolve(c, chain, ctx);
                if (IsTable(target, schema, name)) Hit(chain[^1], RefConfidence.Exact);
            }
        }

        foreach (var h in _base.Find(d.Masked, target, ctx).Hits)
            if (!d.InBlank(h.Offset) && !naming.Contains(h.Offset)) hits.TryAdd(h.Offset, h);

        foreach (var h in d.Headers)
        {
            var (ownSchema, ownName) = Resolve(c, h.Name, ctx);
            if (h.Kind == ClickHouseCreateKind.Dictionary)
            {
                var source = SourceTable(c, h, ctx);
                var (table, _, query, sourceFrom, sourceTo) = SourceParts(c, h);
                // Lead review 2: a SOURCE(… QUERY '…') string names the table it loads from on its own tokens (which table each
                // name belongs to is not resolved: a possible hit).
                var queryReads = query >= 0 && QueryNames(c[query], target.Name);
                if (target.Kind is RefKind.Table or RefKind.View)
                {
                    if (IsTable(target, ownSchema, ownName)) Hit(h.Name[^1], RefConfidence.Exact, null, definition: true);
                    if (source is { } s && IsTable(target, s.Schema, s.Name))
                        Hit(table, s.Exact ? RefConfidence.Exact : RefConfidence.Possible, s.Exact ? null : NoDatabaseReason);
                    // Every SOURCE string that is SQL text and names the table (QUERY, WHERE, INVALIDATE_QUERY, UPDATE_FIELD): listed,
                    // never rewritten (verification review).
                    for (var k = sourceFrom + 1; sourceFrom >= 0 && k + 1 < sourceTo; k++)
                        if (c[k].Kind == PgTokenKind.Word && SourceTextKeys.Contains(c[k].Text) && c[k + 1].Kind == PgTokenKind.String && QueryNames(c[k + 1], target.Name))
                            hits.TryAdd(c[k + 1].Offset, new RefHit(c[k + 1].Offset, c[k + 1].Length, RefConfidence.Possible, SourceQueryReason, NotRenamed: true));
                }
                else if (target.Kind == RefKind.Column && (source is { } s && IsTable(target, s.Schema, s.Name) || queryReads))
                {
                    // Review of lead review 2: every place the dictionary can read the column, on tokens. Outside SOURCE(…): its
                    // attributes, their EXPRESSION / DEFAULT expressions and the PRIMARY KEY (names compared exactly, as the
                    // server does). Inside SOURCE(…): only its strings (QUERY, UPDATE_FIELD, WHERE …), each on its own tokens; its
                    // words are parameter keys and the table's own name.
                    foreach (var k in ColumnPlaces(c, h))
                        if (N.Equals(Name(c[k]), target.Column)) Hit(k, RefConfidence.Possible, AttributeReason);
                    for (var k = sourceFrom + 1; sourceFrom >= 0 && k + 1 < sourceTo; k++)
                        if (c[k].Kind == PgTokenKind.Word && SourceTextKeys.Contains(c[k].Text) && c[k + 1].Kind == PgTokenKind.String && QueryNames(c[k + 1], target.Column!))
                            hits.TryAdd(c[k + 1].Offset, new RefHit(c[k + 1].Offset, c[k + 1].Length, RefConfidence.Possible, SourceQueryReason, NotRenamed: true));
                }
                continue;
            }
            // A refreshable view's DEPENDS ON names other views (it refreshes after them).
            if (target.Kind is RefKind.Table or RefKind.View)
                foreach (var dep in h.DependsOn)
                    if (dep.Count <= 2 && Resolve(c, dep, ctx) is var (depSchema, depName) && IsTable(target, depSchema, depName)) Hit(dep[^1], RefConfidence.Exact);
            if (h.To is not { } to) continue;
            var (toSchema, toName) = Resolve(c, to, ctx);
            if (target.Kind is RefKind.Table or RefKind.View && IsTable(target, toSchema, toName)) Hit(to[^1], RefConfidence.Exact);
            if (target.Kind == RefKind.Column && h.ToColumns is { } list && IsTable(target, toSchema, toName))
                foreach (var col in ClickHouseCreateHeader.ColumnNames(c, list))
                    if (N.Equals(Name(c[col]), target.Column)) Hit(col, RefConfidence.Exact);
        }
        return new RefScan(hits.Values.OrderBy(h => h.Offset).ToList());
    }

    // ---------------------------------------------------------------------------------------------- target at cursor

    public RefTarget? TargetAt(string text, int offset, RefContext ctx)
    {
        var d = Read(text);
        var c = d.Code;
        var at = -1;
        for (var i = 0; i < c.Count; i++)
            if ((Ident(c[i]) || c[i].Kind == PgTokenKind.String) && c[i].Offset <= offset && offset <= c[i].Offset + c[i].Length) { at = i; break; }
        if (at < 0) return null;
        foreach (var h in d.Headers)
        {
            if (at < h.Start || at >= h.End) continue;
            if (h.Name[^1] == at)
            {
                var (schema, name) = Resolve(c, h.Name, ctx);
                return new RefTarget(h.Kind == ClickHouseCreateKind.Dictionary ? RefKind.Table : RefKind.View, schema, name);
            }
            if (h.DependsOn.FirstOrDefault(dep => dep[^1] == at) is { } dependsOn)
            {
                var (schema, name) = Resolve(c, dependsOn, ctx);
                return new RefTarget(RefKind.View, schema, name);
            }
            if (h.To is { } to && to[^1] == at)
            {
                var (schema, name) = Resolve(c, to, ctx);
                return new RefTarget(RefKind.Table, schema, name);
            }
            if (h.To is { } target && h.ToColumns is { } list && ClickHouseCreateHeader.ColumnNames(c, list).Contains(at))
            {
                var (schema, name) = Resolve(c, target, ctx);
                return new RefTarget(RefKind.Column, schema, name, Name(c[at]));
            }
            if (h.Kind == ClickHouseCreateKind.Dictionary && Source(c, h).Table == at && SourceTable(c, h, ctx) is { } s)
                return new RefTarget(RefKind.Table, s.Schema, s.Name);
            if (d.InBlank(c[at].Offset)) return null;
        }
        if (c[at].Kind == PgTokenKind.String)
        {
            if (at < 2 || NamingArgument(c, at - 2) != at) return null;
            var (schema, name) = Split(ClickHouseTokenizer.UnquoteText(c[at].Text));
            return name.Length == 0 ? null : new RefTarget(RefKind.Table, Resolve(schema, name, ctx), name);
        }
        // An identifier naming a dictionary: dictGet(db.d, …).
        for (var i = Math.Max(0, at - 4); i <= at; i++)
        {
            var arg = NamingArgument(c, i);
            if (arg < 0 || !Ident(c[arg])) continue;
            var chain = ClickHouseCreateHeader.Chain(c, arg, c.Count);
            if (!chain.Contains(at)) continue;
            if (chain[^1] != at || chain.Count > 2) return null;
            var (schema, name) = Resolve(c, chain, ctx);
            return new RefTarget(RefKind.Table, schema, name);
        }
        return _base.TargetAt(d.Masked, offset, ctx);
    }

    public IReadOnlyList<(int Offset, int Length)>? LocalOccurrences(string text, int offset)
    {
        var d = Read(text);
        return d.InBlank(offset) ? null : _base.LocalOccurrences(d.Masked, offset);
    }

    // ---------------------------------------------------------------------------------------------- renames

    /// <summary>
    /// A name written the way the original was: bare when it can be, backticks when it was quoted or must be. A string hit
    /// (a dictionary's source table, dictGet's argument) keeps its database part and takes the new name as the server reads
    /// it there: as is, escaped for the string, never in backticks (dictGet('db.`x`') names a dictionary called `x`, measured).
    /// </summary>
    public string Rename(string original, string newName)
    {
        if (newName.Contains('\0')) throw new ArgumentException("A name cannot contain a NUL character.");
        if (original.Length > 0 && original[0] == '\'')
        {
            // A name in a string (dictGet('db.d', …), SOURCE … TABLE 'x'): any characters (a dictionary's source query is a hit
            // marked NotRenamed, never passed here).
            var (schema, _) = Split(ClickHouseTokenizer.UnquoteText(original));
            // The server splits the string at its first dot: a new name with one cannot stand alone there.
            if (schema == null && newName.Contains('.'))
                throw new ArgumentException("A name with a dot cannot be written in a dictionary name given as a string without its database (dictGet('db.name', …)): qualify it first.");
            return ClickHouseTokenizer.Literal(schema == null ? newName : schema + "." + newName);
        }
        return _base.Rename(original, newName);
    }

    /// <summary>ClickHouse stores a view's and a materialized view's query as text: a rename leaves it naming the old name (measured).</summary>
    public bool ServerTracked(string definition, ObjectKind kind) => false;

    public IReadOnlySet<int> UnaliasedSelectItems(string text, IReadOnlyCollection<int> offsets) =>
        offsets.Count == 0 ? new HashSet<int>() : _base.UnaliasedSelectItems(Read(text).Masked, offsets);

    public IReadOnlySet<int> SetOperationOrderItems(string text, IReadOnlyCollection<int> offsets) =>
        offsets.Count == 0 ? new HashSet<int>() : _base.SetOperationOrderItems(Read(text).Masked, offsets);

    public SelectListFacts? SelectList(string text, IReadOnlyCollection<int> offsets) => ((IReferenceFinder)_base).SelectList(Read(text).Masked, offsets);

    /// <summary>
    /// Measured on 26.8: RENAME TABLE of a materialized view's TO table leaves the view writing to the old name (inserts into
    /// its source then fail), and ALTER … MODIFY QUERY changes only the view's SELECT, so it cannot follow; a column renamed in
    /// the TO table is no longer written (the view's rows leave it empty, without an error). A live or window view cannot change
    /// its query in place. Those are refused; a materialized view that only reads the renamed table or column follows with
    /// MODIFY QUERY (see the rename script).
    /// </summary>
    public string? RenameRefusal(string definition, string label, RefTarget target, IReadOnlyList<RefHit> hits)
    {
        // The object's own name in its header is renamed by the server (RENAME TABLE renames a live view too).
        hits = hits.Where(x => !x.Definition).ToList();
        if (hits.Count == 0) return null;
        var d = Read(definition);
        if (d.Headers.FirstOrDefault() is not { } h) return null;
        var c = d.Code;
        bool Within(int from, int to) => hits.Any(x => x.Offset >= c[from].Offset && x.Offset < c[to].Offset + c[to].Length);
        if (h.Kind is ClickHouseCreateKind.LiveView or ClickHouseCreateKind.WindowView)
            return $"{label} is a {(h.Kind == ClickHouseCreateKind.LiveView ? "live" : "window")} view, which reads the old name: ClickHouse cannot change its query in place, and creating it again would lose what it holds. Rename by hand: drop it, rename, and create it again for the new name.";
        if (h.Kind != ClickHouseCreateKind.MaterializedView) return null;
        foreach (var dep in h.DependsOn)
            if (target.Kind != RefKind.Column && Within(dep[0], dep[^1]))
                return $"The refreshable materialized view {label} refreshes after {string.Join('.', dep.Select(k => Name(c[k])))} (DEPENDS ON): ALTER … MODIFY QUERY does not change that. Rename by hand: change its DEPENDS ON (ALTER TABLE … MODIFY REFRESH) after the rename.";
        if (h.To is not { } to) return null;
        var toName = string.Join('.', to.Select(k => Name(c[k])));
        if (target.Kind != RefKind.Column && Within(to[0], to[^1]))
            return $"The materialized view {label} writes into {toName} (TO {toName}): after a rename it would keep writing to the old name, and inserts into the table it reads would fail. ClickHouse cannot point a materialized view at another table in place (ALTER … MODIFY QUERY changes only its SELECT). Rename by hand: create the view again with TO the new name, then rename.";
        if (target.Kind == RefKind.Column && h.ToColumns is { } list && Within(list.Open, list.Close))
            return $"The materialized view {label} writes {target.Column} of {toName} by name: after the rename its rows would leave the renamed column empty without an error (measured), and ClickHouse cannot change the columns a materialized view writes in place. Rename by hand: rename the column, then change the view so it writes the new name.";
        return null;
    }
}
