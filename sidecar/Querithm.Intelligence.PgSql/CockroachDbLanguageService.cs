using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql;

/// <summary>
/// The CockroachDB dialect (Phase D6): the PostgreSQL scanner, splitter, completion and folding (CockroachDB speaks the
/// same lexical language: double-quoted identifiers, dollar quoting, <c>E''</c> strings, standard_conforming_strings
/// always on), plus what only CockroachDB has, read from tokens:
/// <list type="bullet">
/// <item>Statements the production guard must stop although PostgreSQL has none of them: cluster settings, BACKUP /
/// EXPORT / changefeeds / schedules (data copied out of the cluster), RESTORE and IMPORT (tables written from outside),
/// and job, query and session control (other sessions' work stopped).</item>
/// <item>TRUNCATE, IMPORT and RESTORE count as DDL: CockroachDB runs them as schema changes, and an open transaction is
/// committed before them like before any DDL (<c>autocommit_before_ddl</c>, measured v26.2), so the session's transaction
/// state and the metadata are read again after them.</item>
/// <item>A hard refusal of statements that switch the connection's database (<c>USE</c>, <c>SET database</c>): Querithm
/// keeps a pool per database, and a pooled connection left in another database would run the next tab's statements
/// there (§16 D6).</item>
/// </list>
/// Statements inside routine bodies are read by the PostgreSQL rules only: CockroachDB's PL/pgSQL cannot run the
/// statements above.
/// </summary>
public sealed class CockroachDbLanguageService : IDialectService
{
    readonly PgLanguageService _pg = new(cockroach: true);

    public const string DatabaseSwitchRefusal =
        "This statement switches the connection to another database. Querithm keeps a separate set of connections for each CockroachDB database, so a switched connection would run other statements in the wrong database: choose the database in the tab's database list instead of USE, SET database or set_config('database', …).";

    public Classification Classify(string text) => Classify(text, 0);

    /// <summary>How many <c>[ … ]</c> statement sources inside each other are read; deeper ones are read by their words only.</summary>
    internal const int MaxSourceDepth = 8;

    /// <summary>The verbs that change rows or schema: a statement source nested past <see cref="MaxSourceDepth"/> holding one is a finding (fail closed).</summary>
    static readonly string[] WriteVerbs = ["DELETE", "UPDATE", "INSERT", "UPSERT", "DROP", "TRUNCATE", "ALTER", "CREATE", "GRANT", "REVOKE", "BACKUP", "RESTORE", "IMPORT", "EXPORT", "CANCEL", "PAUSE", "RESUME", "SET", "RESET", "USE", "EXECUTE", "EXPERIMENTAL", "REFRESH", "REASSIGN"];

    /// <summary>Words after a first word that make it an expression (<c>ARRAY[update IS NULL]</c>), not a statement.</summary>
    static readonly HashSet<string> ExpressionWords = new(["IS", "ISNULL", "NOTNULL", "AND", "OR", "NOT", "IN", "LIKE", "ILIKE", "BETWEEN", "SIMILAR", "COLLATE"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Reserved words that start a statement: never a column, so whatever follows them is that statement.</summary>
    static readonly HashSet<string> ReservedStarts = new(["SELECT", "WITH", "VALUES", "TABLE"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <c>[ … ]</c> between <paramref name="open"/> and <paramref name="close"/> can hold a statement: a reserved
    /// statement word (SELECT, WITH, VALUES, TABLE) not followed by <c>,</c> or <c>.</c>; two words, as every other statement
    /// starts (<c>DELETE FROM</c>, <c>UPDATE t</c>, <c>SHOW TABLES</c>, <c>USE db</c>, a statement no list here knows);
    /// <c>EXPLAIN (…)</c>; or <c>(</c>. An array literal or subscript — <c>ARRAY[1, 2]</c>, <c>a[i + 1]</c>,
    /// <c>ARRAY[use, b]</c>, <c>a[delete - 1]</c> — is not read as a statement, but is looked into (<see cref="StatementSources"/>).
    /// </summary>
    static bool StatementLike(List<PgToken> words, int open, int close)
    {
        var first = words[open + 1];
        if (first.Text == "(" && first.Kind is PgTokenKind.Punct or PgTokenKind.Operator) return true;
        if (first.Kind != PgTokenKind.Word || open + 2 >= close) return false;
        var next = words[open + 2];
        if (ReservedStarts.Contains(first.Text)) return next.Text is not ("," or ".");
        if (first.Is("EXPLAIN") && next.Text == "(") return true;
        // UPDATE <table> … SET whatever the table is called (`UPDATE between SET`: BETWEEN is not reserved), review round 4:
        // the SET at the source's own level before any ',' (`ARRAY[update, set]` is two columns), within a table reference's
        // length (so nested `a[update[update[…` stays linear).
        if (first.Is("UPDATE") && UpdateSetFollows(words, open + 2, Math.Min(close, open + 2 + 64))) return true;
        return next.Kind == PgTokenKind.QuotedIdent || (next.Kind == PgTokenKind.Word && !ExpressionWords.Contains(next.Text));
    }

    /// <summary>
    /// SET right after a table reference at <paramref name="from"/> (before <paramref name="to"/>): <c>[ONLY] name[.name…]</c>
    /// or <c>[n AS t]</c>, then an index hint (<c>@idx</c>, <c>@[n]</c>, <c>@{…}</c>), PostgreSQL's <c>*</c> and an alias
    /// (<c>[AS] a</c>); each form ran on v26.2.13. OPEN-ITEMS 2026-12-09: any SET at the bracket's level read <c>ARRAY[update = set]</c> (two columns and an operator) as a statement.
    /// </summary>
    static bool UpdateSetFollows(List<PgToken> words, int from, int to)
    {
        static bool Name(PgToken t) => t.Kind == PgTokenKind.QuotedIdent || (t.Kind == PgTokenKind.Word && !t.Is("SET"));
        // The index past a balanced group opening at k (its closing token + 1), or -1 when it is not closed before `to`.
        int Past(int k, string open, string close)
        {
            var depth = 0;
            for (; k < to; k++)
            {
                var t = words[k];
                if (t.Kind is PgTokenKind.String or PgTokenKind.DollarString or PgTokenKind.QuotedIdent) continue;
                if (t.Text == open) depth++;
                else if (t.Text == close && --depth == 0) return k + 1;
            }
            return -1;
        }
        var i = from;
        if (i < to && words[i].Is("ONLY")) i++;
        if (i >= to) return false;
        if (words[i].Text == "[" && words[i].Kind == PgTokenKind.Punct)
        {
            if ((i = Past(i, "[", "]")) < 0) return false;
        }
        else
        {
            if (!Name(words[i])) return false;
            i++;
            while (i + 1 < to && words[i].Text == "." && Name(words[i + 1])) i += 2;
        }
        if (i < to && words[i].Text == "@")
        {
            if (i + 1 < to && words[i + 1].Text == "{") { if ((i = Past(i + 1, "{", "}")) < 0) return false; }
            else if (i + 1 < to && words[i + 1].Text == "[") { if ((i = Past(i + 1, "[", "]")) < 0) return false; }
            else if (i + 1 < to && Name(words[i + 1])) i += 2;
            else return false;
        }
        if (i < to && words[i].Text == "*" && words[i].Kind == PgTokenKind.Operator) i++;
        if (i < to && words[i].Is("AS")) i++;
        if (i < to && Name(words[i])) i++;
        return i < to && words[i].Is("SET");
    }

    /// <summary>
    /// Each <c>[ … ]</c> of the statement that can hold a statement (<see cref="StatementLike"/>) and is not inside another
    /// such one, with its matching <c>]</c> (or the statement's end), in order. A bracket that cannot hold one (an array
    /// literal or subscript) is looked into: <c>ARRAY[x, (SELECT 1 FROM [DELETE FROM t RETURNING 1])]</c> holds a source
    /// (review round 2 of the QA fix).
    /// </summary>
    internal static List<(int Open, int Close)> StatementSources(List<PgToken> words)
    {
        static bool Bracket(PgToken t, string b) => t.Text == b && t.Kind is not (PgTokenKind.String or PgTokenKind.DollarString or PgTokenKind.QuotedIdent);
        var close = new int[words.Count];
        var open = new Stack<int>();
        for (var k = 0; k < words.Count; k++)
        {
            if (Bracket(words[k], "[")) open.Push(k);
            else if (Bracket(words[k], "]") && open.Count > 0) close[open.Pop()] = k;
        }
        while (open.Count > 0) close[open.Pop()] = words.Count;
        var found = new List<(int, int)>();
        for (var k = 0; k < words.Count; k++)
        {
            if (!Bracket(words[k], "[") || close[k] <= k + 1 || !StatementLike(words, k, close[k])) continue;
            found.Add((k, close[k]));
            k = close[k]; // what is inside is read with the source
        }
        return found;
    }

    Classification Classify(string text, int depth)
    {
        var classification = _pg.Classify(text);
        var findings = new List<DestructiveFinding>();
        string? refusal = null;
        var ddl = false;
        foreach (var stmt in PgTokenizer.Statements(PgTokenizer.Tokenize(text), cockroach: true))
        {
            var outer = stmt.Where(t => !t.IsTrivia).ToList();
            if (outer.Count == 0) continue;
            // A `[ … ]` statement source runs a statement of its own (`SELECT * FROM [DELETE FROM t RETURNING 1]`): the PostgreSQL
            // rules above never see it as one, so each outermost source is read whole, as a statement, here (QA 2026-12-09).
            var read = StatementSources(outer);
            foreach (var (open, close) in read)
            {
                var from = outer[open + 1].Offset;
                var sub = text[from..(outer[close - 1].Offset + outer[close - 1].Length)];
                if (depth + 1 >= MaxSourceDepth)
                {
                    var verb = outer.Skip(open + 1).Take(close - open - 1).FirstOrDefault(t => WriteVerbs.Any(t.Is));
                    if (verb.Text != null)
                        findings.Add(new DestructiveFinding
                        {
                            Rule = "crdbNestedSource", Statement = Snippet(text, outer), Line = outer[open].Line, Column = 1,
                            Description = $"A statement nested more than {MaxSourceDepth} levels deep in [ … ] holds {verb.Text.ToUpperInvariant()}: it is not read further, so it is treated as one that changes data.",
                        });
                    continue;
                }
                var inner = Classify(sub, depth + 1);
                foreach (var f in inner.Destructive)
                    findings.Add(f with { Line = f.Line + outer[open + 1].Line - 1 });
                refusal ??= inner.Refusal;
                ddl |= inner.HasDdl;
            }
            // set_config anywhere in the statement, read once over all of it (bodies included).
            if (SetsDatabaseConfig(outer, 0)) refusal ??= DatabaseSwitchRefusal;
            // The statement itself, every statement source it holds (a CTE body `AS (…)` / `AS MATERIALIZED (…)`, and `[…]`:
            // CockroachDB runs `WITH b AS (BACKUP …) SELECT …`, measured v26.2), and then the statement a PREPARE … AS or an
            // EXPLAIN [ANALYZE] holds (CockroachDB prepares USE, SET, SET CLUSTER SETTING, BACKUP …, and EXPLAIN ANALYZE runs
            // them; measured), a few levels deep. Each is read from its first words only, by offset: no copies.
            var seen = new HashSet<(string, string)>();
            var r = 0;
            foreach (var start in StatementStarts(outer)) // in order, as read is
            {
                while (r < read.Count && read[r].Close <= start) r++;
                if (r < read.Count && start > read[r].Open) continue; // inside a source read whole, as a statement, above
                var at = start;
                for (var level = 0; at >= 0 && at < outer.Count && level < 4; at = Inner(outer, at), level++)
                {
                    // USE / SET database only where a statement starts: `WITH a AS (use int)` is a column, not a switch. CockroachDB
                    // refuses them as a statement source (measured v26.2.13: `[USE x]` and `[EXPLAIN ANALYZE SET database = x]` are
                    // errors, a CTE `AS (SET …)` returns no columns); set_config anywhere is read above.
                    if (start == 0 && SwitchesByStatement(outer, at)) refusal ??= DatabaseSwitchRefusal;
                    if (W(outer, at, "TRUNCATE") || W(outer, at, "IMPORT") || W(outer, at, "RESTORE") || W(outer, at, "REFRESH")
                        || (W(outer, at, "REASSIGN") && W(outer, at + 1, "OWNED")))
                        ddl = true;
                    if (Finding(outer, at) is { } f && seen.Add((f.Rule, f.Description)))
                        findings.Add(new DestructiveFinding { Rule = f.Rule, Statement = Snippet(text, outer), Line = outer[0].Line, Column = 1, Description = f.Description });
                }
            }
        }
        if (findings.Count == 0 && refusal == null && !ddl) return classification;
        var known = classification.Destructive.Select(f => (f.Rule, f.Description, f.Statement, f.Line)).ToHashSet();
        return classification with
        {
            Destructive = [.. classification.Destructive, .. findings.Where(f => known.Add((f.Rule, f.Description, f.Statement, f.Line)))], Refusal = classification.Refusal ?? refusal, HasDdl = classification.HasDdl || ddl,
        };
    }

    static bool W(List<PgToken> words, int i, string word) => i >= 0 && i < words.Count && words[i].Is(word);

    /// <summary>Where the statement starts (0), then each statement source inside it: after <c>[</c>, and after <c>AS (</c> / <c>MATERIALIZED (</c>.</summary>
    internal static IEnumerable<int> StatementStarts(List<PgToken> words)
    {
        yield return 0;
        for (var k = 0; k + 1 < words.Count; k++)
        {
            var source = words[k].Text == "["
                         || (words[k].Text == "(" && k > 0 && (words[k - 1].Is("AS") || words[k - 1].Is("MATERIALIZED")));
            if (source) yield return k + 1;
        }
    }

    /// <summary>
    /// Where the statement held by <c>PREPARE name [(types)] AS stmt</c> or <c>EXPLAIN [ANALYZE | ANALYSE] [VERBOSE]
    /// [(options)] stmt</c> starting at <paramref name="at"/> starts; -1 for any other statement.
    /// </summary>
    internal static int Inner(List<PgToken> words, int at)
    {
        if (W(words, at, "PREPARE"))
        {
            var depth = 0;
            for (var k = at + 1; k < words.Count; k++)
            {
                if (words[k].Text is "(" or "[") depth++;
                else if (words[k].Text is ")" or "]") { if (--depth < 0) return -1; }
                else if (depth == 0 && words[k].Is("AS")) return k + 1;
            }
            return -1;
        }
        if (!W(words, at, "EXPLAIN")) return -1;
        var i = at + 1;
        while (W(words, i, "ANALYZE") || W(words, i, "ANALYSE") || W(words, i, "VERBOSE")) i++;
        if (i < words.Count && words[i].Text == "(")
        {
            var depth = 0;
            for (; i < words.Count; i++)
            {
                if (words[i].Text == "(") depth++;
                else if (words[i].Text == ")" && --depth == 0) { i++; break; }
            }
        }
        return i < words.Count ? i : -1;
    }

    /// <summary>
    /// USE x; SET [SESSION | LOCAL] database [=|TO] x; RESET database; and a <c>set_config(…)</c> call anywhere in the
    /// statement — or in a routine or DO body it holds, read on that body's tokens — whose first argument is the literal
    /// <c>'database'</c> or anything but one plain literal (computed, or an E'' / U&amp;'' string with escapes: fail closed).
    /// CockroachDB's set_config switches the session's database as SET does (measured v26.2).
    /// </summary>
    internal static bool SwitchesDatabase(List<PgToken> words) => SetsDatabaseConfig(words, 0) || SwitchesByStatement(words, 0);

    /// <summary>How deep bodies inside bodies are read; deeper text is read as a switch (fail closed).</summary>
    const int MaxBodyDepth = 4;

    static bool SetsDatabaseConfig(List<PgToken> words, int depth)
    {
        var routine = W(words, 0, "DO") || W(words, 0, "CREATE");
        for (var k = 0; k < words.Count; k++)
        {
            var t = words[k];
            // A body (dollar-quoted, or single-quoted in a DO / CREATE FUNCTION) may call set_config when it runs.
            if (t.Kind == PgTokenKind.DollarString || (routine && t.Kind == PgTokenKind.String))
            {
                // E'…' with a backslash and U&'…' can spell set_config in escapes the body reading below does not undo: fail closed.
                if (t.Kind == PgTokenKind.String && !t.Text.StartsWith('\'') && (t.Text.Contains('\\') || t.Text.StartsWith("U&", StringComparison.OrdinalIgnoreCase)))
                    return true;
                // Adjacent literals are one value (`'SELECT set_con'⏎'fig(…)'`): their bodies are read joined.
                var body = BodyText(t);
                while (t.Kind == PgTokenKind.String && k + 1 < words.Count && words[k + 1].Kind == PgTokenKind.String) body += BodyText(words[++k]);
                if (body.Contains("set_config", StringComparison.OrdinalIgnoreCase))
                {
                    if (depth >= MaxBodyDepth) return true;
                    if (SetsDatabaseConfig(PgTokenizer.Tokenize(body).Where(x => !x.IsTrivia).ToList(), depth + 1)) return true;
                }
                continue;
            }
            if (!IsSetConfig(t) || k + 1 >= words.Count || words[k + 1].Text != "(") continue;
            if (k + 3 >= words.Count || words[k + 2].Kind != PgTokenKind.String || words[k + 3].Text != ",") return true;
            var literal = words[k + 2].Text;
            if (!literal.StartsWith('\'')) return true; // E'…', U&'…', B'…': escapes the name check cannot read
            if (string.Equals(LiteralBody(literal), "database", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>The code inside a body literal: $tag$…$tag$ without its tags, '…' with doubled quotes undone.</summary>
    static string BodyText(PgToken t)
    {
        var s = t.Text;
        if (t.Kind == PgTokenKind.DollarString)
        {
            var close = s.IndexOf('$', 1);
            return close > 0 && s.Length >= 2 * (close + 1) ? s[(close + 1)..^(close + 1)] : s;
        }
        return LiteralBody(s).Replace("''", "'");
    }

    static bool SwitchesByStatement(List<PgToken> words, int at)
    {
        if (W(words, at, "USE")) return true;
        if (!W(words, at, "SET") && !W(words, at, "RESET")) return false;
        var i = at + 1;
        if (W(words, i, "SESSION") || W(words, i, "LOCAL")) i++;
        return W(words, i, "database") || (i < words.Count && words[i].Kind == PgTokenKind.QuotedIdent && string.Equals(words[i].Text, "\"database\"", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The function name set_config, bare or quoted ("set_config" is the same function).</summary>
    static bool IsSetConfig(PgToken t) =>
        t.Is("set_config") || (t.Kind == PgTokenKind.QuotedIdent && t.Text == "\"set_config\"");

    /// <summary>A string literal's text between its quotes ('…' or E'…'), quotes doubled inside left as they are.</summary>
    static string LiteralBody(string literal)
    {
        var open = literal.IndexOf('\'');
        return open >= 0 && literal.Length >= open + 2 ? literal[(open + 1)..^1] : literal;
    }

    internal static (string Rule, string Description)? Finding(List<PgToken> words, int at)
    {
        bool At(int i, string word) => W(words, at + i, word);
        if ((At(0, "SET") || At(0, "RESET")) && At(1, "CLUSTER") && At(2, "SETTING"))
            return ("crdbClusterSetting", "SET CLUSTER SETTING changes a setting for every node and session of the cluster.");
        if (At(0, "BACKUP") || At(0, "EXPORT")
            || (At(0, "CREATE") && (At(1, "CHANGEFEED") || At(1, "SCHEDULE") || (At(1, "EXTERNAL") && At(2, "CONNECTION"))))
            || (At(0, "EXPERIMENTAL") && At(1, "CHANGEFEED")))
            return ("crdbExport", $"{Lead(words, at)} copies data out of the cluster to storage outside it.");
        if (At(0, "RESTORE"))
            return ("crdbRestore", "RESTORE writes tables or whole databases from a backup.");
        if (At(0, "IMPORT"))
            return ("crdbImport", "IMPORT loads rows from files outside the database and takes the table offline while it runs.");
        if (At(0, "CANCEL") || At(0, "PAUSE") || At(0, "RESUME"))
            return ("crdbControl", $"{Lead(words, at)} stops or changes work that other sessions or background jobs are doing.");
        return null;
    }

    static string Lead(List<PgToken> words, int at) => string.Join(' ', words.Skip(at).Take(2).Select(w => w.Text.ToUpperInvariant()));

    static string Snippet(string text, List<PgToken> words)
    {
        var from = words[0].Offset;
        var to = words[^1].Offset + words[^1].Length;
        var s = text[from..to].ReplaceLineEndings(" ");
        return s.Length > 120 ? s[..120] + "…" : s;
    }

    public CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct) => _pg.Complete(p, schema, ct);
    public CheckResult Check(CheckParams p, ISchemaSource schema, CancellationToken ct) => _pg.Check(p, schema, ct);
    public Diagnostic[] Diagnostics(DiagnosticsParams p) => _pg.Diagnostics(p);
    public FormatResult Format(FormatParams p) => _pg.Format(p);
    public SignatureHelp Signature(SignatureParams p, ISchemaSource schema, CancellationToken ct) => _pg.Signature(p, schema, ct);
    public FoldingRange[] Folding(FoldingParams p) => _pg.Folding(p);
    public Redaction RedactSecrets(string text) => CockroachDbRedaction.Redact(text);
    public void Forget(string docId) => _pg.Forget(docId);

    public void ReadEffect(string batchText, BatchEffect effect) => _pg.ReadEffect(batchText, effect);
}
