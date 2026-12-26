using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql;

/// <summary>
/// What a PostgreSQL or CockroachDB batch does to data (<see cref="IDialectService.ReadEffect"/>), on tokens: the statement's
/// verb, the data-modifying statements of its CTEs (and CockroachDB's <c>[ … ]</c> sources), and what EXPLAIN ANALYZE runs.
/// A procedure or DO block cannot end the transaction it is called in, and leaves none open, so it settles nothing away.
/// </summary>
static class PgBatchEffect
{
    static HashSet<string> Set(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    static readonly HashSet<string> Writes = Set("INSERT UPDATE DELETE MERGE UPSERT TRUNCATE CREATE ALTER DROP COMMENT GRANT REVOKE REINDEX CLUSTER REFRESH IMPORT SECURITY REASSIGN RESTORE BACKUP EXPORT");
    static readonly HashSet<string> CommitsFirst = Set("CREATE ALTER DROP TRUNCATE COMMENT GRANT REVOKE REFRESH REASSIGN");
    static readonly HashSet<string> Reads = Set("SELECT VALUES TABLE SHOW SET RESET USE DECLARE FETCH MOVE CLOSE LISTEN UNLISTEN NOTIFY LOCK SAVEPOINT RELEASE DISCARD DEALLOCATE PREPARE ANALYZE VACUUM CHECKPOINT LOAD EXPLAIN");
    static readonly HashSet<string> RowWrites = Set("INSERT UPDATE DELETE MERGE UPSERT");
    static readonly HashSet<string> MainVerbs = Set("SELECT VALUES TABLE INSERT UPDATE DELETE MERGE UPSERT");

    /// <summary>EXPLAIN ANALYZE inside EXPLAIN ANALYZE, and sources inside sources, are read this deep.</summary>
    const int MaxNesting = 16;

    public static void Read(string text, bool cockroach, BatchEffect effect)
    {
        var statements = PgTokenizer.Statements(PgTokenizer.Script(text), cockroach).ConvertAll(PgRoutineBody.Code);
        statements.RemoveAll(words => words.Count == 0);
        for (var i = 0; i < statements.Count;)
        {
            var words = statements[i];
            // The body of a routine does not run with it, and its END is no COMMIT.
            i += cockroach ? 1 : PgRoutineBody.Length(statements, i);
            if (words[^1] is { Kind: PgTokenKind.Punct, Text: ";" }) words.RemoveAt(words.Count - 1);
            if (words.Count > 0) Statement(words, cockroach, effect);
        }
    }

    static bool Is(List<PgToken> words, int i, string word) => i < words.Count && words[i].Is(word);

    static void Statement(List<PgToken> words, bool cockroach, BatchEffect effect)
    {
        var chain = Is(words, words.Count - 1, "CHAIN") && !(words.Count > 1 && Is(words, words.Count - 2, "NO"));
        if (Is(words, 0, "BEGIN") || (Is(words, 0, "START") && Is(words, 1, "TRANSACTION"))) effect.Begin();
        // PREPARE TRANSACTION ends the session's transaction and keeps its work on the server, for a later COMMIT PREPARED.
        else if (Is(words, 0, "PREPARE") && Is(words, 1, "TRANSACTION")) effect.Commit();
        else if (Is(words, 1, "PREPARED") && (Is(words, 0, "COMMIT") || Is(words, 0, "ROLLBACK"))) effect.Statement(WriteEffect.Write);
        else if (Is(words, 0, "COMMIT") || Is(words, 0, "END")) effect.Commit(chain);
        else if (Is(words, 0, "ROLLBACK") || Is(words, 0, "ABORT"))
        {
            var to = Is(words, 1, "WORK") || Is(words, 1, "TRANSACTION") ? 2 : 1;
            if (!Is(words, to, "TO")) effect.Rollback(chain); // back to a savepoint: the transaction stays open
        }
        // CockroachDB commits the open transaction before DDL (measured on 26.2), unless autocommit_before_ddl is off: a setting of
        // the session, the role or the cluster. ANALYZE makes statistics, as CREATE STATISTICS does.
        else if (cockroach && ((CommitsFirst.Contains(words[0].Text) && words[0].Kind == PgTokenKind.Word) || Is(words, 0, "ANALYZE")))
        {
            effect.MayEnd();
            if (Is(words, 0, "ANALYZE")) effect.ImpliedCommit();
            else effect.CommittingWrite();
        }
        else if (cockroach && ((Is(words, 0, "RELEASE") && (words[^1].Is("cockroach_restart") || words[^1] is { Kind: PgTokenKind.QuotedIdent, Text: "\"cockroach_restart\"" }))
                               || (Is(words, 0, "SHOW") && Is(words, 1, "COMMIT") && Is(words, 2, "TIMESTAMP"))))
        {
            effect.ImpliedCommit();
            effect.Begin(); // the server still waits for the COMMIT, which has nothing left to keep
        }
        else if (cockroach && Is(words, 0, "RELEASE")) effect.MayEnd(); // of any name it commits with force_savepoint_restart on
        else effect.Statement(Of(words, cockroach, effect.Catalog, 0));
    }

    /// <summary>
    /// A function of the user's that the statement calls: <c>f(…)</c> or <c>s.f(…)</c>. Its volatility is not in the cache: one
    /// declared STABLE or IMMUTABLE writes nothing, and what is told of it ("if this statement writes") holds for it too.
    /// </summary>
    static bool CallsFunction(List<PgToken> words, CatalogNames? catalog)
    {
        static bool Named(PgToken t) => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;
        static string Name(PgToken t) => t.Kind == PgTokenKind.QuotedIdent ? PgIdent.UnquoteDoubleQuoted(t.Text) : t.Text.ToLowerInvariant();
        if (catalog == null) return false;
        for (var i = 1; i < words.Count; i++)
            if (words[i] is { Kind: PgTokenKind.Punct, Text: "(" } && Named(words[i - 1])
                && catalog.IsFunction(i >= 3 && words[i - 2].Text == "." && Named(words[i - 3]) ? Name(words[i - 3]) : null, Name(words[i - 1]))) return true;
        return false;
    }

    static WriteEffect Of(List<PgToken> words, bool cockroach, CatalogNames? catalog, int depth)
    {
        var from = 0;
        while (from < words.Count && words[from] is { Kind: PgTokenKind.Punct, Text: "(" }) from++; // a parenthesized query
        if (from > 0) words = words.GetRange(from, words.Count - from);
        if (words.Count == 0) return WriteEffect.None;
        if (words[0].Is("EXPLAIN") && depth < MaxNesting)
            return PgLanguageService.Scan.ExplainTarget(words) is { Count: > 0 } target ? Of(target, cockroach, catalog, depth + 1) : WriteEffect.None;
        if (cockroach && depth < MaxNesting)
            foreach (var (open, close) in CockroachDbLanguageService.StatementSources(words))
                if (Of(words.GetRange(open + 1, close - open - 1), cockroach, catalog, depth + 1) == WriteEffect.Write) return WriteEffect.Write;
        var with = words[0].Is("WITH");
        var at = with ? Main(words) : 0;
        if (with)
            for (var k = 2; k + 1 < words.Count; k++)
                if (words[k].Text == "(" && (words[k - 1].Is("AS") || words[k - 1].Is("MATERIALIZED")) && words[k + 1].Kind == PgTokenKind.Word
                    && (cockroach ? Writes : RowWrites).Contains(words[k + 1].Text)) return WriteEffect.Write;
        if (at < 0) return WriteEffect.Possible;
        var verb = words[at];
        if (verb.Kind != PgTokenKind.Word) return WriteEffect.Possible;
        if (verb.Is("SELECT")) return IntoTable(words, at) ? WriteEffect.Write : CallsFunction(words, catalog) ? WriteEffect.Possible : WriteEffect.None;
        if (verb.Is("VALUES")) return CallsFunction(words, catalog) ? WriteEffect.Possible : WriteEffect.None;
        if (verb.Is("CREATE") && Temporary(words, at + 1)) return WriteEffect.None;
        if (verb.Is("COPY"))
        {
            if (words.Count > at + 2 && words[at + 1].Text == "(" && depth < MaxNesting) return Of(words.GetRange(at + 2, words.Count - at - 2), cockroach, catalog, depth + 1); // COPY (DELETE … RETURNING …) TO
            return TopLevel(words, at, "FROM") >= 0 ? WriteEffect.Write : WriteEffect.None;
        }
        if (cockroach && verb.Is("SET") && Is(words, at + 1, "CLUSTER")) return WriteEffect.Write;
        return Writes.Contains(verb.Text) ? WriteEffect.Write : Reads.Contains(verb.Text) ? WriteEffect.None : WriteEffect.Possible;
    }

    /// <summary>The main statement's verb after a WITH list, or -1.</summary>
    static int Main(List<PgToken> words)
    {
        var depth = 0;
        for (var i = 1; i < words.Count; i++)
        {
            if (words[i].Text == "(") depth++;
            else if (words[i].Text == ")") depth--;
            else if (depth == 0 && words[i].Kind == PgTokenKind.Word && MainVerbs.Contains(words[i].Text)) return i;
        }
        return -1;
    }

    static int TopLevel(List<PgToken> words, int from, string word)
    {
        var depth = 0;
        for (var i = from + 1; i < words.Count; i++)
        {
            if (words[i].Text == "(") depth++;
            else if (words[i].Text == ")") { if (--depth < 0) return -1; } // the end of the parenthesized query it is in
            else if (depth == 0 && words[i].Is(word)) return i;
        }
        return -1;
    }

    /// <summary><c>SELECT … INTO t</c> makes a table; a temporary one goes with the connection.</summary>
    static bool IntoTable(List<PgToken> words, int at) => TopLevel(words, at, "INTO") is >= 0 and var into && !Temporary(words, into + 1);

    /// <summary><c>[OR REPLACE] [LOCAL | GLOBAL] TEMP | TEMPORARY</c> at <paramref name="i"/>.</summary>
    static bool Temporary(List<PgToken> words, int i)
    {
        if (Is(words, i, "OR") && Is(words, i + 1, "REPLACE")) i += 2;
        if (Is(words, i, "LOCAL") || Is(words, i, "GLOBAL")) i++;
        return Is(words, i, "TEMP") || Is(words, i, "TEMPORARY");
    }
}
