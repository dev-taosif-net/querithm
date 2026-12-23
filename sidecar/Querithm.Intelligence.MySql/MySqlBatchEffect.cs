using Querithm.Contract.Providers;

namespace Querithm.Intelligence.MySql;

/// <summary>
/// What a MySQL, MariaDB or TiDB batch does to data (<see cref="IDialectService.ReadEffect"/>), on tokens. DDL and account
/// statements commit the open transaction before they run, and so do BEGIN and table maintenance
/// (OutcomeUnknownIntegrationTests asks each server).
/// </summary>
static class MySqlBatchEffect
{
    static HashSet<string> Set(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    static readonly HashSet<string> RowWrites = Set("INSERT UPDATE DELETE REPLACE LOAD BATCH");
    static readonly HashSet<string> Committing = Set("CREATE ALTER DROP RENAME TRUNCATE GRANT REVOKE INSTALL UNINSTALL IMPORT RESTORE FLASHBACK RECOVER");

    /// <summary>LOCAL, NO_WRITE_TO_BINLOG, INCREMENTAL and TABLE follow ANALYZE where it collects statistics.</summary>
    static readonly HashSet<string> Reads = Set("SELECT VALUES TABLE SHOW DESCRIBE DESC EXPLAIN SET USE HELP LOCK UNLOCK PREPARE DEALLOCATE CHECK CHECKSUM FLUSH HANDLER KILL SAVEPOINT RELEASE ANALYZE OPTIMIZE REPAIR CACHE TRACE LOCAL NO_WRITE_TO_BINLOG INCREMENTAL");

    /// <summary>Change no rows, but commit the open transaction (measured on MySQL 8.4 and MariaDB 11.8; TiDB 8.5: FLUSH and UNLOCK TABLES only).</summary>
    static readonly HashSet<string> CommittingReads = Set("OPTIMIZE REPAIR CHECK FLUSH");

    /// <summary>MariaDB's SET STATEMENT … FOR inside itself is read this deep.</summary>
    const int MaxNesting = 16;

    public static void Read(string text, MySqlLexMode mode, BatchEffect effect)
    {
        foreach (var st in MySqlSplitter.Split(text, mode))
            foreach (var code in MySqlLanguageService.ServerStatements(st.Tokens.Where(t => !t.IsTrivia).ToList()))
                if (code.Count > 0) Statement(code, mode.TiDb, effect, 0);
    }

    static bool Is(List<MySqlToken> code, int i, string word) => i < code.Count && code[i].Is(word);

    static void Statement(List<MySqlToken> code, bool tidb, BatchEffect effect, int depth)
    {
        if (Is(code, 0, "SET") && Is(code, 1, "STATEMENT") && depth < MaxNesting && MySqlLanguageService.ForStatement(code) is { Count: > 0 } run)
        {
            Statement(run, tidb, effect, depth + 1);
            return;
        }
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
        else if (Is(code, 0, "LOCK") || (tidb && Is(code, 0, "UNLOCK"))) effect.ImpliedCommit(); // LOCK TABLES
        else if (CommittingReads.Contains(code[0].Text) || (!tidb && Is(code, 0, "ANALYZE") && Collects(code)) || (Is(code, 0, "LOAD") && Is(code, 1, "INDEX")))
        {
            effect.ImpliedCommit();
            effect.Statement(WriteEffect.None);
        }
        else if (SetsAutocommit(code) is { } on)
        {
            if (on) effect.AutocommitAgain();
            else effect.Autocommit(false);
        }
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

    /// <summary>ANALYZE [LOCAL | NO_WRITE_TO_BINLOG] TABLE collects statistics; MariaDB's ANALYZE &lt;statement&gt; runs one.</summary>
    static bool Collects(List<MySqlToken> code) => Is(code, 1, "TABLE") || Is(code, 1, "TABLES") || Is(code, 1, "LOCAL") || Is(code, 1, "NO_WRITE_TO_BINLOG");

    /// <summary><c>SET [SESSION | LOCAL | @@[session.]] autocommit = 0 | 1 | ON | OFF</c>, alone or in a list; null when it is not set here (GLOBAL counts for new connections).</summary>
    static bool? SetsAutocommit(List<MySqlToken> code)
    {
        if (!Is(code, 0, "SET")) return null;
        bool? on = null;
        var global = false;
        for (var i = 1; i < code.Count; i++)
        {
            var scope = code[i].Text.TrimStart('@').Split('.')[0].ToUpperInvariant();
            if (scope is "GLOBAL" or "PERSIST" or "PERSIST_ONLY") global = true;
            else if (code[i].Is("SESSION") || code[i].Is("LOCAL")) global = false;
            else if (code[i].IsP(",")) global = false;
            if (!global && Bare(code[i]) == "AUTOCOMMIT" && (code[i].Kind != MySqlTokenKind.Variable || code[i].Text.StartsWith("@@", StringComparison.Ordinal)))
            {
                var value = i + 1;
                while (value < code.Count && (code[value].IsP("=") || code[value].IsP(":") || code[value].IsP(":="))) value++;
                if (value > i + 1 && value < code.Count) on = !(code[value].Text is "0" || code[value].Is("OFF") || code[value].Is("FALSE"));
            }
        }
        return on;
    }

    /// <summary>A name without <c>@@</c>, a scope or backticks, in capitals: <c>@@session.autocommit</c> → AUTOCOMMIT, whichever way the lexer cut it.</summary>
    static string Bare(MySqlToken t) => t.Text.TrimStart('@').Split('.')[^1].Trim('`').ToUpperInvariant();

    static WriteEffect Of(List<MySqlToken> code)
    {
        var at = 0;
        // EXPLAIN ANALYZE and MariaDB's ANALYZE [FORMAT = x] run the statement they are given.
        while (at < code.Count && (code[at].IsP("(") || (at + 1 < code.Count && code[at + 1].Is("ANALYZE") && (code[at].Is("EXPLAIN") || code[at].Is("DESCRIBE") || code[at].Is("DESC")))
                                   || ((code[at].Is("ANALYZE") || code[at].Is("TRACE")) && at + 1 < code.Count))) // TiDB's TRACE too
        {
            var analyze = code[at].Is("ANALYZE") || code[at].Is("TRACE");
            at++;
            if (analyze && Is(code, at, "FORMAT") && at + 1 < code.Count && code[at + 1].IsP("=")) at += 3;
        }
        if (at >= code.Count) return WriteEffect.None;
        var verb = MySqlLanguageService.Verb(code.GetRange(at, code.Count - at));
        return RowWrites.Contains(verb) ? WriteEffect.Write : Reads.Contains(verb) ? WriteEffect.None : WriteEffect.Possible;
    }
}
