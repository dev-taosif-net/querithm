using Querithm.Contract;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql.Checks;

/// <summary>
/// What one statement of a script is to lang.check, kept with the statement through every edit elsewhere
/// (<see cref="PgDocument.Facts{T}"/>): whether it is checked, and what it does to the names of the statements after it.
/// </summary>
/// <param name="Checked">Its first word is one the checks read (SELECT, INSERT, UPDATE …).</param>
/// <param name="Touched">Names its CREATE, ALTER, DROP, RENAME or SELECT … INTO mentions: their tables are not what the snapshot says, wherever it stands.</param>
/// <param name="Stops">Nothing is certain after it (a PL block, USE, SET search_path, ATTACH).</param>
/// <param name="Use">The name a USE chose, when it is one name.</param>
/// <param name="Calls">Routines it calls without a FROM (<c>SELECT create_partitions()</c>): they may change the schema.</param>
/// <param name="Reads">Those it calls beside a FROM: one that makes a table is rarer there, so only a missing table is no news after it.</param>
/// <param name="Makes">Routines it creates: what they do is not read.</param>
sealed record StatementFact(bool Checked, IReadOnlyList<string> Touched, bool Stops, string? Use, IReadOnlyList<string> Calls, IReadOnlyList<string> Reads, IReadOnlyList<string> Makes);

static class ScriptFacts
{
    static HashSet<string> Words(string words) => new(words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    static readonly HashSet<string> Queries = Words("SELECT WITH INSERT UPDATE DELETE MERGE REPLACE UPSERT FROM EXPLAIN");

    /// <summary>Statements that change no name's meaning. Whatever is not listed here or above may.</summary>
    static readonly HashSet<string> Harmless = Words("""
        VALUES TABLE DESCRIBE DESC SHOW SUMMARIZE START COMMIT ROLLBACK END ABORT SAVEPOINT RELEASE TRUNCATE COMMENT GRANT REVOKE ANALYZE ANALYSE VACUUM REINDEX
        CLUSTER REFRESH OPTIMIZE CHECK CHECKSUM REPAIR LOCK UNLOCK FLUSH KILL PRAGMA CHECKPOINT PROMPT LISTEN NOTIFY UNLISTEN DEALLOCATE CLOSE FETCH MOVE COPY DELIMITER PIVOT UNPIVOT
        """);

    static readonly HashSet<string> Definitions = Words("CREATE ALTER DROP RENAME PURGE EXCHANGE UNDROP FLASHBACK");

    /// <summary>Settings that change what an unqualified name reaches, or how a script is read.</summary>
    static readonly HashSet<string> NameSettings = Words("SEARCH_PATH SCHEMA CURRENT_SCHEMA DATABASE CATALOG ROLE AUTHORIZATION SQL_MODE CONTAINER EDITION DIALECT");

    /// <summary>The fact of one statement, at its first word; null when it neither is checked nor changes anything.</summary>
    public static (int At, StatementFact Value)? Of(List<PgToken> st, bool startsUnit)
    {
        if (!startsUnit) return null; // a statement of a PL/SQL body
        var at = 0;
        while (at < st.Count && (st[at].IsTrivia || st[at] is { Kind: PgTokenKind.Punct, Text: "(" })) at++;
        if (at >= st.Count) return null;
        var rules = PgCompletionRules.Current;
        var first = st[at];
        List<string> touched = [], calls = [], reads = [], makes = [];
        var (read, stops) = (false, false);
        string? use = null;
        if (first.Kind != PgTokenKind.Word) stops = first.Text is not (";" or "/"); // Oracle's / alone runs the statement above
        else if (Queries.Contains(first.Text))
        {
            read = true;
            stops = Query(rules, st, touched, calls, reads);
            // EXPLAIN ANALYZE CREATE TABLE t AS …: every name of it.
            if (first.Is("EXPLAIN") && st.FindIndex(t => t.Is("CREATE")) is >= 0 and var create)
                foreach (var t in st.Skip(create)) if (t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent) touched.Add(Name(rules, t));
        }
        else if (Definitions.Contains(first.Text))
        {
            var word = first.Text;
            var code = st.Where(t => !t.IsTrivia).ToList();
            // ClickHouse ALTER TABLE t DELETE WHERE … / UPDATE …: rows, not the table.
            var rows = rules.Dialect == Dialect.ClickHouse && code.Count > 3 && code.Take(8).Any(t => t.Is("DELETE") || t.Is("UPDATE"));
            for (var i = 0; i < code.Count && !rows; i++)
            {
                if (code[i] is { Kind: PgTokenKind.Punct, Text: "(" } && !word.Equals("DROP", StringComparison.OrdinalIgnoreCase) && !word.Equals("ALTER", StringComparison.OrdinalIgnoreCase)) break;
                // s.t: the table, not all of its schema.
                if (code[i].Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent && !(i + 1 < code.Count && code[i + 1].Text == ".")) touched.Add(Name(rules, code[i]));
            }
            stops = word.Equals("ALTER", StringComparison.OrdinalIgnoreCase) && Next(st, at) is { } what && (what.Is("SESSION") || what.Is("SYSTEM") || what.Is("ROLE") || what.Is("USER") || what.Is("DATABASE")) && Sets(st);
            if (code.Take(8).Any(t => t.Is("FUNCTION") || t.Is("PROCEDURE") || t.Is("MACRO") || t.Is("PACKAGE"))) makes.AddRange(touched);
            // CREATE PROCEDURE … BEGIN …; without a DELIMITER: the statements after the first ';' are its body's.
            if (rules.Dialect == Dialect.MySql && code.Exists(t => t.Is("BEGIN")) && !code.Exists(t => t.Is("END"))) stops = true;
        }
        else if (first.Is("SET") || first.Is("RESET")) stops = Sets(st) || Next(st, at)?.Is("ALL") == true;
        // Oracle's BEGIN opens a block that can run anything; elsewhere it starts a transaction.
        else if (first.Is("BEGIN") ? rules.Dialect == Dialect.Oracle : !Harmless.Contains(first.Text)) (stops, use) = (true, first.Is("USE") ? Used(rules, st, at) : null);
        return read || stops || touched.Count > 0 ? (first.Offset, new StatementFact(read, touched, stops, use, calls, reads, makes)) : null;
    }

    static string Name(PgCompletionRules rules, PgToken t) =>
        t.Kind == PgTokenKind.QuotedIdent ? rules.Unquote(t.Text) : rules.FoldsUnquoted ? rules.Fold(t.Text) : t.Text;

    static PgToken? Next(List<PgToken> st, int at)
    {
        for (var i = at + 1; i < st.Count; i++) if (!st[i].IsTrivia) return st[i];
        return null;
    }

    static bool Sets(List<PgToken> st)
    {
        for (var i = 0; i < st.Count; i++)
            if (st[i].Kind == PgTokenKind.Word ? NameSettings.Contains(st[i].Text) : SystemVariable(st, i) is { } name && NameSettings.Contains(name) && Next(st, i) is { Text: "=" or ":=" }) return true;
        return false;
    }

    /// <summary>MySQL's <c>@@sql_mode</c>, <c>@@session.sql_mode</c> (one token): the variable's name. Only one that is assigned is changed: <c>SET @old = @@sql_mode</c> reads it.</summary>
    static string? SystemVariable(List<PgToken> st, int i) =>
        st[i].Text.StartsWith("@@", StringComparison.Ordinal) ? st[i].Text[(st[i].Text.LastIndexOfAny(['@', '.']) + 1)..]
        : st[i].Kind == PgTokenKind.QuotedIdent && i > 0 && st[i - 1].Text.StartsWith("@@", StringComparison.Ordinal) ? st[i].Text.Trim('`') : null; // @@session.`sql_mode`

    /// <summary>The one name a USE takes; null for anything longer.</summary>
    static string? Used(PgCompletionRules rules, List<PgToken> st, int at)
    {
        var rest = st.Skip(at + 1).Where(t => !t.IsTrivia && t.Text != ";").ToList();
        return rest is [{ Kind: PgTokenKind.Word or PgTokenKind.QuotedIdent } one] ? Name(rules, one) : null;
    }

    /// <summary>SELECT … INTO t makes t; a SELECT without FROM may run a routine that makes anything; set_config('search_path', …), for which it answers true.</summary>
    static bool Query(PgCompletionRules rules, List<PgToken> st, List<string> touched, List<string> calls, List<string> reads)
    {
        var (from, stops) = (false, false);
        PgToken before = default, name = default;
        List<string>? called = null;
        for (var i = 0; i < st.Count; i++)
        {
            var t = st[i];
            if (t.IsTrivia) continue;
            if (t.Is("FROM")) from = true;
            else if (t.Kind == PgTokenKind.String && t.Text.Contains("search_path", StringComparison.OrdinalIgnoreCase) && before is { Kind: PgTokenKind.Punct, Text: "(" }) stops = true;
            else if (before.Is("INTO") && t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent && !(name.Is("INSERT") || name.Is("REPLACE") || name.Is("MERGE") || name.Is("UPSERT") || name.Is("IGNORE") || name.Is("OVERWRITE")))
                // INTO [TEMP] [TABLE] t / s.t: every word of the name.
                for (var j = i; j < st.Count && (st[j].IsTrivia || st[j].Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent && !st[j].Is("FROM") || st[j].Text == "."); j++)
                {
                    if (!st[j].IsTrivia && st[j].Text != "." && !(j + 1 < st.Count && st[j + 1].Text == ".")) touched.Add(Name(rules, st[j]));
                }
            // (Nothing stands before a statement's first bracket: before its Text was read as a name there, no statement of the script was checked.)
            else if (t is { Kind: PgTokenKind.Punct, Text: "(" } && before is { Kind: PgTokenKind.Word or PgTokenKind.QuotedIdent, Text: not null }) (called ??= []).Add(Name(rules, before));
            (name, before) = (before, t);
        }
        if (called != null) (from ? reads : calls).AddRange(called);
        return stops;
    }
}
