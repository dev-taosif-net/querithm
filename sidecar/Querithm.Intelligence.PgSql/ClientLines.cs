namespace Querithm.Intelligence.PgSql;

/// <summary>Whose lines a script may hold beside its SQL: none, psql's, mysql's, or the SQLite and DuckDB shells'. (SQL*Plus's: <c>OracleSplitter</c>.)</summary>
public enum ClientSyntax { None, Psql, MySql, Dot }

/// <summary>
/// The lines of a script that a command-line client keeps for itself: <c>\echo don't</c> (psql), <c>\! echo don't</c> and
/// <c>source it's.sql</c> (mysql), <c>.print don't</c> (the SQLite and DuckDB shells). An apostrophe there begins no string,
/// so a string, quoted name or block comment that starts on such a line ends with it: read on, it ended at the next apostrophe,
/// which may stand in a comment, and the comment's words came out as code (and code as a string). The line's words stay
/// ordinary tokens. mysql's <c>DELIMITER //</c> (and <c>\d //</c>) says what ends a statement below it, and so where the next such line may begin.
/// <para>
/// This hides nothing that runs. The server is sent such a line as it is and refuses the text it stands in (<c>\</c> begins no
/// token there, and no statement starts with <c>.</c> or one of mysql's words), so nothing behind it in that text runs, and the
/// run stops at the refused statement (<c>StopOnBatchError</c>).
/// </para>
/// The webview reads the lines the same way (<c>src/editor/completion/clientLines.ts</c>), held to it by one fixture both suites
/// read. Tokens only: a tokenizer passes each one on and asks where the next may end.
/// </summary>
/// <param name="delimiter">What ends a statement where the text begins: <c>;</c>, unless it is a part of a script below mysql's <c>DELIMITER //</c>.
/// Null: the caller cuts the statements and sets <see cref="Fresh"/> at each one's start (<c>MySqlSplitter</c>). A second delimiter kept here
/// could differ from the caller's, and a line inside a statement that the server runs would count as the client's.</param>
public sealed class ClientLines(ClientSyntax syntax, string? delimiter = ";")
{
    /// <summary>
    /// mysql's commands that take free text and are known without a <c>\</c>: the first word where a statement may start. Without HELP
    /// and USE, which the server takes too: cut at the line's end, <c>help 'x⏎'; delete from t;</c> would hide a DELETE that runs.
    /// </summary>
    static readonly HashSet<string> MySqlWords = new(StringComparer.OrdinalIgnoreCase) { "SYSTEM", "SOURCE", "PROMPT", "PAGER", "TEE" };

    const string Delimiter = "DELIMITER";

    /// <summary>What ends a statement: <c>;</c>, or what mysql's last <c>DELIMITER</c> or <c>\d</c> line says.</summary>
    string? _delimiter = delimiter;

    /// <summary>The end of the client's line read last.</summary>
    int _end = -1;

    /// <summary>Where the token read last outside such a line starts: the one that began the line, if any did.</summary>
    int _start = -1;

    /// <summary>The line break found last, for the commands before it: a text on one line may hold thousands.</summary>
    int _break = -1;

    /// <summary>A statement may start here.</summary>
    public bool Fresh { get; set; } = true;

    /// <summary>The offset stands on a client's line.</summary>
    public bool Holds(int offset) => offset < _end;

    /// <summary>Where a string, quoted name or comment that starts at <paramref name="offset"/> ends at the latest.</summary>
    public int Limit(string s, int offset) => offset < _end ? _end : s.Length;

    /// <summary>The token is one of mysql's words where it makes the line the client's, unless a <c>:</c> follows (a label), which the caller looks for.</summary>
    public bool IsWord(string s, int start, int end) =>
        syntax == ClientSyntax.MySql && Fresh && start >= _end && end - start is >= 3 and <= 6 && MySqlWords.Contains(s[start..end]) && StartsLine(s, start);

    /// <summary>The line at <paramref name="offset"/> is read as a client's, whatever starts it.</summary>
    public void Take(string s, int offset) => _end = LineEnd(s, offset);

    /// <summary>Takes the next token that is neither blank nor comment.</summary>
    /// <param name="word">It is a word that <see cref="IsWord"/> found, and no label.</param>
    public void Pass(string s, int start, int end, bool word = false)
    {
        var single = end == start + 1;
        if (start < _end)
        {
            // psql: the arguments end at a \\, and SQL goes on behind it.
            if (syntax == ClientSyntax.Psql && single && s[start] == '\\' && At(s, end) == '\\') _end = end + 1;
            return;
        }
        _start = start;
        if (syntax == ClientSyntax.MySql && Fresh && end - start == Delimiter.Length && StartsLine(s, start)
            && s.AsSpan(start, Delimiter.Length).Equals(Delimiter, StringComparison.OrdinalIgnoreCase))
        {
            _end = LineEnd(s, start);
            ReadDelimiter(s, end);
            return;
        }
        if (word || syntax == ClientSyntax.Dot && Fresh && single && s[start] == '.' && SqlChars.IsAsciiLetter(At(s, end)) && StartsLine(s, start))
        {
            _end = LineEnd(s, start);
            return;
        }
        if (single && s[start] == '\\')
        {
            if (syntax == ClientSyntax.MySql && At(s, end) is 'G' or 'g' or 'c')
            {
                // They end the statement, and SQL may go on behind them.
                _end = end + 1;
                Fresh = true;
                return;
            }
            if (TakesLine(s, start))
            {
                if (_break < start) _break = s.IndexOf('\n', start) is >= 0 and var nl ? nl : s.Length;
                _end = _break > start && _break < s.Length && s[_break - 1] == '\r' ? _break - 1 : _break;
                if (syntax == ClientSyntax.MySql && s[end] == 'd') ReadDelimiter(s, end + 1);
                return;
            }
        }
        // `END$$` is one word with the delimiter `$$`, and mysqldump's `;;` is two tokens.
        Fresh = _delimiter is { } d && (d == ";" ? single && s[start] == ';'
            : s[start] is not ('\'' or '"' or '`') && s.AsSpan(0, end).EndsWith(d, StringComparison.Ordinal));
    }

    /// <summary>The delimiter that the line read last sets, from <paramref name="from"/> on; none stands there: it stays.</summary>
    void ReadDelimiter(string s, int from)
    {
        if (_delimiter != null) _delimiter = DelimiterOf(s.AsSpan(from, Math.Max(0, _end - from))) ?? _delimiter;
    }

    /// <summary>The delimiter that stands behind <c>DELIMITER</c> or <c>\d</c>; null for none, and for one with a <c>\</c>, which mysql refuses.</summary>
    public static string? DelimiterOf(ReadOnlySpan<char> rest)
    {
        var said = rest.Trim();
        return said.Length == 0 || said.Contains('\\') ? null : said.ToString();
    }

    /// <summary>
    /// The caller's delimiter stands in the token that starts at <paramref name="token"/>: a word such as <c>source</c> begins no client's line
    /// then. Left to do so, it cut a string of the statement behind it, and hid what the server runs there.
    /// </summary>
    public void IsDelimiter(int token)
    {
        if (_start == token) _end = -1;
    }

    /// <summary>Whether the command that the <c>\</c> at <paramref name="at"/> starts takes the rest of the line.</summary>
    bool TakesLine(string s, int at)
    {
        var c = At(s, at + 1);
        // mysql: \N is NULL. psql: \; and \: are SQL's, and \\ goes back to it.
        return syntax == ClientSyntax.MySql ? c != 'N' && (SqlChars.IsAsciiLetter(c) || c is '!' or '.' or '#' or '?')
            : syntax == ClientSyntax.Psql && !(c is ';' or ':' or '\\' or '\0' || SqlChars.IsSpace(c)) && !(at > 0 && s[at - 1] == '\\');
    }

    /// <summary>
    /// Whether a client's line may run over <paramref name="offset"/>: a text read from there on its own would not know it.
    /// </summary>
    /// <param name="hasBackslash">Whether a <c>\</c> that is a token of its own (<see cref="IsBackslash"/>) stands from the one offset up to
    /// the other: those in a string or a comment start no command. Asked only where the line has any <c>\</c>.</param>
    public static bool MayRunOver(string s, int offset, ClientSyntax syntax, Func<int, int, bool> hasBackslash)
    {
        if (syntax == ClientSyntax.None || offset == 0) return false;
        for (var k = offset; ; k++)
        {
            if (k >= s.Length || s[k] == '\n') return false; // nothing stands behind it on the line
            if (!SqlChars.IsSpace(s[k])) break;
        }
        var from = s.LastIndexOf('\n', offset - 1) + 1;
        var line = s.AsSpan(from, offset - from);
        if (syntax != ClientSyntax.Dot && line.Contains('\\') && hasBackslash(from, offset)) return true;
        var i = 0;
        while (i < line.Length && line[i] is ' ' or '\t' or '\r') i++;
        if (syntax == ClientSyntax.Dot) return i + 1 < line.Length && line[i] == '.' && SqlChars.IsAsciiLetter(line[i + 1]);
        var end = i;
        while (end < line.Length && SqlChars.IsAsciiLetter(line[end])) end++;
        return syntax == ClientSyntax.MySql && (line[i..end].Equals(Delimiter, StringComparison.OrdinalIgnoreCase)
            || end - i is >= 3 and <= 6 && MySqlWords.Contains(line[i..end].ToString()));
    }

    /// <summary>The token may start a command, whichever client's.</summary>
    public static bool IsBackslash(PgToken t) => t is { Length: 1, Text: "\\" };

    /// <summary>Only spaces, tabs and carriage returns between <paramref name="offset"/> and the start of its line.</summary>
    public static bool StartsLine(string s, int offset)
    {
        for (var i = offset - 1; i >= 0; i--)
        {
            if (s[i] == '\n') return true;
            if (s[i] is not (' ' or '\t' or '\r')) return false;
        }
        return true;
    }

    /// <summary>The end of the line holding <paramref name="offset"/>, before its line break.</summary>
    public static int LineEnd(string s, int offset)
    {
        var nl = s.IndexOf('\n', offset);
        return nl < 0 ? s.Length : nl > offset && s[nl - 1] == '\r' ? nl - 1 : nl;
    }

    static char At(string s, int i) => i < s.Length ? s[i] : '\0';
}
