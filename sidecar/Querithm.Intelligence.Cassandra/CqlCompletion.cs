using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// Tier-2 completion and signature help for CQL: the words that can follow, keyspaces, tables, columns, functions and types.
/// There is one table per statement and no alias, join or subquery, so the place of the cursor in the flat statement decides
/// alone. The table's key (<see cref="CqlKey"/>) decides which of its columns can stand there and which comes first: the
/// partition key in WHERE, only clustering columns in ORDER BY, no key column in SET.
/// </summary>
internal static class CqlCompletion
{
    /// <summary>How much text after the cursor is read for the rest of its statement (the FROM after a select list).</summary>
    const int MaxTail = 20_000;

    public static CompletionItem[] Complete(CompleteParams p, ISchemaSource source, CancellationToken ct)
    {
        // As the shared engine: tier 1 then answers alone, and the host logs it.
        try { return Items(p, source, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { Report(e); return []; }
    }

    /// <summary><see cref="Complete"/> without its net, so a test sees what throws.</summary>
    internal static CompletionItem[] Items(CompleteParams p, ISchemaSource source, CancellationToken ct)
    {
        if (Cursor.At(p.DocId, p.Text ?? "", p.Offset) is not { } cursor) return [];
        var answer = new Answer(cursor, new Schemas(source, p.ProfileId, p.Database, cursor.Keyspace), CompletionMatch.WordBefore(p.Text ?? "", p.Offset), ct);
        answer.Fill();
        return answer.ToArray();
    }

    /// <summary>To the host's log, through the hook every dialect on the shared engine reports to; it never throws.</summary>
    internal static void Report(Exception e)
    {
        try { PgTier2Completion.OnError?.Invoke(e); }
        catch (Exception) { /* a logging failure must not break typing */ }
    }

    // ------------------------------------------------------------------------------------------------ the cursor

    /// <summary>The statement around the cursor, without the word being typed.</summary>
    /// <param name="Before">Its code tokens before that word; only their text and how their lines lie to each other is of use.</param>
    /// <param name="After">Those after it; their offsets count from the cursor, so only their text is of use.</param>
    /// <param name="Keyspace">The last <c>USE</c> before the statement, which may not have run yet; null without one.</param>
    /// <param name="Batch">The cursor is in a BEGIN BATCH that has no APPLY BATCH before it.</param>
    /// <param name="BatchOpened">It stands right after that BATCH, where the batch's own USING TIMESTAMP goes.</param>
    internal sealed record Cursor(List<PgToken> Before, List<PgToken> After, string? Keyspace, bool Batch, bool BatchOpened = false)
    {
        /// <summary>
        /// Null where nothing can be offered: in a string, a comment, a number or a bind marker's name. With
        /// <paramref name="call"/> (signature help) only a string or a comment: <c>f(1|</c> is still inside the call.
        /// </summary>
        public static Cursor? At(string docId, string text, int offset, bool call = false, int piece = CqlScript.Piece)
        {
            offset = Math.Clamp(offset, 0, text.Length);
            var above = Above(docId, text, offset, piece);
            var head = CqlTokenizer.Tokenize(text[above.From.Offset..offset]);
            var quoted = false;
            var typing = default(PgToken);
            if (head.Count > 0)
            {
                typing = head[^1];
                if ((typing.Kind is PgTokenKind.Number && !call) || (typing.Kind == PgTokenKind.Comment && (typing.Text[1] != '*' || CqlTokenizer.IsUnclosed(typing)))) return null;
                if (typing.Kind is PgTokenKind.String or PgTokenKind.DollarString && CqlTokenizer.IsUnclosed(typing)) return null;
                quoted = typing.Kind == PgTokenKind.QuotedIdent && CqlTokenizer.IsUnclosed(typing);
                if (quoted || typing.Kind == PgTokenKind.Word) head.RemoveAt(head.Count - 1);
            }
            var parts = CqlScript.Split(head);
            var current = parts.Count > 0 && !parts[^1].Closed ? parts[^1] : null;
            var ended = Ended(above.From, current == null ? parts : parts.SkipLast(1));
            var keyspace = ended.Count > 0 ? ended[^1].Keyspace : above.From.Keyspace;
            above.Keep(ended);
            List<IReadOnlyList<PgToken>> open = current != null && CqlScript.LastStatement(current) is { Count: > 0 } last ? [.. CqlScript.AtLineStarts(last)] : [];
            if (current != null) keyspace = Used(current, current.Batch ? 0 : 1, keyspace);
            var before = open.Count > 0 ? open[^1].ToList() : [];
            // `= :na|`: the name of a marker is the user's own. In a batch it can stand before its first statement (USING TIMESTAMP :ts).
            var typed = before.Count > 0 ? before : current?.Code ?? [];
            if (!call && typed.Count > 0 && typed[^1].Text == ":")
            {
                var named = typed.Append(new PgToken(PgTokenKind.Word, typed[^1].Offset + 1, 1, typed[^1].Line, "x")).ToList();
                if (CqlMarkers.Find(named) is { Count: > 0 } markers && markers[^1].Offset == typed[^1].Offset) return null;
            }
            return new Cursor(before, Rest(text, offset, quoted), keyspace, current is { Batch: true }, current is { Batch: true } && current.Code[^1].Is("BATCH"));
        }

        /// <summary>From where the text is read to the cursor. What stands above it is read piece by piece, and each piece remembered.</summary>
        static CqlHead Above(string docId, string text, int offset, int piece)
        {
            var above = new CqlHead(docId, text, offset);
            for (var size = piece; offset - above.From.Offset > size;)
            {
                above.Keep(Ended(above.From, CqlScript.Whole(CqlTokenizer.Tokenize(text.Substring(above.From.Offset, size)))));
                var next = new CqlHead(docId, text, offset);
                // One request longer than the piece, or the memory is gone.
                if (next.From.Offset <= above.From.Offset) size *= 2;
                else (above, size) = (next, piece);
            }
            return above;
        }

        static List<CqlHead.Place> Ended(CqlHead.Place from, IEnumerable<CqlPart> parts)
        {
            var keyspace = from.Keyspace;
            var ended = new List<CqlHead.Place>();
            foreach (var part in parts)
            {
                keyspace = Used(part, 0, keyspace);
                ended.Add(new CqlHead.Place(from.Offset + part.End, from.Offset + part.ClosedAt, keyspace));
            }
            return ended;
        }

        /// <summary>
        /// The keyspace in force after the statements of a request but its <paramref name="last"/> ones; a USE that a line starts
        /// counts without the ';' behind it, before a batch too, as in the webview and the live checks.
        /// </summary>
        static string? Used(CqlPart part, int last, string? keyspace)
        {
            if (!part.Code.Any(t => t.Is("USE"))) return keyspace;
            foreach (var s in CqlScript.Statements(part).SelectMany(CqlScript.AtLineStarts).SkipLast(last))
                if (s[0].Is("USE") && CqlStatement.Read(s).Object is { } used) keyspace = used.Name.Name;
            return keyspace;
        }

        static List<PgToken> Rest(string text, int offset, bool quoted)
        {
            // The rest of the word the cursor is in belongs to it, and a closing quote the editor added.
            while (offset < text.Length && (char.IsAsciiLetterOrDigit(text[offset]) || text[offset] == '_')) offset++;
            if (quoted && offset < text.Length && text[offset] == '"') offset++;
            var rest = new List<PgToken>();
            var previous = default(PgToken) with { Line = 1, Text = "" };
            foreach (var t in CqlTokenizer.Tokenize(text.Substring(offset, Math.Min(MaxTail, text.Length - offset))))
            {
                if (t.IsTrivia) continue;
                if (t is { Kind: PgTokenKind.Punct, Text: ";" } || t.Is("APPLY") || CqlScript.StartsLine(t, previous.Line, previous)) break;
                rest.Add(previous = t);
            }
            return rest;
        }
    }

    // ------------------------------------------------------------------------------------------------ the schema

    /// <summary>The cached keyspaces of the connection. A failing or missing snapshot only makes the answer smaller.</summary>
    sealed class Schemas(ISchemaSource source, string? profileId, string? database, string? used)
    {
        /// <summary>The keyspace an unqualified name is looked up in; null when the tab has none.</summary>
        public string? Current { get; } = used ?? database;

        public IReadOnlyList<string> Keyspaces() => Try(() => source.Databases(profileId)) ?? [];

        public SchemaSnapshot? Of(string? keyspace)
        {
            if (keyspace == null) return null;
            // A name typed in the text is asked for only when it is a keyspace: the cache would keep an entry for any other.
            return keyspace == database || Keyspaces().Contains(keyspace, StringComparer.Ordinal) ? Try(() => source.Get(profileId, keyspace)) : null;
        }

        public IEnumerable<SnapObject> Objects(string? keyspace) =>
            Of(keyspace) is { } s ? s.Objects.Where(o => o.Schema == keyspace) : [];

        /// <summary>The server's version, from any keyspace of the connection that was read.</summary>
        public string? Version => (Of(Current) ?? Try(() => source.Get(profileId, database)))?.ServerVersion;

        static T? Try<T>(Func<T?> read) where T : class
        {
            try { return read(); }
            catch (Exception e) when (e is not OperationCanceledException) { Report(e); return null; }
        }
    }

    // ------------------------------------------------------------------------------------------------ the answer

    sealed class Answer
    {
        readonly Dictionary<(CompletionKind, string), CompletionItem> _items = [];
        readonly Schemas _schemas;
        readonly CancellationToken _ct;
        /// <summary>The word being typed, which the answer is filtered by (CompletionFilter); only a large schema's names are chosen by it here.</summary>
        readonly string _word;
        /// <summary>How many words of the grammar were added: they keep the order they come in.</summary>
        int _words;
        readonly bool _batch, _batchOpened;
        /// <summary>The statement is the query of a CREATE MATERIALIZED VIEW, the only one that takes IS NOT NULL.</summary>
        readonly bool _view;
        /// <summary>The tokens before the cursor, without a qualifier.</summary>
        readonly List<PgToken> _b;
        /// <summary>The same read as a statement, and with what follows the cursor.</summary>
        readonly CqlStatement _head, _whole;
        /// <summary>The keyspace typed before a '.', or null. Only what it holds is listed then.</summary>
        readonly string? _qualifier;

        public Answer(Cursor cursor, Schemas schemas, string word, CancellationToken ct)
        {
            (_schemas, _word, _ct, _batch, _batchOpened) = (schemas, word, ct, cursor.Batch, cursor.BatchOpened);
            _whole = CqlStatement.Read([.. cursor.Before, .. cursor.After]);
            _b = cursor.Before;
            if (_b.Count > 1 && _b[^1].Text == "." && CqlKeywords.IsName(_b[^2]))
            {
                _qualifier = CqlTokenizer.NameOf(_b[^2]);
                _b = _b.GetRange(0, _b.Count - 2);
                // FROM shop.| — the reader took the keyspace for the table.
                _whole = CqlStatement.Read([.. _b, .. cursor.After]);
            }
            _head = CqlStatement.Read(_b);
        }

        public CompletionItem[] ToArray() => [.. _items.Values];

        // ---- what is offered ----

        void Add(string label, CompletionKind kind, string? detail, string sort, string? insert = null, string? doc = null, bool pk = false) =>
            _items.TryAdd((kind, label), new CompletionItem
            {
                Label = label, Kind = kind, Detail = detail, SortText = sort + label, InsertText = insert == label ? null : insert, Documentation = doc, Pk = pk ? true : null,
            });

        /// <summary>
        /// Words that can follow, in the order the grammar has them. ALLOW FILTERING sorts behind everything: it makes every
        /// node read the whole table, so it is never the first thing to reach for.
        /// </summary>
        void Keywords(params string[] words)
        {
            if (_qualifier != null) return;
            foreach (var w in words)
                if (w == "ALLOW FILTERING") Add(w, CompletionKind.Keyword, null, "9", doc: "The server reads every row of the table and throws away those that do not match. It can be very slow on a large table.");
                else Add(w, CompletionKind.Keyword, null, "5" + (char)('a' + Math.Min(25, _words++)));
        }

        void Keyspaces()
        {
            if (_qualifier != null) return;
            foreach (var k in _schemas.Keyspaces()) Add(k, CompletionKind.Schema, "keyspace", "2", CqlKeywords.Name(k));
        }

        void Objects(string sort, Func<string, string> write, params ObjectKind[] kinds)
        {
            if ((_qualifier ?? _schemas.Current) is not { } keyspace || _schemas.Of(keyspace) is not { } schema) return;
            var (seen, names) = (0, new HashSet<string>(StringComparer.Ordinal));
            foreach (var o in CqlTables.IsLarge(schema) ? CqlTables.Of(schema).Slot(keyspace, kinds).Best(_word, CompletionNames.Limit, static _ => true, _ct) : CqlTables.Listed(schema, keyspace, kinds))
            {
                if ((++seen & 255) == 0) _ct.ThrowIfCancellationRequested();
                if (!names.Add(o.Name)) continue; // another overload of a function
                var kind = o.Kind switch { ObjectKind.View => CompletionKind.View, ObjectKind.Type => CompletionKind.Type, ObjectKind.Func => CompletionKind.Func, _ => CompletionKind.Table };
                Add(o.Name, kind, o.Note ?? (o.Kind == ObjectKind.Func ? Shown(o) : o.Kind.ToString().ToLowerInvariant()), sort, write(o.Name), o.Comment);
            }
        }

        /// <summary>Tables and, where they can be read, views; and the keyspaces to name one of another keyspace.</summary>
        void Tables(bool views = false)
        {
            Objects("1", CqlKeywords.Name, views ? [ObjectKind.Table, ObjectKind.View] : [ObjectKind.Table]);
            Keyspaces();
        }

        /// <summary>The statement's one table or view, when a snapshot has it.</summary>
        SnapObject? Table => _whole.Table is { } name && (name.Keyspace?.Name ?? _schemas.Current) is { } keyspace && _schemas.Of(keyspace) is { } s ? CqlTables.Of(s).Find(keyspace, name.Name.Name) : null;

        /// <summary>
        /// The columns of the statement's table that can stand here, the likeliest first (<see cref="Place"/>); in the table's
        /// order while its key is not known. <paramref name="listed"/>: the clause whose columns are left out once written.
        /// </summary>
        void Columns(ColumnUse use, CqlClause? listed = null)
        {
            if (_qualifier != null || Table is not { Columns: { } columns } table) return;
            var written = listed is { } clause ? _whole.Columns.Where(c => c.Clause == clause).Select(c => c.Name.Name).ToHashSet(StringComparer.Ordinal) : [];
            // token( … ) takes the partition key, in its order, wherever it stands. Neither it nor a tuple has a column twice.
            var open = OpenBracket();
            if (open > 0 && _b[open - 1].Is("TOKEN")) use = ColumnUse.Token;
            if (use is ColumnUse.Token or ColumnUse.Tuple)
            {
                written = _b.Skip(open + 1).Where(CqlKeywords.IsName).Select(CqlTokenizer.NameOf).ToHashSet(StringComparer.Ordinal);
            }
            var key = CqlKey.Of(table);
            var named = use is ColumnUse.Filter or ColumnUse.KeyFilter ? Restricted() : [];
            foreach (var c in columns.Where(c => !written.Contains(c.Name)))
            {
                if (!key.Known) { Column(c, table, $"0{Math.Min(c.Ordinal, 9999):D4}"); continue; }
                if (Place(use, key, c, named) is not { } place) continue;
                // A letter, not a digit: tier 1 writes how a row matched there (rank.ts sortText), and 4 says it is a guess.
                Column(c, table, $"0{(char)('a' + place)}{Math.Min(place is 0 or 1 or 2 && c.KeyPosition is { } p ? p : c.Ordinal, 9999):D4}");
            }
        }

        void Column(SnapColumn c, SnapObject table, string sort) =>
            Add(c.Name, CompletionKind.Column,
                CqlKey.RoleText(c) is { } role ? ColumnDetail.Text($"{c.Type} · {role}", null, false, $"{table.Schema}.{table.Name}") : ColumnDetail.Text(c.Type, c.Nullable, c.Pk, $"{table.Schema}.{table.Name}"),
                sort, CqlKeywords.Name(c.Name), c.Comment, c.Pk);

        /// <summary>What a column would be used for, which is what the key decides on.</summary>
        enum ColumnUse
        {
            /// <summary>Any column does: a select list, an index.</summary>
            Any,
            /// <summary>SELECT DISTINCT: the partition key and what is kept once per partition.</summary>
            Distinct,
            /// <summary>The WHERE of a SELECT: the key first, since it is what finds rows.</summary>
            Filter,
            /// <summary>The WHERE of an UPDATE or DELETE, which takes nothing but the key.</summary>
            KeyFilter,
            /// <summary><c>(c1, c2) &gt; (…)</c>: clustering columns.</summary>
            Tuple,
            Token,
            /// <summary>What a statement sets, clears, drops or puts a condition on: never the key.</summary>
            Value,
            GroupBy,
            OrderBy,
            Insert,
            /// <summary>ALTER TABLE … RENAME: only the key's columns.</summary>
            Rename,
        }

        /// <summary>
        /// Which group of the list a column belongs to, or null when it cannot stand there. A key column is ordered by its
        /// place in the key, so it is only ever in the groups 0, 1 and 2; the others go by the table's order.
        /// </summary>
        int? Place(ColumnUse use, CqlKey key, SnapColumn c, Dictionary<string, Bounds> named)
        {
            var part = c.KeyRole;
            var inKey = part is KeyRole.Partition or KeyRole.Clustering;
            switch (use)
            {
                case ColumnUse.Distinct: return part switch { KeyRole.Partition => 0, KeyRole.Static => 3, _ => null };
                case ColumnUse.Filter or ColumnUse.KeyFilter:
                    if (!inKey && use == ColumnUse.KeyFilter) return null;
                    var bounds = named.GetValueOrDefault(c.Name);
                    if (bounds == Bounds.Both) return 5;
                    // x > 1 AND …: the other end of the range is what is written most.
                    if (bounds == Bounds.One) return part == KeyRole.Clustering ? 1 : 5;
                    return part switch { KeyRole.Partition => 0, KeyRole.Clustering => 2, _ => key.Indexed.Contains(c.Name) ? 3 : 4 };
                case ColumnUse.Tuple: return part == KeyRole.Clustering ? 0 : null;
                case ColumnUse.Token: return part == KeyRole.Partition ? 0 : null;
                case ColumnUse.Value: return inKey ? null : 3;
                case ColumnUse.GroupBy or ColumnUse.Rename: return part switch { KeyRole.Partition => 0, KeyRole.Clustering => 1, _ => null };
                // … ORDER BY embedding ANN OF [ … ] (5.0): a vector with an index.
                case ColumnUse.OrderBy: return part == KeyRole.Clustering ? 0 : key.Indexed.Contains(c.Name) && CqlKey.TypeWord(c.Type) == "vector" ? 3 : null;
                case ColumnUse.Insert: return part switch { KeyRole.Partition => 0, KeyRole.Clustering => 1, _ => 3 };
                default: return 3;
            }
        }

        /// <summary>What a WHERE already says about a column: one end of a range, or all there is to say.</summary>
        enum Bounds { None, One, Both }

        Dictionary<string, Bounds> Restricted()
        {
            var named = new Dictionary<string, Bounds>(StringComparer.Ordinal);
            var code = _whole.Code;
            foreach (var where in _whole.Clauses.Where(c => c.Clause == CqlClause.Where))
                foreach (var r in CqlStatement.Relations(code, where.From + 1, where.To))
                {
                    if (r.Operator == null) continue;
                    for (var i = r.From; i < r.OperatorAt && code[i].Text != "["; i++)
                        if (CqlKeywords.IsName(code[i]) && CqlTokenizer.NameOf(code[i]) is var name)
                            named[name] = !r.Token && r.Operator is "<" or ">" or "<=" or ">=" && !named.ContainsKey(name) ? Bounds.One : Bounds.Both;
                }
            return named;
        }

        /// <summary>Functions only a select list can hold: aggregates, and what is known about a stored value.</summary>
        static readonly HashSet<string> SelectionOnly = new(["count", "min", "max", "sum", "avg", "ttl", "writetime", "maxwritetime"], StringComparer.Ordinal);

        void Functions(bool selection)
        {
            // Native functions belong to the keyspace system, and need no name before them.
            if (_qualifier is null or "system")
                foreach (var f in CqlBuiltins.For(_schemas.Version))
                    if (!CqlBuiltins.IsDeprecated(f) && (selection || !SelectionOnly.Contains(f.Name))) Add(f.Name, CompletionKind.Func, Shown(f), "3", doc: f.ReturnType);
            Objects("3", CqlKeywords.RoutineName, ObjectKind.Func);
        }

        void Types()
        {
            if (_qualifier == null)
                foreach (var t in CqlKeywords.Types)
                    if (t != "vector" || CqlBuiltins.HasVectors(_schemas.Version)) Add(t, CompletionKind.Type, null, "0");
            Objects("1", CqlKeywords.TypeName, ObjectKind.Type);
        }

        void Values()
        {
            Functions(selection: false);
            Keywords("NULL", "TRUE", "FALSE");
        }

        // ---- where the cursor is ----

        PgToken Prev => _b.Count > 0 ? _b[^1] : default;
        bool After(string word) => _b.Count > 0 && _b[^1].Is(word);
        bool AfterP(string punct) => _b.Count > 0 && _b[^1].Kind == PgTokenKind.Punct && _b[^1].Text == punct;

        /// <summary>The last token is an operator or an opening bracket or comma: a value or a name comes next.</summary>
        bool Expects => _b.Count > 0 && (Prev.Kind == PgTokenKind.Operator || AfterP("(") || AfterP(",") || AfterP("[") || AfterP("{") || AfterP(":") || AfterP(".."));

        /// <summary>The last bracket before the cursor that is still open, from <paramref name="from"/> on; -1 without one.</summary>
        int OpenBracket(int from = 0)
        {
            var depth = 0;
            for (var i = _b.Count - 1; i >= from; i--)
            {
                if (_b[i].Kind != PgTokenKind.Punct) continue;
                if (_b[i].Text is ")" or "]" or "}") depth++;
                else if (_b[i].Text is "(" or "[" or "{" && depth-- == 0) return i;
            }
            return -1;
        }

        public void Fill()
        {
            if (_b.Count == 0)
            {
                if (_batchOpened) Keywords("INSERT INTO", "UPDATE", "DELETE", "USING TIMESTAMP", "APPLY BATCH");
                else if (_batch) Keywords("INSERT INTO", "UPDATE", "DELETE", "APPLY BATCH");
                else Keywords("SELECT", "INSERT INTO", "UPDATE", "DELETE", "USE", "DESCRIBE", "BEGIN BATCH", "CREATE", "ALTER", "DROP", "TRUNCATE", "GRANT", "REVOKE", "LIST");
                return;
            }
            var clause = _head.ClauseAt(_b.Count);
            switch (_head.Verb)
            {
                case "SELECT": Select(clause); break;
                case "INSERT": Insert(clause); break;
                case "UPDATE": Update(clause); break;
                case "DELETE": Delete(clause); break;
                case "TRUNCATE":
                    if (After("TRUNCATE")) Keywords("TABLE");
                    if (_b.Count == 1 || (_b.Count == 2 && CqlStatement.ObjectTypeOf(Prev) == "TABLE")) Tables();
                    break;
                case "USE":
                    if (_b.Count == 1) Keyspaces();
                    break;
                case "BEGIN":
                    if (After("BEGIN")) Keywords("BATCH", "UNLOGGED BATCH", "COUNTER BATCH");
                    else if (After("UNLOGGED") || After("COUNTER")) Keywords("BATCH");
                    break;
                case "APPLY": // of a batch, as is a USING that starts (CqlScript.LastStatement)
                    if (After("APPLY")) Keywords("BATCH");
                    break;
                case "USING":
                    if (After("USING")) Keywords("TIMESTAMP");
                    break;
                case "CREATE": Create(); break;
                case "ALTER": Alter(); break;
                case "DROP": Drop(); break;
                case "DESCRIBE": Describe(); break;
                case "GRANT" or "REVOKE": Grant(); break;
                case "LIST":
                    if (After("LIST")) Keywords("ROLES", "USERS", "ALL PERMISSIONS");
                    break;
            }
        }

        void Select(CqlClause clause)
        {
            string[] rest = ["GROUP BY", "ORDER BY", "PER PARTITION LIMIT", "LIMIT", "ALLOW FILTERING"];
            switch (clause)
            {
                case CqlClause.Selection:
                    if (After("AS"))
                    {
                        // CAST(x AS int); any other AS gives a name of the user's own.
                        if (OpenBracket() is var open and > 0 && _b[open - 1].Is("CAST")) Types();
                    }
                    else if (After("SELECT") || After("DISTINCT") || (After("JSON") && _b.Count == 2) || (Expects && !AllColumns()))
                    {
                        // SELECT [JSON] DISTINCT …, not a column of that name (SELECT distinct, id).
                        var word = _b.Count > 1 && _b[1].Is("JSON") ? 2 : 1;
                        Columns(_b.Count > word && _b[word].Is("DISTINCT") && !(_b.Count > word + 1 && _b[word + 1].Text == ",") ? ColumnUse.Distinct : ColumnUse.Any);
                        Functions(selection: true);
                        if (After("SELECT")) Keywords("DISTINCT", "JSON");
                        else if (After("JSON")) Keywords("DISTINCT");
                    }
                    else if (OpenBracket() < 0) Keywords("FROM", "AS");
                    else if (_b[Math.Max(0, OpenBracket() - 1)].Is("CAST")) Keywords("AS");
                    break;
                case CqlClause.Table:
                    if (After("FROM")) Tables(views: true);
                    else Keywords(["WHERE", .. rest]);
                    break;
                case CqlClause.Where:
                    Where(clause, ["AND", .. rest]);
                    break;
                case CqlClause.GroupBy:
                    if (After("GROUP")) Keywords("BY");
                    else if (After("BY") || AfterP(",")) { Columns(ColumnUse.GroupBy, listed: clause); Functions(selection: false); }
                    else if (OpenBracket() < 0) Keywords(rest[1..]);
                    break;
                case CqlClause.OrderBy:
                    if (After("ORDER")) Keywords("BY");
                    else if (After("BY") || AfterP(",")) Columns(ColumnUse.OrderBy, listed: clause);
                    else if (After("ASC") || After("DESC")) Keywords(rest[2..]);
                    else if (OpenBracket() < 0) Keywords(["ASC", "DESC", .. rest[2..]]);
                    break;
                case CqlClause.Limit:
                    if (After("PER")) Keywords("PARTITION LIMIT");
                    else if (After("PARTITION")) Keywords("LIMIT");
                    else if (!After("LIMIT")) Keywords(_b[_head.Clauses[^1].From].Is("PER") ? ["LIMIT", "ALLOW FILTERING"] : ["ALLOW FILTERING"]);
                    break;
                case CqlClause.Filtering:
                    if (After("ALLOW")) Keywords("FILTERING");
                    break;
            }
        }

        /// <summary>The '*' before the cursor is the one of <c>SELECT *</c> or <c>count(*</c>, not a multiplication.</summary>
        bool AllColumns() => Prev.Text == "*" && (_b.Count < 2 || _b[^2].Is("SELECT") || _b[^2].Is("DISTINCT") || _b[^2].Text is "(" or ",");

        void Insert(CqlClause clause)
        {
            switch (clause)
            {
                case CqlClause.Head:
                    if (After("INSERT")) Keywords("INTO");
                    break;
                case CqlClause.Table:
                    if (After("INTO")) Tables();
                    else Keywords("JSON");
                    break;
                case CqlClause.InsertColumns:
                    if (AfterP("(") || AfterP(",")) Columns(ColumnUse.Insert, listed: clause);
                    else if (AfterP(")")) Keywords("VALUES");
                    break;
                case CqlClause.Values:
                    if (OpenBracket() >= 0) { if (Expects) Values(); }
                    else if (!After("VALUES") && !After("JSON")) Keywords("IF NOT EXISTS", "USING TTL", "USING TIMESTAMP");
                    break;
                case CqlClause.Conditions:
                    if (After("IF")) Keywords("NOT EXISTS");
                    else if (After("NOT")) Keywords("EXISTS");
                    else if (After("EXISTS")) Keywords("USING TTL", "USING TIMESTAMP");
                    break;
                case CqlClause.Using:
                    Using();
                    break;
            }
        }

        void Update(CqlClause clause)
        {
            switch (clause)
            {
                case CqlClause.Table:
                    if (After("UPDATE")) Tables();
                    else Keywords("SET", "USING TTL", "USING TIMESTAMP");
                    break;
                case CqlClause.Using:
                    Using("SET");
                    break;
                case CqlClause.Set:
                    var bracket = OpenBracket(_head.Clauses[^1].From);
                    if (After("SET") || (AfterP(",") && bracket < 0)) Columns(ColumnUse.Value);
                    else if (Expects)
                    {
                        // c = c + 1, l = l + ['x']: a counter and a collection change by their own value.
                        if (bracket < 0) Columns(ColumnUse.Value);
                        Values();
                    }
                    else if (bracket < 0) Keywords("WHERE");
                    break;
                case CqlClause.Where:
                    Where(clause, ["AND", "IF", "IF EXISTS"]);
                    break;
                case CqlClause.Conditions:
                    Conditions();
                    break;
            }
        }

        void Delete(CqlClause clause)
        {
            switch (clause)
            {
                case CqlClause.Selection:
                    if (After("DELETE")) { Keywords("FROM"); Columns(ColumnUse.Value); }
                    else if (AfterP(",")) Columns(ColumnUse.Value);
                    else if (AfterP("[")) Values();
                    else if (OpenBracket() < 0) Keywords("FROM");
                    break;
                case CqlClause.Table:
                    if (After("FROM")) Tables();
                    else Keywords("WHERE", "USING TIMESTAMP");
                    break;
                case CqlClause.Using: // a DELETE takes no TTL
                    if (After("USING")) Keywords("TIMESTAMP");
                    else if (!After("TIMESTAMP")) Keywords("WHERE");
                    break;
                case CqlClause.Where:
                    Where(clause, ["AND", "IF", "IF EXISTS"]);
                    break;
                case CqlClause.Conditions:
                    Conditions();
                    break;
            }
        }

        void Using(params string[] after)
        {
            if (After("USING") || After("AND")) Keywords("TTL", "TIMESTAMP");
            else if (!After("TTL") && !After("TIMESTAMP")) Keywords(["AND", .. after]);
        }

        void Conditions()
        {
            if (After("IF")) Keywords("EXISTS");
            if (!After("EXISTS")) Where(CqlClause.Conditions, ["AND"]);
        }

        /// <summary>One condition of a WHERE or an IF: a column, then what compares it, then a value, then what may follow.</summary>
        void Where(CqlClause clause, string[] after)
        {
            var from = _b.Count;
            while (from > 0 && !_b[from - 1].Is("AND") && !_b[from - 1].Is("WHERE") && !_b[from - 1].Is("IF")) from--;
            var r = CqlStatement.Relations(_b, from, _b.Count).Last();
            var bracket = OpenBracket(from);
            if (r.Operator == null)
            {
                if (_b.Count == from || AfterP("(") || AfterP(","))
                {
                    Columns(clause != CqlClause.Where ? ColumnUse.Value : AfterP(",") ? ColumnUse.Tuple : _head.Verb == "SELECT" ? ColumnUse.Filter : ColumnUse.KeyFilter);
                    // Only a SELECT may ask by token.
                    if (_head.Verb == "SELECT" && _qualifier == null && _b.Count == from) Add("token", CompletionKind.Func, "token(partition key columns…)", "3");
                }
                else if (AfterP("[")) Values();
                else if (bracket < 0) Keywords(Operators(from));
            }
            else if (After("IS")) Keywords("NOT NULL");
            else if (After("NOT")) Keywords(r.Operator == "IS" ? "NULL" : "IN");
            else if (r.OperatorAt == _b.Count - 1 || Expects || (After("KEY") && r.OperatorAt == _b.Count - 2)) Values();
            else if (bracket < 0) Keywords(after);
        }

        /// <summary>The words that can compare what stands from <paramref name="from"/> on, by its type where the schema has it.</summary>
        string[] Operators(int from)
        {
            if (_head.Verb != "SELECT") return ["IN"];
            // m['k'] and token(…) are compared with an operator only; a tuple can be one of several.
            if (AfterP("]") || _b[from].Is("TOKEN")) return [];
            if (_b.Count - from != 1) return ["IN"];
            var name = CqlTokenizer.NameOf(_b[from]);
            var column = Table?.Columns?.FirstOrDefault(c => c.Name == name);
            string[] words = column == null ? ["IN", "CONTAINS", "CONTAINS KEY", "LIKE"] : CqlKey.TypeWord(column.Type) switch
            {
                "map" => ["CONTAINS", "CONTAINS KEY"],
                "list" or "set" => ["CONTAINS"],
                "text" or "varchar" or "ascii" => ["IN", "LIKE"],
                _ => ["IN"],
            };
            return _view ? ["IS NOT NULL", .. words] : words;
        }

        // ---- CREATE, ALTER, DROP, DESCRIBE, GRANT ----

        void Create()
        {
            // CREATE MATERIALIZED VIEW v AS SELECT …: the rest is that SELECT.
            var select = _b.FindIndex(t => t.Is("SELECT"));
            if (_head.ObjectType == "VIEW" && select >= 0)
            {
                var inner = new Answer(new Cursor(_b.GetRange(select, _b.Count - select), [], null, false), _schemas, _word, _ct, _whole.Query ?? _whole, _qualifier);
                inner.Fill();
                foreach (var i in inner._items) _items.TryAdd(i.Key, i.Value);
                return;
            }
            if (After("CREATE")) Keywords("TABLE", "KEYSPACE", "INDEX", "CUSTOM INDEX", "MATERIALIZED VIEW", "TYPE", "FUNCTION", "AGGREGATE", "OR REPLACE FUNCTION", "OR REPLACE AGGREGATE", "ROLE", "USER", "TRIGGER");
            else if (After("OR")) Keywords("REPLACE FUNCTION", "REPLACE AGGREGATE");
            else if (After("REPLACE")) Keywords("FUNCTION", "AGGREGATE");
            else if (After("CUSTOM")) Keywords("INDEX");
            else if (After("MATERIALIZED")) Keywords("VIEW");
            else if (_head.ObjectType != null && _head.Object == null && CqlStatement.ObjectTypeOf(Prev) != null) Keywords("IF NOT EXISTS");
            else if (_head.ObjectType is "INDEX" or "TRIGGER")
            {
                if (After("ON")) Tables();
                else if (_head.ObjectType == "INDEX" && _head.Table != null && (AfterP("(") || AfterP(","))) Columns(ColumnUse.Any);
                else if (_head.Table == null && _head.Object != null) Keywords("ON");
                else if (_head is { ObjectType: "INDEX", Table: not null } && AfterP(")")) Keywords("USING");
            }
            else if (_head.ObjectType == "VIEW" && After("AS")) Keywords("SELECT");
            else if (_head is { ObjectType: "VIEW", Object: not null }) Keywords("AS SELECT");
            else if (TypePlace()) Types();
            else if (_head.ObjectType == "TABLE" && OpenBracket() >= 0 && !Expects) Keywords("PRIMARY KEY", "STATIC");
            else if (_head.ObjectType == "TABLE" && AfterP(")") && OpenBracket() < 0) Keywords("WITH", "WITH CLUSTERING ORDER BY");
            else if (_head is { ObjectType: "KEYSPACE", Object: not null } && _b.Count - 1 == LastOfName()) Keywords("WITH REPLICATION =");
        }

        /// <summary>The place of the last token of the name the statement defines.</summary>
        int LastOfName() => _b.FindLastIndex(t => t.Offset == _head.Object!.Value.Name.Offset);

        /// <summary>
        /// A type comes next: inside <c>list&lt;</c> … <c>&gt;</c>, after RETURNS or STYPE, after the name of a column, field or argument
        /// in the definition's own list, and after the name in ADD name.
        /// </summary>
        bool TypePlace()
        {
            if (After("RETURNS") || After("STYPE")) return true;
            var angle = 0;
            for (var i = _b.Count - 1; i >= 0 && _b[i].Text is not ("(" or ")" or "{" or "}" or "="); i--)
            {
                if (_b[i].Text == ">") angle++;
                else if (_b[i].Text == "<" && angle-- == 0) return Prev.Text is "<" or ",";
            }
            if (_b.Count < 2 || !CqlKeywords.IsName(Prev)) return false;
            var before = _b[^2];
            if (_head.Verb == "ALTER") return before.Is("ADD") || (before.Text == "," && Action() == "ADD");
            var open = OpenBracket();
            return open > 0 && OpenBrackets() == 1 && (before.Text == "," || _b.Count - 2 == open) && _head.ObjectType is "TABLE" or "TYPE" or "FUNCTION";
        }

        int OpenBrackets()
        {
            var n = 0;
            foreach (var t in _b)
                if (t.Kind == PgTokenKind.Punct) n += t.Text switch { "(" or "[" or "{" => 1, ")" or "]" or "}" => -1, _ => 0 };
            return n;
        }

        /// <summary>ADD, DROP, RENAME …: the word after the name in an ALTER.</summary>
        string? Action()
        {
            var at = LastOfName() + 1;
            return at < _b.Count ? _b[at].Text.ToUpperInvariant() : null;
        }

        void Alter()
        {
            if (After("ALTER") && _b.Count == 1) Keywords("TABLE", "KEYSPACE", "TYPE", "MATERIALIZED VIEW", "ROLE", "USER");
            else if (After("MATERIALIZED")) Keywords("VIEW");
            else if (_head.Object == null) Named();
            else if (_b.Count - 1 == LastOfName())
                Keywords(_head.ObjectType switch
                {
                    "TABLE" => ["ADD", "DROP", "RENAME", "WITH"],
                    "TYPE" => ["ADD", "RENAME"],
                    _ => ["WITH"],
                });
            else if (TypePlace()) Types();
            else if (_head.ObjectType == "TABLE" && (After("DROP") || (AfterP(",") && Action() is "DROP"))) Columns(ColumnUse.Value);
            else if (_head.ObjectType == "TABLE" && After("RENAME")) Columns(ColumnUse.Rename);
            else if (_b.Count > 1 && _b[^2].Is("RENAME")) Keywords("TO");
        }

        void Drop()
        {
            if (After("DROP")) Keywords("TABLE", "KEYSPACE", "INDEX", "MATERIALIZED VIEW", "TYPE", "FUNCTION", "AGGREGATE", "ROLE", "USER", "TRIGGER");
            else if (After("MATERIALIZED")) Keywords("VIEW");
            else if (_head.Object == null) Named();
            else if (_head.ObjectType == "TRIGGER" && After("ON")) Tables();
        }

        void Describe()
        {
            if (_b.Count == 1)
            {
                Tables(views: true);
                Keywords("TABLE", "TABLES", "KEYSPACE", "KEYSPACES", "TYPE", "TYPES", "MATERIALIZED VIEW", "INDEX", "FUNCTION", "FUNCTIONS", "AGGREGATE", "AGGREGATES", "SCHEMA", "FULL SCHEMA", "CLUSTER");
            }
            else if (After("MATERIALIZED")) Keywords("VIEW");
            else if (_head.Object == null) Named();
        }

        /// <summary>After an object type (and IF EXISTS): the names of that type.</summary>
        void Named()
        {
            var type = CqlStatement.ObjectTypeOf(Prev);
            if (type == null && !After("EXISTS")) return;
            if (type != null && _head.Verb != "DESCRIBE") Keywords("IF EXISTS");
            switch (_head.ObjectType)
            {
                case "KEYSPACE":
                    Keyspaces();
                    return;
                case "TABLE":
                    Tables();
                    return;
                case "VIEW":
                    Objects("1", CqlKeywords.Name, ObjectKind.View);
                    break;
                case "TYPE":
                    Objects("1", CqlKeywords.TypeName, ObjectKind.Type);
                    break;
                case "FUNCTION" or "AGGREGATE":
                    Objects("1", CqlKeywords.RoutineName, ObjectKind.Func);
                    break;
                case "INDEX":
                    if ((_qualifier ?? _schemas.Current) is { } keyspace && _schemas.Of(keyspace) is { } schema)
                        foreach (var (name, table) in CqlTables.IsLarge(schema) ? CqlTables.Of(schema).Indexes(keyspace).Best(_word, CompletionNames.Limit, static _ => true, _ct) : CqlTables.IndexesOf(schema, keyspace))
                            Add(name, CompletionKind.Index, "index of " + table, "1", CqlKeywords.Name(name));
                    break;
                default:
                    return; // roles and users are not in the snapshot
            }
            Keyspaces();
        }

        void Grant()
        {
            if (_b.Count == 1) Keywords("SELECT", "MODIFY", "ALL PERMISSIONS", "CREATE", "ALTER", "DROP", "AUTHORIZE", "DESCRIBE", "EXECUTE");
            else if (After("ON"))
            {
                Tables();
                Keywords("TABLE", "KEYSPACE", "ALL KEYSPACES", "ROLE", "ALL ROLES", "FUNCTION", "ALL FUNCTIONS");
            }
            else if (_head.Object == null && CqlStatement.ObjectTypeOf(Prev) is { } type)
            {
                if (type == "KEYSPACE") Keyspaces();
                else if (type == "TABLE") Tables();
                else if (type == "FUNCTION") Objects("1", CqlKeywords.RoutineName, ObjectKind.Func);
            }
            else if (!_b.Exists(t => t.Is("ON"))) Keywords("ON");
            else if (!After("TO") && !After("FROM") && !_b.Skip(1).Any(t => t.Is("TO") || t.Is("FROM"))) Keywords(_head.Verb == "GRANT" ? "TO" : "FROM");
        }

        /// <summary>The query of a CREATE MATERIALIZED VIEW: its own tokens before the cursor, the whole one as already read.</summary>
        Answer(Cursor cursor, Schemas schemas, string word, CancellationToken ct, CqlStatement whole, string? qualifier)
        {
            (_schemas, _word, _ct, _view, _b, _whole, _qualifier) = (schemas, word, ct, true, cursor.Before, whole, qualifier);
            _head = CqlStatement.Read(_b);
        }
    }

    /// <summary><c>f(a int, b text)</c>; a native function's parameters are written as its documentation has them.</summary>
    static string Shown(SnapObject f) => $"{f.Name}({string.Join(", ", ParamsOf(f))})";

    static IEnumerable<string> ParamsOf(SnapObject f) => (f.Params ?? []).OrderBy(x => x.Ordinal).Select(x => $"{x.Name} {x.Type}".Trim());

    // ------------------------------------------------------------------------------------------------ signature help

    public static SignatureHelp Signature(SignatureParams p, ISchemaSource source, CancellationToken ct)
    {
        try { return Call(p, source, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { Report(e); return new SignatureHelp { Signatures = [] }; }
    }

    /// <summary><see cref="Signature"/> without its net.</summary>
    internal static SignatureHelp Call(SignatureParams p, ISchemaSource source, CancellationToken ct)
    {
        var none = new SignatureHelp { Signatures = [] };
        if (Cursor.At(p.DocId, p.Text ?? "", p.Offset, call: true) is not { } cursor) return none;
        var schemas = new Schemas(source, p.ProfileId, p.Database, cursor.Keyspace);
        var b = cursor.Before;
        var depth = 0;
        var argument = 0;
        // Outward from the cursor: the innermost call of a function that is known.
        for (var i = b.Count - 1; i > 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            if (b[i].Kind != PgTokenKind.Punct) continue;
            if (b[i].Text is ")" or "]" or "}") depth++;
            else if (b[i].Text == "," && depth == 0) argument++;
            else if (b[i].Text is "(" or "[" or "{")
            {
                if (depth > 0) { depth--; continue; }
                if (b[i].Text == "(" && Called(b, i, schemas) is { Count: > 0 } found)
                {
                    var best = found.FindIndex(f => (f.Params?.Length ?? 0) > argument);
                    return new SignatureHelp
                    {
                        Signatures = found.Select(f => new SignatureInfo
                        {
                            Label = Shown(f), Parameters = ParamsOf(f).Select(x => new ParameterInfo { Label = x }).ToArray(),
                            Documentation = f.Schema.Length > 0 ? f.ReturnType is { } r ? "returns " + r : null : f.Comment is { } note ? $"{f.ReturnType}. {note}" : f.ReturnType,
                        }).ToArray(),
                        ActiveSignature = Math.Max(0, best), ActiveParameter = argument,
                    };
                }
                argument = 0;
            }
        }
        return none;
    }

    /// <summary>Every overload of the function whose '(' stands at <paramref name="open"/>; empty when the name before it is none.</summary>
    static List<SnapObject> Called(List<PgToken> b, int open, Schemas schemas)
    {
        var name = b[open - 1];
        if (!CqlKeywords.IsName(name) && !name.Is("TOKEN")) return [];
        var keyspace = open > 2 && b[open - 2].Text == "." && CqlKeywords.IsName(b[open - 3]) ? CqlTokenizer.NameOf(b[open - 3]) : null;
        var called = CqlTokenizer.NameOf(name);
        // Native names match in any case unless they are quoted: the server keeps them in lower case.
        var native = keyspace is null or "system"
            ? CqlBuiltins.For(schemas.Version).Where(f => name.Kind == PgTokenKind.QuotedIdent ? f.Name == called : f.Name.Equals(called, StringComparison.OrdinalIgnoreCase)) : [];
        return [.. native, .. schemas.Objects(keyspace ?? schemas.Current).Where(o => o.Kind == ObjectKind.Func && o.Name == called)];
    }
}
