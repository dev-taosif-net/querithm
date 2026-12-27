namespace Querithm.Intelligence.Oracle;

public enum OracleStatementKind { Sql, PlSql, ClientCommand }

/// <summary>
/// A SQL*Plus command line (D4 S02, O5): never sent to the server. <c>SET SERVEROUTPUT ON|OFF</c> sets
/// <see cref="ServerOutput"/> (the DBMS_OUTPUT toggle D4 S04 applies); every other command carries a <see cref="Refusal"/>.
/// </summary>
public sealed record OracleClientCommand(string Name, string Text, int Line, bool? ServerOutput, string? Refusal);

/// <summary>
/// One statement: its tokens (trivia inside it included), and where the text sent to the driver starts and ends. A plain
/// SQL statement's <c>;</c> and every <c>/</c> terminator line are outside [Start, End); a PL/SQL unit keeps its final
/// <c>END;</c>.
/// </summary>
public sealed record OracleStatement(OracleStatementKind Kind, List<OracleToken> Tokens, int Start, int End, int StartLine, int EndLine, OracleClientCommand? Command = null)
{
    public IEnumerable<OracleToken> Code => Tokens.Where(t => !t.IsTrivia);
}

/// <summary>
/// Statement boundaries as SQL*Plus draws them (D4 S02), on <see cref="OracleTokenizer"/> tokens, so a <c>;</c> or
/// <c>/</c> inside a string, a quoted name or a comment never ends anything:
/// <list type="bullet">
/// <item>Plain SQL ends at <c>;</c> or at a <c>/</c> alone on its line; the terminator is not part of the statement.</item>
/// <item>PL/SQL units — <c>DECLARE</c> / <c>BEGIN</c> / <c>&lt;&lt;label&gt;&gt;</c> blocks, <c>CREATE [OR REPLACE]
/// [EDITIONABLE | NONEDITIONABLE]</c> <c>PROCEDURE</c>, <c>FUNCTION</c>, <c>PACKAGE [BODY]</c>, <c>TRIGGER</c> (compound
/// included), <c>TYPE BODY</c>, <c>LIBRARY</c>, <c>JAVA</c>, and <c>WITH FUNCTION</c> queries — end only at a <c>/</c>
/// line or at the end of the script, and keep their <c>;</c>.</item>
/// <item><c>CREATE TYPE</c> without <c>BODY</c> (an object spec, methods declared, a collection, a forward declaration)
/// holds no PL/SQL scope: it ends at its <c>;</c> like SQL, or at a <c>/</c> line.</item>
/// <item>A SQL*Plus command (first word of a line before any statement text: <c>SET</c> but not <c>SET TRANSACTION</c> /
/// <c>ROLE</c> / <c>CONSTRAINT[S]</c>, <c>PROMPT</c>, <c>SPOOL</c>, <c>EXEC</c>, <c>DEFINE</c>, <c>@file</c> …) runs to the
/// end of its line (a trailing <c>-</c> continues it) and becomes an <see cref="OracleClientCommand"/>. What starts on it ends
/// with it: the apostrophe in <c>REM don't</c> begins no string, which would run into the lines below.</item>
/// </list>
/// </summary>
public static class OracleSplitter
{
    /// <summary>SQL*Plus commands, <c>PRO[MPT]</c> in every length from PRO on, as SQL*Plus takes them (the webview's SQLPLUS_WORDS).</summary>
    static readonly HashSet<string> ClientWords = new(new[]
    {
        "ACC[EPT]", "APPEND", "ARCHIVE", "ATTR[IBUTE]", "BRE[AK]", "BTI[TLE]", "CL[EAR]", "COL[UMN]", "COMP[UTE]", "CONN[ECT]", "COPY",
        "DEF[INE]", "DESC[RIBE]", "DISC[ONNECT]", "ED[IT]", "EXEC[UTE]", "EXIT", "QUIT", "GET", "HELP", "HIST[ORY]", "HO[ST]", "INPUT", "LIST",
        "PASSW[ORD]", "PAU[SE]", "PRI[NT]", "PRO[MPT]", "RECOVER", "REM[ARK]", "REPF[OOTER]", "REPH[EADER]", "RUN", "SAV[E]", "SET",
        "SHO[W]", "SHUTDOWN", "SPO[OL]", "STA[RT]", "STARTUP", "STORE", "TIMI[NG]", "TTI[TLE]", "UNDEF[INE]", "VAR[IABLE]", "WHENEVER", "XQUERY",
    }.SelectMany(EveryLength), StringComparer.OrdinalIgnoreCase);

    static IEnumerable<string> EveryLength(string command)
    {
        var least = command.IndexOf('[');
        if (least < 0) return [command];
        var full = command.Remove(least, 1).TrimEnd(']');
        return Enumerable.Range(least, full.Length - least + 1).Select(n => full[..n]);
    }

    /// <summary><c>SET x</c> forms that are SQL, not SQL*Plus.</summary>
    static readonly HashSet<string> SqlSetWords = new(StringComparer.OrdinalIgnoreCase) { "TRANSACTION", "ROLE", "CONSTRAINT", "CONSTRAINTS" };

    static readonly HashSet<string> PlSqlUnits = new(StringComparer.OrdinalIgnoreCase) { "PROCEDURE", "FUNCTION", "PACKAGE", "TRIGGER", "LIBRARY", "JAVA" };

    public static List<OracleStatement> Split(string text) => Read(text).Statements;

    /// <summary>
    /// A script's tokens and statements. The tokens are <see cref="OracleTokenizer.Tokenize"/>'s, but for a string, quoted name
    /// or comment that starts on a client command's line: it ends with the command. Whether a line is one is known from the
    /// statements before it, so both are read in one pass.
    /// </summary>
    public static (List<OracleToken> Tokens, List<OracleStatement> Statements) Read(string text)
    {
        var script = new Script(text ??= "");
        return (script.Tokens, Split(text, script));
    }

    /// <summary>The tokens of a script, lexed as far as they are asked for.</summary>
    sealed class Script
    {
        readonly string _text;
        readonly OracleTokenizer.Limit _limit = new();
        IEnumerator<OracleToken> _next;

        public Script(string text)
        {
            _text = text;
            Tokens = new List<OracleToken>(Math.Max(16, text.Length / 5));
            _next = OracleTokenizer.Lex(text, 0, 1, _limit).GetEnumerator();
        }

        public List<OracleToken> Tokens { get; }

        /// <summary>There is a token <paramref name="i"/>: it and those before it are in <see cref="Tokens"/>.</summary>
        public bool Has(int i)
        {
            while (Tokens.Count <= i)
            {
                if (!_next.MoveNext()) return false;
                Tokens.Add(_next.Current);
            }
            return true;
        }

        /// <summary>What starts before <paramref name="end"/> and is not lexed yet ends there. Before its line's '\r\n', not between the two.</summary>
        public void EndAt(int end) => _limit.At = end > 0 && end < _text.Length && _text[end - 1] == '\r' ? end - 1 : end;

        /// <summary>Reads on without a limit, from token <paramref name="i"/> again when it is given.</summary>
        public void Unlimited(int i = -1)
        {
            _limit.At = 0;
            if (i < 0) return;
            _next = OracleTokenizer.Lex(_text, Tokens[i].Offset, Tokens[i].Line, _limit).GetEnumerator();
            Tokens.RemoveRange(i, Tokens.Count - i);
        }
    }

    static List<OracleStatement> Split(string text, Script script)
    {
        var tokens = script.Tokens;
        var result = new List<OracleStatement>();
        var current = new List<OracleToken>();
        var code = new List<OracleToken>();
        bool? plsql = null;

        void Close()
        {
            if (code.Count > 0)
            {
                var kind = (plsql ??= IsPlSql(code)) ? OracleStatementKind.PlSql : OracleStatementKind.Sql;
                // Trailing trivia is not part of the statement.
                var last = current.FindLastIndex(t => !t.IsTrivia);
                var kept = current.GetRange(0, last + 1);
                result.Add(new OracleStatement(kind, kept, code[0].Offset, code[^1].End, code[0].Line, code[^1].Line + LinesIn(code[^1].Text)));
            }
            current = [];
            code = [];
            plsql = null;
        }

        for (var i = 0; script.Has(i); i++)
        {
            Querithm.Intelligence.PgSql.Tier2Cancellation.Check(i);
            var t = tokens[i];
            if (t.IsP("/") && AloneOnLine(text, t))
            {
                Close();
                continue;
            }
            if (code.Count == 0)
            {
                if (t.IsTrivia) continue;
                if (StartsLine(text, t.Offset) && IsClientStart(text, script, i, out var end))
                {
                    var (command, next) = ClientCommand(text, script, i, end);
                    result.Add(command);
                    i = next - 1;
                    continue;
                }
            }
            current.Add(t);
            if (t.IsTrivia) continue;
            if (t.IsP(";"))
            {
                plsql ??= IsPlSql(code);
                if (!plsql.Value) { current.RemoveAt(current.Count - 1); Close(); continue; }
            }
            code.Add(t);
        }
        Close();
        return result;
    }

    /// <summary>The unit kind from its first words: anonymous blocks, stored PL/SQL, <c>TYPE BODY</c>, <c>WITH FUNCTION</c>.</summary>
    public static bool IsPlSql(IReadOnlyList<OracleToken> code)
    {
        if (code.Count == 0) return false;
        if (code[0].Is("DECLARE") || code[0].Is("BEGIN") || code[0].IsP("<<")) return true;
        // WITH FUNCTION / PROCEDURE f … opens a query with PL/SQL declarations, also after DML with the WITH_PLSQL hint
        // (INSERT /*+ WITH_PLSQL */ INTO t WITH FUNCTION …; fourth round, M14). `WITH function AS (…)` and `WITH function (a) AS (…)`
        // are CTEs named function.
        for (var k = 0; k + 2 < code.Count; k++)
            if (code[k].Is("WITH") && (code[k + 1].Is("FUNCTION") || code[k + 1].Is("PROCEDURE"))
                && code[k + 2].Kind is (OracleTokenKind.Word or OracleTokenKind.QuotedIdent) && !code[k + 2].Is("AS")) return true;
        if (code[0].Is("WITH")) return false;
        if (!code[0].Is("CREATE")) return false;
        var i = 1;
        if (i + 1 < code.Count && code[i].Is("OR") && code[i + 1].Is("REPLACE")) i += 2;
        while (i < code.Count && (code[i].Is("EDITIONABLE") || code[i].Is("NONEDITIONABLE") || code[i].Is("EDITIONING")
            || code[i].Is("FORCE") || code[i].Is("NOFORCE") || code[i].Is("SHARING") || code[i].Is("AND") || code[i].Is("RESOLVE")
            || code[i].Is("COMPILE") || code[i].Is("NO") || code[i].Is("OR")))
            i++;
        if (i >= code.Count) return false;
        if (code[i].Is("TYPE")) return i + 1 < code.Count && code[i + 1].Is("BODY");
        return PlSqlUnits.Contains(code[i].Text);
    }

    /// <summary>Whether token <paramref name="i"/>, the last one lexed, starts a client command. If so, what starts before its end ends there.</summary>
    static bool IsClientStart(string text, Script script, int i, out int end)
    {
        end = 0;
        var t = script.Tokens[i];
        if (!(t.Kind == OracleTokenKind.Operator && t.Text[0] is '@' or '!' || t.Kind == OracleTokenKind.Word && ClientWords.Contains(t.Text))) return false;
        end = CommandEnd(text, t.Offset);
        script.EndAt(end);
        if (!t.Is("SET")) return true;
        // SET TRANSACTION and its like are SQL: the word may stand on a later line, or behind comments.
        for (var k = i + 1; script.Has(k); k++)
        {
            var next = script.Tokens[k];
            if (next.Offset < end && next.Text.StartsWith("/*", StringComparison.Ordinal) && !(next.Length > 3 && next.Text.EndsWith("*/", StringComparison.Ordinal)))
            {
                // SQL*Plus has no command with a comment over several lines.
                script.Unlimited(k);
                return false;
            }
            if (next.IsTrivia) continue;
            if (next.Kind != OracleTokenKind.Word || !SqlSetWords.Contains(next.Text)) return true;
            script.Unlimited();
            return false;
        }
        return true;
    }

    /// <summary>The end of the line of <paramref name="start"/>, or of the last line that a trailing <c>-</c> adds to it.</summary>
    static int CommandEnd(string text, int start)
    {
        while (true)
        {
            var nl = text.IndexOf('\n', start);
            if (nl < 0) return text.Length;
            // This line only (code audit 2026-11-25, L7): from the command's start, a blank line after a continued one still
            // "ended in -" and took the next line (a SQL statement) into the command, and each line re-copied every line
            // before it. Compared in place, without copying.
            var last = nl - 1;
            while (last >= start && PgSql.SqlChars.IsSpace(text[last])) last--;
            // A trailing "--" starts a comment, not a continuation (fourth round, M15: SET SERVEROUTPUT ON -- took the next
            // line's SQL into the command, where it never ran).
            if (!(last >= start && text[last] == '-' && !(last - 1 >= start && text[last - 1] == '-'))) return nl;
            start = nl + 1;
        }
    }

    /// <summary>The command from token <paramref name="i"/> to <paramref name="end"/>.</summary>
    static (OracleStatement Command, int Next) ClientCommand(string text, Script script, int i, int end)
    {
        var tokens = script.Tokens;
        var start = tokens[i].Offset;
        var k = i;
        var own = new List<OracleToken>();
        while (script.Has(k) && tokens[k].Offset < end) { own.Add(tokens[k]); k++; }
        var raw = text[start..end].TrimEnd();
        if (raw.EndsWith(';')) raw = raw[..^1].TrimEnd();
        var words = own.Where(t => !t.IsTrivia && !t.IsP(";")).ToList();
        var line = tokens[i].Line;
        var name = words[0].Kind == OracleTokenKind.Word ? words[0].Text.ToUpperInvariant() : words[0].Text[..1] is "@" ? "@" : words[0].Text[..1];
        bool? serverOutput = null;
        string? refusal = null;
        if (words[0].Is("SET") && words.Count >= 3 && words[1].Kind == OracleTokenKind.Word && IsServerOutput(words[1].Text)
            && (words[2].Is("ON") || words[2].Is("OFF")))
            serverOutput = words[2].Is("ON");
        else
            refusal = Refusal(name, line);
        var cmd = new OracleClientCommand(name, raw, line, serverOutput, refusal);
        var endLine = line + LinesIn(text[start..end].TrimEnd());
        return (new OracleStatement(OracleStatementKind.ClientCommand, own, start, start + raw.Length, line, endLine, cmd), k);
    }

    /// <summary>SERVEROUTPUT and its SQL*Plus abbreviations down to SERVEROUT.</summary>
    static bool IsServerOutput(string word) =>
        word.Length is >= 9 and <= 12 && "SERVEROUTPUT".StartsWith(word, StringComparison.OrdinalIgnoreCase);

    static string Refusal(string name, int line) => name switch
    {
        "EXEC" or "EXECUTE" => $"EXEC on line {line} is a SQL*Plus command, which Querithm does not run. Write the call as a block instead: BEGIN proc(…); END;",
        "@" => $"\"@file\" on line {line} runs a SQL*Plus script file, which Querithm does not do. Open the file and run its text instead.",
        "CONNECT" or "CONN" or "DISCONNECT" or "DISC" => $"{name} on line {line} is a SQL*Plus command, which Querithm does not run. Use a connection profile to sign in as another user.",
        "DESCRIBE" or "DESC" => $"{name} on line {line} is a SQL*Plus command, which Querithm does not run. The Explorer shows an object's columns.",
        _ => $"{name} on line {line} is a SQL*Plus command, which Querithm does not run. Only SET SERVEROUTPUT ON / OFF is understood; remove the line and run the script again.",
    };

    /// <summary>A <c>/</c> with only spaces and tabs between it and both ends of its line.</summary>
    static bool AloneOnLine(string text, OracleToken t) => StartsLine(text, t.Offset) && EndsLine(text, t.End);

    static bool StartsLine(string text, int offset)
    {
        for (var i = offset - 1; i >= 0; i--)
        {
            if (text[i] == '\n') return true;
            if (text[i] is not (' ' or '\t' or '\r')) return false;
        }
        return true;
    }

    static bool EndsLine(string text, int offset)
    {
        for (var i = offset; i < text.Length; i++)
        {
            if (text[i] == '\n') return true;
            if (text[i] is not (' ' or '\t' or '\r')) return false;
        }
        return true;
    }

    static int LinesIn(string s)
    {
        var n = 0;
        foreach (var c in s) if (c == '\n') n++;
        return n;
    }
}
