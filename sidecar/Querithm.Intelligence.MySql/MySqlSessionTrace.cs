using Querithm.Contract.Providers;

namespace Querithm.Intelligence.MySql;

/// <summary>
/// What a MySQL, MariaDB or TiDB run leaves on its connection (<see cref="IDbProvider.LeavesOnSession"/>), on tokens. As on
/// PostgreSQL (<see cref="PgSql.PgSessionTrace"/>) the answer is never "nothing": a used connection is reset before anybody else
/// gets it, and what is read here decides only whether its tab keeps it while the pool has room.
/// </summary>
public static class MySqlSessionTrace
{
    static readonly HashSet<string> Keeps = new("SET LOCK FLUSH PREPARE EXECUTE CALL DO HANDLER".Split(' '), StringComparer.OrdinalIgnoreCase);

    public static SessionTrace Read(string text, MySqlLexMode? mode = null)
    {
        foreach (var st in MySqlSplitter.Split(text, mode))
            if (Kept(st.Tokens.Where(t => !t.IsTrivia).ToList())) return SessionTrace.Kept;
        return SessionTrace.Perhaps;
    }

    static bool Kept(List<MySqlToken> words)
    {
        var at = words.FindIndex(t => !t.IsP("("));
        if (at < 0) return false;
        var first = words[at];
        if (first.Is("SET") && at + 1 < words.Count && (words[at + 1].Is("GLOBAL") || words[at + 1].Is("PERSIST") || words[at + 1].Is("PERSIST_ONLY") || words[at + 1].Is("PASSWORD")))
            return words.Exists(t => t.IsP(",")); // the server's, unless another assignment follows
        if (first.Kind == MySqlTokenKind.Word && Keeps.Contains(first.Text)) return true;
        if (first.Is("CREATE"))
            return words.Skip(at + 1).Take(3).Any(t => t.Is("TEMPORARY")); // CREATE [OR REPLACE] TEMPORARY; a body's own statements run when it is called
        // @x may be what an earlier run of the tab set, or is set here (@x := 1, INTO @x); GET_LOCK is held until the session ends.
        return words.Exists(t => t.Kind == MySqlTokenKind.Variable && !t.Text.StartsWith("@@", StringComparison.Ordinal) || t.Is("GET_LOCK"));
    }
}
