using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.MySql;

public enum MySqlTokenKind { Word, QuotedIdent, String, Number, Operator, Punct, Comment, Hint, Whitespace, Param, Variable }

public readonly record struct MySqlToken(MySqlTokenKind Kind, int Offset, int Length, int Line, string Text)
{
    public bool IsTrivia => Kind is MySqlTokenKind.Whitespace or MySqlTokenKind.Comment or MySqlTokenKind.Hint;
    public bool Is(string word) => Kind == MySqlTokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);
    public bool IsP(string punct) => Kind is MySqlTokenKind.Punct or MySqlTokenKind.Operator && Text == punct;
}

/// <summary>
/// The SQL modes that change how MySQL reads text (Phase D2), and the server facts the text cannot tell: which
/// version-gated executable comments run. By default every executable comment is code. With <paramref name="CodeUpTo"/>
/// set the reading is a server of that version: MySQL runs <c>/*!NNNNN</c> when NNNNN ≤ it and never MariaDB's
/// <c>/*M!</c>; with <paramref name="MariaDb"/>, MariaDB runs <c>/*M!NNNNNN</c> when ≤ it, <c>/*M!</c> always, and
/// <c>/*!NNNNN</c> below 50700 (MySQL 5.7+ comments are skipped) or a six-digit one ≤ it. A skipped one is a comment that
/// may hold one nested <c>/* … */</c> (the server's consume_comment(lip, 1)), but <c>/*M!</c> is a plain comment to MySQL and
/// TiDB: it ends at the first <c>*/</c>. With <paramref name="TiDb"/> (Phase D7) TiDB's own
/// executable comments, <c>/*T! … */</c> and <c>/*T![feature,…] … */</c>, are code too (TiDB runs them; MySQL reads a comment);
/// without <paramref name="TiDbFeatures"/> it is a TiDB that knows no named feature, and the second kind is a plain comment.
/// </summary>
public sealed record MySqlLexMode(bool AnsiQuotes = false, bool NoBackslashEscapes = false, int CodeUpTo = int.MaxValue, bool MariaDb = false, bool TiDb = false,
    bool TiDbFeatures = true)
{
    public static readonly MySqlLexMode Default = new();

    /// <summary>Every executable comment is code (no server version assumed).</summary>
    public bool AllCode => CodeUpTo == int.MaxValue && !MariaDb;

    /// <summary>
    /// TiDB runs <c>/*!NNNNN</c> whatever the version and never <c>/*M!</c>, which no MySQL or MariaDB server does. Not a property:
    /// a record's ToString prints those, and this one's is a mode again, without end.
    /// </summary>
    public MySqlLexMode TiDbGates() => this with { CodeUpTo = int.MaxValue - 1, MariaDb = false };

    /// <summary>Whether this reading's server runs the executable comment of this kind and version.</summary>
    public bool Runs(bool mariaMarker, int? version)
    {
        if (AllCode) return true;
        if (mariaMarker) return MariaDb && (version is not { } m || m <= CodeUpTo);
        if (version is not { } v) return true;
        return MariaDb ? v < 50700 || (v >= 100000 && v <= CodeUpTo) : v <= CodeUpTo;
    }
}

/// <summary>
/// Tolerant MySQL / MariaDB tokenizer (Phase D2): never throws; unterminated constructs run to the end. Identifiers in
/// backticks (and in "…" under ANSI_QUOTES, else "…" is a string); strings with backslash escapes unless
/// NO_BACKSLASH_ESCAPES; comments "#…", "-- " (the dashes must be followed by whitespace or end) and /* */. Executable
/// comments — /*! … */, /*!80000 … */ and MariaDB's /*M! … */ — are code: their opening and closing markers are trivia and
/// the text between them is tokenized like any other, so the classifier sees inside them. /*+ … */ is an optimizer hint.
/// @x is a user variable, @@x a system variable; ? a parameter. What starts on one of the mysql client's lines
/// (<c>\! echo don't</c>, <c>source it's.sql</c>) ends with it (<see cref="ClientLines"/>).
/// </summary>
public static class MySqlTokenizer
{
    /// <param name="delimiter">What ends a statement at the start of the text: ";", unless the text is a later part of a script.</param>
    public static List<MySqlToken> Tokenize(string s, MySqlLexMode? mode = null, string delimiter = ";")
    {
        var list = new List<MySqlToken>(Math.Max(16, s.Length / 5));
        list.AddRange(Lex(s, 0, 1, mode ?? MySqlLexMode.Default, delimiter: delimiter));
        return list;
    }

    /// <summary>
    /// The tokens from offset <paramref name="i"/> (on line <paramref name="line"/>) to the end, one at a time, so a caller
    /// can stop at what it looks for (<see cref="MySqlSplitter"/> stops at each delimiter).
    /// </summary>
    /// <summary>What lexing carries from one statement to the next: the executable comments still open, and the client's line it is on.</summary>
    /// <param name="delimiter">As <see cref="ClientLines"/>'s: null where the caller cuts the statements.</param>
    public sealed class LexState(string? delimiter = ";")
    {
        /// <summary>How many "/*!" stand open. The first "*/" ends them all: MySQL, MariaDB and TiDB keep one flag, not a count.</summary>
        public int InExecutable;
        /// <summary>The mysql client's lines. A ';' in a body kept whole by a DELIMITER starts no statement of the script's.</summary>
        internal readonly ClientLines Lines = new(ClientSyntax.MySql, delimiter);
    }

    /// <param name="state">
    /// Shared by the statements of one split (fourth round, M13): <c>/*!50000 SELECT 1; DROP TABLE t; */</c> is still inside
    /// the executable comment after the ';', so its "*/" closes it instead of becoming a statement of its own.
    /// </param>
    public static IEnumerable<MySqlToken> Lex(string s, int i, int line, MySqlLexMode mode, LexState? state = null, string delimiter = ";")
    {
        var st = state ?? new LexState(delimiter); // open executable comments: their "*/" closes the marker, not a comment
        var lines = st.Lines;
        var lexed = 0;
        while (i < s.Length)
        {
            Tier2Cancellation.Check(lexed++);
            var start = i;
            var startLine = line;
            var c = s[i];
            var to = lines.Limit(s, i);
            MySqlTokenKind kind;
            // PT7-1: the server's character classes (SqlChars) — ASCII whitespace only, every multibyte character an
            // identifier character (utf8mb4), so "a<U+00A0>WHERE" is one name here as it is to the server.
            if (SqlChars.IsSpace(c))
            {
                while (i < s.Length && SqlChars.IsSpace(s[i])) { if (s[i] == '\n') line++; i++; }
                kind = MySqlTokenKind.Whitespace;
            }
            else if (st.InExecutable > 0 && c == '*' && At(s, i + 1) == '/')
            {
                i += 2;
                st.InExecutable = 0;
                kind = MySqlTokenKind.Comment; // the executable comment's closing marker
            }
            else if (c == '#' || (c == '-' && At(s, i + 1) == '-' && (i + 2 >= s.Length || DashCommentEnd(s[i + 2]))))
            {
                while (i < s.Length && s[i] != '\n') i++;
                kind = MySqlTokenKind.Comment;
            }
            else if (c == '/' && At(s, i + 1) == '*' && !lines.Holds(i) && Executable(s, i, mode.TiDb, mode.TiDbFeatures) is { } marker)
            {
                if (mode.Runs(marker.Maria, marker.Version))
                {
                    // Executable comment: the marker (and version number) is trivia; what follows is code.
                    i = marker.End;
                    st.InExecutable++;
                }
                else
                {
                    // Skipped by this reading's server: a comment, which may hold one nested comment (third round).
                    i = SkippedEnd(s, marker.End, nests: !marker.Maria || mode.MariaDb, ref line);
                }
                kind = MySqlTokenKind.Comment;
            }
            else if (c == '/' && At(s, i + 1) == '*')
            {
                var hint = At(s, i + 2) == '+';
                i += 2;
                while (i < to && !(s[i] == '*' && At(s, i + 1) == '/')) { if (s[i] == '\n') line++; i++; }
                i = Math.Min(to, i + 2);
                kind = hint ? MySqlTokenKind.Hint : MySqlTokenKind.Comment;
            }
            else if (c == '`' || (c == '"' && mode.AnsiQuotes))
            {
                i = Quoted(s, i, to, c, false, ref line);
                kind = MySqlTokenKind.QuotedIdent;
            }
            else if (c is '\'' or '"')
            {
                i = Quoted(s, i, to, c, !mode.NoBackslashEscapes, ref line);
                kind = MySqlTokenKind.String;
            }
            else if (c == '@' && At(s, i + 1) == '@')
            {
                i += 2;
                while (i < s.Length && (SqlChars.IsIdentPart(s[i]) || s[i] == '.')) i++;
                kind = MySqlTokenKind.Variable;
            }
            else if (c == '@')
            {
                i++;
                // @'x' / @"x" (and 'u'@'h'): the quoted part is read like a string of this reading, backslash escapes included
                // (third round: `SELECT @'\' ' ; DROP TABLE t; -- '` hid a DROP); `x` and ANSI_QUOTES "x" are names.
                if (i < s.Length && s[i] is '`' or '\'' or '"')
                    i = Quoted(s, i, to, s[i], !mode.NoBackslashEscapes && (s[i] == '\'' || (s[i] == '"' && !mode.AnsiQuotes)), ref line);
                else while (i < s.Length && (SqlChars.IsIdentPart(s[i]) || s[i] == '.')) i++;
                kind = MySqlTokenKind.Variable;
            }
            else if (c == '?')
            {
                i++;
                kind = MySqlTokenKind.Param;
            }
            else if (SqlChars.IsIdentStart(c) || c == '$')
            {
                while (i < s.Length && SqlChars.IsIdentPart(s[i])) i++;
                kind = MySqlTokenKind.Word;
            }
            else if (SqlChars.IsDigit(c) || (c == '.' && i + 1 < s.Length && SqlChars.IsDigit(s[i + 1])))
            {
                // A sign belongs to the number only before a digit: in "0x1e-- '" the comment starts right behind the number.
                while (i < s.Length && (SqlChars.IsNumberPart(s[i]) || s[i] == '$' || ((s[i] is '+' or '-') && s[i - 1] is 'e' or 'E' && SqlChars.IsDigit(At(s, i + 1))))) i++;
                kind = MySqlTokenKind.Number;
            }
            else if (c is '(' or ')' or ',' or ';')
            {
                i++;
                kind = MySqlTokenKind.Punct;
            }
            else
            {
                while (i < s.Length && "+-*/<>=~!%^&|.:".Contains(s[i]))
                {
                    if (s[i] == '/' && At(s, i + 1) == '*') break;
                    if (st.InExecutable > 0 && s[i] == '*' && At(s, i + 1) == '/') break;
                    if (s[i] == '-' && At(s, i + 1) == '-' && (i + 2 >= s.Length || DashCommentEnd(s[i + 2]))) break;
                    i++;
                }
                if (i == start) i++;
                kind = MySqlTokenKind.Operator;
            }
            if (kind is not (MySqlTokenKind.Whitespace or MySqlTokenKind.Comment or MySqlTokenKind.Hint))
            {
                // `prompt: BEGIN …` is a label, whatever stands before its ':' (a comment may).
                lines.Pass(s, start, i, kind == MySqlTokenKind.Word && lines.IsWord(s, start, i) && !IsLabel(s, i, line, mode));
            }
            yield return new MySqlToken(kind, start, i - start, startLine, s.Substring(start, i - start));
        }
    }

    /// <summary>
    /// Whether the word that ends at <paramref name="i"/> is a label or a variable (MariaDB's Oracle mode): a ':' follows it. Before
    /// a block comment, which may run over the line's end or be code, it is taken for one, and the line is read as SQL.
    /// </summary>
    static bool IsLabel(string s, int i, int line, MySqlLexMode mode)
    {
        var ahead = new LexState();
        ahead.Lines.Take(s, i);
        foreach (var t in Lex(s, i, line, mode, ahead))
        {
            if (!ahead.Lines.Holds(t.Offset)) return false;
            if (t.Text.StartsWith("/*", StringComparison.Ordinal)) return true;
            if (!t.IsTrivia) return t.Text[0] == ':';
        }
        return false;
    }

    static int Quoted(string s, int i, int to, char q, bool backslash, ref int line)
    {
        i++;
        while (i < to)
        {
            if (backslash && s[i] == '\\') { i += 2; continue; }
            if (s[i] == q) { if (At(s, i + 1) == q) { i += 2; continue; } return i + 1; }
            if (s[i] == '\n') line++;
            i++;
        }
        return Math.Min(i, to);
    }

    /// <summary>False for a string or quoted name that the text ends in, or a client's line: no server takes it.</summary>
    public static bool IsClosed(MySqlToken t, MySqlLexMode mode)
    {
        if (t.Kind is not (MySqlTokenKind.String or MySqlTokenKind.QuotedIdent or MySqlTokenKind.Variable)) return true;
        var quote = t.Kind == MySqlTokenKind.Variable ? 1 : 0; // @'x'
        var c = At(t.Text, quote);
        if (c is not ('\'' or '"' or '`')) return true;
        var line = 0;
        // Read once more with a sign behind it: a closed one ends before that.
        return Quoted(t.Text + " ", quote, t.Length + 1, c, !mode.NoBackslashEscapes && (c == '\'' || (c == '"' && !mode.AnsiQuotes)), ref line) == t.Length;
    }

    static char At(string s, int i) => i < s.Length ? s[i] : '\0';

    /// <summary>
    /// The executable comment opening at <paramref name="i"/> (<c>/*!</c>, <c>/*!NNNNN</c>, <c>/*M!</c>, <c>/*M!NNNNNN</c>):
    /// whether it is MariaDB's, its version (5 or 6 digits; none for an ungated one) and where its code starts. Null otherwise.
    /// With <paramref name="tidb"/>, TiDB's <c>/*T!</c> and <c>/*T![feature,…]</c> too: never gated. Without
    /// <paramref name="features"/> the one that names a feature is a comment (TiDB's lexer reads on to the first <c>*/</c>).
    /// </summary>
    internal static (bool Maria, int? Version, int End)? Executable(string s, int i, bool tidb = false, bool features = true)
    {
        bool maria;
        int j;
        if (tidb && At(s, i + 2) == 'T' && At(s, i + 3) == '!')
        {
            j = i + 4;
            if (At(s, j) == '[')
            {
                // Names (TiDB's isIdentChar) and commas only. Behind anything else TiDB reads code from the '[' on, which is an error.
                var k = j + 1;
                while (k < s.Length && (SqlChars.IsDigit(s[k]) || s[k] is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_' or '$' or ',' or >= '\u0080')) k++;
                if (At(s, k) == ']')
                {
                    if (!features) return null;
                    j = k + 1;
                }
            }
            return (false, null, j);
        }
        if (At(s, i + 2) == '!') { maria = false; j = i + 3; }
        else if (At(s, i + 2) == 'M' && At(s, i + 3) == '!') { maria = true; j = i + 4; }
        else return null;
        var from = j;
        var version = 0;
        while (j < s.Length && j - from < 6 && SqlChars.IsDigit(s[j])) version = version * 10 + (s[j++] - '0');
        while (j < s.Length && SqlChars.IsDigit(s[j])) j++; // longer runs: trivia as before
        return (maria, j - from >= 5 ? version : null, j);
    }

    /// <summary>
    /// The end of a skipped executable comment from <paramref name="i"/>: its <c>*/</c>, stepping over one nested comment where
    /// the server does (<paramref name="nests"/>). It is not looked for past <paramref name="to"/>.
    /// </summary>
    static int SkippedEnd(string s, int i, bool nests, ref int line, int to = int.MaxValue)
    {
        var nested = false;
        while (i < s.Length && i < to)
        {
            if (s[i] == '*' && At(s, i + 1) == '/')
            {
                if (!nested) return i + 2;
                nested = false;
                i += 2;
                continue;
            }
            if (nests && !nested && s[i] == '/' && At(s, i + 1) == '*') { nested = true; i += 2; continue; }
            if (s[i] == '\n') line++;
            i++;
        }
        return s.Length;
    }

    /// <summary>
    /// A version-gated executable comment some server skips: <c>/*!NNNNN</c> (a server older than NNNNN, MariaDB for
    /// 50700–99999) and <c>/*M!</c> (MySQL). <c>/*!</c> without a version runs everywhere.
    /// </summary>
    static bool IsGated(string s, int i) => Executable(s, i) is { } e && (e.Maria || e.Version != null);

    /// <summary>
    /// Whether the executable comment at <paramref name="i"/> is code on some servers of the reading's kind only. TiDB runs
    /// <c>/*!NNNNN</c> whatever the version, reads <c>/*M!</c> as a comment, and skips <c>/*T![feature]</c> without the feature.
    /// Up to 4.1.1 (<c>/*!40101</c>) it runs on every MySQL and MariaDB there is today.
    /// </summary>
    internal static bool RunsOnSomeOnly(string s, int i, bool tidb) =>
        Executable(s, i, tidb) is { } e && (e.Maria || (tidb ? At(s, i + 2) == 'T' && At(s, i + 4) == '[' : e.Version > 40101));

    /// <summary>The comment token of a reading that runs every executable comment is a mark of one: "/*!" or the "*/" that ends it.</summary>
    public static bool IsExecutableMark(string s, MySqlToken t) =>
        t.Text == "*/" || (t.Text.StartsWith("/*", StringComparison.Ordinal) && Executable(s, t.Offset) != null);

    /// <summary>
    /// Where a number with a decimal point and an <c>e</c> without digits stands right before <c>-- </c>, or -1. This tokenizer
    /// starts the comment there, as TiDB does; MariaDB refuses the text; MySQL's lexer takes the first <c>-</c> into the number and
    /// drops both, so <c>1.5e-- 7; DROP TABLE t</c> is a minus, a 7 and a DROP (measured on 8.4 and 9.7, 2026-12-26). No script means
    /// that, so such a text is asked about, and gets no plan and no compare, instead of being read as MySQL's lexer steps through it.
    /// A character check, so some of the questions are needless (<c>2024_sales.e-- </c>). Only behind a plain name (<c>t.5e-- </c>,
    /// <c>t1.e-- </c>), where every server starts the comment, it answers no.
    /// </summary>
    public static int OpenReal(string s)
    {
        for (var e = s.IndexOf("e--", StringComparison.OrdinalIgnoreCase); e >= 0; e = s.IndexOf("e--", e + 1, StringComparison.OrdinalIgnoreCase))
        {
            if (e + 3 >= s.Length || !DashCommentEnd(s[e + 3])) continue;
            var dot = e - 1;
            while (dot >= 0 && SqlChars.IsDigit(s[dot])) dot--;
            if (dot < 0 || s[dot] != '.') continue;
            var from = dot;
            var ascii = true;
            while (from > 0 && SqlChars.IsIdentPart(s[from - 1])) ascii &= s[--from] < '\u0080';
            if (from == dot)
            {
                if (dot + 1 < e) return from; // .5e
                continue; // `q`.e
            }
            // Before the '.' stands a plain name, unless it starts with a digit (1.e, 0x1e.5e), is the end of \N or of a number with an
            // exponent (\N1.e, 1.e5.5e), or has a letter outside ASCII, which can be a blank to a latin1 session (à1.5e).
            var name = ascii && !SqlChars.IsDigit(s[from])
                && !(from > 0 && s[from - 1] == '\\') && !(from > 1 && s[from - 1] == '.' && SqlChars.IsDigit(s[from - 2]));
            if (!name) return from;
        }
        return -1;
    }

    /// <summary>
    /// The text holds a <c>/*T![</c>: whether TiDB runs the comment depends on the features it knows. A character check, so a reading
    /// is added at most needlessly. (A <c>/*T!</c> without a feature is code on every TiDB.)
    /// </summary>
    public static bool NamesTiDbFeature(string s) => s.Contains("/*T![", StringComparison.Ordinal);

    /// <summary>The text holds a version-gated executable comment (a character check, so a reading is added at most needlessly).</summary>
    public static bool HasGatedComment(string s)
    {
        for (var i = s.IndexOf("/*", StringComparison.Ordinal); i >= 0; i = s.IndexOf("/*", i + 2, StringComparison.Ordinal))
            if (IsGated(s, i)) return true;
        return false;
    }

    /// <summary>
    /// The version-gated comments whose reading as code or as a comment can change more than their own content (third
    /// round): the comment reading ends somewhere else than the code reading's closing marker (a quote, a nested comment,
    /// a <c>--</c> inside), or the code inside holds a ';', an unbalanced parenthesis, a compound-statement word or the
    /// client's delimiter command (DELIMITER, <c>\d</c>). Only these get a reading per server version; the others
    /// (mysqldump's) change only their own content, which the all-comment reading covers. Read in
    /// <paramref name="mode"/> with every executable comment as code.
    /// </summary>
    public static List<(bool Maria, int? Version)> SplitChangingGates(string s, MySqlLexMode mode)
    {
        var result = new List<(bool, int?)>();
        var open = new Stack<(int Offset, bool Maria, int? Version, int Parens, bool Risky)>();
        foreach (var t in Lex(s, 0, 1, mode with { CodeUpTo = int.MaxValue, MariaDb = false }))
        {
            if (t.Kind == MySqlTokenKind.Comment && t.Text.StartsWith("/*", StringComparison.Ordinal) && Executable(s, t.Offset, mode.TiDb, mode.TiDbFeatures) is { } e)
            {
                open.Push((t.Offset, e.Maria, e.Version, 0, false));
                continue;
            }
            if (open.Count == 0) continue;
            if (t.Kind == MySqlTokenKind.Comment && t.Text == "*/")
            {
                var nested = open.Count > 1; // it ends them all, unless the server skips an inner one
                foreach (var m in open)
                {
                    if (!m.Maria && m.Version == null) continue;
                    if (nested || m.Risky || m.Parens != 0 || EndsElsewhere(m.Offset, t.Offset + 2, nests: true) || (m.Maria && EndsElsewhere(m.Offset, t.Offset + 2, nests: false)))
                        result.Add((m.Maria, m.Version));
                }
                open.Clear();
                continue;
            }
            var top = open.Pop();
            if (t.IsP("(")) top.Parens++;
            else if (t.IsP(")")) top.Parens--;
            else if (t.IsP(";") || (t.Kind == MySqlTokenKind.Comment && !t.Text.StartsWith("/*!", StringComparison.Ordinal)) || t.Kind == MySqlTokenKind.Hint
                     || (t.Kind == MySqlTokenKind.Word && CompoundWords.Contains(t.Text)) || (t.IsP("\\") && At(s, t.Offset + 1) == 'd')) top.Risky = true;
            open.Push(top);
        }
        foreach (var unclosed in open)
            if (unclosed.Maria || unclosed.Version != null) result.Add((unclosed.Maria, unclosed.Version));
        return result;

        // Whether a server that skips the comment ends it at another place than its closing mark.
        bool EndsElsewhere(int mark, int close, bool nests)
        {
            var line = 0;
            return SkippedEnd(s, Executable(s, mark, mode.TiDb)!.Value.End, nests, ref line, close) != close;
        }
    }

    /// <summary>
    /// An optimizer hint (<c>/*+ … */</c>) that MySQL's hint scanner ends at another <c>*/</c> (third round): it reads
    /// <c>`…`</c> and <c>"…"</c> (and, to fail closed, <c>'…'</c>) as quoted, so a <c>*/</c> inside them does not end the
    /// hint there — ``SELECT /*+ BKA(`*/ ' `) */ 1; DROP TABLE t; -- '`` hid a DROP behind one SELECT.
    /// </summary>
    public static bool HintEndsElsewhere(string s, MySqlToken hint) =>
        hint.Kind == MySqlTokenKind.Hint && (HintEnd(s, hint.Offset, backslash: false) != hint.Offset + hint.Length || HintEnd(s, hint.Offset, backslash: true) != hint.Offset + hint.Length);

    /// <summary>
    /// Where the hint reader ends a hint opening at <paramref name="at"/>; read both with and without backslash escapes in
    /// its quotes (fourth round, H3: <c>SET_VAR(x='\' */ ')</c>), since it is not known which the server uses there.
    /// </summary>
    static int HintEnd(string s, int at, bool backslash)
    {
        var i = at + 3;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '*' && At(s, i + 1) == '/') return i + 2;
            if (c is '`' or '"' or '\'')
            {
                i++;
                while (i < s.Length)
                {
                    if (backslash && c != '`' && s[i] == '\\') { i += 2; continue; }
                    if (s[i] == c) { if (At(s, i + 1) == c) { i += 2; continue; } break; }
                    i++;
                }
                i++;
                continue;
            }
            i++;
        }
        return s.Length;
    }

    /// <summary>
    /// The versions the text's executable comments name, by a character scan (markers inside strings included, so a gate
    /// another gate's string hides is counted too — fourth round, C1): MySQL's five-digit /*!NNNNN, and MariaDB's /*M!N…
    /// (any length) with six-digit /*!NNNNNN.
    /// </summary>
    public static (List<int> MySql, List<int> MariaDb) GateVersions(string s)
    {
        var mysql = new SortedSet<int>();
        var maria = new SortedSet<int>();
        for (var i = s.IndexOf("/*", StringComparison.Ordinal); i >= 0; i = s.IndexOf("/*", i + 2, StringComparison.Ordinal))
        {
            if (Executable(s, i) is not { Version: { } v } e) continue;
            if (!e.Maria && v < 100000) mysql.Add(v);
            if (e.Maria || v >= 100000) maria.Add(v);
        }
        return ([.. mysql], [.. maria]);
    }

    static readonly HashSet<string> CompoundWords = new(StringComparer.OrdinalIgnoreCase) { "BEGIN", "END", "CASE", "IF", "LOOP", "WHILE", "REPEAT", "FOR", "DELIMITER" };

    /// <summary>
    /// What makes "--" a comment: the server's my_isspace or my_iscntrl on the next byte — ASCII whitespace and ASCII
    /// control characters (a multibyte character's lead byte is neither).
    /// </summary>
    static bool DashCommentEnd(char c) => c < ' ' || c == '\u007F' || SqlChars.IsSpace(c);

    public static string Unquote(MySqlToken t) => t.Kind != MySqlTokenKind.QuotedIdent || t.Text.Length < 2 ? t.Text : t.Text[0] switch
    {
        '`' => t.Text[1..^1].Replace("``", "`"),
        '"' => t.Text[1..^1].Replace("\"\"", "\""),
        _ => t.Text,
    };

    /// <summary>Quotes one identifier part with backticks, doubling any backtick (independent of ANSI_QUOTES).</summary>
    public static string Quote(string identifier) => "`" + identifier.Replace("`", "``") + "`";
}

/// <summary>
/// Statement boundaries (Phase D2), as the mysql client draws them: the current delimiter (";" until a
/// <c>DELIMITER x</c> line changes it — a client command, never sent to the server) at the top level, outside strings,
/// identifiers and comments. A stored-program body typed under <c>DELIMITER $$</c> stays one statement.
/// </summary>
public static class MySqlSplitter
{
    /// <summary>
    /// One statement: its tokens, and where the text that is sent for it starts and ends (the delimiter excluded). That text
    /// keeps the marks of the executable comments around its first and its last code token: without them
    /// <c>/*!99999 DROP TABLE t */</c> would run on the servers that skip it, and mysqldump's lines would lose half a mark.
    /// </summary>
    public sealed record Statement(List<MySqlToken> Tokens, int Start, int End)
    {
        /// <summary>
        /// Some of its code stands in a comment that only some servers run and that begins or ends outside this statement:
        /// sent on its own, that code would run on every server. Or one mark of a comment that every server runs stands
        /// between its code without the other: sent on its own, <c>2*/* ' */ 3</c> is no string but a comment.
        /// </summary>
        public bool CutsGate { get; init; }
        /// <summary>What ends it: ";" or what the last DELIMITER line before it chose.</summary>
        public string Delimiter { get; init; } = ";";
        /// <summary>It starts inside an executable comment that an earlier statement opened.</summary>
        public bool InComment { get; init; }
    }

    /// <summary>
    /// Where a reading of the whole text stands between two statements. A part that begins and ends there is read the same by
    /// itself, unless something of the client's stands in it (<see cref="Client"/>): the server knows no <c>DELIMITER</c> and no <c>\!</c> line.
    /// Any other part may read otherwise, since a comment or a string runs on over one of its ends.
    /// </summary>
    public sealed class Seams
    {
        readonly HashSet<int> _starts = [], _ends = [];
        readonly List<int> _client = []; // ascending
        internal void Start(int offset) => _starts.Add(offset);
        /// <summary>A statement ends behind its last code, or behind any blank or comment after that.</summary>
        internal void End(List<MySqlToken> taken)
        {
            for (var i = taken.Count - 1; i >= 0; i--)
            {
                _ends.Add(taken[i].Offset + taken[i].Length);
                if (!taken[i].IsTrivia) break;
            }
        }
        /// <summary>A DELIMITER line, a delimiter other than ";", or a token on one of the client's lines.</summary>
        internal void Client(int offset) => _client.Add(offset);
        public bool Hold(int offset, int length)
        {
            if (!_starts.Contains(offset) || !_ends.Contains(offset + length)) return false;
            var next = _client.BinarySearch(offset);
            if (next < 0) next = ~next;
            return next == _client.Count || _client[next] >= offset + length;
        }
    }

    /// <param name="delimiter">
    /// What ends a statement at the start of the text: ";", unless the text is a later part of a script. Empty for a batch as the
    /// server gets it: one statement here, whatever ";" or DELIMITER line is in it (<see cref="MySqlLanguageService.ServerStatements"/> cuts it).
    /// </param>
    /// <param name="seams">Takes where this reading stands between two statements.</param>
    public static List<Statement> Split(string text, MySqlLexMode? mode = null, string delimiter = ";", Seams? seams = null)
    {
        var result = new List<Statement>();
        var pos = 0;
        int line = 1, counted = 0;
        var statements = 0;
        var lexState = new MySqlTokenizer.LexState(null); // the statements' starts are said below
        var reading = mode ?? MySqlLexMode.Default;
        var open = new List<(int Mark, bool SomeOnly)>(); // the executable comments the lexer stands in, outermost first
        var gate = int.MaxValue; // the first of them that only some servers run
        var client = delimiter.Length > 0;
        while (pos < text.Length)
        {
            Tier2Cancellation.Check(statements++);
            for (; counted < pos; counted++) if (text[counted] == '\n') line++;
            // A DELIMITER line (only at the start of a line, before any statement text). Code audit 2026-11-25 (H4): the
            // rest of the line was cut out and trimmed for every statement, so 100,000 statements on one line allocated
            // the line 100,000 times; and a DELIMITER after a statement on the same line counted, which the mysql client
            // does not do. Now the text is only compared in place, at a line start.
            if (client && LineStartsAt(text, pos))
            {
                var lead = pos;
                while (lead < text.Length && text[lead] is ' ' or '\t' or '\r') lead++;
                if (string.Compare(text, lead, "DELIMITER", 0, 9, StringComparison.OrdinalIgnoreCase) == 0 && lead + 9 < text.Length && text[lead + 9] is ' ' or '\t')
                {
                    var lineEnd = text.IndexOf('\n', lead);
                    if (lineEnd < 0) lineEnd = text.Length;
                    delimiter = ClientLines.DelimiterOf(text.AsSpan((lead + 9)..lineEnd)) ?? delimiter;
                    seams?.Client(lead);
                    pos = Math.Min(text.Length, lineEnd + 1);
                    continue;
                }
            }
            // Lex from here and stop at the first top-level delimiter (or at a DELIMITER command line): re-tokenizing the rest
            // of the text for every statement made a 10,000-statement script quadratic (it never finished in 10 minutes).
            var taken = new List<MySqlToken>();
            int? end = null;
            (int At, int Length)? command = null; // DELIMITER or its short form \d
            var startedCode = false;
            var inComment = lexState.InExecutable > 0;
            List<(int Mark, int Close, int End, bool SomeOnly)>? closed = null; // the ones this statement ends
            lexState.Lines.Fresh = true;
            foreach (var t in MySqlTokenizer.Lex(text, pos, line, reading, lexState))
            {
                var abs = t;
                if (!startedCode && open.Count == 0) seams?.Start(t.Offset);
                if (lexState.Lines.Holds(t.Offset)) seams?.Client(t.Offset);
                // Only the lexer knows whether "/*!" and "*/" are marks here.
                if (lexState.InExecutable > open.Count)
                {
                    open.Add((t.Offset, MySqlTokenizer.RunsOnSomeOnly(text, t.Offset, reading.TiDb)));
                    if (open[^1].SomeOnly) gate = Math.Min(gate, t.Offset);
                }
                else if (lexState.InExecutable < open.Count)
                {
                    foreach (var m in open) (closed ??= []).Add((m.Mark, t.Offset, t.Offset + t.Length, m.SomeOnly));
                    open.Clear();
                    gate = int.MaxValue;
                }
                if (!t.IsTrivia && !startedCode)
                {
                    startedCode = true;
                    if (client && t.Is("DELIMITER") && LineStartsAt(text, abs.Offset)) { command = (abs.Offset, t.Length); break; }
                    if (client && t is { Length: 1, Text: "\\" } && abs.Offset + 1 < text.Length && text[abs.Offset + 1] == 'd') { command = (abs.Offset, 2); break; }
                }
                // The delimiter may end a word ("END$$") or sit inside an operator run; never inside a string or identifier.
                // It may also run on past the token: mysqldump's ";;" is two ';' tokens.
                var at = t.IsTrivia || t.Kind is MySqlTokenKind.String or MySqlTokenKind.QuotedIdent ? -1 : DelimiterAt(text, t, delimiter);
                if (at >= 0)
                {
                    lexState.Lines.IsDelimiter(abs.Offset);
                    if (at > 0) taken.Add(abs with { Length = at, Text = t.Text[..at] });
                    end = abs.Offset + at;
                    if (delimiter != ";") seams?.Client(abs.Offset + at);
                    break;
                }
                taken.Add(abs);
            }
            if (command is { } c)
            {
                // A client command: change the delimiter, never send it to the server.
                var nl = text.IndexOf('\n', c.At);
                delimiter = ClientLines.DelimiterOf(text.AsSpan((c.At + c.Length)..(nl < 0 ? text.Length : nl))) ?? delimiter;
                seams?.Client(c.At);
                pos = nl < 0 ? text.Length : nl + 1;
                continue;
            }
            if (open.Count == 0) seams?.End(taken);
            if (!startedCode) break; // only trivia left
            var code = taken.Where(t => !t.IsTrivia).ToList();
            if (code.Count > 0)
            {
                int first = code[0].Offset, last = code[^1].Offset, from = first, to = last + code[^1].Length;
                var inner = open.Count - 1; // the innermost that begins before the last code
                while (inner >= 0 && open[inner].Mark > last) inner--;
                var cuts = inner >= 0 && (open[inner].Mark > first || gate < last);
                foreach (var m in closed ?? [])
                {
                    if (m.Mark < pos) { cuts |= m.Close > first && (m.SomeOnly || m.Close < last); continue; } // an earlier statement opened it
                    if (m.Mark < first && m.Close > first) from = Math.Min(from, m.Mark);
                    if (m.Mark < last && m.Close > last) to = Math.Max(to, m.End);
                }
                result.Add(new Statement(taken, from, to) { Delimiter = delimiter, InComment = inComment, CutsGate = cuts });
            }
            pos = end is { } e ? e + delimiter.Length : text.Length;
        }
        return result;
    }

    /// <summary>Where in the token the delimiter starts (compared with the text, so it may run past the token), or -1.</summary>
    static int DelimiterAt(string text, MySqlToken t, string delimiter)
    {
        if (delimiter.Length < 2) return delimiter.Length == 0 ? -1 : t.Text.IndexOf(delimiter[0]);
        for (var k = 0; k < t.Length; k++)
            if (string.CompareOrdinal(text, t.Offset + k, delimiter, 0, delimiter.Length) == 0) return k;
        return -1;
    }

    static bool LineStartsAt(string text, int offset)
    {
        for (var i = offset - 1; i >= 0; i--)
        {
            if (text[i] == '\n') return true;
            if (!SqlChars.IsSpace(text[i])) return false;
        }
        return true;
    }

}
