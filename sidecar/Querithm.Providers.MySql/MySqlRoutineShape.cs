using Querithm.Intelligence.MySql;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.MySql;

/// <summary>
/// Whether the server reads the text of a routine or trigger as one statement (the checks of a saved schema file). The server knows
/// no DELIMITER: what stands behind the body runs as the next statement, because the driver lets a text hold several.
/// </summary>
/// <remarks>
/// The body is read by its grammar. A simple statement goes on to the next ';' whatever words it holds, so a block opens and ends
/// only where a statement starts, and a column named end, begin or t.case says nothing. Only a condition (IF … THEN, WHEN … THEN,
/// WHILE … DO, UNTIL … END REPEAT) is searched for its end. What is not understood is refused: a wrong "one" is a hidden statement.
/// MariaDB's sql_mode=ORACLE has forms of its own (AS, DECLARE before the body, LOOP for DO, EXCEPTION); each is a syntax error in
/// the other mode, where nothing of the text runs, so they are read without asking for the mode.
/// </remarks>
sealed class MySqlRoutineShape
{
    const int MaxDepth = 200, MaxVersions = 8;
    /// <summary>MySQL 5.7, the oldest server asked about: a comment for one before it is code everywhere.</summary>
    const int Oldest = 50700;

    static readonly HashSet<string> BlockKinds = Words("IF", "CASE", "LOOP", "WHILE", "REPEAT", "FOR");
    static readonly HashSet<string> Labelled = Words("BEGIN", "LOOP", "WHILE", "REPEAT", "FOR");
    static readonly HashSet<string> TypeWords = Words("UNSIGNED", "SIGNED", "ZEROFILL", "BINARY", "ASCII", "UNICODE", "BYTE", "PRECISION", "VARYING", "CHAR", "VARCHAR", "CHARACTER");

    /// <summary>A value follows each of these reserved words, so an END or DO behind one is a column's name.</summary>
    static readonly HashSet<string> BeforeValueWords = Words("CASE", "WHEN", "THEN", "ELSE", "AND", "OR", "XOR", "NOT", "LIKE", "BETWEEN", "DIV", "MOD", "REGEXP", "RLIKE", "BINARY", "INTERVAL", "IN");

    /// <summary>
    /// Reserved words that end a value: constants, units of an INTERVAL, and those that only some servers reserve, a column to the
    /// others. Any other reserved word is in doubt, and so are the words behind it that are not reserved and may need a value.
    /// </summary>
    static readonly HashSet<string> ValueWords = Words(
        "NULL", "TRUE", "FALSE", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "CURRENT_USER", "CURRENT_ROLE", "LOCALTIME", "LOCALTIMESTAMP", "UTC_DATE", "UTC_TIME", "UTC_TIMESTAMP",
        "DAY_HOUR", "DAY_MICROSECOND", "DAY_MINUTE", "DAY_SECOND", "HOUR_MICROSECOND", "HOUR_MINUTE", "HOUR_SECOND", "MINUTE_MICROSECOND", "MINUTE_SECOND", "SECOND_MICROSECOND", "YEAR_MONTH",
        "CUBE", "CUME_DIST", "DENSE_RANK", "EMPTY", "FIRST_VALUE", "GENERAL", "GENERATED", "GROUPS", "LAG", "LAST_VALUE", "LEAD", "NTH_VALUE", "NTILE", "OFFSET", "PERCENT_RANK", "RANK", "ROWNUM", "ROW_NUMBER", "SLOW", "STORED", "SYSTEM", "VIRTUAL");
    static readonly HashSet<string> OpenWords = Words("ESCAPE", "ZONE", "PRIOR", "REVERSE");

    static HashSet<string> Words(params string[] words) => new(words, StringComparer.OrdinalIgnoreCase);

    readonly List<MySqlToken> _code = [];
    /// <summary>Each token is one to the server too.</summary>
    readonly bool _sure = true;
    int _at;

    /// <summary>
    /// The tokens as the server has them: no line of the text is the client's (hence the state without a delimiter), and a word that
    /// touches a '.' is a name whatever it says (kept as a quoted one).
    /// </summary>
    MySqlRoutineShape(string text, MySqlLexMode mode)
    {
        foreach (var t in MySqlTokenizer.Lex(text, 0, 1, mode, new MySqlTokenizer.LexState(null)))
            if (t.IsTrivia) _sure &= !IsOddGate(t);
            else if (t.Kind == MySqlTokenKind.Number) _sure &= AddNumber(t);
            else _code.Add(t);
        for (var i = 0; i < _code.Count; i++)
        {
            var (t, before, next) = (_code[i], At(i - 1), At(i + 1));
            if (t.Kind != MySqlTokenKind.Word) continue;
            if (t.Text[0] == '$' && t.Text.IndexOf('$', 1) > 0) _sure = false; // MySQL 9 begins a string with $js$ or $$
            var dotted = next.IsP(".") && Touch(t, next) && IsName(At(i + 2)) && Touch(next, At(i + 2));
            if (dotted || before is { Kind: MySqlTokenKind.Operator, Text: [.., '.'] } && !before.Text.EndsWith("..", StringComparison.Ordinal)) _code[i] = t with { Kind = MySqlTokenKind.QuotedIdent };
            else if (before.IsP("\\") && t.Text != "N") _sure = false; // \N is NULL, and what touches it a word of its own
        }
    }

    static bool Touch(MySqlToken a, MySqlToken b) => a.Offset + a.Length == b.Offset;

    /// <summary>
    /// <c>/*!1 … */</c>: a version has five digits (behind /*M! six too), and with fewer or more some server reads them, or the rest of
    /// them, as code; the tokenizer takes all.
    /// </summary>
    static bool IsOddGate(MySqlToken t)
    {
        var maria = t.Text.StartsWith("/*M!", StringComparison.Ordinal);
        if (!maria && !t.Text.StartsWith("/*!", StringComparison.Ordinal)) return false;
        var rest = t.Text.AsSpan(maria ? 4 : 3);
        var digits = rest.IndexOfAnyExceptInRange('0', '9') is >= 0 and var end ? end : rest.Length;
        return digits != 0 && digits != 5 && !(maria && digits == 6);
    }

    /// <summary>
    /// The tokenizer takes all letters, digits and dots that touch a number into it: 2024_sales.id, 1..n, 1.5or. Here they are what the
    /// server makes of them. False for a word that touches a number: no routine is written so.
    /// </summary>
    bool AddNumber(MySqlToken t)
    {
        var s = t.Text;
        var last = _code.Count > 0 ? _code[^1] : default;
        if (last is { Kind: MySqlTokenKind.Operator, Text: [.., '.'] } && !last.Text.EndsWith("..", StringComparison.Ordinal))
        {
            _code.Add(t);
            return NumberEnd("." + s, 0) == s.Length + 1; // a=.5
        }
        var name = IsName(last) && Touch(last, t); // a '.' that touches it stands before a part of the name
        var part = false;
        for (int i = 0, end; i < s.Length; i = end)
        {
            var word = i;
            while (word < s.Length && SqlChars.IsIdentPart(s[word])) word++;
            var kind = MySqlTokenKind.Operator;
            if (s[i] == '.' && i + 1 < s.Length && s[i + 1] == '.') (end, name, part) = (i + 2, false, false);
            else if (s[i] == '.' && (name || i + 1 == s.Length)) (end, name, part) = (i + 1, false, true);
            else if (s[i] is '+' or '-') (end, name, part) = (i + 1, false, false);
            else if (part || word > i && !SqlChars.IsDigit(s[i])) (kind, end, name, part) = (part ? MySqlTokenKind.QuotedIdent : MySqlTokenKind.Word, word, true, false);
            else
            {
                end = NumberEnd(s, i);
                if (end == i) return false;
                kind = MySqlTokenKind.Number;
                if (end < word || end < s.Length && SqlChars.IsIdentPart(s[end]))
                {
                    if (!IsDigitName(s.AsSpan(i, word - i))) return false;
                    (kind, end, name) = (MySqlTokenKind.QuotedIdent, word, true);
                }
            }
            _code.Add(new MySqlToken(kind, t.Offset + i, end - i, t.Line, s[i..end]));
        }
        return true;
    }

    /// <summary>A name that begins with a digit (2fa). Of 1e5or the server reads the number first.</summary>
    static bool IsDigitName(ReadOnlySpan<char> s)
    {
        var letter = s.IndexOfAnyExceptInRange('0', '9');
        return letter > 0 && !(s[letter] is 'e' or 'E' && letter + 1 < s.Length && SqlChars.IsDigit(s[letter + 1]));
    }

    /// <summary>The end of the number that begins at <paramref name="i"/>: 0x1F, 0b01, 1, 1.5, .5, 1e5, 1.5e-3; the first of the two dots of 1..n is none of its own.</summary>
    static int NumberEnd(string s, int i)
    {
        int Run(int from, string of) { while (from < s.Length && of.Contains(s[from])) from++; return from; }
        const string digits = "0123456789";
        if (s[i] == '0' && i + 2 < s.Length && s[i + 1] is 'x' or 'X' or 'b' or 'B' && Run(i + 2, s[i + 1] is 'x' or 'X' ? "0123456789abcdefABCDEF" : "01") is var coded && coded > i + 2) return coded;
        var end = Run(i, digits);
        if (end < s.Length && s[end] == '.' && !(end + 1 < s.Length && s[end + 1] == '.')) end = Run(end + 1, digits);
        if (end > i && end < s.Length && s[end] is 'e' or 'E')
        {
            var from = end + 1 < s.Length && s[end + 1] is '+' or '-' ? end + 2 : end + 1;
            if (Run(from, digits) is var to && to > from) end = to;
        }
        return end;
    }

    /// <summary>One statement on every server: with the version comments the text holds as code, and skipped as older and other servers do.</summary>
    public static bool IsOneStatement(string text)
    {
        if (!text.Contains(';')) return true;
        if (!new MySqlRoutineShape(text, MySqlLexMode.Default).IsOne()) return false;
        if (!text.Contains("/*!", StringComparison.Ordinal) && !text.Contains("/*M!", StringComparison.Ordinal)) return true;
        var (mysql, maria) = MySqlTokenizer.GateVersions(text);
        List<int> versions = [Oldest, .. mysql.Where(v => v > Oldest), .. maria.Where(v => v > Oldest)];
        return versions.Count <= MaxVersions && versions.All(v => new MySqlRoutineShape(text, new MySqlLexMode(CodeUpTo: v)).IsOne() && new MySqlRoutineShape(text, new MySqlLexMode(CodeUpTo: v, MariaDb: true)).IsOne())
            && new MySqlRoutineShape(text, MySqlLexMode.Default.TiDbGates()).IsOne();
    }

    MySqlToken At(int i) => i >= 0 && i < _code.Count ? _code[i] : default;
    MySqlToken Now => At(_at);

    bool Take(params ReadOnlySpan<string> words)
    {
        for (var i = 0; i < words.Length; i++)
            if (!At(_at + i).Is(words[i])) return false;
        _at += words.Length;
        return true;
    }

    static bool IsName(MySqlToken t) => t.Kind == MySqlTokenKind.QuotedIdent || t.Kind == MySqlTokenKind.Word && t.Text != null || t.Kind == MySqlTokenKind.String && t.Text[0] == '"'; // ANSI_QUOTES

    bool IsOne()
    {
        // Before the body itself DECLARE stands in the ORACLE mode only; in a list of statements it is one of them in both.
        if (!_sure || !Header() || Take("DECLARE") && !Declarations() || !Statement(0)) return false;
        while (Now.IsP(";")) _at++;
        return _at == _code.Count;
    }

    // ------------------------------------------------------------------------------------------------ header

    /// <summary>Up to the body: the name, the arguments, the type and the characteristics, or a trigger's FOR EACH ROW.</summary>
    bool Header()
    {
        if (!Take("CREATE")) return false;
        Take("OR", "REPLACE");
        if (Take("DEFINER"))
        {
            if (!Now.IsP("=")) return false;
            _at += 2; // the user, who may be named like the kind
            if (Now.Kind == MySqlTokenKind.Variable) _at++; // @host
            else if (Now.IsP("(")) _at += 2; // CURRENT_USER()
        }
        Take("AGGREGATE");
        var (function, trigger) = (Now.Is("FUNCTION"), Now.Is("TRIGGER"));
        if (!function && !trigger && !Now.Is("PROCEDURE")) return false;
        _at++;
        Take("IF", "NOT", "EXISTS");
        if (!Name()) return false;
        if (trigger)
        {
            while (!Take("FOR", "EACH", "ROW"))
                if (_at >= _code.Count || Now.IsP(";")) return false;
                else _at++;
            return !(Take("FOLLOWS") || Take("PRECEDES")) || Name();
        }
        if (Now.IsP("(") && !Brackets()) return false;
        if (function && (Take("RETURNS") || Take("RETURN")) && !Type()) return false;
        while (true)
        {
            if (Take("NOT", "DETERMINISTIC") || Take("DETERMINISTIC") || Take("CONTAINS", "SQL") || Take("NO", "SQL") || Take("READS", "SQL", "DATA") || Take("MODIFIES", "SQL", "DATA")) continue;
            if (Take("COMMENT") || Take("LANGUAGE") || Take("SQL", "SECURITY")) { _at++; continue; }
            if (Take("USING")) { if (!Brackets()) return false; continue; } // MySQL 9's libraries
            break;
        }
        if (!(Take("AS") || Take("IS")) || Now.Kind == MySqlTokenKind.String) return true; // MySQL 9: LANGUAGE JAVASCRIPT AS '…'
        return Declarations();
    }

    /// <summary>
    /// The ORACLE mode's declarations, up to the BEGIN of the body, which is left. A routine among them has a body of its own, and
    /// a BEGIN inside one may be the body's: both are refused.
    /// </summary>
    bool Declarations()
    {
        while (!Now.Is("BEGIN"))
        {
            if (Handler()) { if (!Statement(1)) return false; }
            else if (!IsName(Now) || Now.Is("END") || Now.Is("PROCEDURE") || Now.Is("FUNCTION")) return false;
            for (; !Now.IsP(";"); _at++)
                if (_at >= _code.Count || Now.Is("BEGIN")) return false;
            _at++;
        }
        return true;
    }

    /// <summary>Behind [DECLARE] CONTINUE HANDLER FOR and its conditions, where its statement begins.</summary>
    bool Handler()
    {
        var from = Now.Is("DECLARE") ? 1 : 0;
        var kind = At(_at + from); // any other word before HANDLER FOR: a column or a cursor of that name
        if (!(kind.Is("CONTINUE") || kind.Is("EXIT") || kind.Is("UNDO")) || !At(_at + from + 1).Is("HANDLER") || !At(_at + from + 2).Is("FOR")) return false;
        _at += from + 3;
        do
            if (Take("SQLSTATE")) { Take("VALUE"); _at++; }
            else if (!Take("NOT", "FOUND")) _at++;
        while (Now.IsP(",") && ++_at > 0);
        return true;
    }

    /// <summary>A name with up to two more parts.</summary>
    bool Name()
    {
        if (!IsName(Now)) return false;
        _at++;
        for (var parts = 1; parts < 3 && Now.IsP(".") && IsName(At(_at + 1)); parts++) _at += 2;
        return true;
    }

    bool Brackets()
    {
        var depth = 0;
        for (; _at < _code.Count; _at++)
        {
            if (Now.IsP(";")) return false;
            if (Now.IsP("(")) depth++;
            else if (Now.IsP(")") && --depth == 0) { _at++; return true; }
        }
        return false;
    }

    bool Type()
    {
        if (Take("TYPE", "OF") || Take("ROW", "TYPE", "OF")) return Name(); // MariaDB: of a table or a column
        if (!Name()) return false;
        if (Now.IsP("%")) _at += 2; // t.a%TYPE, t%ROWTYPE
        while (true)
        {
            if (Now.IsP("(")) { if (!Brackets()) return false; }
            else if (Take("CHARACTER", "SET") || Take("CHAR", "SET") || Take("CHARSET") || Take("COLLATE")) _at++;
            else if (Now.Kind == MySqlTokenKind.Word && TypeWords.Contains(Now.Text ?? "")) _at++;
            else return true;
        }
    }

    // ------------------------------------------------------------------------------------------------ statements

    /// <summary>One statement, up to its ';' (which is left).</summary>
    bool Statement(int depth)
    {
        if (depth > MaxDepth || _at >= _code.Count || Now.IsP(";")) return false;
        if (IsLabel()) _at += 2;
        while (Now.IsP("<<") && At(_at + 2).IsP(">>")) _at += 3;
        if (Take("BEGIN"))
        {
            if (Now.Text is [':', '=', ..]) return false; // a variable of that name?
            Take("NOT", "ATOMIC");
            if (!List(depth, "END", "EXCEPTION")) return false;
            if (Take("EXCEPTION") && !Branches(depth)) return false;
            return End(null);
        }
        if (Take("IF"))
        {
            do if (!Until("THEN") || !List(depth, "ELSEIF", "ELSIF", "ELSE", "END")) return false;
            while (Take("ELSEIF") || Take("ELSIF"));
            return (!Take("ELSE") || List(depth, "END")) && End("IF");
        }
        if (Take("CASE")) return Branches(depth) && End("CASE");
        if (Take("LOOP")) return List(depth, "END") && End("LOOP");
        if (Now.Is("WHILE") || Now.Is("FOR"))
        {
            var kind = Now.Text;
            _at++;
            return Until("DO", "LOOP") && (At(_at - 1).Is("LOOP") ? List(depth, "END") && End("LOOP") : List(depth, "END") && End(kind));
        }
        if (Take("REPEAT")) return List(depth, "UNTIL") && Take("UNTIL") && Until("END") && Take("REPEAT") && Label();
        if (Handler()) return Statement(depth + 1);
        while (_at < _code.Count && !Now.IsP(";")) _at++;
        return true;
    }

    /// <summary>x: in front of what may have a label. The ORACLE mode's :NEW.a may stand behind a word too.</summary>
    bool IsLabel() => IsName(Now) && At(_at + 1).IsP(":") && At(_at + 2) is { Kind: MySqlTokenKind.Word } block && Labelled.Contains(block.Text);

    /// <summary>Statements with their ';' up to one of the words, which is left.</summary>
    bool List(int depth, params ReadOnlySpan<string> ends)
    {
        while (true)
        {
            foreach (var end in ends)
                if (Now.Is(end) && !IsLabel()) return true;
            if (!Statement(depth + 1) || !Now.IsP(";")) return false;
            _at++;
        }
    }

    /// <summary>… WHEN a THEN statements … [ELSE statements], from behind CASE or EXCEPTION up to the END.</summary>
    bool Branches(int depth)
    {
        do if (!Until("THEN") || !List(depth, "WHEN", "ELSE", "END")) return false;
        while (Take("WHEN"));
        return !Take("ELSE") || List(depth, "END");
    }

    bool End(string? kind) => Take("END") && (kind == null || Take(kind)) && Label();

    bool Label()
    {
        return !IsName(Now) || Now.Kind == MySqlTokenKind.Word && BlockKinds.Contains(Now.Text) || Name();
    }

    /// <summary>
    /// Behind the word that ends a condition (for UNTIL the END before REPEAT). The words of a CASE expression in it and all that
    /// stands in brackets are none.
    /// </summary>
    bool Until(string word, string? or = null)
    {
        int brackets = 0, cases = 0;
        for (var start = _at; _at < _code.Count && !Now.IsP(";"); _at++)
        {
            if (Now.IsP("(")) brackets++;
            else if (Now.IsP(")")) { if (--brackets < 0) return false; }
            else if (brackets > 0 || Now.Kind != MySqlTokenKind.Word) continue;
            else if (cases == 0 && (Now.Is(word) || or != null && Now.Is(or)) && (word != "END" || At(_at + 1).Is("REPEAT")))
            {
                if (Now.Is("DO")) // not reserved: a column of that name may stand before the word itself
                {
                    var ended = _at > start ? ValueEnded() : false;
                    if (ended == null) return false;
                    if (ended == false) continue;
                }
                _at++;
                return true;
            }
            else if (Now.Is("CASE")) cases++;
            else if (Now.Is("END") && cases > 0)
            {
                if (ValueEnded() is not { } ends) return false;
                if (ends) cases--;
            }
        }
        return false;
    }

    /// <summary>Whether a value ends before this END or DO, which then is the word itself; false where one must follow, so it is a column's name; null when that is not sure.</summary>
    bool? ValueEnded()
    {
        var (before, mark) = (At(_at - 1), At(_at - 2));
        if (before.Kind == MySqlTokenKind.Punct) return before.Text == ")"; // a '(' or ',' before it
        if (before.Kind == MySqlTokenKind.Operator) return before.Text is "}" ? true : before.Text is ":" or "\\" or [.., '.', '*'] ? null : false;
        if (mark.IsP("{")) return false; // {d end}
        if (before.Kind == MySqlTokenKind.Variable && before.Text[^1] == '.') return null; // @@global. end
        if (before.Kind != MySqlTokenKind.Word) return true;
        if (mark.Is("COLLATE")) return true; // COLLATE binary
        if (BeforeValueWords.Contains(before.Text)) return false;
        return OpenWords.Contains(before.Text) || MySqlKeywords.IsReserved(before.Text) && !ValueWords.Contains(before.Text) ? null : true;
    }
}
