namespace Querithm.Intelligence.PgSql;

/// <summary>
/// A routine with a SQL-standard body, <c>CREATE [OR REPLACE] FUNCTION | PROCEDURE … BEGIN ATOMIC …; …; END</c> (PostgreSQL 14):
/// one statement to the server, though <see cref="PgSplitter"/> ends one at each ';' of its body, and so does Npgsql.
/// The pieces stay the classifier's to read, each by itself, and only what is sent is put together again. So a text that is
/// wrongly taken for a routine hides nothing from the guards, and nothing in it runs unseen: the provider sends it as one
/// command, in which the server takes one statement and refuses more ("cannot insert multiple commands into a prepared
/// statement").
/// </summary>
public static class PgRoutineBody
{
    /// <summary>The text is one such routine and nothing else.</summary>
    public static bool IsOne(string text)
    {
        if (!text.Contains("ATOMIC", StringComparison.OrdinalIgnoreCase)) return false;
        var statements = PgTokenizer.Statements(PgTokenizer.Script(text)).ConvertAll(Code);
        return statements.Count > 1 && Length(statements, 0) == statements.Count;
    }

    /// <summary>
    /// How many statements from <paramref name="at"/> on are one routine; 1 when none begins there, or when a piece is no
    /// statement that a body may hold: PostgreSQL takes queries, INSERT, UPDATE, DELETE, MERGE and RETURN, and no other.
    /// </summary>
    /// <param name="statements">The splitter's statements without their blanks and comments.</param>
    internal static int Length(List<List<PgToken>> statements, int at)
    {
        if (!Opens(statements[at])) return 1;
        for (var i = at + 1; i < statements.Count; i++)
        {
            Tier2Cancellation.Check(i);
            var piece = statements[i];
            if (piece.Count == 1 && piece[0].Is("END")) return i - at + 1;
            if (!InBody(piece[0])) return 1;
        }
        return 1;
    }

    internal static List<PgToken> Code(List<PgToken> statement) => statement.FindAll(t => !t.IsTrivia);

    /// <summary>The header, then BEGIN ATOMIC outside parentheses and the body's first statement.</summary>
    static bool Opens(List<PgToken> code)
    {
        if (code.Count < 6 || !code[0].Is("CREATE")) return false;
        var at = code[1].Is("OR") && code[2].Is("REPLACE") ? 3 : 1;
        if (!code[at].Is("FUNCTION") && !code[at].Is("PROCEDURE")) return false;
        var depth = 0;
        for (var i = at + 1; i + 2 < code.Count; i++)
        {
            if (code[i].Text == "(") depth++;
            else if (code[i].Text == ")") depth--;
            else if (depth == 0 && code[i].Is("BEGIN") && code[i + 1].Is("ATOMIC")) return InBody(code[i + 2]);
        }
        return false;
    }

    static bool InBody(PgToken first) =>
        first.Is("SELECT") || first.Is("INSERT") || first.Is("UPDATE") || first.Is("DELETE") || first.Is("MERGE") || first.Is("WITH")
        || first.Is("VALUES") || first.Is("TABLE") || first.Is("RETURN") || first is { Kind: PgTokenKind.Punct, Text: "(" };
}
