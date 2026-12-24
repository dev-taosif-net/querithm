using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

internal enum CqlClause
{
    /// <summary>The verb and what stands before the first clause word (CREATE TABLE IF NOT EXISTS …).</summary>
    Head,
    /// <summary>The columns a SELECT reads or a DELETE clears.</summary>
    Selection,
    /// <summary>The table's name, from the word before it (FROM, INTO, UPDATE, TRUNCATE) on.</summary>
    Table,
    /// <summary>INSERT INTO t ( … ).</summary>
    InsertColumns,
    /// <summary>VALUES ( … ), or JSON '…'.</summary>
    Values,
    Set,
    Using,
    Where,
    /// <summary>IF EXISTS, IF NOT EXISTS, IF col = value.</summary>
    Conditions,
    GroupBy,
    OrderBy,
    /// <summary>PER PARTITION LIMIT and LIMIT.</summary>
    Limit,
    /// <summary>ALLOW FILTERING.</summary>
    Filtering,
}

/// <summary>A name as the server knows it (folded unless quoted) and where it stands.</summary>
internal readonly record struct CqlName(string Name, int Offset, int Length);

/// <summary>A possibly qualified name: <c>ks.t</c>, <c>t</c>.</summary>
internal readonly record struct CqlObjectName(CqlName? Keyspace, CqlName Name);

/// <summary>One clause: the tokens from its first word up to the next clause (indexes into <see cref="CqlStatement.Code"/>).</summary>
internal readonly record struct CqlClauseSpan(CqlClause Clause, int From, int To);

/// <summary>A column named by a clause.</summary>
internal readonly record struct CqlColumn(CqlName Name, CqlClause Clause);

/// <summary>
/// One condition of a WHERE, between its ANDs. <paramref name="Operator"/> is what compares, upper case (<c>=</c>,
/// <c>&lt;</c>, <c>IN</c>, <c>CONTAINS</c>, <c>LIKE</c>, <c>IS</c> …), null when nothing does; <paramref name="OperatorAt"/>
/// its place, so the tokens before it are the left side.
/// </summary>
internal readonly record struct CqlRelation(int From, int To, string? Operator, int OperatorAt, bool Token);

/// <summary>
/// One statement read flat, once (plan §6): CQL has one table per statement, no aliases, joins or subqueries, so there is
/// no scope to resolve. It reads what is there and never throws on a text that is still being typed.
/// </summary>
internal sealed class CqlStatement
{
    /// <summary>The statement's tokens without blanks, comments and ';'.</summary>
    public required IReadOnlyList<PgToken> Code { get; init; }
    /// <summary>The first word, upper case (DESC as DESCRIBE); "" without one.</summary>
    public required string Verb { get; init; }
    /// <summary>What a CREATE, ALTER, DROP or DESCRIBE is about, upper case: KEYSPACE, TABLE, INDEX, VIEW, TYPE, FUNCTION, AGGREGATE, ROLE, USER, TRIGGER. SCHEMA and COLUMNFAMILY are read as KEYSPACE and TABLE.</summary>
    public string? ObjectType { get; private set; }
    /// <summary>That object's name.</summary>
    public CqlObjectName? Object { get; private set; }
    /// <summary>The table the statement reads, writes or changes; also an index's or a trigger's.</summary>
    public CqlObjectName? Table { get; private set; }
    public IReadOnlyList<CqlClauseSpan> Clauses => _clauses;
    public IReadOnlyList<CqlColumn> Columns => _columns;
    /// <summary>The SELECT of a CREATE MATERIALIZED VIEW … AS.</summary>
    public CqlStatement? Query { get; private set; }

    readonly List<CqlClauseSpan> _clauses = [];
    readonly List<CqlColumn> _columns = [];

    static readonly Dictionary<string, string> ObjectTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["KEYSPACE"] = "KEYSPACE", ["SCHEMA"] = "KEYSPACE", ["TABLE"] = "TABLE", ["COLUMNFAMILY"] = "TABLE", ["INDEX"] = "INDEX", ["VIEW"] = "VIEW",
        ["TYPE"] = "TYPE", ["FUNCTION"] = "FUNCTION", ["AGGREGATE"] = "AGGREGATE", ["ROLE"] = "ROLE", ["USER"] = "USER", ["TRIGGER"] = "TRIGGER",
    };

    /// <summary>The object type a word names (<see cref="ObjectType"/>'s spelling), or null.</summary>
    internal static string? ObjectTypeOf(PgToken t) => t.Kind == PgTokenKind.Word && ObjectTypes.TryGetValue(t.Text, out var type) ? type : null;

    public static CqlStatement Read(IReadOnlyList<PgToken> code)
    {
        var at = 0;
        while (at < code.Count && code[at].Kind != PgTokenKind.Word) at++;
        var verb = at < code.Count ? code[at].Text.ToUpperInvariant() : "";
        var s = new CqlStatement { Code = code, Verb = verb == "DESC" ? "DESCRIBE" : verb };
        switch (s.Verb)
        {
            case "SELECT" or "INSERT" or "UPDATE" or "DELETE":
                s.ReadClauses(at);
                break;
            case "TRUNCATE":
                s._clauses.Add(new CqlClauseSpan(CqlClause.Table, at, code.Count));
                s.Table = s.NameAt(at + 1 < code.Count && ObjectTypeOf(code[at + 1]) == "TABLE" ? at + 2 : at + 1, out _);
                break;
            case "USE":
                s.ObjectType = "KEYSPACE";
                s.Object = s.NameAt(at + 1, out _);
                break;
            case "CREATE" or "ALTER" or "DROP" or "DESCRIBE":
                s.ReadDefinition(at);
                break;
            case "GRANT" or "REVOKE":
                s.ReadGrant(at);
                break;
        }
        return s;
    }

    /// <summary>The clause a token at <paramref name="index"/> belongs to; the last one for the end of the statement.</summary>
    public CqlClause ClauseAt(int index)
    {
        for (var k = _clauses.Count - 1; k >= 0; k--)
            if (_clauses[k].From <= index) return _clauses[k].Clause;
        return CqlClause.Head;
    }

    // ---- SELECT, INSERT, UPDATE, DELETE ----

    void ReadClauses(int verbAt)
    {
        var clause = Verb switch { "SELECT" or "DELETE" => CqlClause.Selection, "UPDATE" => CqlClause.Table, _ => CqlClause.Head };
        var from = verbAt;
        var depth = 0;
        void Next(CqlClause next, int at)
        {
            _clauses.Add(new CqlClauseSpan(clause, from, at));
            (clause, from) = (next, at);
        }
        var i = verbAt + 1;
        if (Verb == "UPDATE") Table = NameAt(i, out i);
        while (i < Code.Count)
        {
            Tier2Cancellation.Check(i);
            var t = Code[i];
            if (t.Kind == PgTokenKind.Punct)
            {
                if (t.Text is "(" or "[" or "{")
                {
                    // INSERT INTO t ( — the table's own name was read, so this is its column list.
                    if (depth == 0 && t.Text == "(" && Verb == "INSERT" && clause == CqlClause.Table && Table != null) Next(CqlClause.InsertColumns, i);
                    depth++;
                }
                else if (t.Text is ")" or "]" or "}") depth = Math.Max(0, depth - 1);
            }
            else if (t.Kind == PgTokenKind.Word && (depth == 0 || EndsBrackets(t)) && ClauseOf(i) is { } next)
            {
                depth = 0;
                Next(next, i);
                if (next == CqlClause.Table)
                {
                    // The name is read here, so a table called values or group starts no clause.
                    Table = NameAt(i + 1, out i);
                    continue;
                }
            }
            i++;
        }
        _clauses.Add(new CqlClauseSpan(clause, from, Code.Count));
        foreach (var c in _clauses) ReadColumns(c);
    }

    /// <summary>
    /// Reserved words no bracket can hold (CQL has no subquery): one there says that the bracket before it is still being
    /// typed, <c>SELECT max(| FROM t</c>. SET is not one: <c>(set&lt;int&gt;) x</c> is a cast.
    /// </summary>
    static bool EndsBrackets(PgToken t) => t.Is("FROM") || t.Is("WHERE") || t.Is("ORDER") || t.Is("LIMIT") || t.Is("ALLOW");

    /// <summary>
    /// The clause a word at the statement's own level starts. GROUP, PER, VALUES and JSON are names too, so they count only
    /// where the clause can stand and with the word that follows them.
    /// </summary>
    CqlClause? ClauseOf(int i)
    {
        var t = Code[i];
        bool Then(string word) => i + 1 >= Code.Count || Code[i + 1].Is(word);
        if (t.Is("FROM")) return Verb is "SELECT" or "DELETE" ? CqlClause.Table : null;
        if (t.Is("INTO")) return Verb == "INSERT" ? CqlClause.Table : null;
        if (t.Is("WHERE")) return CqlClause.Where;
        if (t.Is("SET")) return Verb == "UPDATE" ? CqlClause.Set : null;
        if (t.Is("USING")) return CqlClause.Using;
        if (t.Is("IF")) return CqlClause.Conditions;
        if (t.Is("ORDER")) return CqlClause.OrderBy;
        if (t.Is("LIMIT")) return i > 0 && Code[i - 1].Is("PARTITION") ? null : CqlClause.Limit;
        if (t.Is("ALLOW")) return CqlClause.Filtering;
        if (Table == null) return null;
        if (t.Is("GROUP") && Verb == "SELECT" && Then("BY")) return CqlClause.GroupBy;
        if (t.Is("PER") && Verb == "SELECT" && Then("PARTITION")) return CqlClause.Limit;
        if (Verb == "INSERT" && (t.Is("VALUES") || t.Is("JSON"))) return CqlClause.Values;
        return null;
    }

    void ReadColumns(CqlClauseSpan c)
    {
        switch (c.Clause)
        {
            case CqlClause.Where or CqlClause.Conditions: // IF EXISTS has no operator, so no name is read from it
                foreach (var r in Relations(Code, c.From + 1, c.To))
                    for (var i = r.From; i < (r.OperatorAt < 0 ? r.From : r.OperatorAt); i++)
                    {
                        // m['key']: the key is a value; addr.city: a field of the column; f(…): no column at all.
                        if (Code[i].Text is "[" or "." || (IsPunct(i + 1, "(") && CqlKeywords.IsName(Code[i]))) break;
                        if (CqlKeywords.IsName(Code[i])) Add(i, c.Clause);
                    }
                break;
            case CqlClause.InsertColumns:
                for (var i = c.From + 1; i < c.To && !IsPunct(i, ")"); i++)
                    if (CqlKeywords.IsName(Code[i])) Add(i, c.Clause);
                break;
            case CqlClause.Set or CqlClause.GroupBy or CqlClause.OrderBy:
                var depth = 0;
                for (var i = c.From + 1; i < c.To; i++)
                {
                    if (IsPunct(i, "(") || IsPunct(i, "[") || IsPunct(i, "{")) depth++;
                    else if (IsPunct(i, ")") || IsPunct(i, "]") || IsPunct(i, "}")) depth = Math.Max(0, depth - 1);
                    else if (depth == 0 && CqlKeywords.IsName(Code[i]) && (i == c.From + 1 || Code[i - 1].Is("BY") || IsPunct(i - 1, ",")) && !(i + 1 < c.To && IsPunct(i + 1, "("))) Add(i, c.Clause);
                }
                break;
            case CqlClause.Selection:
                // (map<text, int>) {…}, (vector<float, 3>) […]: a select list compares nothing, so what stands in < > is a type.
                var inType = 0;
                for (var i = c.From + 1; i < c.To; i++)
                {
                    if (Code[i].Kind == PgTokenKind.Operator)
                        foreach (var sign in Code[i].Text) inType = sign == '<' ? inType + 1 : sign == '>' ? Math.Max(0, inType - 1) : inType;
                    else if (inType == 0 && IsSelected(i, c.From, c.To)) Add(i, c.Clause);
                }
                break;
        }
    }

    /// <summary>
    /// A name in a SELECT or DELETE list that is a column: not a function's, a field's (<c>addr.city</c>), an alias, or a type
    /// (<c>CAST(x AS int)</c>, <c>(int) x</c>).
    /// </summary>
    bool IsSelected(int i, int from, int to)
    {
        if (!CqlKeywords.IsName(Code[i])) return false;
        var before = Code[i - 1];
        // What a '(' opens is a cast's type, unless a function's name stands before it: the JSON of SELECT JSON (int) 5 is none.
        if (IsPunct(i - 1, "(") && !(i - 2 > from && !IsSelectWord(i - 2, from, to) && (CqlKeywords.IsName(Code[i - 2]) || Code[i - 2].Is("TOKEN")))) return false;
        if (before.Kind != PgTokenKind.Operator && !IsPunct(i - 1, ",") && !IsPunct(i - 1, "(") && !(i - 1 == from) && !before.Is("DISTINCT") && !before.Is("JSON")) return false;
        if (IsSelectWord(i, from, to)) return false;
        return i + 1 >= to || !(IsPunct(i + 1, "(") || (IsPunct(i + 1, ".") && i + 3 < to && IsPunct(i + 3, "(")));
    }

    /// <summary>The JSON or DISTINCT of SELECT itself, or both (<c>SELECT JSON DISTINCT a</c>); in <c>SELECT json FROM t</c> it is a column.</summary>
    bool IsSelectWord(int i, int from, int to) =>
        (Code[i].Is("DISTINCT") || Code[i].Is("JSON")) && (i - 1 == from || (i - 2 == from && Code[i].Is("DISTINCT") && Code[i - 1].Is("JSON")))
        && i + 1 < to && !IsPunct(i + 1, ",") && !Code[i + 1].Is("AS");

    void Add(int i, CqlClause clause) => _columns.Add(new CqlColumn(Name(Code[i]), clause));

    bool IsPunct(int i, string text) => i >= 0 && i < Code.Count && Code[i].Kind == PgTokenKind.Punct && Code[i].Text == text;

    /// <summary>
    /// The conditions from <paramref name="from"/> (after WHERE) to <paramref name="to"/>, cut at every AND: parentheses only
    /// group one condition or a tuple, and no value holds an AND. In <c>x BETWEEN 1 AND 5</c> (Cassandra 6) the first part has
    /// BETWEEN and the second no operator: neither reads as an equality.
    /// </summary>
    public static IEnumerable<CqlRelation> Relations(IReadOnlyList<PgToken> code, int from, int to)
    {
        var start = from;
        for (var i = from; i <= to; i++)
        {
            Tier2Cancellation.Check(i);
            if (i < to && !code[i].Is("AND")) continue;
            var op = -1;
            var token = false;
            for (var k = start; k < i; k++)
            {
                if (op < 0 && Compares(code, k, start)) op = k;
                token |= code[k].Is("TOKEN");
            }
            yield return new CqlRelation(start, i, op < 0 ? null : code[op].Text.ToUpperInvariant(), op, token);
            start = i + 1;
        }
    }

    /// <summary>
    /// What compares a column with a value. CONTAINS, LIKE and BETWEEN are plain names too, so they count only after a
    /// column: <c>contains = 1</c> compares with '='.
    /// </summary>
    static bool Compares(IReadOnlyList<PgToken> code, int i, int start)
    {
        var t = code[i];
        if (t.Kind == PgTokenKind.Operator) return t.Text is "=" or "<" or ">" or "<=" or ">=" or "!=";
        if (t.Is("IN") || t.Is("IS") || t.Is("NOT")) return true;
        return i > start && (t.Is("CONTAINS") || t.Is("LIKE") || t.Is("BETWEEN")) && (CqlKeywords.IsName(code[i - 1]) || code[i - 1].Text is "]" or ")");
    }

    // ---- CREATE, ALTER, DROP, DESCRIBE, GRANT ----

    void ReadDefinition(int verbAt)
    {
        var i = verbAt + 1;
        while (i < Code.Count && (Code[i].Is("OR") || Code[i].Is("REPLACE") || Code[i].Is("CUSTOM") || Code[i].Is("MATERIALIZED") || Code[i].Is("FULL") || Code[i].Is("ONLY"))) i++;
        if (i >= Code.Count) return;
        ObjectType = ObjectTypeOf(Code[i]);
        if (ObjectType == null) return;
        i++;
        if (i < Code.Count && Code[i].Is("IF"))
        {
            i++;
            if (i < Code.Count && Code[i].Is("NOT")) i++;
            if (i < Code.Count && Code[i].Is("EXISTS")) i++;
        }
        Object = NameAt(i, out var after);
        if (ObjectType is "TABLE" or "VIEW") Table = Object;
        if (ObjectType is "INDEX" or "TRIGGER")
        {
            var on = after;
            while (on < Code.Count && !Code[on].Is("ON")) on++;
            Table = NameAt(on + 1, out _);
        }
        if (Verb != "CREATE" || ObjectType != "VIEW") return;
        for (var k = after; k < Code.Count; k++)
            if (Code[k].Is("SELECT"))
            {
                Query = Read(Code.Skip(k).ToArray());
                return;
            }
    }

    void ReadGrant(int verbAt)
    {
        var on = verbAt + 1;
        while (on < Code.Count && !Code[on].Is("ON")) on++;
        if (++on >= Code.Count || Code[on].Is("ALL")) return;
        ObjectType = ObjectTypeOf(Code[on]);
        Object = NameAt(ObjectType == null ? on : on + 1, out _);
        ObjectType ??= "TABLE";
        if (ObjectType == "TABLE") Table = Object;
    }

    /// <summary>The name at <paramref name="i"/>, with its keyspace when one stands before a '.'; null when no name is there.</summary>
    CqlObjectName? NameAt(int i, out int after)
    {
        after = i;
        if (i >= Code.Count || !CqlKeywords.IsName(Code[i])) return null;
        after = i + 1;
        if (!IsPunct(i + 1, ".") || i + 2 >= Code.Count || !CqlKeywords.IsName(Code[i + 2])) return new CqlObjectName(null, Name(Code[i]));
        after = i + 3;
        return new CqlObjectName(Name(Code[i]), Name(Code[i + 2]));
    }

    static CqlName Name(PgToken t) => new(CqlTokenizer.NameOf(t), t.Offset, t.Length);
}
