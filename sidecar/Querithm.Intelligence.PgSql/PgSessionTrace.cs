using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql;

/// <summary>
/// What a PostgreSQL or CockroachDB run leaves on its connection (<see cref="IDbProvider.LeavesOnSession"/>), on tokens. Every
/// statement may leave something no text shows (a trigger, a function in a view), so the answer is never "nothing": a used
/// connection is reset before anybody else gets it (DISCARD ALL). What is read here is only whether the tab may count on it
/// in its next run, and then keeps the connection while the pool has room. A statement missed here never runs in the wrong place.
/// </summary>
public static class PgSessionTrace
{
    static HashSet<string> Set(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>First words of statements that leave a setting, a prepared statement, a subscription, or run text nobody reads here.</summary>
    static readonly HashSet<string> Keeps = Set("SET PREPARE EXECUTE LISTEN LOAD CALL DO");

    /// <summary><c>SET x</c> forms that end with the transaction, or are not the session's.</summary>
    static readonly HashSet<string> SetsNothing = Set("LOCAL TRANSACTION CONSTRAINTS CLUSTER");

    /// <summary>Built-in functions that change the session: settings, and locks held until it ends.</summary>
    static readonly HashSet<string> Functions = Set("set_config pg_advisory_lock pg_advisory_lock_shared pg_try_advisory_lock pg_try_advisory_lock_shared");

    /// <summary>Statements in which a name with a schema before a parenthesis is a call, but for the names after these words (<c>INSERT INTO s.t (a)</c>).</summary>
    static readonly HashSet<string> Queries = Set("SELECT WITH VALUES"), TakesTable = Set("INTO TABLE UPDATE");

    public static SessionTrace Read(string text, bool cockroach)
    {
        foreach (var st in PgTokenizer.Statements(PgTokenizer.Script(text), cockroach))
            if (Kept(st.Where(t => !t.IsTrivia).ToList())) return SessionTrace.Kept;
        return SessionTrace.Perhaps;
    }

    static bool Kept(List<PgToken> words)
    {
        var at = words.FindIndex(t => t.Text != "(");
        if (at < 0) return false;
        var first = words[at];
        bool Is(int i, string word) => i < words.Count && words[i].Is(word);
        if (first.Is("SET") && at + 1 < words.Count && SetsNothing.Contains(words[at + 1].Text)) return false;
        if (first.Kind == PgTokenKind.Word && Keeps.Contains(first.Text)) return true;
        if (first.Is("DECLARE")) return words.Exists(t => t.Is("HOLD"));
        if (first.Is("CREATE"))
        {
            var i = Is(at + 1, "OR") ? at + 3 : at + 1; // OR REPLACE
            if (Is(i, "LOCAL") || Is(i, "GLOBAL")) i++;
            return Is(i, "TEMP") || Is(i, "TEMPORARY"); // a body's own statements run when it is called
        }
        var query = Queries.Contains(first.Text);
        for (var i = at; i < words.Count; i++)
        {
            var t = words[i];
            if (t.Kind != PgTokenKind.Word && t.Kind != PgTokenKind.QuotedIdent) continue;
            if (t.Is("INTO") && (Is(i + 1, "TEMP") || Is(i + 1, "TEMPORARY") || ((Is(i + 1, "LOCAL") || Is(i + 1, "GLOBAL")) && i + 2 < words.Count))) return true;
            if (i + 1 >= words.Count || words[i + 1].Text != "(") continue;
            if (Functions.Contains(t.Text)) return true;
            // app.set_tenant(5): somebody's function, which may set what the next statement needs.
            if (query && i >= 2 && words[i - 1].Text == "." && !words[i - 2].Is("pg_catalog") && !(i >= 3 && TakesTable.Contains(words[i - 3].Text))) return true;
        }
        return false;
    }
}
