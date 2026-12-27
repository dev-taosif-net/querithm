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
        var same = MySqlLanguageService.ReadsTheSameInEveryMode(text);
        var seams = new MySqlSplitter.Seams();
        foreach (var st in MySqlSplitter.Split(text, mode, seams: seams))
        {
            var cut = !seams.Hold(st.Start, st.End - st.Start);
            var before = same && !cut ? null : effect.Copy();
            foreach (var code in MySqlLanguageService.ServerStatements(st.Tokens.Where(t => !t.IsTrivia).ToList())) Next(code, mode, effect);
            if (HintEndsElsewhere(st.Tokens, text)) effect.Call();
            if (before != null) OtherReadings(text[st.Start..st.End], mode, cut, before, effect);
        }
    }

    static void Next(List<MySqlToken> code, MySqlLexMode mode, BatchEffect effect)
    {
        if (code.Count == 0) return;
        effect.GoesOn();
        Statement(code, mode.TiDb, effect, 0);
    }

    /// <summary>
    /// The session's sql_mode, the server's version and its features are not known here, and in <c>SELECT 'a\'; DELETE FROM t; -- '</c> they
    /// decide whether there is a DELETE. So the batch is also read by itself in the other ways a server of today may
    /// (<see cref="BatchEffect.Or"/>). Data with a <c>\'</c> in it keeps its precise answer: read so, it is no SQL (<see cref="Refused"/>).
    /// </summary>
    /// <param name="cut">In <paramref name="mode"/> too the batch may read otherwise by itself than in its script: something before it is still open there.</param>
    static void OtherReadings(string batch, MySqlLexMode mode, bool cut, BatchEffect before, BatchEffect effect)
    {
        if (!mode.TiDb && (MySqlTokenizer.OpenReal(batch) >= 0 || MoreVersionsThanRead(batch))) effect.Call(); // a server may run what no reading here shows
        var readings = MySqlLanguageService.ReadsTheSameInEveryMode(batch) ? [mode] : MySqlLanguageService.ModesToRead(batch, mode, everyVersion: true).Select(OfToday).Distinct();
        foreach (var m in readings)
        {
            if (m == mode && !cut) continue; // read in its script
            var other = before.Copy();
            var tokens = MySqlSplitter.Split(batch, m, "");
            var pieces = tokens.SelectMany(st => MySqlLanguageService.ServerStatements(st.Tokens.Where(t => !t.IsTrivia).ToList())).ToList();
            var lastEnd = pieces.FindLastIndex(code => Is(code, 0, "END"));
            var refused = false;
            for (var i = 0; i < pieces.Count; i++)
            {
                if (refused = pieces[i].Count > 0 && Refused(pieces[i], m, ends: lastEnd > i)) break; // and nothing behind it runs
                Next(pieces[i], m, other);
            }
            effect.Or(other, refused);
            if (tokens.Exists(st => HintEndsElsewhere(st.Tokens, batch))) effect.Call();
        }
    }

    /// <summary>MySQL ends an optimizer hint at another <c>*/</c> than is read here, and runs what is behind that.</summary>
    static bool HintEndsElsewhere(List<MySqlToken> tokens, string text) => tokens.Exists(t => MySqlTokenizer.HintEndsElsewhere(text, t));

    static bool MoreVersionsThanRead(string batch) =>
        MySqlTokenizer.HasGatedComment(batch) && MySqlTokenizer.GateVersions(batch) is var (mysql, maria)
        && (mysql.Count > MySqlLanguageService.MaxGateVersions || maria.Count > MySqlLanguageService.MaxGateVersions);

    /// <summary>
    /// Words that start a statement on MySQL, MariaDB or TiDB beside those of <see cref="RowWrites"/>, <see cref="Committing"/> and <see cref="Reads"/>, and are
    /// followed by anything.
    /// </summary>
    static readonly HashSet<string> OtherStarts = Set("START XA SIGNAL RESIGNAL GET BINLOG RESET PURGE STOP SHUTDOWN CLONE RESTART BACKUP ADMIN SPLIT CANCEL CALIBRATE DISTRIBUTE PLAN QUERY REFRESH TRAFFIC PAUSE RESUME RECOMMEND");

    /// <summary>Values that are words: <c>DO NULL</c> runs, "do it" does not.</summary>
    static readonly HashSet<string> WordValues = Set("NULL TRUE FALSE CASE CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER LOCALTIME LOCALTIMESTAMP UTC_DATE UTC_TIME UTC_TIMESTAMP");

    /// <summary>What English puts behind an apostrophe: <c>it\'s</c>, <c>don\'t</c>.</summary>
    static readonly HashSet<string> Contractions = Set("s t re ll ve d m");

    /// <summary>
    /// No server takes the statement: a string in it is not closed, a <c>\</c> stands outside one (<c>\N</c> is NULL), or it does not go on as its first word
    /// asks. Asked of a reading that is most likely not the server's, where the rest of a string is mostly prose ("don\'t; call me later"). In doubt the
    /// answer is false.
    /// </summary>
    /// <param name="ends">A later piece of the batch starts with END: sql_mode ORACLE of MariaDB has blocks (<c>BEGIN DELETE …; END</c>) that are cut at their semicolons here.</param>
    static bool Refused(List<MySqlToken> code, MySqlLexMode mode, bool ends)
    {
        if (!MySqlTokenizer.IsClosed(code[^1], mode)) return true;
        for (var i = 0; i < code.Count; i++)
            if (code[i].IsP("\\") && !(i + 1 < code.Count && code[i + 1].Offset == code[i].Offset + 1 && code[i + 1].Text.StartsWith('N'))) return true;
        bool Has(string word) => code.Exists(t => t.Is(word));
        var block = ends || Has("END");
        if (code.Count > 2 && (code[1].IsP(":") || code[0].IsP("<<") || (code[0].IsP("<") && code[1].IsP("<")))) return !block; // a block's label
        var first = code.Find(t => !t.IsP("("));
        if (first is not { Kind: MySqlTokenKind.Word }) return true;
        if (code[0].IsP("(")) return !(first.Is("SELECT") || first.Is("VALUES") || first.Is("TABLE") || first.Is("WITH"));
        var word = first.Text.ToUpperInvariant();
        // The others need something behind them. The first three may have a number that the lexer keeps in a comment's mark: SELECT /*!9999 */.
        if (code.Count == 1) return word is not ("SELECT" or "DO" or "KILL" or "COMMIT" or "ROLLBACK" or "BEGIN" or "SHUTDOWN" or "RESTART");
        // A string that is a value has no alias.
        if (RowWrites.Contains(word) && !Has("SELECT") && !Has("RETURNING"))
            for (var i = 1; i < code.Count; i++)
                if (code[i - 1].Kind == MySqlTokenKind.String && code[i].Kind == MySqlTokenKind.Word && code[i].Offset == code[i - 1].Offset + code[i - 1].Length && Contractions.Contains(code[i].Text)) return true;
        return word switch
        {
            "INSERT" or "REPLACE" => !(Has("VALUES") || Has("VALUE") || Has("SET") || Has("SELECT") || Has("TABLE")),
            "UPDATE" => !Has("SET"),
            "DELETE" => !(Has("FROM") || Has("WHERE")),
            "LOAD" => !(Is(code, 1, "DATA") || Is(code, 1, "XML") || Is(code, 1, "INDEX") || Is(code, 1, "STATS")),
            "CREATE" or "DROP" or "ALTER" or "RENAME" => code.Count < 3,
            "GRANT" => !Has("TO"),
            "REVOKE" => !Has("FROM"),
            "WITH" => !Has("AS"),
            "CHANGE" => !(Is(code, 1, "MASTER") || Is(code, 1, "REPLICATION") || Is(code, 1, "PUMP") || Is(code, 1, "DRAINER")),
            "CALL" => code.Count > 2 && !(code[2].IsP("(") || code[2].IsP(".")),
            "DO" => code[1].Kind == MySqlTokenKind.Word && !WordValues.Contains(code[1].Text) && !code.Exists(t => t.IsP("(") || t.Kind is MySqlTokenKind.Number or MySqlTokenKind.String),
            "EXECUTE" => code.Count > 2 && !(Is(code, 1, "IMMEDIATE") || Is(code, 2, "USING")),
            "COMMIT" or "ROLLBACK" => !(Is(code, 1, "WORK") || Is(code, 1, "AND") || Is(code, 1, "TO") || Is(code, 1, "RELEASE") || Is(code, 1, "NO")),
            "BEGIN" => !(Is(code, 1, "WORK") || Is(code, 1, "PESSIMISTIC") || Is(code, 1, "OPTIMISTIC") || block),
            "DECLARE" or "IF" or "CASE" or "FOR" or "LOOP" or "WHILE" or "REPEAT" => !block, // MariaDB runs a block without a procedure
            _ => !(RowWrites.Contains(word) || Committing.Contains(word) || Reads.Contains(word) || OtherStarts.Contains(word)),
        };
    }

    /// <summary>Every server of today runs a <c>/*!NNNNN</c> below this version.</summary>
    const int SkippedFrom = 50700;

    /// <summary>The guard also reads as a server that skips every version. None does: mysqldump's <c>/*!50001 CREATE … */</c> runs, and commits.</summary>
    static MySqlLexMode OfToday(MySqlLexMode m) => m.AllCode ? m : m.TiDb ? m.TiDbGates()
        : m with { CodeUpTo = Math.Max(m.CodeUpTo, m.MariaDb ? 99_999 : SkippedFrom - 1) }; // MariaDB's own versions have six digits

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
        else if (Of(code, effect.Catalog, out var function) is var does && does == WriteEffect.Possible && !function) effect.Call();
        else
        {
            effect.Statement(does); // a function can neither begin nor end the transaction
            if (does == WriteEffect.Write && effect.Catalog != null)
                foreach (var (schema, table) in Targets(code)) effect.WritesTo(schema, table);
        }
    }

    /// <summary>
    /// The tables a row write may change, as written. An UPDATE or DELETE of several tables names those it only reads as
    /// well: which are changed is in its columns. A table only a subquery names is none.
    /// </summary>
    internal static IEnumerable<(string? Schema, string Table)> Targets(List<MySqlToken> code)
    {
        var at = code.FindIndex(t => RowWrites.Contains(t.Text) && t.Kind == MySqlTokenKind.Word && !t.Is("BATCH")); // after a WITH list, EXPLAIN ANALYZE, or TiDB's BATCH
        if (at < 0) yield break;
        var many = code[at].Is("UPDATE") || code[at].Is("DELETE");
        var depth = 0;
        var named = false; // a table is expected here: after the verb, INTO, TABLE, FROM, JOIN or a comma
        for (var i = at; i < code.Count; i++)
        {
            var t = code[i];
            if (t.IsP("(")) depth++;
            else if (t.IsP(")")) depth--;
            if (depth > 0) continue;
            if (t.IsP("(") || t.IsP(")")) named = false;
            else if ((i == at && !t.Is("LOAD")) || t.Is("INTO") || t.Is("TABLE") || t.Is("FROM") || t.Is("USING") || t.Is("JOIN") || t.Is("STRAIGHT_JOIN") || (many && t.IsP(","))) named = true;
            else if (t.Is("SET") || t.Is("WHERE") || t.Is("SELECT") || t.Is("VALUES") || t.Is("VALUE")) yield break;
            else if (named && !(t.Kind == MySqlTokenKind.Word && Modifiers.Contains(t.Text)) && t.Kind is MySqlTokenKind.Word or MySqlTokenKind.QuotedIdent)
            {
                named = false;
                var dotted = i + 2 < code.Count && code[i + 1].IsP(".") && code[i + 2].Kind is MySqlTokenKind.Word or MySqlTokenKind.QuotedIdent;
                yield return dotted ? (MySqlTokenizer.Unquote(t), MySqlTokenizer.Unquote(code[i + 2])) : (null, MySqlTokenizer.Unquote(t));
                if (dotted) i += 2;
                if (!many) yield break;
            }
        }
    }

    static readonly HashSet<string> Modifiers = Set("LOW_PRIORITY HIGH_PRIORITY DELAYED QUICK IGNORE LATERAL");

    /// <summary>A function of the user's that the statement calls: <c>f(…)</c> or <c>db.f(…)</c>.</summary>
    static bool CallsFunction(List<MySqlToken> code, CatalogNames? catalog)
    {
        if (catalog == null) return false;
        for (var i = 1; i < code.Count; i++)
        {
            if (!code[i].IsP("(") || code[i - 1].Kind is not (MySqlTokenKind.Word or MySqlTokenKind.QuotedIdent)) continue;
            var schema = i >= 3 && code[i - 2].IsP(".") && code[i - 3].Kind is MySqlTokenKind.Word or MySqlTokenKind.QuotedIdent ? MySqlTokenizer.Unquote(code[i - 3]) : null;
            if (catalog.IsFunction(schema, MySqlTokenizer.Unquote(code[i - 1]))) return true;
        }
        return false;
    }

    /// <summary>These run the functions they call at once; EXPLAIN, PREPARE and the like do not.</summary>
    static readonly HashSet<string> Queries = Set("SELECT VALUES TABLE SET");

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

    /// <summary>
    /// False: the batch has a statement that turns the session's autocommit off, or may, and later runs on the connection begin transactions
    /// by themselves then. True: all it does is to turn it on. Null: it leaves it as it was.
    /// </summary>
    internal static bool? TurnsAutocommit(string batch)
    {
        if (!batch.Contains("autocommit", StringComparison.OrdinalIgnoreCase)) return null;
        var statements = MySqlSplitter.Split(batch, MySqlLexMode.Default)
            .SelectMany(st => MySqlLanguageService.ServerStatements(st.Tokens.Where(t => !t.IsTrivia).ToList())).Where(code => code.Count > 0).ToList();
        if (statements.Exists(code => SetsAutocommit(code, out var on) && on != true)) return false;
        return statements is [var only] && SetsAutocommit(only, out _) ? true : null; // in a block a branch may hold it
    }

    /// <summary>A name without <c>@@</c>, a scope or backticks, in capitals: <c>@@session.autocommit</c> → AUTOCOMMIT, whichever way the lexer cut it.</summary>
    static string Bare(MySqlToken t) => t.Text.TrimStart('@').Split('.')[^1].Trim('`').ToUpperInvariant();

    /// <param name="function">What makes it <see cref="WriteEffect.Possible"/> is a function a query calls.</param>
    static WriteEffect Of(List<MySqlToken> code, CatalogNames? catalog, out bool function)
    {
        function = false;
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
        if (RowWrites.Contains(verb)) return WriteEffect.Write;
        if (!Reads.Contains(verb)) return WriteEffect.Possible;
        function = Queries.Contains(verb) && CallsFunction(code, catalog);
        return function ? WriteEffect.Possible : WriteEffect.None;
    }
}
