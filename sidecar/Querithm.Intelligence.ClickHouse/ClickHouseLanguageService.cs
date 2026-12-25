using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.ClickHouse;

/// <summary>
/// ClickHouse dialect intelligence (Phase D5), on <see cref="ClickHouseTokenizer"/> tokens — never regex over query text.
/// Tier 1 completion lives in the webview; tier 2 and signature help are PostgreSQL's token-scoped engine under ClickHouse's
/// rules (names compare case-sensitively, backticks quote them, the default database is the session's). There is no ClickHouse
/// parser in the sidecar, so diagnostics stay empty and the server reports syntax errors when it runs.
/// <para>
/// The classifier finds destructive statements (DROP, TRUNCATE, DELETE / UPDATE without WHERE, ALTER … DELETE / UPDATE
/// mutations, DETACH, EXCHANGE, OPTIMIZE … DEDUPLICATE / FINAL, KILL, SYSTEM), DDL, and refuses outright what the HTTP interface
/// cannot keep or Querithm cannot read (<see cref="Refused"/>): it keeps no session between requests, so SET, USE and
/// temporary tables would silently do nothing for the next statement, and it has no transactions.
/// </para>
/// </summary>
public sealed class ClickHouseLanguageService : IDialectService
{
    static HashSet<string> Set(params string[] words) => new(words, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// L4: secrets in ClickHouse SQL. <c>IDENTIFIED [WITH method] BY 'x'</c> (CREATE / ALTER USER), <c>PASSWORD 'x'</c> /
    /// <c>password = 'x'</c> (dictionary sources, named collections), and the password, key and connection-string arguments of
    /// the table functions and engines that reach other systems.
    /// </summary>
    internal static readonly SecretRules SecretSyntax = new()
    {
        IdentifiedBy = true,
        SecretNames = new HashSet<string> { "SECRET_ACCESS_KEY", "ACCESS_KEY_ID", "ACCOUNT_KEY", "SESSION_TOKEN", "BEARER_TOKEN", "TOKEN", "CONNECTION_STRING", "SAS_TOKEN" },
        SecretArguments = new Dictionary<string, int[]>
        {
            // mysql / postgresql / mongodb('host:port', 'db', 'table', 'user', 'password', …): the user too (harmless to mask).
            // redis: the engine form Redis('host:port', db_index, 'password') and the table function redis('host:port', 'key',
            // 'structure', db_index, 'password').
            ["MYSQL"] = [3, 4], ["POSTGRESQL"] = [3, 4], ["MATERIALIZEDPOSTGRESQL"] = [3, 4], ["MONGODB"] = [3, 4], ["REDIS"] = [2, 3, 4],
            // The database engine MaterializedMySQL('host:port', 'db', 'user', 'password') and
            // ExternalDistributed('MySQL' | 'PostgreSQL', 'host:port', 'db', 'table', 'user', 'password') (QA 2026-12-09).
            ["MATERIALIZEDMYSQL"] = [2, 3], ["EXTERNALDISTRIBUTED"] = [4, 5],
            // remote('addresses', db, table | 'db.table', 'user', 'password'): position 3 is the user or the password.
            ["REMOTE"] = [3, 4], ["REMOTESECURE"] = [3, 4],
            // s3 / gcs / oss / cosn('url', 'access_key_id', 'secret_access_key', …).
            // s3's fourth argument is a session token when keys are given (or the format: masking it is harmless, QA 2026-12-09).
            ["S3"] = [1, 2, 3], ["S3CLUSTER"] = [2, 3, 4], ["GCS"] = [1, 2], ["OSS"] = [1, 2], ["COSN"] = [1, 2],
            // azureBlobStorage('connection string' | 'url', 'container', 'path', 'account_name', 'account_key', …): an Azure
            // connection string carries AccountKey / SharedAccessSignature, so the first argument is masked whatever it holds.
            ["AZUREBLOBSTORAGE"] = [0, 4], ["AZUREBLOBSTORAGECLUSTER"] = [1, 5],
            // The engines and table functions that take S3 keys or an Azure connection string the same way.
            // … and the session token after the keys, as s3 (review round 2 of the QA fix).
            ["S3QUEUE"] = [1, 2, 3], ["ICEBERG"] = [1, 2, 3], ["ICEBERGS3"] = [1, 2, 3], ["DELTALAKE"] = [1, 2, 3], ["HUDI"] = [1, 2, 3],
            ["AZUREQUEUE"] = [0, 4], ["ICEBERGAZURE"] = [0, 4], ["DELTALAKEAZURE"] = [0, 4],
            // ArrowFlight('host:port', 'dataset', 'user', 'password'); YTsaurus('url', 'path', 'oauth_token').
            ["ARROWFLIGHT"] = [2, 3], ["YTSAURUS"] = [2],
            // The *Cluster forms take the cluster name first.
            ["ICEBERGS3CLUSTER"] = [2, 3, 4], ["ICEBERGCLUSTER"] = [2, 3, 4], ["DELTALAKECLUSTER"] = [2, 3, 4], ["HUDICLUSTER"] = [2, 3, 4], ["GCSCLUSTER"] = [2, 3],
            ["ICEBERGAZURECLUSTER"] = [1, 5], ["DELTALAKEAZURECLUSTER"] = [1, 5],
        },
        ConnectionArguments = new Dictionary<string, int[]>
        {
            // A URI with user:password@ (url, mongodb's connection-string form).
            ["ODBC"] = [0], ["JDBC"] = [0], ["URL"] = [0], ["MONGODB"] = [0],
        },
        SecretPositions = CallSecretPositions,
        Extra = AuthMethodSecret,
        Triggers = ["MYSQL", "POSTGRES", "MONGO", "REDIS", "REMOTE", "S3", "GCS", "OSS", "COSN", "AZURE", "ODBC", "JDBC", "KEY", "TOKEN", "CONNECTION", "URL", "_HASH",
            "ICEBERG", "DELTA", "HUDI", "ARROW", "YTSAURUS", "EXTERNALDISTRIBUTED", "AUTHORIZATION", "COOKIE", "://"],
    };

    /// <summary>
    /// The S3-shaped functions and engines (the URL, then keys): their url's index. A call whose arguments after the URL are
    /// a format and the like holds no key (OPEN-ITEMS 2026-12-08: <c>s3('url', 'CSV', 'a String')</c> lost its format and
    /// structure in history).
    /// </summary>
    static readonly Dictionary<string, int> KeyedUrlFunctions = new(StringComparer.Ordinal)
    {
        ["S3"] = 0, ["GCS"] = 0, ["OSS"] = 0, ["COSN"] = 0, ["S3QUEUE"] = 0, ["ICEBERG"] = 0, ["ICEBERGS3"] = 0, ["DELTALAKE"] = 0, ["HUDI"] = 0,
        ["S3CLUSTER"] = 1, ["GCSCLUSTER"] = 1, ["ICEBERGS3CLUSTER"] = 1, ["ICEBERGCLUSTER"] = 1, ["DELTALAKECLUSTER"] = 1, ["HUDICLUSTER"] = 1,
    };

    /// <summary>The input / output formats a call names after its URL, as ClickHouse's own secret finder tells them from keys (and 'auto').</summary>
    static readonly HashSet<string> Formats = Set(
        "auto", "CSV", "CSVWithNames", "CSVWithNamesAndTypes", "TSV", "TSVRaw", "TSVWithNames", "TSVWithNamesAndTypes", "TabSeparated",
        "TabSeparatedRaw", "TabSeparatedWithNames", "TabSeparatedWithNamesAndTypes", "TSKV", "Template", "TemplateIgnoreSpaces",
        "CustomSeparated", "CustomSeparatedWithNames", "CustomSeparatedWithNamesAndTypes", "Values", "JSON", "JSONAsString", "JSONAsObject",
        "JSONStrings", "JSONColumns", "JSONColumnsWithMetadata", "JSONCompact", "JSONCompactStrings", "JSONCompactColumns", "JSONEachRow",
        "JSONEachRowWithProgress", "JSONStringsEachRow", "JSONCompactEachRow", "JSONCompactEachRowWithNames", "JSONCompactEachRowWithNamesAndTypes",
        "JSONCompactStringsEachRow", "JSONCompactStringsEachRowWithNames", "JSONCompactStringsEachRowWithNamesAndTypes", "JSONObjectEachRow",
        "JSONLines", "NDJSON", "BSONEachRow", "TSVWithNames", "Native", "RowBinary", "RowBinaryWithNames", "RowBinaryWithNamesAndTypes",
        "RowBinaryWithDefaults", "Parquet", "ParquetMetadata", "Arrow", "ArrowStream", "ORC", "Avro", "AvroConfluent", "Protobuf",
        "ProtobufSingle", "ProtobufList", "CapnProto", "LineAsString", "LineAsStringWithNames", "LineAsStringWithNamesAndTypes", "RawBLOB",
        "Regexp", "MsgPack", "MySQLDump", "Npy", "One", "Form", "DWARF", "Markdown", "XML", "SQLInsert", "Prometheus", "Null", "Hash");

    /// <summary>
    /// The secret positions of one call (<see cref="SecretRules.SecretPositions"/>), as ClickHouse's own
    /// <c>FunctionSecretArgumentsFinder</c> decides: for the S3-shaped calls the key id, the secret and a session token only
    /// when the call has keys (more than one argument after the URL, the first of them neither NOSIGN nor a format); a
    /// session token is the argument after the secret when it is no format. The redis table function's password is its fifth
    /// argument, the engine's its third (a number, the database index, comes second in the engine form). Null: the table's.
    /// </summary>
    static int[]? CallSecretPositions(string function, IReadOnlyList<CallArgument> args)
    {
        // Named-collection forms and trailing maps are no positional arguments.
        var n = args.Count;
        while (n > 0 && args[n - 1].Literal == null && args[n - 1].Word is { } w && (w.Equals("headers", StringComparison.OrdinalIgnoreCase) || w.Equals("extra_credentials", StringComparison.OrdinalIgnoreCase))) n--;
        static string? Text(CallArgument a) => a.Literal is { Length: >= 2 } l && l[0] == '\'' && l[^1] == '\'' ? l[1..^1] : null;
        static bool FormatLike(CallArgument a) =>
            Text(a) is { } t ? Formats.Contains(t) || t.Equals("NOSIGN", StringComparison.OrdinalIgnoreCase)
                             : a.Literal == null && a.Word is { } w && (Formats.Contains(w) || w.Equals("NOSIGN", StringComparison.OrdinalIgnoreCase));
        if (KeyedUrlFunctions.TryGetValue(function, out var url))
        {
            if (n <= url + 2 || FormatLike(args[url + 1])) return [];
            return n > url + 3 && !FormatLike(args[url + 3]) ? [url + 1, url + 2, url + 3] : [url + 1, url + 2];
        }
        if (function == "REDIS")
            // Redis('h', db_index, 'pw'): a number second; redis('h', key | 'key', 'structure', db_index, 'pw').
            // Unsure (a quoted name, a query parameter second): both, as the table had them (fail closed).
            return n < 2 ? [] : args[1].Number ? [2] : args[1].Literal != null || args[1].Word != null ? [4] : [2, 3, 4];
        return null;
    }

    /// <summary>
    /// <c>IDENTIFIED WITH plaintext_password BY 'a', bcrypt_password BY 'b'</c> (several sign-in methods, 24.9+) and
    /// <c>ssh_key BY KEY 'k'</c>: the literal after BY (or BY KEY) that follows a method name — every one, not only the first
    /// the shared IDENTIFIED rule reaches before a comma.
    /// </summary>
    static int AuthMethodSecret(IReadOnlyList<RedactToken> t, int i)
    {
        if (t[i].Kind != RedactTokenKind.String) return -1;
        // A URI that carries user:password@ wherever it stands (a dictionary SOURCE(HTTP(url '…')), a named collection).
        if (UriWithCredentials(t[i].Text)) return i;
        // headers('Authorization' = 'Bearer …') and SOURCE(HTTP(… headers(header(name 'Authorization' value '…')))): a header
        // value after a header name that names a credential.
        if (i >= 2 && t[i - 1].IsP("=") && t[i - 2].Kind == RedactTokenKind.String && CredentialHeader(t[i - 2].Text)) return i;
        if (i >= 3 && t[i - 1].Is("VALUE") && t[i - 2].Kind == RedactTokenKind.String && t[i - 3].Is("NAME") && CredentialHeader(t[i - 2].Text)) return i;
        if (i < 2) return -1;
        var by = t[i - 1].Is("KEY") && i >= 3 ? i - 2 : i - 1;
        if (!t[by].Is("BY") || by < 1 || t[by - 1].Kind != RedactTokenKind.Word) return -1;
        var method = t[by - 1].Name.ToUpperInvariant();
        return method.EndsWith("_PASSWORD", StringComparison.Ordinal) || method.EndsWith("_HASH", StringComparison.Ordinal) || method == "SSH_KEY" || method == "PASSWORD"
            ? i : -1;
    }

    /// <summary>
    /// A literal holding a URI with a credential: <c>scheme://user:password@host</c>, the password possibly holding an
    /// unencoded '/', '?' or '#' (the part before the first '@' holds a ':'; a URL with a port and an '@' further on is masked
    /// too, history only), or a query parameter that names a credential (<c>?api_key=…</c>, <c>&amp;access_token=…</c>,
    /// <c>password=</c>, <c>sig=</c>). OPEN-ITEMS 2026-12-08: both reached history unmasked. A check on one literal's own text.
    /// </summary>
    internal static bool UriWithCredentials(string literal)
    {
        var at = literal.IndexOf("://", StringComparison.Ordinal);
        if (at < 0) return false;
        var rest = literal[(at + 3)..];
        var userEnd = rest.IndexOf('@');
        if (userEnd > 0 && rest[..userEnd].Contains(':')) return true;
        var query = rest.IndexOf('?');
        if (query < 0) return false;
        foreach (var pair in rest[(query + 1)..].Split('&', '#', ';'))
        {
            var eq = pair.IndexOf('=');
            var name = (eq < 0 ? pair : pair[..eq]).Trim('\'', '"', ' ');
            if (name.Length > 0 && (CredentialHeader(name) || name.Equals("sig", StringComparison.OrdinalIgnoreCase) || name.Equals("key", StringComparison.OrdinalIgnoreCase)
                                    || name.Contains("Signature", StringComparison.OrdinalIgnoreCase) || name.Contains("Credential", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// A header name that carries a credential: Authorization, Cookie, Token, Secret, Passphrase, Credential(s), ApiKey, one
    /// ending in Key / Token / Secret / Credential(s) (X-Api-Key, client_secret), or one naming a password or passphrase
    /// (X-Auth-Password). Over-masking a non-secret header's value touches history only.
    /// </summary>
    internal static bool CredentialHeader(string literal)
    {
        var name = literal.Trim('\'', '"', '`', ' ').ToUpperInvariant();
        return name is "AUTHORIZATION" or "PROXY-AUTHORIZATION" or "COOKIE" or "TOKEN" or "SECRET" or "PASSPHRASE" or "CREDENTIAL" or "CREDENTIALS" or "APIKEY" or "API-KEY" or "API_KEY"
            || name.EndsWith("-KEY", StringComparison.Ordinal) || name.EndsWith("_KEY", StringComparison.Ordinal) || name.EndsWith("APIKEY", StringComparison.Ordinal)
            || name.EndsWith("-TOKEN", StringComparison.Ordinal) || name.EndsWith("_TOKEN", StringComparison.Ordinal) || name.EndsWith("-SECRET", StringComparison.Ordinal)
            || name.EndsWith("_SECRET", StringComparison.Ordinal) || name.Contains("PASSWORD", StringComparison.Ordinal) || name.Contains("PASSWD", StringComparison.Ordinal)
            || name.Contains("PASSPHRASE", StringComparison.Ordinal) || name.EndsWith("-CREDENTIAL", StringComparison.Ordinal) || name.EndsWith("_CREDENTIAL", StringComparison.Ordinal)
            || name.EndsWith("-CREDENTIALS", StringComparison.Ordinal) || name.EndsWith("_CREDENTIALS", StringComparison.Ordinal)
            // AccessToken, X-AuthToken, ClientSecret: a suffix without a separator (verification review; history only).
            || name.EndsWith("TOKEN", StringComparison.Ordinal) || name.EndsWith("SECRET", StringComparison.Ordinal);
    }

    public Redaction RedactSecrets(string text) =>
        SecretRedaction.MayContainSecrets(text, SecretSyntax)
            ? SecretRedaction.Apply(text, RedactTokens(ClickHouseTokenizer.TokenizeRowsToo(text)), SecretSyntax)
            : new Redaction(text, []);

    /// <summary>The significant tokens as the redactor reads them (heredocs are strings; quoted names unescaped).</summary>
    internal static List<RedactToken> RedactTokens(List<PgToken> tokens)
    {
        var list = new List<RedactToken>(tokens.Count);
        foreach (var t in tokens)
        {
            RedactTokenKind? kind = t.Kind switch
            {
                PgTokenKind.Whitespace or PgTokenKind.Comment => null,
                PgTokenKind.Word => RedactTokenKind.Word,
                PgTokenKind.QuotedIdent => RedactTokenKind.QuotedName,
                PgTokenKind.String or PgTokenKind.DollarString => RedactTokenKind.String,
                PgTokenKind.Number => RedactTokenKind.Number,
                PgTokenKind.Operator or PgTokenKind.Punct => RedactTokenKind.Punct,
                _ => RedactTokenKind.Other,
            };
            if (kind is not { } k) continue;
            var name = k switch
            {
                RedactTokenKind.Word => t.Text,
                RedactTokenKind.QuotedName => ClickHouseTokenizer.UnquoteText(t.Text),
                _ => "",
            };
            list.Add(new RedactToken(k, t.Offset, t.Length, t.Text, name));
        }
        return list;
    }

    public void Forget(string docId) => DocumentCaches.Forget(docId);

    public Classification Classify(string text)
    {
        var tokens = ClickHouseTokenizer.Tokenize(text);
        var findings = new List<DestructiveFinding>();
        var batches = new List<BatchInfo>();
        string? refusal = null;
        bool ddl = false, begins = false, ends = false;
        foreach (var st in ClickHouseTokenizer.Split(tokens))
        {
            var code = st.Where(t => !t.IsTrivia).ToList();
            if (code.Count > 0 && code[^1] is { Kind: PgTokenKind.Punct, Text: ";" }) code.RemoveAt(code.Count - 1);
            if (code.Count == 0) continue;
            var first = code[0];
            var last = code[^1];
            var length = last.Offset + last.Length - first.Offset;
            batches.Add(new BatchInfo { Index = batches.Count, StartLine = first.Line, EndLine = last.Line, StartOffset = first.Offset, Length = length });
            refusal ??= Refused(code);
            Statement(code, Excerpt(text, first, last), findings, ref ddl, ref begins, ref ends);
        }
        return new Classification
        {
            Destructive = findings.ToArray(), HasDdl = ddl, BeginsTransaction = begins, EndsTransaction = ends, Batches = batches.ToArray(),
            ParseErrors = [], Refusal = refusal,
        };
    }

    /// <summary>Words that start a DDL statement (the snapshot is read again after a run that has one).</summary>
    static readonly HashSet<string> DdlVerbs = Set("CREATE", "REPLACE", "ALTER", "DROP", "RENAME", "TRUNCATE", "ATTACH", "DETACH", "EXCHANGE", "UNDROP", "GRANT", "REVOKE", "RESTORE");

    /// <summary>OPTIMIZE too: with FINAL or DEDUPLICATE it folds or drops rows, and a plain one starts the same merges.</summary>
    static readonly HashSet<string> RowWrites = Set("INSERT", "UPDATE", "DELETE", "OPTIMIZE");
    static readonly HashSet<string> Reads = Set("SELECT", "WITH", "FROM", "EXPLAIN", "DESCRIBE", "DESC", "SHOW", "EXISTS", "CHECK", "SET", "USE", "KILL");

    /// <summary>Every statement stands on its own: Querithm refuses transactions here (<see cref="Refused"/>).</summary>
    public void ReadEffect(string batchText, BatchEffect effect)
    {
        foreach (var st in ClickHouseTokenizer.Split(ClickHouseTokenizer.Tokenize(batchText)))
        {
            var code = st.Where(t => !t.IsTrivia).SkipWhile(t => t.Text == "(").ToList();
            if (code.Count == 0 || code[0].Text == ";") continue;
            var verb = code[VerbIndex(code)].Text;
            if (code[0].Is("CREATE") && code.Count > 1 && (code[1].Is("TEMPORARY") || code[1].Is("TEMP"))) effect.Statement(WriteEffect.None);
            else effect.Statement(RowWrites.Contains(verb) || DdlVerbs.Contains(verb) ? WriteEffect.Write : Reads.Contains(verb) ? WriteEffect.None : WriteEffect.Possible);
        }
    }

    static void Statement(List<PgToken> code, string excerpt, List<DestructiveFinding> findings, ref bool ddl, ref bool begins, ref bool ends)
    {
        var first = code[0];
        void Add(string rule, string description) =>
            findings.Add(new DestructiveFinding { Rule = rule, Statement = excerpt, Line = first.Line, Column = 1, Description = description });
        // EXPLAIN never runs the statement in ClickHouse (there is no EXPLAIN ANALYZE): nothing it names is destructive.
        if (first.Is("EXPLAIN") || first.Is("DESCRIBE") || first.Is("DESC") || first.Is("SHOW") || first.Is("EXISTS") || first.Is("CHECK")) return;
        var verbAt = VerbIndex(code);
        var verb = code[verbAt];
        if (DdlVerbs.Contains(verb.Text) && verb.Kind == PgTokenKind.Word) ddl = true;
        if (verb.Is("DELETE") && !HasTopLevel(code, verbAt, "WHERE", needsOperand: true)) Add("deleteWithoutWhere", "DELETE without a WHERE clause removes every row.");
        else if (verb.Is("UPDATE") && !HasTopLevel(code, verbAt, "WHERE", needsOperand: true)) Add("updateWithoutWhere", "UPDATE without a WHERE clause changes every row.");
        else if (verb.Is("DROP")) Add("drop", $"DROP {Word(code, verbAt + 1)} permanently removes the object.");
        else if (verb.Is("TRUNCATE")) Add("truncate", "TRUNCATE removes every row.");
        else if (verb.Is("DETACH")) Add("detach", $"DETACH {Word(code, verbAt + 1)} takes the object out of the server until it is attached again (PERMANENTLY: also after a restart).");
        else if (verb.Is("EXCHANGE")) Add("alter", "EXCHANGE swaps two tables or dictionaries: each name then holds the other's data.");
        else if (verb.Is("RENAME")) Add("alter", "RENAME changes the name queries and views use to reach the object.");
        else if (verb.Is("ALTER")) Add(Mutation(code, verbAt) ?? "alter", AlterDescription(code, verbAt));
        else if (verb.Is("REPLACE") && code.Count > verbAt + 1 && (code[verbAt + 1].Is("TABLE") || code[verbAt + 1].Is("DICTIONARY") || code[verbAt + 1].Is("TEMPORARY")))
            Add("alter", $"REPLACE {Word(code, verbAt + 1)} replaces an existing object and every row it holds.");
        else if (verb.Is("CREATE") && code.Count > verbAt + 2 && code[verbAt + 1].Is("OR") && code[verbAt + 2].Is("REPLACE"))
            Add("alter", "CREATE OR REPLACE replaces an existing object (a table's rows with it).");
        else if (verb.Is("OPTIMIZE") && HasTopLevel(code, verbAt, "DEDUPLICATE")) Add("deduplicate", "OPTIMIZE … DEDUPLICATE removes rows it finds duplicated; they cannot be brought back.");
        // OPEN-ITEMS 2026-12-09 (owner's decision): OPTIMIZE … FINAL merges and rewrites every part of the table (or partition),
        // and a ReplacingMergeTree / CollapsingMergeTree / AggregatingMergeTree drops or folds rows while doing it.
        else if (verb.Is("OPTIMIZE") && HasTopLevel(code, verbAt, "FINAL")) Add("optimizeFinal", "OPTIMIZE … FINAL rewrites every part of the table (heavy on a large table), and a Replacing, Collapsing or Aggregating table drops or folds rows while merging; they cannot be brought back.");
        else if (verb.Is("KILL")) Add("kill", $"KILL {Word(code, verbAt + 1)} stops work running on the server, also work of other users.");
        // QA 2026-12-09: data copied out of the server, and tables written from a backup (CockroachDB's crdbExport / crdbRestore).
        else if (verb.Is("BACKUP")) Add("backup", "BACKUP copies data out of the server to storage outside it.");
        else if (verb.Is("RESTORE")) Add("restore", "RESTORE writes tables or whole databases from a backup (with allow_non_empty_tables, into tables that hold rows).");
        // INSERT INTO [TABLE] FUNCTION f(…).
        else if (verb.Is("INSERT") && FunctionAt(code, verbAt) is { } fn)
            Add("export", $"INSERT INTO FUNCTION {Word(code, fn + 1)} writes rows to a system outside this server.");
        else if (verb.Is("SYSTEM")) Add("system", $"SYSTEM {Word(code, verbAt + 1)} changes how the whole server runs (caches, merges, replication, shutdown).");
        else if (verb.Is("BEGIN") || (verb.Is("START") && code.Count > verbAt + 1 && code[verbAt + 1].Is("TRANSACTION"))) begins = true;
        else if (verb.Is("COMMIT") || verb.Is("ROLLBACK")) ends = true;
    }

    /// <summary>Where FUNCTION stands in <c>INSERT INTO [TABLE] FUNCTION …</c> starting at <paramref name="verbAt"/>, else null.</summary>
    static int? FunctionAt(List<PgToken> code, int verbAt)
    {
        var i = verbAt + 1;
        if (i >= code.Count || !code[i].Is("INTO")) return null;
        i++;
        if (i < code.Count && code[i].Is("TABLE")) i++;
        return i < code.Count && code[i].Is("FUNCTION") ? i : null;
    }

    /// <summary>The rule of an <c>ALTER TABLE … DELETE / UPDATE</c> mutation (rows changed in the background, no undo), else null.</summary>
    static string? Mutation(List<PgToken> code, int verbAt)
    {
        if (HasTopLevel(code, verbAt, "DELETE")) return "mutationDelete";
        if (HasTopLevel(code, verbAt, "UPDATE")) return "mutationUpdate";
        return null;
    }

    static string AlterDescription(List<PgToken> code, int verbAt) =>
        HasTopLevel(code, verbAt, "DELETE") ? "ALTER TABLE … DELETE removes the rows its WHERE matches in a background mutation that cannot be undone."
        : HasTopLevel(code, verbAt, "UPDATE") ? "ALTER TABLE … UPDATE rewrites the rows its WHERE matches in a background mutation that cannot be undone."
        : HasTopLevel(code, verbAt, "DROP") || HasTopLevel(code, verbAt, "CLEAR") ? $"ALTER {Word(code, verbAt + 1)} … DROP / CLEAR removes columns, partitions or data for good."
        : $"ALTER {Word(code, verbAt + 1)} changes an existing object.";

    /// <summary>The statement's verb: the first statement keyword after an optional WITH … clause (WITH x AS (…) SELECT …).</summary>
    static int VerbIndex(List<PgToken> code)
    {
        if (!code[0].Is("WITH")) return 0;
        var depth = 0;
        for (var i = 1; i < code.Count; i++)
        {
            var t = code[i];
            if (t.Text is "(" or "[") depth++;
            else if (t.Text is ")" or "]") depth--;
            else if (depth == 0 && (t.Is("SELECT") || t.Is("INSERT") || t.Is("DELETE") || t.Is("UPDATE"))) return i;
        }
        return 0;
    }

    /// <summary>
    /// The keyword at depth 0 after <paramref name="from"/>. With <paramref name="needsOperand"/> (WHERE), only a keyword some
    /// code follows counts: a WHERE that ends the statement is no condition.
    /// </summary>
    static bool HasTopLevel(List<PgToken> code, int from, string keyword, bool needsOperand = false)
    {
        var depth = 0;
        for (var i = from + 1; i < code.Count; i++)
        {
            if (code[i].Text is "(" or "[") depth++;
            else if (code[i].Text is ")" or "]") depth--;
            else if (depth == 0 && code[i].Is(keyword) && (!needsOperand || i + 1 < code.Count)) return true;
        }
        return false;
    }

    /// <summary>
    /// What the HTTP interface cannot do as the text expects, or Querithm cannot read: a hard refusal (no confirmation lifts
    /// it), with what to do instead. Null when the statement may run.
    /// </summary>
    internal static string? Refused(List<PgToken> code)
    {
        var first = code[0];
        if (first.Is("SET") && !(code.Count > 1 && (code[1].Is("ROLE") || code[1].Is("DEFAULT"))))
            return "SET has no effect here: ClickHouse over HTTP keeps no session between statements, so the setting would end with this statement. Add SETTINGS name = value at the end of the statement that needs it.";
        if (first.Is("SET"))
            return "SET ROLE has no effect here: ClickHouse over HTTP keeps no session between statements. Grant the role as a default role of the user instead.";
        if (first.Is("USE"))
            return "USE has no effect here: ClickHouse over HTTP keeps no session between statements. Pick the database in the toolbar, or name it in the query (database.table).";
        if (first.Is("BEGIN") || first.Is("COMMIT") || first.Is("ROLLBACK") || (first.Is("START") && code.Count > 1 && code[1].Is("TRANSACTION")))
            return "Transactions are not available for ClickHouse in Querithm: the HTTP interface keeps no session to hold one, and the server's transactions are experimental. Each statement takes effect when it runs.";
        if ((first.Is("CREATE") || first.Is("REPLACE")) && code.Count > 1 && (code[1].Is("TEMPORARY") || (code.Count > 3 && code[1].Is("OR") && code[2].Is("REPLACE") && code[3].Is("TEMPORARY"))))
            return "A temporary table would end with this statement: ClickHouse over HTTP keeps no session between statements. Create an ordinary table (ENGINE = Memory) and drop it when you are done.";
        var depth = 0;
        for (var i = 0; i < code.Count; i++)
        {
            var t = code[i];
            if (t.Text is "(" or "[") depth++;
            else if (t.Text is ")" or "]") depth--;
            else if (t.Is("INTO") && i + 1 < code.Count && code[i + 1].Is("OUTFILE"))
                return "INTO OUTFILE writes a file, which Querithm does not do from SQL. Export the results from the grid instead.";
            else if (t.Is("FROM") && i + 1 < code.Count && code[i + 1].Is("INFILE"))
                return "FROM INFILE reads a file on the computer that sends the query, which Querithm does not do from SQL. Use Import for CSV, JSON or Excel files.";
            else if (depth == 0 && t.Is("FORMAT") && i > 0 && !first.Is("INSERT") && IsFormatClause(code, i))
                return "FORMAT is not available here: Querithm reads results in ClickHouse's binary format to show them in the grid. Remove the FORMAT clause and export the results from the grid instead.";
        }
        return null;
    }

    /// <summary>
    /// FORMAT as the output clause: a format name follows it, and then the end of the statement or its SETTINGS; the word
    /// before it ends an expression (not AS, BY, SELECT, an operator, ',' or '('). A column or setting called format stays.
    /// </summary>
    static bool IsFormatClause(List<PgToken> code, int i)
    {
        if (i + 1 >= code.Count || code[i + 1].Kind is not (PgTokenKind.Word or PgTokenKind.QuotedIdent)) return false;
        if (i + 2 < code.Count && !code[i + 2].Is("SETTINGS")) return false;
        var before = code[i - 1];
        return before.Kind is not (PgTokenKind.Operator or PgTokenKind.Punct) || before.Text is ")" or "]"
            ? !(before.Is("AS") || before.Is("BY") || before.Is("SELECT") || before.Is("DISTINCT"))
            : false;
    }

    static string Word(List<PgToken> code, int i) => i < code.Count ? code[i].Text.ToUpperInvariant() : "";

    static string Excerpt(string text, PgToken first, PgToken last)
    {
        var s = text[first.Offset..(last.Offset + last.Length)];
        return s.Length > 200 ? s[..200] + "…" : s;
    }

    /// <summary>
    /// Keywords Querithm never writes as a bare name in a completion insert or a script (they start or end a clause): such a name
    /// is quoted. ClickHouse reserves few words, so this is the conservative set the explorer and completion quote.
    /// </summary>
    internal static readonly HashSet<string> ReservedWords = Set((
        "ALL AND ANTI ANY ARRAY AS ASC ASOF BETWEEN BY CASE CAST CROSS DESC DISTINCT ELSE END EXCEPT EXISTS FALSE FINAL FORMAT FROM FULL GLOBAL " +
        "GROUP HAVING ILIKE IN INNER INTERSECT INTERVAL INTO IS JOIN LEFT LIKE LIMIT NOT NULL OFFSET ON OR ORDER OUTER PASTE PREWHERE QUALIFY " +
        "RIGHT SAMPLE SELECT SEMI SETTINGS THEN TO TOP TOTALS TRUE UNION USING WHEN WHERE WINDOW WITH").Split(' '));

    static bool Plain(string name) =>
        name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$') && !ReservedWords.Contains(name);

    /// <summary>A name ClickHouse reads bare as itself: Script as writes it unquoted.</summary>
    public static bool IsPlainName(string name) => Plain(name);

    /// <summary>A name as written in generated SQL: bare when plain, else backticks.</summary>
    public static string Name(string name) => Plain(name) ? name : ClickHouseTokenizer.Quote(name);

    /// <summary>A word after a FROM item that starts a clause instead of naming the alias (FINAL, SAMPLE, PREWHERE, ARRAY JOIN, GLOBAL …).</summary>
    static bool EndsFromItem(string word, string? next) => ReservedWords.Contains(word);

    static readonly RulesCache<string> RulesByDatabase = new(CreateRules, StringComparer.Ordinal);

    internal static PgCompletionRules RulesFor(string database) => RulesByDatabase.Get(database);

    /// <summary>
    /// The rules with the server's built-in functions once they are read for <paramref name="serverVersion"/> (the snapshot's,
    /// <see cref="ClickHouseBuiltins"/>); without them until then. Keyed by both, so rules made before the read never keep an
    /// empty list for the version.
    /// </summary>
    internal static PgCompletionRules RulesFor(string database, string? serverVersion) =>
        serverVersion != null && ClickHouseBuiltins.For(serverVersion) != null ? RulesByDatabase.Get(database + VersionSeparator + serverVersion) : RulesFor(database);

    const char VersionSeparator = '\u0001';

    /// <summary>The server version of the snapshot completion reads (null without one; a failing source never fails completion).</summary>
    static string? ServerVersionOf(ISchemaSource schema, string? profileId, string? database)
    {
        try { return schema.Get(profileId, database)?.ServerVersion; }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    /// <summary>ClickHouse's system relations a script reads unqualified only through system.x: none resolve without the database.</summary>
    static readonly IReadOnlySet<string> NoUnqualified = new HashSet<string>(StringComparer.Ordinal);

    static PgCompletionRules CreateRules(string key)
    {
        var cut = key.IndexOf(VersionSeparator);
        var database = cut < 0 ? key : key[..cut];
        // Phase D5: no bundled list — the server's own functions, read live per server version (empty until then).
        return CreateRules(key, database, cut < 0 ? [] : ClickHouseBuiltins.For(key[(cut + 1)..]) ?? []);
    }

    static PgCompletionRules CreateRules(string key, string database, IReadOnlyList<SnapObject> builtins) => new()
    {
        Id = "clickhouse:" + key, Dialect = Dialect.ClickHouse, DocumentKey = "clickhouse", StarExpressions = true, BuiltinRoutines = builtins,
        // Database, table and column names are case-sensitive in ClickHouse, quoted or not.
        Names = StringComparer.Ordinal, FoldsUnquoted = false, ExactRelationNames = true, DefaultSchema = database,
        IsReserved = ReservedWords.Contains, IsPlain = Plain, DollarBodiesAreCode = false,
        Tokenize = ClickHouseTokenizer.Tokenize, Statements = (_, tokens) => ClickHouseTokenizer.Split(tokens),
        ClosedBy = ClickHouseTokenizer.OpenHeredoc,
        Unquote = ClickHouseTokenizer.UnquoteText, Delimit = ClickHouseTokenizer.Quote, NamedArguments = false,
        EndsFromItem = EndsFromItem, UnqualifiedSystemSchemas = NoUnqualified, TempTablesApart = false, OtherDatabases = OtherDatabaseNames.AreSchemas, AliasedKeepsName = true,
        Fold = static s => s,
        BuiltinTypes =
        [
            "UInt8", "UInt16", "UInt32", "UInt64", "UInt128", "UInt256", "Int8", "Int16", "Int32", "Int64", "Int128", "Int256", "Float32", "Float64",
            "BFloat16", "Decimal", "Decimal32", "Decimal64", "Decimal128", "Decimal256", "Bool", "String", "FixedString", "UUID", "Date", "Date32",
            "DateTime", "DateTime64", "Time", "Time64", "Enum8", "Enum16", "LowCardinality", "Nullable", "Array", "Tuple", "Map", "Nested", "JSON",
            "Dynamic", "Variant", "IPv4", "IPv6", "Point", "Ring", "LineString", "Polygon", "MultiPolygon", "MultiLineString",
        ],
    };

    public CompletionItem[] Complete(CompleteParams p, ISchemaSource schema, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cancel = Tier2Cancellation.Use(ct);
        using var _ = PgCompletionRules.Use(RulesFor(p.Database ?? "default", ServerVersionOf(schema, p.ProfileId, p.Database)));
        return PgTier2Completion.Complete(p, schema, ct);
    }

    public SignatureHelp Signature(SignatureParams p, ISchemaSource schema, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var cancel = Tier2Cancellation.Use(ct);
        using var _ = PgCompletionRules.Use(RulesFor(p.Database ?? "default", ServerVersionOf(schema, p.ProfileId, p.Database)));
        return PgTier2Completion.Signature(p, schema, ct);
    }

    public CheckResult Check(CheckParams p, ISchemaSource schema, CancellationToken ct) =>
        Querithm.Intelligence.PgSql.Checks.TokenChecks.Check(p, schema, RulesFor(p.Database ?? "default", ServerVersionOf(schema, p.ProfileId, p.Database)), ct);
    public Diagnostic[] Diagnostics(DiagnosticsParams p) => [];
    public FormatResult Format(FormatParams p) => new() { Text = p.Text };

    /// <summary>One region per multi-line statement.</summary>
    public FoldingRange[] Folding(FoldingParams p) =>
        ClickHouseTokenizer.Split(ClickHouseTokenizer.Tokenize(p.Text))
            .Select(st => st.Where(t => !t.IsTrivia).ToList()).Where(c => c.Count > 0 && c[^1].Line > c[0].Line)
            .Select(c => new FoldingRange { StartLine = c[0].Line, EndLine = c[^1].Line }).ToArray();
}
