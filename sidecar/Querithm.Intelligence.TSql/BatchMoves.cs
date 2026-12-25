using Querithm.Contract.Providers;
using Querithm.Intelligence.TSql.Completion;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// Which table names the statements of a batch may take from a table or give to another one (<see cref="IDbProvider.MovesTables"/>),
/// from the tokens: DROP, CREATE, SELECT … INTO, ALTER SCHEMA … TRANSFER, and a procedure or a text that is run (EXEC), which may
/// do any of them (sp_rename does). A verdict decided again after the run finds the result's table by its name. What the words say of
/// transactions is taken as it stands, in a branch or a CATCH too: a ROLLBACK may have run.
/// </summary>
public static class BatchMoves
{
    static readonly System.Buffers.SearchValues<string> Words = System.Buffers.SearchValues.Create(
        ["CREATE", "INTO", "DROP", "TRAN", "EXEC", "COMMIT", "ROLLBACK", "GOTO", "IMPLICIT_", "ANSI_DEFAULTS"], StringComparison.OrdinalIgnoreCase);

    /// <summary>A longer batch is not read (a script of INSERTs, mostly): it may do anything.</summary>
    const int MaxText = 500_000;

    enum What { Name, Any, Goto, Rollback, Commit, Begin, Implicit }
    readonly record struct Move(int At, What What, string? Schema = null, string Name = "");

    /// <summary>The moves of one batch in its order: read once, however many results ask for what stands behind them. The text itself is not kept.</summary>
    sealed record Reading(WeakReference<string> Batch, List<Move> Moves);
    static volatile Reading? _last;

    /// <param name="after">Only what stands behind this offset counts; -1 for the whole batch.</param>
    public static TableMoves Read(string batch, int after)
    {
        if (_last is not { } last || !last.Batch.TryGetTarget(out var read) || !ReferenceEquals(read, batch)) _last = last = new Reading(new(batch), MovesOf(batch));
        List<(string? Schema, string Name)> before = [], names = [];
        bool anyBefore = false, any = false, undone = false, begins = false, commits = false, opens = false;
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
                case What.Commit: commits |= late; break;
                case What.Implicit: (begins, opens) = (begins || late, opens || late); break;
                default: begins |= late; break;
            }
        }
        if (!any && names.Count == 0 && !undone && !begins && !commits) return TableMoves.None;
        return new TableMoves(names, any, undone, Begins: begins, Commits: commits, Implicit: opens) { Before = undone && (anyBefore || before.Count > 0) ? new TableMoves(before, anyBefore) : null };
    }

    static List<Move> MovesOf(string batch)
    {
        List<Move> moves = [];
        // dbo.p 1: a procedure's name alone, which only the first statement of a batch may be.
        var first = SqlLexer.Lex(batch.Length > 4_096 ? batch[..4_096] : batch).Tokens.Find(t => t.Kind != TK.Punct || batch[t.Start] != ';');
        if (first.Length == 0 ? batch.Length > 4_096 : first.Kind == TK.Quoted || first.Kind == TK.Word && first.Kw == null) moves.Add(new(0, What.Any));
        if (!batch.AsSpan().ContainsAny(Words)) return moves;
        if (batch.Length > MaxText)
        {
            void Says(string word, What what) { if (batch.Contains(word, StringComparison.OrdinalIgnoreCase)) moves.Add(new(int.MaxValue, what)); }
            moves.AddRange([new(0, What.Any), new(int.MaxValue, What.Any)]);
            Says("ROLLBACK", What.Rollback);
            Says("COMMIT", What.Commit);
            Says("TRAN", What.Begin);
            Says("IMPLICIT_", What.Implicit);
            Says("ANSI_DEFAULTS", What.Implicit);
            return moves;
        }
        var tokens = SqlLexer.Lex(batch).Tokens;
        bool Is(int i, string word) => i >= 0 && i < tokens.Count && tokens[i].Kind == TK.Word && batch.AsSpan(tokens[i].Start, tokens[i].Length).Equals(word, StringComparison.OrdinalIgnoreCase);
        bool Dot(int i) => i < tokens.Count && tokens[i].Kind == TK.Punct && batch[tokens[i].Start] == '.';
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != TK.Word) continue;
            var at = tokens[i].Start;
            if (Is(i, "CREATE"))
            {
                var kind = Is(i + 1, "OR") && Is(i + 2, "ALTER") ? i + 3 : i + 1;
                // The rest of the batch is its body, which does not run now.
                if (Is(kind, "PROCEDURE") || Is(kind, "PROC") || Is(kind, "FUNCTION") || Is(kind, "TRIGGER")) break;
                if (Is(kind, "TABLE") || Is(kind, "VIEW") || Is(kind, "SYNONYM")) Name(kind + 1, at);
            }
            // Nor does a body that is altered.
            else if (Is(i, "ALTER") && (Is(i + 1, "PROCEDURE") || Is(i + 1, "PROC") || Is(i + 1, "FUNCTION") || Is(i + 1, "TRIGGER"))) break;
            else if (Is(i, "INTO") && !Is(i - 1, "INSERT") && !Is(i - 1, "MERGE")) Name(i + 1, at);
            else if (Is(i, "DROP") && (Is(i + 1, "TABLE") || Is(i + 1, "VIEW") || Is(i + 1, "SYNONYM")))
            {
                var name = Is(i + 2, "IF") ? i + 4 : i + 2;
                while (Name(name, at) is { } next && next < tokens.Count && batch[tokens[next].Start] == ',') name = next + 1;
            }
            else if (Is(i, "SCHEMA") && Is(i - 1, "ALTER")) moves.Add(new(at, What.Any)); // … TRANSFER [OBJECT::]name
            else if ((Is(i, "EXEC") || Is(i, "EXECUTE")) && !Is(i + 1, "AS") && !Is(i - 1, "GRANT") && !Is(i - 1, "DENY") && !Is(i - 1, "REVOKE")) moves.Add(new(at, What.Any));
            else if (Is(i, "GOTO")) moves.Add(new(at, What.Goto));
            else if (Is(i, "ROLLBACK")) moves.Add(new(at, What.Rollback));
            else if (Is(i, "COMMIT")) moves.Add(new(at, What.Commit));
            else if ((Is(i, "TRAN") || Is(i, "TRANSACTION")) && (Is(i - 1, "BEGIN") || Is(i - 1, "DISTRIBUTED"))) moves.Add(new(at, What.Begin));
            else if (Is(i, "IMPLICIT_TRANSACTIONS") || Is(i, "ANSI_DEFAULTS")) moves.Add(new(at, What.Implicit));
        }
        return moves;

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
