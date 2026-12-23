using Querithm.Contract.Providers;

namespace Querithm.Intelligence.MySql;

/// <summary>
/// What a MySQL, MariaDB or TiDB batch does to data (<see cref="IDialectService.ReadEffect"/>), on tokens. DDL and account
/// statements commit the open transaction before they run, and so do BEGIN and table maintenance
/// (OutcomeUnknownIntegrationTests asks each server). Code the text does not show, a compound statement and a changed
/// autocommit leave the reading uncertain: a procedure may begin or end the transaction, and turn autocommit off.
/// </summary>
static class MySqlBatchEffect
{
    static HashSet<string> Set(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    static readonly HashSet<string> RowWrites = Set("INSERT UPDATE DELETE REPLACE LOAD BATCH");
    static readonly HashSet<string> Committing = Set("CREATE ALTER DROP RENAME TRUNCATE GRANT REVOKE INSTALL UNINSTALL IMPORT RESTORE FLASHBACK RECOVER");

    /// <summary>What CREATE, ALTER and DROP commit the transaction for, as far as it is known; the first word after them (and OR REPLACE).</summary>
    static readonly HashSet<string> CommittingKinds = Set("TABLE TABLES DATABASE SCHEMA INDEX UNIQUE FULLTEXT SPATIAL ONLINE IGNORE SERVER TABLESPACE VIEW USER ROLE PROCEDURE FUNCTION AGGREGATE TRIGGER EVENT SEQUENCE PACKAGE ALGORITHM DEFINER SQL");

    /// <summary>LOCAL, NO_WRITE_TO_BINLOG, INCREMENTAL and TABLE follow ANALYZE where it collects statistics.</summary>
    static readonly HashSet<string> Reads = Set("SELECT VALUES TABLE SHOW DESCRIBE DESC EXPLAIN SET USE HELP LOCK UNLOCK PREPARE DEALLOCATE CHECK CHECKSUM FLUSH HANDLER KILL SAVEPOINT RELEASE ANALYZE OPTIMIZE REPAIR CACHE TRACE LOCAL NO_WRITE_TO_BINLOG INCREMENTAL");

    /// <summary>Change no rows, but commit the open transaction (measured on MySQL 8.4 and MariaDB 11.8; TiDB 8.5: FLUSH and UNLOCK TABLES only).</summary>
    static readonly HashSet<string> CommittingReads = Set("OPTIMIZE REPAIR CHECK FLUSH CACHE");

    /// <summary>MariaDB's SET STATEMENT … FOR inside itself is read this deep.</summary>
    const int MaxNesting = 16;

    public static void Read(string text, MySqlLexMode mode, BatchEffect effect)
    {
        effect.AutocommitMayBeOff();
        foreach (var st in MySqlSplitter.Split(text, mode))
        {
            if (st.Tokens.Exists(SkippedSomewhere)) effect.NotCertain();
            foreach (var code in MySqlLanguageService.ServerStatements(st.Tokens.Where(t => !t.IsTrivia).ToList()))
                if (code.Count > 0) Statement(code, mode.TiDb, effect, 0);
        }
    }

    /// <summary>The marker of a comment that is code on some servers of today only: <c>/*!80000</c> (MariaDB skips 50700 to 99999, MySQL what is newer than itself) and <c>/*M!</c>.</summary>
    static bool SkippedSomewhere(MySqlToken t) =>
        t.Kind == MySqlTokenKind.Comment && t.Text.StartsWith("/*", StringComparison.Ordinal) && MySqlTokenizer.Executable(t.Text, 0) is { } e && (e.Maria || e.Version >= 50700);

    static bool Is(List<MySqlToken> code, int i, string word) => i < code.Count && code[i].Is(word);

    static void Statement(List<MySqlToken> code, bool tidb, BatchEffect effect, int depth)
    {
        if (Is(code, 0, "SET") && Is(code, 1, "STATEMENT") && depth < MaxNesting && MySqlLanguageService.ForStatement(code) is { Count: > 0 } run)
        {
            Statement(run, tidb, effect, depth + 1);
            return;
        }
        var begins = Is(code, 0, "BEGIN") && (code.Count == 1 || Is(code, 1, "WORK") || Is(code, 1, "PESSIMISTIC") || Is(code, 1, "OPTIMISTIC")); // the last two: TiDB
        if (!begins && MySqlLanguageService.RunsNowAsBlock(code))
        {
            effect.Call();
            if (code.Exists(t => t.Is("COMMIT"))) effect.Commit();
            return;
        }
        var chain = code.FindIndex(t => t.Is("CHAIN")) is > 0 and var last && !code[last - 1].Is("NO"); // … AND CHAIN [NO RELEASE]
        if (begins || (Is(code, 0, "START") && Is(code, 1, "TRANSACTION")))
        {
            effect.ImpliedCommit();
            effect.Begin();
        }
        else if ((Is(code, 0, "LOCK") || (tidb && Is(code, 0, "UNLOCK"))) && (Is(code, 1, "TABLES") || Is(code, 1, "TABLE"))) effect.ImpliedCommit();
        else if (Is(code, 0, "LOCK")) effect.MayEnd(); // INSTANCE, and what else a version may have
        // MySQL commits what ran under the locks, and only with autocommit off; a BEGIN of this run has released them.
        else if (Is(code, 0, "UNLOCK") && effect.BeganInTransaction) effect.MayEnd();
        else if (CommittingReads.Contains(code[0].Text) || (!tidb && Is(code, 0, "ANALYZE") && Collects(code)) || (Is(code, 0, "LOAD") && Is(code, 1, "INDEX")))
        {
            if (Is(code, 0, "LOAD") || Is(code, 0, "CACHE")) effect.MayEnd(); // these commit on MySQL, not on MariaDB (measured)
            effect.ImpliedCommit();
            effect.Statement(WriteEffect.None);
        }
        else if (SetsAutocommit(code, out var on))
        {
            // On, where nothing of the run or before it can have turned it off, changes nothing (measured).
            if (on == true && effect.Certain && !effect.BeganInTransaction) return;
            effect.NotCertain(mayBegin: true);
            if (on == true) effect.ImpliedCommit();
        }
        else if (Is(code, 0, "SET") && code.Exists(t => Bare(t) == "COMPLETION_TYPE")) effect.NotCertain(mayBegin: true); // 1: every COMMIT begins the next transaction
        else if (Is(code, 0, "COMMIT")) effect.Commit(chain);
        else if (Is(code, 0, "ROLLBACK"))
        {
            if (!Is(code, Is(code, 1, "WORK") ? 2 : 1, "TO")) effect.Rollback(chain); // back to a savepoint: the transaction stays open
        }
        else if (Committing.Contains(code[0].Text) && code[0].Kind == MySqlTokenKind.Word)
        {
            // A temporary table goes with the connection, and making or dropping one commits nothing.
            var kind = Is(code, 1, "OR") ? 3 : 1;
            if (Is(code, kind, "TEMPORARY") || (Is(code, 0, "DROP") && Is(code, 1, "PREPARE"))) effect.Statement(WriteEffect.None);
            else
            {
                // TiDB keeps statistics and bindings beside the transaction, MySQL has kinds of its own (INSTANCE, RESOURCE GROUP), and IMPORT and RESTORE are no DDL.
                if (code[0].Text.ToUpperInvariant() is "CREATE" or "ALTER" or "DROP" ? kind >= code.Count || !CommittingKinds.Contains(code[kind].Text) : Is(code, 0, "IMPORT") || Is(code, 0, "RESTORE")) effect.MayEnd();
                effect.CommittingWrite();
            }
        }
        else if (Is(code, 0, "SET") && (Is(code, 1, "PASSWORD") || (Is(code, 1, "DEFAULT") && Is(code, 2, "ROLE"))))
        {
            if (tidb) effect.MayEnd(); // TiDB writes it beside the open transaction (measured for the role)
            effect.CommittingWrite();
        }
        else if (Of(code) is var does && does == WriteEffect.Possible) effect.Call();
        else effect.Statement(does);
    }

    /// <summary>ANALYZE [LOCAL | NO_WRITE_TO_BINLOG] TABLE collects statistics; MariaDB's ANALYZE &lt;statement&gt; runs one.</summary>
    static bool Collects(List<MySqlToken> code) => Is(code, 1, "TABLE") || Is(code, 1, "TABLES") || Is(code, 1, "LOCAL") || Is(code, 1, "NO_WRITE_TO_BINLOG");

    /// <summary><c>SET [SESSION | LOCAL | @@[session.]] autocommit = 0 | 1 | ON | OFF</c>, alone or in a list (GLOBAL counts for new connections).</summary>
    /// <param name="on">Null: a value the text does not show (<c>= @old</c>).</param>
    static bool SetsAutocommit(List<MySqlToken> code, out bool? on)
    {
        on = null;
        if (!Is(code, 0, "SET")) return false;
        var found = false;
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
                if (value == i + 1 || value >= code.Count) continue;
                found = true;
                on = code[value].Text.Trim('\'', '"').ToUpperInvariant() switch { "0" or "OFF" or "FALSE" => false, "1" or "ON" or "TRUE" => true, _ => null };
            }
        }
        return found;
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
