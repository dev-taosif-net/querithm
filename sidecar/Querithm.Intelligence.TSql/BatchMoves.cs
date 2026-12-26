using System.Collections.Frozen;
using Querithm.Contract.Providers;
using Querithm.Intelligence.TSql.Completion;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// Which table names the statements of a batch may take from a table or give to another one (<see cref="IDbProvider.MovesTables"/>),
/// from the tokens: DROP, CREATE, SELECT … INTO, ALTER SCHEMA … TRANSFER, and a procedure or a text that is run (EXEC), which may
/// do any of them (sp_rename does). A verdict decided again after the run finds the result's table by its name. What the words say of
/// transactions is taken as it stands, in a branch or a CATCH too: a ROLLBACK may have run. Only one that surely did ends what came before it.
/// </summary>
public static class BatchMoves
{
    static readonly System.Buffers.SearchValues<string> Words = System.Buffers.SearchValues.Create(
        ["CREATE", "INTO", "DROP", "TRAN", "EXEC", "COMMIT", "ROLLBACK", "GOTO", "IMPLICIT_", "ANSI_DEFAULTS", "NOEXEC", "PARSEONLY", "FMTONLY", "SHOWPLAN_"], StringComparison.OrdinalIgnoreCase);

    /// <summary>What a batch that is not read may do, by the words in it (each begins with one of <see cref="Words"/>).</summary>
    static readonly FrozenDictionary<string, What>.AlternateLookup<ReadOnlySpan<char>> Told = new Dictionary<string, What>
    {
        ["CREATE"] = What.Any, ["INTO"] = What.Any, ["DROP"] = What.Any, ["EXEC"] = What.Any, ["EXECUTE"] = What.Any, ["TRANSFER"] = What.Any, ["GOTO"] = What.Any,
        ["ROLLBACK"] = What.Rollback, ["COMMIT"] = What.Commit, ["TRAN"] = What.Begin, ["TRANSACTION"] = What.Begin, ["IMPLICIT_TRANSACTIONS"] = What.Implicit, ["ANSI_DEFAULTS"] = What.Implicit,
        ["NOEXEC"] = What.Skips, ["PARSEONLY"] = What.Skips, ["FMTONLY"] = What.Skips, ["SHOWPLAN_ALL"] = What.Skips, ["SHOWPLAN_TEXT"] = What.Skips, ["SHOWPLAN_XML"] = What.Skips,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Reserved words that begin or end a statement: behind ROLLBACK none of them is the name of a savepoint.</summary>
    static readonly FrozenSet<string> Reserved = FrozenSet.Create(
        "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "DECLARE", "SET", "EXEC", "EXECUTE", "IF", "WHILE", "BEGIN", "END", "RETURN", "PRINT", "CREATE", "ALTER", "DROP", "TRUNCATE", "COMMIT", "ROLLBACK", "RAISERROR", "USE");

    /// <summary>
    /// The words a statement may begin with. Any other first word is the name of a procedure or of its schema, also one that is a keyword
    /// for what it means elsewhere (SOURCE, TYPE, FIRST). None of these ever is, reserved or not (measured: the server refuses <c>receive 1</c> and <c>move.p 1</c>).
    /// </summary>
    static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> Openers = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "WITH", "DECLARE", "SET", "EXEC", "EXECUTE", "IF", "WHILE", "BEGIN", "END", "RETURN", "PRINT", "CREATE", "ALTER", "DROP", "TRUNCATE",
        "OPEN", "FETCH", "CLOSE", "DEALLOCATE", "THROW", "RAISERROR", "USE", "BREAK", "CONTINUE", "GOTO", "WAITFOR", "GRANT", "REVOKE", "DENY", "COMMIT", "ROLLBACK", "SAVE", "DBCC", "BACKUP",
        "RESTORE", "CHECKPOINT", "KILL", "BULK", "REVERT", "ENABLE", "DISABLE", "ADD", "RECEIVE", "SEND", "GET", "MOVE", "RECONFIGURE").GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>A longer batch is not read (a script of INSERTs, mostly): it may do anything its words say.</summary>
    const int MaxText = 500_000;

    /// <summary>Ended: a ROLLBACK of all that is open, which no branch, jump or savepoint makes uncertain.</summary>
    enum What { Name, Any, Goto, Rollback, Ended, Begin, Commit, Implicit, Explicit, Skips }
    readonly record struct Move(int At, What What, string? Schema = null, string Name = "");

    /// <summary>The moves of one batch in its order: read once, however many results ask for what stands behind them. The text itself is not kept.</summary>
    sealed record Reading(WeakReference<string> Batch, List<Move> Moves);
    static volatile Reading? _last;

    /// <param name="after">Only what stands behind this offset counts; -1 for the whole batch.</param>
    public static TableMoves Read(string batch, int after)
    {
        if (_last is not { } last || !last.Batch.TryGetTarget(out var read) || !ReferenceEquals(read, batch)) _last = last = new Reading(new(batch), MovesOf(batch));
        List<(string? Schema, string Name)> before = [], names = [];
        bool anyBefore = false, any = false, undone = false, begins = false, commits = false, opens = false, closes = false, skips = false;
        var ended = -1;
        foreach (var m in last.Moves)
        {
            var late = m.At >= after;
            switch (m.What)
            {
                case What.Name: (late ? names : before).Add((m.Schema, m.Name)); break;
                case What.Any: if (late) any = true; else anyBefore = true; break;
                // Back to what stands before the result: it may run again after it.
                case What.Goto: any |= late && after >= 0; break;
                case What.Rollback: undone |= late; break;
                case What.Ended: (undone, ended) = (undone || late, m.At); break;
                case What.Commit: commits |= late; break;
                case What.Implicit: (begins, opens, closes) = (begins || late, opens || late, closes && !late); break;
                case What.Explicit: closes |= late; break;
                case What.Skips: skips |= late; break;
                default: (begins, commits) = (begins || late, commits && !late); break;
            }
        }
        if (!any && names.Count == 0 && !undone && !begins && !commits && !closes && !skips) return TableMoves.None;
        return new TableMoves(names, any, undone, Begins: begins, Commits: commits, Implicit: opens, Skips: skips)
        {
            Explicit = closes,
            Before = undone && (anyBefore || before.Count > 0) ? new TableMoves(before, anyBefore) : null,
            Since = after < 0 && ended >= 0 && !skips ? Read(batch, ended + 1) : null,
        };
    }

    /// <summary>The batch may begin with a procedure's name alone (dbo.p 1), which only its first statement may be.</summary>
    /// <param name="first">The batch's first token, where the answer is not for want of one (a batch too long to be read).</param>
    internal static bool Calls(string batch, out Tok first)
    {
        static (Tok First, Tok Next) FirstOf(string text)
        {
            var tokens = SqlLexer.Lex(text).Tokens;
            var i = tokens.FindIndex(t => t.Kind != TK.Punct || text[t.Start] != ';');
            return i < 0 ? default : (tokens[i], i + 1 < tokens.Count ? tokens[i + 1] : default);
        }
        (first, var next) = FirstOf(batch.Length > 4_096 ? batch[..4_096] : batch);
        if (batch.Length > 4_096 && (first.Length == 0 || first.End == 4_096)) // behind a long comment, or cut
        {
            if (batch.Length > MaxText) return true;
            (first, next) = FirstOf(batch);
        }
        if (next.IsPunct(batch, ':')) return false; // a label, behind which no name alone is a call (measured)
        return first.Length > 0 && (first.Kind == TK.Quoted || first.Kind == TK.Word && !Openers.Contains(batch.AsSpan(first.Start, first.Length))
            || first.Kind == TK.Punct && batch[first.Start] == '.'); // ..p 1: the current database and the default schema
    }

    /// <summary>
    /// Whether an INTO makes a table: a SELECT's does. The table of an INSERT, a MERGE or an OUTPUT clause is there already. Each pair of
    /// parentheses is asked for itself, since a subquery's SELECT has no INTO: <c>SET a = (SELECT 1) OUTPUT inserted.id INTO log</c>.
    /// </summary>
    internal struct IntoReader(string batch, List<Tok> tokens)
    {
        readonly Stack<bool> _around = new();
        public bool MakesATable { get; private set; }

        /// <summary>Told every token in order.</summary>
        public void Read(int i)
        {
            var t = tokens[i];
            if (t.IsPunct(batch, '('))
            {
                _around.Push(MakesATable);
                MakesATable = false;
            }
            else if (t.IsPunct(batch, ')')) MakesATable = _around.TryPop(out var before) && before;
            else if (t.Kw == "SELECT") MakesATable = true;
            // Not the join hint or the function {fn INSERT(…)}.
            else if (t.Kw is "INSERT" or "UPDATE" or "DELETE" or "MERGE") MakesATable &= Is(i + 1, "JOIN") || Is(i - 1, "FN") && i > 1 && batch[tokens[i - 2].Start] == '{';
        }

        readonly bool Is(int i, string word) => i >= 0 && i < tokens.Count && tokens[i].Kind == TK.Word && batch.AsSpan(tokens[i].Start, tokens[i].Length).Equals(word, StringComparison.OrdinalIgnoreCase);
    }

    static List<Move> MovesOf(string batch)
    {
        List<Move> moves = [];
        var runs = Calls(batch, out var first);
        if (runs) moves.Add(new(0, What.Any));
        if (!batch.AsSpan().ContainsAny(Words)) return moves;
        if (batch.Length > MaxText) return Unread();
        var tokens = SqlLexer.Lex(batch).Tokens;
        bool Is(int i, string word) => i >= 0 && i < tokens.Count && tokens[i].Kind == TK.Word && batch.AsSpan(tokens[i].Start, tokens[i].Length).Equals(word, StringComparison.OrdinalIgnoreCase);
        bool Dot(int i) => i < tokens.Count && tokens[i].Kind == TK.Punct && batch[tokens[i].Start] == '.';
        bool Routine(int i) => Is(i, "PROCEDURE") || Is(i, "PROC") || Is(i, "FUNCTION") || Is(i, "TRIGGER");
        // SET a, b ON, or not to be told. OFF of what makes the server pass over statements changes nothing the connection was told before: it may be passed over.
        bool On(int i)
        {
            var on = i + 1;
            while (on - i < 32 && on < tokens.Count && batch[tokens[on].Start] != ';' && !Is(on, "ON") && !Is(on, "OFF")) on++;
            return !Is(on, "OFF");
        }
        var into = new IntoReader(batch, tokens);
        var branches = false; // a statement so far may have kept a later one from running
        for (var i = 0; i < tokens.Count; i++)
        {
            into.Read(i);
            if (tokens[i].Kind == TK.Quoted && !Closed(tokens[i])) return Unread();
            if (tokens[i].Kind != TK.Word) continue;
            var at = tokens[i].Start;
            switch (tokens[i].Kw)
            {
                case null:
                    if (Is(i, "IMPLICIT_TRANSACTIONS") || Is(i, "ANSI_DEFAULTS"))
                    {
                        if (On(i)) moves.Add(new(at, What.Implicit));
                        else if (!branches) moves.Add(new(at, What.Explicit));
                    }
                    // PARSEONLY acts while the batch is parsed, on what stands before it too (TSqlBatchEffect).
                    else if ((Is(i, "NOEXEC") || Is(i, "PARSEONLY") || Is(i, "FMTONLY") || Is(i, "SHOWPLAN_ALL") || Is(i, "SHOWPLAN_TEXT") || Is(i, "SHOWPLAN_XML")) && On(i)) moves.Add(new(at, What.Skips));
                    break;
                case "WHILE" or "TRY" or "RETURN": branches = true; break;
                case "IF": branches |= !(Is(i + 1, "EXISTS") && i + 2 < tokens.Count && batch[tokens[i + 2].Start] != '('); break; // DROP … IF EXISTS name
                case "GOTO": moves.Add(new(at, What.Goto)); branches = true; break;
                case "CREATE":
                    var kind = Is(i + 1, "OR") && Is(i + 2, "ALTER") ? i + 3 : i + 1;
                    // The rest of the batch is its body, which does not run now. (Behind anything else it is no routine: GRANT CREATE PROCEDURE.)
                    if (at == first.Start && Routine(kind)) return moves;
                    if (Is(kind, "TABLE") || Is(kind, "VIEW") || Is(kind, "SYNONYM")) Name(kind + 1, at);
                    break;
                case "ALTER":
                    if (at == first.Start && Routine(i + 1)) return moves; // nor does a body that is altered
                    if (Is(i + 1, "SCHEMA")) moves.Add(new(at, What.Any)); // … TRANSFER [OBJECT::]name
                    break;
                case "INTO": if (into.MakesATable) Name(i + 1, at); break;
                case "DROP" when Is(i + 1, "TABLE") || Is(i + 1, "VIEW") || Is(i + 1, "SYNONYM"):
                    var name = Is(i + 2, "IF") ? i + 4 : i + 2;
                    while (Name(name, at) is { } next && next < tokens.Count && batch[tokens[next].Start] == ',') name = next + 1;
                    break;
                case "EXEC" or "EXECUTE": if (!Is(i + 1, "AS") && !Is(i - 1, "GRANT") && !Is(i - 1, "DENY") && !Is(i - 1, "REVOKE")) moves.Add(new(at, What.Any)); break;
                case "ROLLBACK":
                    // Before a name it may only go back to a savepoint.
                    var after = Is(i + 1, "TRAN") || Is(i + 1, "TRANSACTION") || Is(i + 1, "WORK") ? i + 2 : i + 1;
                    var all = after >= tokens.Count || batch[tokens[after].Start] == ';' || tokens[after].Kw is { } word && Reserved.Contains(word);
                    moves.Add(new(at, all && !branches ? What.Ended : What.Rollback));
                    break;
                case "COMMIT": moves.Add(new(at, What.Commit)); break;
                case "TRAN" or "TRANSACTION": if (Is(i - 1, "BEGIN") || Is(i - 1, "DISTRIBUTED")) moves.Add(new(at, What.Begin)); break;
            }
        }
        return moves;

        // Nothing is known but which whole words the batch has, in a text or a comment too: it is too long, or the lexer lost its way in it.
        List<Move> Unread()
        {
            var said = new HashSet<What>();
            if (runs) said.Add(What.Any);
            for (int found, at = 0; (found = batch.AsSpan(at).IndexOfAny(Words)) >= 0;)
            {
                var start = at + found;
                for (at = start; at < batch.Length && SqlLexer.IsWordChar(batch[at]);) at++;
                // Within a word, unless that begins as a number, and the lexer ends the number there: 1DROP is two tokens, and so is 1_DROP.
                var word = start;
                while (word > 0 && SqlLexer.IsWordChar(batch[word - 1])) word--;
                if (word < start && batch[word] == '$') word++;
                // An exponent may stand behind the number's point: 1.e5DROP, 1.eCOMMIT. (a1.eCOMMIT is a column.)
                if (word < start && batch[word] is 'e' or 'E' && word > 1 && batch[word - 1] == '.' && char.IsDigit(batch[word - 2]))
                {
                    while (word > 0 && (char.IsDigit(batch[word - 1]) || batch[word - 1] == '.')) word--;
                    if (word > 0 && SqlLexer.IsWordChar(batch[word - 1]) && (batch[word - 1] != '$' || word > 1 && SqlLexer.IsWordChar(batch[word - 2]))) continue;
                }
                if (word < start && (!(char.IsDigit(batch[word]) || batch[word] == '.') || word + SqlLexer.Lex(batch[word..at]).Tokens[^1].Start != start)) continue;
                if (Told.TryGetValue(batch.AsSpan(start, at - start), out var what)) said.Add(what);
            }
            if (!batch.Contains("BEGIN", StringComparison.OrdinalIgnoreCase)) said.Remove(What.Begin);
            List<Move> all = [.. said.Order().Select(what => new Move(int.MaxValue, what))]; // a COMMIT counts for the last
            if (said.Contains(What.Any)) all.Add(new(0, What.Any));
            return all;
        }

        // A name in brackets may go on over the line's end, and so does a text in "…" under QUOTED_IDENTIFIER OFF: the lexer ends both there.
        bool Closed(Tok t)
        {
            var rest = batch.AsSpan(t.Start + 1, t.Length - 1);
            return (rest.Length - rest.TrimEnd(batch[t.Start] == '[' ? ']' : '"').Length) % 2 == 1;
        }

        // The name at token i (temporary tables and variables left out) and the token behind it.
        int? Name(int i, int at)
        {
            if (i >= tokens.Count || tokens[i].Kind is not (TK.Word or TK.Quoted)) return null;
            var (schema, name) = ((string?)null, Unquoted(tokens[i++]));
            while (Dot(i) && i + 1 < tokens.Count)
            {
                // db..t names no schema.
                if (Dot(i + 1)) { (name, i) = ("", i + 1); continue; }
                (schema, name, i) = (name.Length == 0 ? null : name, Unquoted(tokens[i + 1]), i + 2);
            }
            if (!name.StartsWith('#')) moves.Add(new(at, What.Name, schema, name));
            return i;
        }

        string Unquoted(Tok t)
        {
            var text = batch.AsSpan(t.Start, t.Length);
            if (t.Kind != TK.Quoted || text.Length < 2) return text.ToString();
            return text[0] == '[' ? text[1..^1].ToString().Replace("]]", "]") : text[1..^1].ToString().Replace("\"\"", "\"");
        }
    }
}
