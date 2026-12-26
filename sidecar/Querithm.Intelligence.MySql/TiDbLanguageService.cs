using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.MySql;

/// <summary>
/// TiDB's language (Phase D7): MySQL's dialect read the way TiDB reads it, plus the statements only TiDB has. Built on
/// <see cref="MySqlLanguageService"/> readings, never on text matching:
/// <list type="bullet">
/// <item>TiDB runs the code inside <c>/*T! … */</c> and <c>/*T![feature] … */</c> (a feature it lacks leaves a comment) and
/// inside every <c>/*!NNNNN … */</c> whatever the version (measured on 8.5.8: <c>/*!99999 DELETE FROM t … */</c> deletes).
/// MySQL reads a <c>/*T!</c> as a comment, so a destructive statement inside one passed MySQL's guard. A text that names a
/// feature is read twice — by a TiDB that knows every feature and by one that knows none — and every finding of either counts.</item>
/// <item>Statements MySQL has not: <c>BATCH … DELETE / UPDATE / INSERT</c> (non-transactional DML, committed in pieces),
/// <c>FLASHBACK CLUSTER</c>, <c>RESTORE</c>, <c>IMPORT INTO</c>, <c>ADMIN</c> commands that change the cluster and
/// <c>SHUTDOWN</c> are destructive findings.</item>
/// <item>Storage URLs of <c>BACKUP</c>, <c>RESTORE</c>, <c>IMPORT INTO</c> and <c>LOAD DATA</c> carry cloud keys in their
/// query (<c>s3://b/p?access-key=…&amp;secret-access-key=…</c>): every such string literal is masked before text is kept.</item>
/// </list>
/// </summary>
public sealed class TiDbLanguageService : IDialectService
{
    /// <summary>TiDB's reading: its executable comments are code.</summary>
    public static readonly MySqlLexMode TiDbMode = new(TiDb: true);

    /// <summary>A TiDB that knows none of the features the text names: their comments are comments, <c>/*T! … */</c> is code.</summary>
    static readonly MySqlLexMode NoFeatures = TiDbMode with { TiDbFeatures = false };

    readonly MySqlLanguageService _tidb = new(TiDbMode);
    readonly MySqlLanguageService _noFeatures = new(NoFeatures);
    readonly MySqlLanguageService _plain = new(); // MySQL's own reading: secrets are masked in it too

    public Classification Classify(string text)
    {
        var primary = _tidb.Classify(text);
        var findings = primary.Destructive.ToList();
        var seen = new HashSet<(string, int, string)>(findings.Select(f => (f.Rule, f.Line, f.Statement)));
        void Add(DestructiveFinding f, string suffix = "")
        {
            if (seen.Add((f.Rule, f.Line, f.Statement))) findings.Add(suffix.Length == 0 ? f : f with { Description = f.Description + suffix });
        }
        var refusal = primary.Refusal;
        bool ddl = primary.HasDdl, begins = primary.BeginsTransaction, ends = primary.EndsTransaction;
        var unseen = new HashSet<BatchInfo>();
        var client = new HashSet<BatchInfo>(); // those that already TiDB's own reading, the first, does not hold by themselves
        // The text, or a part of it that starts so many lines below its top.
        void Read(string part, int above)
        {
            if (NamesFeature(part))
            {
                var other = _noFeatures.Classify(part, sent: false);
                refusal ??= other.Refusal;
                ddl |= other.HasDdl;
                begins |= other.BeginsTransaction;
                ends |= other.EndsTransaction;
                foreach (var f in other.Destructive) Add(f with { Line = f.Line + above }, " (Read with TiDB's /*T![feature] … */ comments as comments: a server without the feature skips them.)");
            }
            foreach (var mode in Readings(part))
            {
                foreach (var f in TiDbFindings(part, mode)) Add(f with { Line = f.Line + above });
                var seams = part.Length == text.Length ? new MySqlSplitter.Seams() : null;
                if (TiDbDdl(part, mode, seams)) ddl = true;
                refusal ??= UnsupportedObject(part, mode);
                if (seams == null) continue;
                var off = primary.Batches.Where(b => !seams.Hold(b.StartOffset, b.Length)).ToList();
                unseen.UnionWith(off);
                if (mode == TiDbMode) client.UnionWith(off);
            }
        }
        Read(text, 0);
        // As MySQL's classifier does: a batch that some reading of the whole text runs over is read as it is sent too.
        foreach (var b in primary.Batches.Where(unseen.Contains))
        {
            var part = text.Substring(b.StartOffset, b.Length);
            if (client.Contains(b) || NamesFeature(part) || !MySqlLanguageService.ReadsTheSameInEveryMode(part)) Read(part, b.StartLine - 1); // else the first reading above is the only one
        }
        return primary with { Destructive = findings.ToArray(), Refusal = refusal, HasDdl = ddl, BeginsTransaction = begins, EndsTransaction = ends };
    }

    /// <summary>
    /// Every reading the TiDB-only rules check: TiDB's (its comments as code) in each sql_mode reading MySQL's classifier
    /// reads (ANSI_QUOTES, NO_BACKSLASH_ESCAPES, gated versions: <see cref="MySqlLanguageService.ModesToRead"/>), and the same
    /// of a TiDB that knows no feature when the text names one. A statement only some reading sees still counts (review
    /// 2026-12-08: <c>SELECT 'x'; FLASHBACK CLUSTER …; -- '</c> under NO_BACKSLASH_ESCAPES).
    /// </summary>
    internal static IEnumerable<MySqlLexMode> Readings(string text)
    {
        var seen = new HashSet<MySqlLexMode>();
        foreach (var from in NamesFeature(text) ? [TiDbMode, NoFeatures] : new[] { TiDbMode })
            foreach (var m in MySqlLanguageService.ModesToRead(text, from))
                if (seen.Add(m)) yield return m;
    }

    /// <summary>
    /// The text holds a <c>/*T![</c>. A character check: which of them open a comment depends on the server's sql_mode, and one in
    /// a string adds a reading at most needlessly. (A <c>/*T!</c> without a feature is code on every TiDB.)
    /// </summary>
    static bool NamesFeature(string text) => text.Contains("/*T![", StringComparison.Ordinal);

    /// <summary>Whether a <c>/*T!</c> or <c>/*!</c> executable comment opens anywhere in the text, read on TiDB's tokens.</summary>
    public static bool HasExecutableComment(string text) =>
        text.Contains("/*", StringComparison.Ordinal) && HasExecutableComment(MySqlTokenizer.Tokenize(text, TiDbMode));

    public static bool HasExecutableComment(List<MySqlToken> tokens) =>
        tokens.Exists(t => t.Kind == MySqlTokenKind.Comment && (t.Text.StartsWith("/*T!", StringComparison.Ordinal) || t.Text.StartsWith("/*!", StringComparison.Ordinal)));

    /// <summary>
    /// Object kinds TiDB 8.5 does not have (its parser fails on them, or answers "Unsupported type"): refused before the text
    /// runs, with the reason, instead of the server's error.
    /// </summary>
    static readonly Dictionary<string, string> Unsupported = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PROCEDURE"] = "TiDB has no stored procedures: CREATE PROCEDURE is not supported. Run the statements directly, or from the application.",
        ["FUNCTION"] = "TiDB has no stored functions: CREATE FUNCTION is not supported. Use an expression, or a view.",
        ["TRIGGER"] = "TiDB has no triggers: CREATE TRIGGER is not supported. Do the work in the statements that change the table.",
        ["EVENT"] = "TiDB has no event scheduler: CREATE EVENT is not supported. Schedule the statement outside the database.",
    };

    /// <summary>What CREATE makes, after OR REPLACE, ALGORITHM / DEFINER / SQL SECURITY clauses and AGGREGATE.</summary>
    static readonly HashSet<string> CreatedKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "TABLE", "VIEW", "INDEX", "UNIQUE", "FULLTEXT", "SPATIAL", "DATABASE", "SCHEMA", "SEQUENCE", "USER", "ROLE", "TEMPORARY", "GLOBAL",
        "PLACEMENT", "RESOURCE", "BINDING", "TABLESPACE", "SERVER", "LOGFILE", "PROCEDURE", "FUNCTION", "TRIGGER", "EVENT",
    };

    /// <summary>The refusal for the first CREATE of an object kind TiDB lacks, read in <paramref name="mode"/>; null when none.</summary>
    static string? UnsupportedObject(string text, MySqlLexMode mode)
    {
        foreach (var code in Statements(text, mode))
        {
            if (!code[0].Is("CREATE")) continue;
            foreach (var t in code.Skip(1))
            {
                if (t.Kind != MySqlTokenKind.Word || !CreatedKinds.Contains(t.Text)) continue;
                if (Unsupported.TryGetValue(t.Text, out var why)) return why;
                break;
            }
        }
        return null;
    }

    /// <summary>The DDL statements MySQL's reading does not count (FLASHBACK, RECOVER, RESTORE, IMPORT INTO, BATCH).</summary>
    static bool TiDbDdl(string text, MySqlLexMode mode, MySqlSplitter.Seams? seams) =>
        Statements(text, mode, seams).Any(code => code.Count > 0 && (code[0].Is("FLASHBACK") || code[0].Is("RECOVER") || code[0].Is("RESTORE")));

    static IEnumerable<List<MySqlToken>> Statements(string text, MySqlLexMode mode, MySqlSplitter.Seams? seams = null)
    {
        foreach (var st in MySqlSplitter.Split(text, mode, seams: seams))
            foreach (var piece in MySqlLanguageService.ServerStatements(st.Tokens.Where(t => !t.IsTrivia).ToList()))
                if (piece.Count > 0) yield return piece;
    }

    /// <summary>Findings for the statements only TiDB has, read in <paramref name="mode"/>.</summary>
    static IEnumerable<DestructiveFinding> TiDbFindings(string text, MySqlLexMode mode)
    {
        var lineAt = LineIndex(text);
        foreach (var code in Statements(text, mode))
        {
            var verb = code[0].Text.ToUpperInvariant();
            var stmt = Shorten(text, code[0].Offset, code[^1].Offset + code[^1].Length);
            DestructiveFinding F(string rule, string description) =>
                new() { Rule = rule, Statement = stmt, Line = lineAt(code[0].Offset), Column = 1, Description = description };
            switch (verb)
            {
                // BATCH [ON col] LIMIT n [DRY RUN [QUERY]] <DML>: the DML runs as many transactions committed one by one.
                case "BATCH":
                {
                    var dml = code.FindIndex(t => t.Is("DELETE") || t.Is("UPDATE") || t.Is("INSERT") || t.Is("REPLACE"));
                    // DRY RUN only where the grammar puts it, right after LIMIT n: DRY is not reserved, so `BATCH ON dry` is a
                    // shard column (QA 2026-12-09).
                    var limit = code.FindIndex(t => t.Is("LIMIT"));
                    var dry = limit >= 0 && (dml < 0 || limit < dml) && limit + 3 < code.Count
                              && code[limit + 2].Is("DRY") && code[limit + 3].Is("RUN");
                    if (dry) break;
                    yield return F("nonTransactional", "BATCH runs the statement as many transactions that commit one by one: a failure or Cancel leaves part of it done, and none of it can be rolled back.");
                    if (dml >= 0)
                    {
                        var inner = code.GetRange(dml, code.Count - dml);
                        var innerVerb = inner[0].Text.ToUpperInvariant();
                        if (innerVerb is "DELETE" or "UPDATE" && !MySqlLanguageService.HasTopLevel(inner, innerVerb, "WHERE", needsOperand: true))
                            yield return F(innerVerb == "DELETE" ? "deleteWithoutWhere" : "updateWithoutWhere",
                                innerVerb == "DELETE" ? "DELETE without WHERE removes every row." : "UPDATE without WHERE changes every row.");
                    }
                    break;
                }
                // FLASHBACK CLUSTER TO TIMESTAMP / TSO rewinds every table of the cluster; FLASHBACK TABLE / DATABASE only
                // brings a dropped one back.
                case "FLASHBACK" when code.Any(t => t.Is("CLUSTER")):
                    yield return F("flashback", "FLASHBACK CLUSTER rewinds every database of the cluster to the given time: every change made since is lost.");
                    break;
                case "RESTORE":
                    yield return F("restore", "RESTORE writes tables from a backup over what the cluster holds.");
                    break;
                // QA 2026-12-09: data copied out of the cluster, and settings changed for every node (CockroachDB's crdbExport /
                // crdbClusterSetting).
                case "BACKUP":
                    yield return F("backup", "BACKUP copies data out of the cluster to storage outside it.");
                    break;
                case "SET" when code.Count > 1 && code[1].Is("CONFIG"):
                    yield return F("clusterConfig", "SET CONFIG changes a setting of every TiDB, TiKV or PD node of that kind in the cluster.");
                    break;
                case "IMPORT" when code.Count > 1 && code[1].Is("INTO"):
                    yield return F("import", "IMPORT INTO loads rows outside any transaction: it cannot be rolled back, and a failure can leave part of it written.");
                    break;
                // ADMIN SHOW / CHECK / CHECKSUM only read.
                case "ADMIN" when code.Count > 1 && !(code[1].Is("SHOW") || code[1].Is("CHECK") || code[1].Is("CHECKSUM")):
                    yield return F("admin", $"ADMIN {code[1].Text.ToUpperInvariant()} changes the cluster's state (DDL jobs, indexes, settings) and cannot be rolled back.");
                    break;
                case "SHUTDOWN":
                    yield return F("shutdown", "SHUTDOWN stops the TiDB server this connection is on.");
                    break;
            }
        }
    }

    public bool IsPlainQuery(string batchText, SchemaSnapshot? schema) =>
        // An executable comment reads differently on TiDB (always code) than in MySQL's reading: never stopped early.
        !HasExecutableComment(batchText) && _tidb.IsPlainQuery(batchText, schema);

    public Redaction RedactSecrets(string text)
    {
        // MySQL's secret syntax in both readings (a secret inside a /*T! comment is code to TiDB), then storage URLs.
        var a = _tidb.RedactSecrets(text);
        var b = _plain.RedactSecrets(a.Text);
        var c = RedactStorageUrls(b.Text);
        return new Redaction(c.Text, [.. a.Secrets, .. b.Secrets, .. c.Secrets]);
    }

    /// <summary>
    /// Every string literal of a BACKUP, RESTORE, IMPORT INTO or LOAD DATA statement that holds a URL (<c>://</c>) or a
    /// query (<c>?</c>): TiDB's external storage takes its keys there. In any other statement, a literal that is a URL
    /// naming a credential (<c>SET GLOBAL tidb_cloud_storage_uri = 's3://…?secret-access-key=…'</c>, QA 2026-12-09). The
    /// literal is replaced by the mask, which is not a literal, so a re-run fails instead of using a wrong location.
    /// </summary>
    internal static Redaction RedactStorageUrls(string text)
    {
        if (!(text.Contains("BACKUP", StringComparison.OrdinalIgnoreCase) || text.Contains("RESTORE", StringComparison.OrdinalIgnoreCase)
              || text.Contains("IMPORT", StringComparison.OrdinalIgnoreCase) || text.Contains("LOAD", StringComparison.OrdinalIgnoreCase)
              || text.Contains("://", StringComparison.Ordinal)))
            return new Redaction(text, []); // exact shortcut: none of the verbs and no URL, nothing to mask
        var spans = new SortedDictionary<int, int>();
        foreach (var mode in Readings(text))
            foreach (var code in Statements(text, mode))
            {
                var verb = code[0].Text.ToUpperInvariant();
                var storage = verb is "BACKUP" or "RESTORE" or "IMPORT" or "LOAD";
                foreach (var t in code)
                    if (t.Kind == MySqlTokenKind.String && (storage
                            ? t.Text.Contains("://", StringComparison.Ordinal) || t.Text.Contains('?')
                            : Querithm.Intelligence.PgSql.CockroachDbRedaction.HoldsUriCredential(t.Text)))
                        spans[t.Offset] = Math.Max(spans.GetValueOrDefault(t.Offset), t.Length);
            }
        if (spans.Count == 0) return new Redaction(text, []);
        var sb = new StringBuilder();
        var secrets = new List<string>();
        var from = 0;
        foreach (var (offset, length) in spans)
        {
            if (offset < from) continue; // inside a span already masked
            sb.Append(text, from, offset - from).Append(SecretRedaction.Mask);
            var literal = text.Substring(offset, length);
            var inner = literal.Length >= 2 ? literal[1..^1] : literal;
            if (inner.Length > 0) secrets.Add(inner);
            from = offset + length;
        }
        sb.Append(text, from, text.Length - from);
        return new Redaction(sb.ToString(), secrets);
    }

    public CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct) => _tidb.Complete(p, schema, ct);
    public SignatureHelp Signature(SignatureParams p, ISchemaSource schema, CancellationToken ct) => _tidb.Signature(p, schema, ct);
    public CheckResult Check(CheckParams p, ISchemaSource schema, CancellationToken ct) => _tidb.Check(p, schema, ct);
    public Diagnostic[] Diagnostics(DiagnosticsParams p) => _tidb.Diagnostics(p);
    public FormatResult Format(FormatParams p) => _tidb.Format(p);
    public FoldingRange[] Folding(FoldingParams p) => _tidb.Folding(p);

    public void ReadEffect(string batchText, BatchEffect effect) => _tidb.ReadEffect(batchText, effect);

    public void Forget(string docId)
    {
        _tidb.Forget(docId);
        _plain.Forget(docId);
    }

    static string Shorten(string text, int from, int to) => to - from > 200 ? text.Substring(from, 200) + "…" : text[from..to];

    static Func<int, int> LineIndex(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
        return offset =>
        {
            var idx = starts.BinarySearch(Math.Clamp(offset, 0, text.Length));
            return (idx >= 0 ? idx : ~idx - 1) + 1;
        };
    }
}
