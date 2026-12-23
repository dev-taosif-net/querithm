using Querithm.Contract.Providers;

namespace Querithm.Intelligence.MySql;

/// <summary>
/// What a MySQL, MariaDB or TiDB batch does to data (<see cref="IDialectService.ReadEffect"/>), on tokens. DDL and account
/// statements commit the open transaction before they run, and so does BEGIN.
/// </summary>
static class MySqlBatchEffect
{
    static HashSet<string> Set(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    static readonly HashSet<string> RowWrites = Set("INSERT UPDATE DELETE REPLACE LOAD BATCH");
    static readonly HashSet<string> Committing = Set("CREATE ALTER DROP RENAME TRUNCATE GRANT REVOKE INSTALL UNINSTALL IMPORT RESTORE FLASHBACK RECOVER");

    /// <summary>LOCAL, NO_WRITE_TO_BINLOG, INCREMENTAL and TABLE follow ANALYZE where it collects statistics.</summary>
    static readonly HashSet<string> Reads = Set("SELECT VALUES TABLE SHOW DESCRIBE DESC EXPLAIN SET USE HELP LOCK UNLOCK PREPARE DEALLOCATE CHECK CHECKSUM FLUSH HANDLER KILL SAVEPOINT RELEASE ANALYZE OPTIMIZE REPAIR CACHE TRACE LOCAL NO_WRITE_TO_BINLOG INCREMENTAL");

    public static void Read(string text, MySqlLexMode mode, BatchEffect effect)
    {
        foreach (var st in MySqlSplitter.Split(text, mode))
            foreach (var code in MySqlLanguageService.ServerStatements(st.Tokens.Where(t => !t.IsTrivia).ToList()))
                if (code.Count > 0) Statement(code, effect);
    }

    static bool Is(List<MySqlToken> code, int i, string word) => i < code.Count && code[i].Is(word);

    static void Statement(List<MySqlToken> code, BatchEffect effect)
    {
        if (MySqlLanguageService.RunsNowAsBlock(code))
        {
            effect.Statement(WriteEffect.Possible);
            if (code.Exists(t => t.Is("COMMIT"))) effect.ImpliedCommit();
            return;
        }
        var chain = Is(code, code.Count - 1, "CHAIN") && !(code.Count > 1 && Is(code, code.Count - 2, "NO"));
        if (Is(code, 0, "BEGIN") || (Is(code, 0, "START") && Is(code, 1, "TRANSACTION")))
        {
            effect.ImpliedCommit();
            effect.Begin();
        }
        else if (Is(code, 0, "LOCK")) effect.ImpliedCommit(); // LOCK TABLES
        else if (Is(code, 0, "COMMIT")) effect.Commit(chain);
        else if (Is(code, 0, "ROLLBACK"))
        {
            if (!Is(code, Is(code, 1, "WORK") ? 2 : 1, "TO")) effect.Rollback(chain); // back to a savepoint: the transaction stays open
        }
        else if (Committing.Contains(code[0].Text) && code[0].Kind == MySqlTokenKind.Word)
        {
            // A temporary table goes with the connection, and making or dropping one commits nothing.
            if (!(Is(code, 1, "TEMPORARY") || (Is(code, 1, "OR") && Is(code, 3, "TEMPORARY")))) effect.CommittingWrite();
        }
        else if (Is(code, 0, "SET") && Is(code, 1, "PASSWORD")) effect.CommittingWrite();
        else effect.Statement(Of(code));
    }

    static WriteEffect Of(List<MySqlToken> code)
    {
        var at = 0;
        // EXPLAIN ANALYZE and MariaDB's ANALYZE [FORMAT = x] run the statement they are given.
        while (at < code.Count && (code[at].IsP("(") || (at + 1 < code.Count && code[at + 1].Is("ANALYZE") && (code[at].Is("EXPLAIN") || code[at].Is("DESCRIBE") || code[at].Is("DESC")))
                                   || (code[at].Is("ANALYZE") && at + 1 < code.Count)))
        {
            var analyze = code[at].Is("ANALYZE");
            at++;
            if (analyze && Is(code, at, "FORMAT") && at + 1 < code.Count && code[at + 1].IsP("=")) at += 3;
        }
        if (at >= code.Count) return WriteEffect.None;
        var verb = MySqlLanguageService.Verb(code.GetRange(at, code.Count - at));
        return RowWrites.Contains(verb) ? WriteEffect.Write : Reads.Contains(verb) ? WriteEffect.None : WriteEffect.Possible;
    }
}
