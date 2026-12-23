using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// What a script would do, for the guard (§13 rule 7, plan §6). Destructive: DROP, TRUNCATE, ALTER, CREATE OR REPLACE, and a
/// DELETE whose text shows a range (owner decision O3); each statement of a batch on its own. An INSERT and an UPDATE are
/// writes, not findings. What cannot be read — a first word CQL does not have, a character its lexer refuses, a string that
/// never ends — is reported as not parsed, so Production asks.
/// </summary>
internal static class CqlClassifier
{
    /// <summary>The first words CQL has (<see cref="CqlStatement.Verb"/>: DESC is DESCRIBE). A write is no finding by itself: GRANT, REVOKE and a new role change rights, as on every other engine.</summary>
    static readonly HashSet<string> Reads = new(["SELECT", "USE", "LIST", "DESCRIBE"], StringComparer.Ordinal);
    static readonly HashSet<string> Writes = new(["INSERT", "UPDATE", "DELETE", "TRUNCATE", "CREATE", "ALTER", "DROP", "GRANT", "REVOKE", "ADD"], StringComparer.Ordinal);

    public static Classification Classify(string text)
    {
        var errors = new List<CqlLexError>();
        var tokens = CqlTokenizer.Tokenize(text, errors);
        var findings = new List<DestructiveFinding>();
        var batches = new List<BatchInfo>();
        string? refusal = null, use = null;
        var ddl = false;
        var unknown = 0;
        foreach (var part in CqlScript.Split(tokens))
        {
            batches.Add(new BatchInfo { Index = batches.Count, StartLine = part.Code[0].Line, EndLine = CassandraLanguageService.EndLine(part), StartOffset = part.Start, Length = part.End - part.Start });
            refusal ??= CqlRefusals.For(part);
            foreach (var code in CqlScript.Statements(part))
            {
                var s = CqlStatement.Read(code);
                Statement(text, s, findings, errors, ref unknown);
                ddl |= s.Verb is "CREATE" or "ALTER" or "DROP" or "GRANT" or "REVOKE" or "ADD";
                if (s is { Verb: "USE", Object: { } keyspace }) use = keyspace.Name.Name;
            }
        }
        return new Classification
        {
            Destructive = [.. findings], HasDdl = ddl, UseDatabase = use, Batches = [.. batches], Refusal = refusal,
            // BEGIN BATCH is no transaction: nothing stays open after it, and nothing in it can be rolled back.
            BeginsTransaction = false, EndsTransaction = false,
            ParseErrors = errors.OrderBy(e => e.Offset).Take(CqlTokenizer.MaxErrors)
                .Select(e => new Diagnostic { Line = e.Line, Column = e.Column, EndLine = e.Line, EndColumn = e.Column + 1, Message = e.Message, Severity = Severity.Error }).ToArray(),
        };
    }

    /// <summary>The statement starts with a word CQL knows, and with nothing in front of it.</summary>
    static bool IsKnown(CqlStatement s) => s.Code[0].Kind == PgTokenKind.Word && (Reads.Contains(s.Verb) || Writes.Contains(s.Verb));

    /// <summary>
    /// §7: what a request whose answer never came may have left behind. Each request stands on its own: Cassandra has no
    /// transactions, and BEGIN BATCH … APPLY BATCH is one write. A text that cannot be read (a first word CQL does not
    /// have, a character its lexer refuses, a batch without its end) may have done something.
    /// </summary>
    public static void ReadEffect(string text, BatchEffect effect)
    {
        var errors = new List<CqlLexError>();
        foreach (var part in CqlScript.Split(CqlTokenizer.Tokenize(text, errors)))
            effect.Statement(EffectOf(part, CqlStatement.Read(part.Code), errors.Count > 0));
    }

    /// <summary>One request's own effect. <paramref name="unreadable"/>: the text holds something CQL's lexer refuses.</summary>
    internal static WriteEffect EffectOf(CqlPart part, CqlStatement s, bool unreadable) =>
        unreadable || !(part.Batch ? part.Closed : IsKnown(s)) ? WriteEffect.Possible : part.Batch || Writes.Contains(s.Verb) ? WriteEffect.Write : WriteEffect.None;

    static void Statement(string text, CqlStatement s, List<DestructiveFinding> findings, List<CqlLexError> errors, ref int unknown)
    {
        var code = s.Code;
        void Add(string rule, string description) =>
            findings.Add(new DestructiveFinding { Rule = rule, Statement = Excerpt(text, code[0], code[^1]), Line = code[0].Line, Column = 1, Description = description });
        // The verb counts wherever it stands (a character in front makes the server refuse the text, not us skip the DROP),
        // but a statement that does not start with a word CQL knows was not understood.
        switch (s.Verb)
        {
            case "DROP":
                Add("drop", s.ObjectType == "KEYSPACE" ? "DROP KEYSPACE permanently removes the keyspace with every table and row in it." : $"DROP {Kind(s)}".TrimEnd() + " permanently removes the object.");
                break;
            case "TRUNCATE":
                Add("truncate", $"Removes every row of {TableAsWritten(s)} on all replicas. There is no transaction to roll back.");
                break;
            case "ALTER":
                Add("alter", $"ALTER {Kind(s)}".TrimEnd() + " changes an existing object.");
                break;
            case "CREATE" when Next(s, 1).Is("OR") && Next(s, 2).Is("REPLACE"):
                Add("alter", $"CREATE OR REPLACE replaces an existing {(s.ObjectType is { } type ? type.ToLowerInvariant() : "object")}.");
                break;
            // The server refuses both; the text still says what was asked for, as on every other engine.
            case "DELETE" when !HasWhere(s, out _):
                Add("deleteWithoutWhere", "DELETE without a WHERE clause removes every row.");
                break;
            case "UPDATE" when !HasWhere(s, out _):
                Add("updateWithoutWhere", "UPDATE without a WHERE clause changes every row.");
                break;
            case "DELETE" when HasWhere(s, out var where) && ShowsRange(s, where):
                Add("deleteRange", "This DELETE shows a range (such as IN, <, > or token()), so it can remove many rows at once. There is no transaction to roll back.");
                break;
        }
        if (IsKnown(s)) return;
        var first = code[0];
        // The lexer's own message says more about a refused character.
        if (CqlTokenizer.IsRefused(first)) return;
        // They come in the order of the text, so the ones past the limit are never shown; each looks back for its line's start.
        if (++unknown > CqlTokenizer.MaxErrors) return;
        errors.Add(new CqlLexError(first.Offset, first.Line, ColumnOf(text, first.Offset), "This does not start with a CQL statement Querithm knows."));
    }

    /// <summary>The first WHERE of the statement that something follows; the last words of an unfinished text are no condition.</summary>
    static bool HasWhere(CqlStatement s, out int where)
    {
        var depth = 0;
        for (where = 0; where < s.Code.Count; where++)
        {
            var t = s.Code[where];
            if (t.Kind == PgTokenKind.Punct && t.Text is "(" or "[" or "{") depth++;
            else if (t.Kind == PgTokenKind.Punct && t.Text is ")" or "]" or "}") depth = Math.Max(0, depth - 1);
            else if (depth == 0 && t.Is("WHERE")) return where + 1 < s.Code.Count && !s.Code[where + 1].Is("IF");
        }
        return false;
    }

    /// <summary>
    /// O3: whether a DELETE's conditions show a range. Turned around on purpose — a condition is safe only when it is an
    /// equality and names no token() — so IN, the comparisons, and anything a later version adds (BETWEEN, NOT IN) ask. What
    /// follows an '=' is not looked at: a value can hold '&lt;' and '&gt;' only in a cast, <c>(list&lt;int&gt;)</c>. The
    /// conditions after IF decide whether the statement runs, not which rows it removes.
    /// </summary>
    static bool ShowsRange(CqlStatement s, int where)
    {
        var end = where + 1;
        for (var depth = 0; end < s.Code.Count; end++)
        {
            var t = s.Code[end];
            if (t.Kind == PgTokenKind.Punct && t.Text is "(" or "[" or "{") depth++;
            else if (t.Kind == PgTokenKind.Punct && t.Text is ")" or "]" or "}") depth--;
            else if (depth <= 0 && t.Is("IF")) break;
        }
        return CqlStatement.Relations(s.Code, where + 1, end).Any(r => r.Operator != "=" || r.Token);
    }

    /// <summary>The code token <paramref name="after"/> places past the verb; a blank one past the end.</summary>
    static PgToken Next(CqlStatement s, int after)
    {
        var at = 0;
        while (at < s.Code.Count && s.Code[at].Kind != PgTokenKind.Word) at++;
        return at + after < s.Code.Count ? s.Code[at + after] : new PgToken(PgTokenKind.Whitespace, 0, 0, 0, "");
    }

    static string Kind(CqlStatement s) => s.ObjectType == "VIEW" ? "MATERIALIZED VIEW" : s.ObjectType ?? Next(s, 1).Text.ToUpperInvariant();

    /// <summary>The table as the statement writes it, without the blanks and comments inside.</summary>
    static string TableAsWritten(CqlStatement s)
    {
        if (s.Table is not { } table) return "the table";
        var written = string.Concat(s.Code.Where(t => t.Offset >= (table.Keyspace ?? table.Name).Offset && t.Offset <= table.Name.Offset).Select(t => t.Text));
        return written.Length > 200 ? written[..200] + "…" : written;
    }

    static int ColumnOf(string text, int offset) => offset - (offset == 0 ? -1 : text.LastIndexOf('\n', offset - 1));

    static string Excerpt(string text, PgToken first, PgToken last)
    {
        var s = text[first.Offset..(last.Offset + last.Length)];
        return s.Length > 200 ? s[..200] + "…" : s;
    }
}
