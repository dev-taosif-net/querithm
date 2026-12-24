using System.Text;

namespace Querithm.Contract.Providers;

/// <summary>What the redactor needs to know about one significant token (comments and whitespace are left out).</summary>
public enum RedactTokenKind { Word, QuotedName, Variable, String, Number, Punct, Other }

/// <summary>
/// One significant token of the engine's own lexer. <paramref name="Name"/> is a word's text, a quoted name without its
/// quotes, or a variable without its sigils; empty for the other kinds.
/// </summary>
public readonly record struct RedactToken(RedactTokenKind Kind, int Offset, int Length, string Text, string Name)
{
    public bool Is(string word) => Kind == RedactTokenKind.Word && string.Equals(Name, word, StringComparison.OrdinalIgnoreCase);
    public bool IsP(string punct) => Kind == RedactTokenKind.Punct && Text == punct;
    public bool Named => Kind is RedactTokenKind.Word or RedactTokenKind.QuotedName or RedactTokenKind.Variable;
}

/// <summary>Query text with the secret literals masked, and the literals' text (to mask them in an error message too).</summary>
public readonly record struct Redaction(string Text, IReadOnlyList<string> Secrets)
{
    /// <summary>The shortest cut-off start of a secret <see cref="Mask"/> still masks (PT6-9).</summary>
    public const int TruncatedPrefix = 8;

    /// <summary>
    /// <paramref name="message"/> with every secret this redaction found replaced by <c>***</c>. Also its start (PT6-9): an
    /// engine error may quote a window of the statement that cuts the secret short (MySQL 1064's <c>near '%.80s'</c>), so as
    /// much of its start as stands somewhere goes too, when that is at least <see cref="TruncatedPrefix"/> characters and runs
    /// to a quote, to the bracket or the dots a server puts behind what it cut (Cassandra), or to the end of the message.
    /// </summary>
    public string? Mask(string? message)
    {
        if (string.IsNullOrEmpty(message)) return message;
        // Every place is looked for in the message as it came, and what they cover together is masked. Masked one after the
        // other, one secret can take away the start or the middle of another, whose rest then stays readable.
        // Every place counts, one inside another match of the same secret too (aaa stands three times in aaaaa).
        int[]? ends = null; // for each place, the end of the longest match that starts there
        foreach (var s in Secrets)
        {
            if (s.Length == 0) continue;
            var head = s.Length > TruncatedPrefix ? s[..TruncatedPrefix] : s;
            var at = message.IndexOf(head, StringComparison.Ordinal);
            if (at < 0) continue;
            // The Z algorithm: one pass, however often the secret repeats itself. message[left..right] is the secret's start as
            // far as it is known; behind it, straight on to the next place that can count.
            var own = OwnStarts(s);
            for (int left = 0, right = 0; at >= 0; at = at + 1 < right ? at + 1 : message.IndexOf(head, at + 1, StringComparison.Ordinal))
            {
                var n = at < right ? Math.Min(right - at, own[at - left]) : 0;
                while (n < s.Length && at + n < message.Length && s[n] == message[at + n]) n++;
                if (at + n > right) (left, right) = (at, at + n);
                if (n == s.Length || (n >= TruncatedPrefix && (at + n == message.Length || message[at + n] is '\'' or '"' or '`' or ']' or '…' || message.AsSpan(at + n).StartsWith("..."))))
                    (ends ??= new int[message.Length])[at] = Math.Max(ends[at], at + n);
            }
        }
        if (ends == null) return message;
        var sb = new StringBuilder(message.Length);
        for (var i = 0; i < message.Length;)
        {
            var end = ends[i];
            if (end == 0) { sb.Append(message[i++]); continue; }
            while (++i < end) end = Math.Max(end, ends[i]);
            sb.Append("***");
        }
        return sb.ToString();
    }

    /// <summary>For each place of <paramref name="secret"/> but the first, how many characters of its own start stand there.</summary>
    static int[] OwnStarts(string secret)
    {
        var own = new int[secret.Length];
        for (int i = 1, left = 0, right = 0; i < secret.Length; i++)
        {
            var n = i < right ? Math.Min(right - i, own[i - left]) : 0;
            while (i + n < secret.Length && secret[n] == secret[i + n]) n++;
            own[i] = n;
            if (i + n > right) (left, right) = (i, i + n);
        }
        return own;
    }
}

/// <summary>
/// One argument of a call, as <see cref="SecretRules.SecretPositions"/> reads it: the string literal's text when the
/// argument is one (quotes included), and the first word when it starts with one (a format name, a nested call's name).
/// </summary>
public readonly record struct CallArgument(string? Literal, string? Word, bool Number = false);

/// <summary>An engine's secret-bearing syntax, on top of the rules every engine shares (<see cref="SecretRedaction"/>).</summary>
public sealed class SecretRules
{
    /// <summary>Extra names whose string value is a secret (DuckDB KEY_ID, TOKEN …); upper case.</summary>
    public IReadOnlySet<string> SecretNames { get; init; } = new HashSet<string>();
    /// <summary>Functions whose argument at each 0-based position is a secret when it is a string literal; upper case.</summary>
    public IReadOnlyDictionary<string, int[]> SecretArguments { get; init; } = new Dictionary<string, int[]>();
    /// <summary>
    /// For a function of <see cref="SecretArguments"/> whose secret positions depend on the call (ClickHouse's
    /// <c>s3(url, format, structure)</c> holds none, <c>s3(url, key_id, secret)</c> holds two): the positions for this call,
    /// given the function's upper-case name and its arguments; null keeps the table's. OPEN-ITEMS 2026-12-08.
    /// </summary>
    public Func<string, IReadOnlyList<CallArgument>, int[]?>? SecretPositions { get; init; }
    /// <summary>
    /// Functions whose argument at each 0-based position is a connection string (OPENROWSET, dblink …): masked whole when it
    /// is a string literal that holds a credential (<see cref="SecretRedaction.HoldsCredential"/>); upper case.
    /// </summary>
    public IReadOnlyDictionary<string, int[]> ConnectionArguments { get; init; } = new Dictionary<string, int[]>();
    /// <summary>T-SQL system procedures called without parentheses: secret positional arguments and named parameters; upper case.</summary>
    public IReadOnlyDictionary<string, (int[] Positions, string[] Parameters)> SecretProcedures { get; init; } = new Dictionary<string, (int[], string[])>();
    /// <summary>MySQL / MariaDB: <c>IDENTIFIED [WITH plugin] BY | AS 'x'</c>, <c>IDENTIFIED VIA plugin USING 'x'</c>, <c>REPLACE 'old'</c>, and <c>SET PASSWORD FOR u = 'x'</c>.</summary>
    public bool IdentifiedBy { get; init; }
    /// <summary>
    /// Engine-specific rule over the significant tokens: returns the index of a secret string at <c>i</c>, or −1 (SQLite's
    /// <c>PRAGMA key = '…'</c>).
    /// </summary>
    public Func<IReadOnlyList<RedactToken>, int, int>? Extra { get; init; }
    /// <summary>Fragments the engine's extra rules fire on (with <see cref="SecretRedaction"/>'s own: see <see cref="SecretRedaction.Apply"/>).</summary>
    public string[] Triggers { get; init; } = [];
}

/// <summary>
/// L4: secrets typed in SQL (a password in ALTER LOGIN / CREATE ROLE / IDENTIFIED BY, a credential's or DuckDB secret's
/// key) become <c>&lt;redacted&gt;</c> before the text is kept anywhere — query history, the monitor's text store. It works on the
/// engine's own tokens, never on the raw text: a string literal is masked when a secret-naming word or variable stands
/// before it (with or without <c>=</c>), when it is a secret argument of a known function or procedure, or when the
/// engine's own rule says so. Everything else in the statement is kept as typed.
/// </summary>
public static class SecretRedaction
{
    /// <summary>
    /// What a secret literal becomes. Not a literal in any engine (8a review: <c>'***'</c> was one, so re-running
    /// <c>ALTER ROLE app PASSWORD '***'</c> from history set the password to <c>***</c>): <c>&lt;</c> cannot begin a
    /// value or an expression in T-SQL, PostgreSQL, MySQL / MariaDB, SQLite or DuckDB, so a re-run fails with a syntax error.
    /// </summary>
    public const string Mask = "<redacted>";

    /// <summary>Characters an engine's lexer may join with a following <c>&lt;</c> into one operator (PostgreSQL's <c>=&lt;</c>): the mask gets a space after them.</summary>
    const string OperatorChars = "=<>!~+-*/%^&|#@?:";

    /// <summary>
    /// Every rule fires on a token whose text contains one of these (case-insensitive), so a text with none of them has
    /// nothing to mask and is not tokenized at all — an exact shortcut, not a match: the decision is still made on tokens.
    /// </summary>
    static readonly System.Buffers.SearchValues<string> Triggers = System.Buffers.SearchValues.Create(
        ["PASS", "PWD", "SECRET", "PHRASE", "IDENTIFIED", "CRYPT", "PGP", "LOGIN", "APPROLE", "TOKEN", "JWT", "SALTED"], StringComparison.OrdinalIgnoreCase);

    /// <summary>What stands with KEY in a secret's name. KEY alone is in every table's text.</summary>
    static readonly System.Buffers.SearchValues<string> KeyTriggers = System.Buffers.SearchValues.Create(
        ["API", "ACCESS", "PRIVATE", "ENCRYPTION", "SIGNING", "SSH"], StringComparison.OrdinalIgnoreCase);

    /// <summary>Quick check before tokenizing: false means no rule can fire.</summary>
    public static bool MayContainSecrets(string text, SecretRules rules)
    {
        if (text.AsSpan().ContainsAny(Triggers)) return true;
        foreach (var t in rules.Triggers) if (text.Contains(t, StringComparison.OrdinalIgnoreCase)) return true;
        return text.Contains("KEY", StringComparison.OrdinalIgnoreCase) && text.AsSpan().ContainsAny(KeyTriggers)
            || text.Contains("HASH", StringComparison.OrdinalIgnoreCase) && text.Contains("PW", StringComparison.OrdinalIgnoreCase) || HoldsUriPassword(text);
    }

    /// <summary>
    /// A name that holds a secret: PASSWORD, OLD_PASSWORD, MEDIAPASSWORD, @rmtpassword, @passwd, SECRET, PASSPHRASE, PWD, and the
    /// usual ones of a user table: userpass, pass_hash, api_key, refreshToken. A bare token or key stays: it is a page's or a
    /// map's as often.
    /// </summary>
    public static bool NamesSecret(string name, SecretRules rules)
    {
        var n = name.TrimStart('@').ToUpperInvariant();
        return n.Contains("PASSWORD", StringComparison.Ordinal) || n.Contains("PASSWD", StringComparison.Ordinal)
            || n.Contains("PASSPHRASE", StringComparison.Ordinal) || n.Contains("SECRET", StringComparison.Ordinal)
            || n is "PWD" || n.StartsWith("PWD_", StringComparison.Ordinal) || n.EndsWith("_PWD", StringComparison.Ordinal)
            || rules.SecretNames.Contains(n) || IsCompound(n);
    }

    static readonly string[] Endings =
        ["APIKEY", "ACCESSKEY", "PRIVATEKEY", "ENCRYPTIONKEY", "SIGNINGKEY", "SSHKEY", "ACCESSTOKEN", "REFRESHTOKEN", "SESSIONTOKEN", "APITOKEN", "AUTHTOKEN", "BEARERTOKEN",
            "PASSCODE", "PASSHASH", "PASSKEY", "PWHASH", "SALTEDHASH", "JWT", "PWD"];

    /// <summary>Words that end in "pass" and mean no password.</summary>
    static readonly string[] OtherPasses = ["BYPASS", "COMPASS", "TRESPASS", "SURPASS", "OVERPASS", "UNDERPASS", "BOARDINGPASS", "SEASONPASS", "SKIPASS"];

    /// <summary>What follows "pass" in a password's name: pass_hash, but not pass_fail or pass_type.</summary>
    static readonly string[] BehindPass = ["HASH", "HASHED", "WORD", "CODE", "KEY", "PHRASE", "OLD", "NEW", "SALT", "ENC", "ENCRYPTED", "TEXT", "PLAIN", "VALUE", "MD5", "SHA1", "SHA256"];

    /// <summary>pass_hash, userPass2, api-key, db_pwd_old: the name's words, or how it ends without what parts them.</summary>
    static bool IsCompound(string upper)
    {
        var words = upper.Split('_', '-', ' ', '.');
        for (var i = 0; i < words.Length; i++)
            if (words[i] is "PWD" or "JWT" || words[i] == "PASS" && i + 1 < words.Length && BehindPass.Contains(words[i + 1])) return true;
        var name = string.Concat(words).TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        foreach (var e in Endings) if (name.EndsWith(e, StringComparison.Ordinal)) return true;
        return name.EndsWith("PASS", StringComparison.Ordinal) && !OtherPasses.Any(o => name.EndsWith(o, StringComparison.Ordinal));
    }

    public static Redaction Apply(string text, IReadOnlyList<RedactToken> tokens, SecretRules rules)
    {
        var secret = new SortedSet<int>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Named && NamesSecret(t.Name, rules)) ValuesOfName(tokens, i, rules, secret);
            if (t.Kind == RedactTokenKind.String && (HoldsUriPassword(t.Text) || HoldsJsonSecret(t.Text, rules))) AddRun(tokens, i, secret);
            if (t.Is("INTO") || t.Is("INSERT") || t.Is("REPLACE")) Inserted(tokens, i, rules, secret);
            if (t.Kind == RedactTokenKind.Word && i + 1 < tokens.Count && tokens[i + 1].IsP("(")
                && rules.SecretArguments.TryGetValue(t.Name.ToUpperInvariant(), out var positions))
            {
                var arguments = Arguments(tokens, i + 2, ")").ToList();
                if (rules.SecretPositions?.Invoke(t.Name.ToUpperInvariant(), arguments.Select(a => new CallArgument(
                        a.Single is { } lit ? tokens[lit].Text : null, tokens[a.Start] is { Kind: RedactTokenKind.Word } w ? w.Name : null,
                        tokens[a.Start].Kind == RedactTokenKind.Number)).ToList()) is { } own)
                    positions = own;
                foreach (var a in arguments) if (positions.Contains(a.Position) && a.Single is { } s) AddRun(tokens, s, secret);
            }
            if (t.Kind == RedactTokenKind.Word && i + 1 < tokens.Count && tokens[i + 1].IsP("(")
                && rules.ConnectionArguments.TryGetValue(t.Name.ToUpperInvariant(), out var connections))
                foreach (var a in Arguments(tokens, i + 2, ")"))
                    if (connections.Contains(a.Position) && a.Single is { } s && Run(tokens, s).Any(k => HoldsCredential(tokens[k].Text))) AddRun(tokens, s, secret);
            if (t.Kind is RedactTokenKind.Word or RedactTokenKind.QuotedName && rules.SecretProcedures.TryGetValue(t.Name.ToUpperInvariant(), out var proc)
                && !(i + 1 < tokens.Count && (tokens[i + 1].IsP("(") || tokens[i + 1].IsP("."))))
                foreach (var a in Arguments(tokens, i + 1, null))
                    if ((a.Parameter == null ? proc.Positions.Contains(a.Position) : proc.Parameters.Contains(a.Parameter.TrimStart('@').ToUpperInvariant())) && a.Single is { } s)
                        AddRun(tokens, s, secret);
            if (rules.IdentifiedBy) Identified(tokens, i, secret);
            if (rules.Extra?.Invoke(tokens, i) is int x and >= 0) AddRun(tokens, x, secret);
        }
        if (secret.Count == 0) return new Redaction(text, []);
        // Written once from the front: a script can hold tens of thousands of secrets (an import of INSERTs with a password column).
        var sb = new StringBuilder(text.Length);
        var values = new List<string>();
        var copied = 0;
        foreach (var k in secret)
        {
            var t = tokens[k];
            if (t.Kind != RedactTokenKind.String || t.Offset < copied) continue;
            values.AddRange(Inner(t.Text));
            // The whole token goes, a prefix too (N'…', E'…', X'…', $$…$$): what is left must not be a literal.
            sb.Append(text, copied, t.Offset - copied).Append(t.Offset > 0 && OperatorChars.Contains(text[t.Offset - 1]) ? " " + Mask : Mask);
            copied = t.Offset + t.Length;
            if (RestEnd(text, tokens, k) is var rest && rest > copied)
            {
                // Each part between two quotes: the server quotes the token it stopped at, or the text around it.
                values.Add(text[(t.Offset + 1)..rest].TrimEnd('\''));
                values.AddRange(text[copied..rest].Split('\''));
                foreach (var part in text[copied..rest].Split(' ', '\'')) values.Add(part);
                copied = rest;
            }
        }
        sb.Append(text, copied, text.Length - copied);
        return new Redaction(sb.ToString(), values.SelectMany(AsQuoted).Where(v => v.Length >= 3).Distinct().OrderByDescending(v => v.Length).ToArray());
    }

    /// <summary>A secret as it stands, and as a server quotes one with a line break in it: without the break, or with a blank for it.</summary>
    static IEnumerable<string> AsQuoted(string value) =>
        value.AsSpan().IndexOfAny('\r', '\n') < 0 ? [value]
            : [value, value.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal), value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ')];

    /// <summary>
    /// Where a secret ends whose apostrophe was not doubled (<c>'it's Hunter2'</c>): a word stands right against the literal, and the
    /// rest runs to the next quote, the line's end or a ';', whichever comes first. An apostrophe inside a word (<c>Bob's</c>) is no
    /// such end, and a quote that opens the next literal stays with it. The literal's own end when nothing does.
    /// </summary>
    static int RestEnd(string text, IReadOnlyList<RedactToken> tokens, int k)
    {
        var end = tokens[k].Offset + tokens[k].Length;
        if (text[end - 1] != '\'' || k + 1 >= tokens.Count || tokens[k + 1].Offset != end || tokens[k + 1].Kind is not (RedactTokenKind.Word or RedactTokenKind.Number)) return end;
        for (var at = end; ; at++)
        {
            var stop = text.AsSpan(at).IndexOfAny("'\r\n;");
            if (stop < 0) return text.Length;
            at += stop;
            if (text[at] != '\'') return at;
            if (at + 1 >= text.Length || !char.IsLetterOrDigit(text[at + 1])) return at + 1;
            if (!char.IsLetterOrDigit(text[at - 1])) return at;
        }
    }

    /// <summary>
    /// A connection-string literal that carries a credential: a password / pwd keyword, or a URI's <c>user:password@</c>.
    /// A check on one token's own text, after the lexer said it is a string.
    /// </summary>
    public static bool HoldsCredential(string literal) =>
        literal.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) || literal.Contains("PWD", StringComparison.OrdinalIgnoreCase)
        || (literal.Contains("://", StringComparison.Ordinal) && literal.Contains('@'));

    /// <summary>
    /// An address with a user's password in it, <c>scheme://user:password@host</c>, anywhere in a text. The password may hold a raw
    /// '/', '?' or '#', which belongs escaped; <c>https://h:8443/path@x</c> has a port there (the log scrubber's rule, PT6-4).
    /// </summary>
    static bool HoldsUriPassword(string text)
    {
        int tokenEnd = 0, last = -1; // the token's last '@', looked for once: a token may hold thousands of "://"
        for (var at = 0; (at = text.IndexOf("://", at, StringComparison.Ordinal)) >= 0;)
        {
            at += 3;
            var rest = text.AsSpan(at);
            var end = rest.IndexOfAny("/?#'\" \t\r\n");
            var authority = end < 0 ? rest : rest[..end];
            var user = authority.LastIndexOf('@');
            if (user > 0 && authority[..user].Contains(':')) return true;
            if (authority.IndexOf(':') is not (>= 0 and var colon) || end < 0 || rest[end] is not ('/' or '?' or '#')) continue;
            if (colon + 1 < end && !rest[(colon + 1)..end].ContainsAnyExceptInRange('0', '9')) continue; // a port
            if (at + end >= tokenEnd)
            {
                var stop = rest[end..].IndexOfAny("'\" \t\r\n");
                tokenEnd = stop < 0 ? text.Length : at + end + stop;
                last = text.LastIndexOf('@', tokenEnd - 1, tokenEnd - (at + end));
            }
            if (last > at + end) return true;
        }
        return false;
    }

    /// <summary>A literal that is a JSON document with a secret's name in it: <c>'{"password": "x"}'</c>. A function's body that only writes one is none.</summary>
    static bool HoldsJsonSecret(string literal, SecretRules rules)
    {
        // Behind the literal's own start: N', E', _utf8mb4'; $$ or $json$; Oracle's q'[ with its extra delimiter.
        var from = literal.Length == 0 ? -1 : literal[0] == '$' ? literal.IndexOf('$', 1) : literal.AsSpan(0, Math.Min(literal.Length, 40)).IndexOfAny("'\"");
        if (from < 0) return false;
        var quote = literal[from++];
        if (from > 1 && literal[from - 2] is 'q' or 'Q' && from < literal.Length && literal[from] is not ('{' or '[')) from++;
        while (from < literal.Length && char.IsWhiteSpace(literal[from])) from++;
        if (from >= literal.Length || literal[from] is not ('{' or '[')) return false;
        // The document's quotes as the literal has to write them: \" (E'…', MySQL), or "" between double quotes.
        return NamesJsonSecret(literal, from, rules)
            || literal.Contains("\\\"", StringComparison.Ordinal) && NamesJsonSecret(literal[from..].Replace("\\\"", "\"", StringComparison.Ordinal), 0, rules)
            || quote == '"' && literal.Contains("\"\"", StringComparison.Ordinal) && NamesJsonSecret(literal[from..].Replace("\"\"", "\"", StringComparison.Ordinal), 0, rules);
    }

    static bool NamesJsonSecret(string json, int start, SecretRules rules)
    {
        for (var open = json.IndexOf('"', start); open >= 0;)
        {
            var close = json.IndexOf('"', open + 1);
            while (close > 0 && IsEscaped(json, close)) close = json.IndexOf('"', close + 1);
            if (close < 0) return false;
            var next = close + 1;
            while (next < json.Length && char.IsWhiteSpace(json[next])) next++;
            if (next < json.Length && json[next] == ':' && close - open <= 128 && NamesSecret(json[(open + 1)..close], rules)) return true;
            open = json.IndexOf('"', close + 1);
        }
        return false;
    }

    static bool IsEscaped(string s, int at)
    {
        var slashes = 0;
        while (at - slashes > 0 && s[at - slashes - 1] == '\\') slashes++;
        return slashes % 2 == 1;
    }

    /// <summary>
    /// The values of an INSERT whose column names a secret: <c>INTO t (id, password) VALUES (1, 'x'), (2, 'y')</c>, or
    /// <c>SELECT 1, 'x' FROM …</c>. Read once per list, from the word before the table; every literal of the value goes.
    /// </summary>
    static void Inserted(IReadOnlyList<RedactToken> tokens, int i, SecretRules rules, SortedSet<int> secret)
    {
        // The table's name, its alias and hints. INSERT INTO is read from its INTO.
        var open = i + 1;
        while (open < tokens.Count && open <= i + 16 && !tokens[open].IsP("("))
        {
            if (tokens[open].IsP(";") || tokens[open].Is("INTO") || tokens[open].Is("VALUES") || tokens[open].Is("SELECT")) return;
            open++;
        }
        if (open >= tokens.Count || !tokens[open].IsP("(")) return;
        HashSet<int>? columns = null;
        var k = open + 1;
        for (var column = 0; k < tokens.Count && !tokens[k].IsP(")"); k++)
        {
            if (tokens[k].IsP(",")) column++;
            else if (!(tokens[k].Named || tokens[k].IsP(".")) || tokens[k - 1].Named) return; // no list of names: a call, a routine's parameters
            else if (tokens[k].Named && NamesSecret(tokens[k].Name, rules)) (columns ??= []).Add(column);
        }
        if (columns == null) return;
        // OVERRIDING SYSTEM VALUE, OUTPUT inserted.id, FORMAT stand before the values.
        var last = k + 32;
        for (k++; k < tokens.Count && !tokens[k].Is("SELECT"); k++)
        {
            if (k > last || tokens[k].IsP(";")) return;
            if ((tokens[k].Is("VALUES") || tokens[k].Is("VALUE")) && k + 1 < tokens.Count && tokens[k + 1].IsP("(")) break;
            if (tokens[k].Is("WITH")) { k = SelectOf(tokens, k + 1); break; }
        }
        if (k >= tokens.Count) return;
        if (tokens[k].Is("SELECT")) { Selected(tokens, k + 1, columns, secret); return; }
        do k = Items(tokens, k + 2, columns, secret) + 1; // behind the ')'
        while (k + 1 < tokens.Count && tokens[k].IsP(",") && tokens[k + 1].IsP("("));
    }

    /// <summary>Adds the literals of the items at the places <paramref name="wanted"/>; returns where the list ends: its ')', a ';', the next INSERT or the end.</summary>
    static int Items(IReadOnlyList<RedactToken> tokens, int k, HashSet<int> wanted, SortedSet<int> secret)
    {
        var (item, depth) = (0, 0);
        for (; k < tokens.Count && !tokens[k].IsP(";") && !IsInsert(tokens, k); k++)
        {
            var t = tokens[k];
            if (Opens(t)) depth++;
            else if (Closes(t)) { if (depth-- == 0) return k; }
            else if (depth == 0 && t.IsP(",")) item++;
            else if (t.Kind == RedactTokenKind.String && wanted.Contains(item)) secret.Add(k);
        }
        return k;
    }

    /// <summary>
    /// The same for a SELECT's list, from behind its SELECT. The rows' source holds no value of a column, and a UNION starts the
    /// next list. T-SQL parts two statements without a ';', so one ends where the next one's word stands.
    /// </summary>
    static void Selected(IReadOnlyList<RedactToken> tokens, int k, HashSet<int> wanted, SortedSet<int> secret)
    {
        var (item, depth, groups, list) = (0, 0, 0, true);
        for (; k < tokens.Count && !tokens[k].IsP(";") && !IsInsert(tokens, k); k++)
        {
            var t = tokens[k];
            if (depth > 0)
            {
                if (Opens(t)) depth++;
                else if (Closes(t)) depth--;
                else if (list && t.Kind == RedactTokenKind.String && wanted.Contains(item)) secret.Add(k);
            }
            else if (t.IsP("(") && k + 1 < tokens.Count && tokens[k + 1].Is("SELECT") && Joins(tokens[k - 1])) groups++; // UNION ALL (SELECT …)
            else if (Opens(t)) depth++;
            else if (Closes(t)) { if (groups-- == 0) return; list = false; }
            else if (t.IsP(",")) item++;
            else if (t.Is("FROM") && !tokens[k - 1].Is("DISTINCT")) list = false; // a IS DISTINCT FROM b
            else if (t.Is("SELECT"))
            {
                if (!Joins(tokens[k - 1]) && !tokens[k - 1].IsP("(")) return;
                (item, list) = (0, true);
            }
            else if (StartsStatement(tokens, k)) return;
            else if (list && t.Kind == RedactTokenKind.String && wanted.Contains(item)) secret.Add(k);
        }
    }

    static bool Opens(RedactToken t) => t.IsP("(") || t.IsP("[") || t.IsP("{");
    static bool Closes(RedactToken t) => t.IsP(")") || t.IsP("]") || t.IsP("}");

    /// <summary>The word before a further SELECT: UNION, UNION ALL, EXCEPT DISTINCT, UNION BY NAME.</summary>
    static bool Joins(RedactToken t) => t.Is("UNION") || t.Is("ALL") || t.Is("DISTINCT") || t.Is("EXCEPT") || t.Is("INTERSECT") || t.Is("MINUS") || t.Is("NAME");

    /// <summary>The next INSERT, in whatever bracket was left open before it: each list is then read once. INSERT( and REPLACE( are functions.</summary>
    static bool IsInsert(IReadOnlyList<RedactToken> tokens, int k) =>
        (tokens[k].Is("INSERT") || tokens[k].Is("INTO")) && !(k + 1 < tokens.Count && tokens[k + 1].IsP("("));

    static readonly HashSet<string> StatementWords = new(
        ["UPDATE", "DELETE", "MERGE", "REPLACE", "EXEC", "EXECUTE", "CALL", "DECLARE", "SET", "PRINT", "IF", "WHILE", "BEGIN", "COMMIT", "ROLLBACK", "RETURN", "THROW", "GO", "USE", "CREATE",
            "ALTER", "DROP", "TRUNCATE", "GRANT", "REVOKE", "DENY"], StringComparer.OrdinalIgnoreCase);

    /// <summary>A word that starts a statement, behind something that can end one: not <c>IF(</c>, not a column of that name.</summary>
    static bool StartsStatement(IReadOnlyList<RedactToken> tokens, int k) =>
        tokens[k].Kind == RedactTokenKind.Word && StatementWords.Contains(tokens[k].Name) && !(k + 1 < tokens.Count && (tokens[k + 1].IsP("(") || tokens[k + 1].IsP(",")))
        && tokens[k - 1].Kind is not (RedactTokenKind.Punct or RedactTokenKind.Other) | tokens[k - 1].IsP(")") && !tokens[k - 1].Is("AS") && !tokens[k - 1].Is("SELECT");

    /// <summary>The SELECT behind a WITH's queries, or the end when there is none.</summary>
    static int SelectOf(IReadOnlyList<RedactToken> tokens, int k)
    {
        for (var depth = 0; k < tokens.Count && !tokens[k].IsP(";") && !IsInsert(tokens, k); k++)
        {
            if (Opens(tokens[k])) depth++;
            else if (Closes(tokens[k])) { if (depth-- == 0) break; }
            else if (depth == 0 && tokens[k].Is("SELECT")) return k;
        }
        return tokens.Count;
    }

    /// <summary>
    /// PT6-11: a literal and the ones right after it, which the engine joins into one value (MySQL <c>'a' 'b'</c>,
    /// PostgreSQL <c>'a'</c> newline <c>'b'</c>): all of them are the secret.
    /// </summary>
    static IEnumerable<int> Run(IReadOnlyList<RedactToken> tokens, int first)
    {
        for (var k = first; k < tokens.Count && tokens[k].Kind == RedactTokenKind.String; k++) yield return k;
    }

    static void AddRun(IReadOnlyList<RedactToken> tokens, int first, SortedSet<int> secret)
    {
        if (secret.Contains(first)) return; // the run it is in was added to its end: a rule may name each string of a long one
        foreach (var k in Run(tokens, first)) secret.Add(k);
    }

    /// <summary>
    /// The literal at <paramref name="j"/>, after a MySQL / MariaDB character-set introducer (<c>_utf8mb4'x'</c>, PT6-11) or its
    /// <c>BINARY 'x'</c>: its index, or −1.
    /// </summary>
    static int LiteralAt(IReadOnlyList<RedactToken> tokens, int j)
    {
        if (j + 1 < tokens.Count && tokens[j].Kind == RedactTokenKind.Word && tokens[j].Name is { Length: > 1 } w && (w[0] == '_' || tokens[j].Is("BINARY"))
            && tokens[j + 1].Kind == RedactTokenKind.String)
            j++;
        return j < tokens.Count && tokens[j].Kind == RedactTokenKind.String ? j : -1;
    }

    /// <summary>
    /// Adds what a secret's name is given or compared with: <c>name = 'x'</c>, <c>name = MD5('x')</c>, <c>name = 'x' + 'y'</c>,
    /// <c>name != 'x'</c>, <c>'x' = name</c>, <c>name NOT IN ('x', 'y')</c>.
    /// </summary>
    static void ValuesOfName(IReadOnlyList<RedactToken> tokens, int i, SecretRules rules, SortedSet<int> secret)
    {
        var name = i;
        while (name >= 2 && tokens[name - 1].IsP(".") && tokens[name - 2].Named) name -= 2;
        if (name >= 2 && tokens[name - 1].IsP("=") && tokens[name - 2].Kind == RedactTokenKind.String) secret.Add(name - 2);
        if (ValueAfterName(tokens, i) is var v and >= 0) { Expression(tokens, v, rules, secret); return; }
        // Up to three operators: a lexer may give != as two, and an engine that refuses <> or == still has its text kept.
        var j = i + 1;
        while (j < tokens.Count && j <= i + 3 && tokens[j] is { Kind: RedactTokenKind.Punct or RedactTokenKind.Other, Text: "=" or "!" or "!=" or "<" or ">" or "<>" or "<=" or ">=" or "==" or "<=>" or ":=" or "=>" or "~" or "~*" or "!~" or "!~*" }) j++;
        if (j == i + 1)
        {
            if (j < tokens.Count && tokens[j].Is("NOT")) j++;
            if (j < tokens.Count && (tokens[j].Is("LIKE") || tokens[j].Is("ILIKE") || tokens[j].Is("REGEXP") || tokens[j].Is("RLIKE") || tokens[j].Is("GLOB"))) j++;
            else if (j + 1 < tokens.Count && tokens[j].Is("IN") && tokens[j + 1].IsP("("))
            {
                for (j += 2; j < tokens.Count && !tokens[j].IsP(")") && !tokens[j].IsP(";"); j++)
                    if (tokens[j].Kind == RedactTokenKind.String) secret.Add(j);
                return;
            }
            else return;
        }
        Expression(tokens, j, rules, secret);
    }

    /// <summary>The most tokens of one call or CASE that are looked through for a secret: calls in calls would be read again and again.</summary>
    const int MostTokens = 2_000;

    /// <summary>The literals a value is made of: one, a call's, the results of a CASE, and what is joined to it with <c>+</c>, <c>||</c> or <c>&amp;</c>.</summary>
    static void Expression(IReadOnlyList<RedactToken> tokens, int j, SecretRules rules, SortedSet<int> secret)
    {
        for (; j < tokens.Count; j++)
        {
            if (LiteralAt(tokens, j) is var literal and >= 0)
            {
                AddRun(tokens, literal, secret);
                for (j = literal; j < tokens.Count && tokens[j].Kind == RedactTokenKind.String;) j++;
            }
            else if (tokens[j].Is("CASE"))
            {
                for (var to = Math.Min(tokens.Count, j + MostTokens); j < to && !tokens[j].Is("END"); j++)
                    if ((tokens[j].Is("THEN") || tokens[j].Is("ELSE")) && LiteralAt(tokens, j + 1) is var result and >= 0) AddRun(tokens, result, secret);
                j++;
            }
            else if (tokens[j].Named || tokens[j].Kind == RedactTokenKind.Number || tokens[j].IsP("("))
            {
                while (j + 2 < tokens.Count && tokens[j + 1].IsP(".") && tokens[j + 2].Named) j += 2;
                var function = tokens[j].Named ? tokens[j++].Name.ToUpperInvariant() : "";
                if (function.Length == 0 && tokens[j].Kind == RedactTokenKind.Number) j++;
                if (j < tokens.Count && tokens[j].IsP("(")) j = Call(tokens, j, rules.SecretArguments.GetValueOrDefault(function), secret);
            }
            else return;
            if (j >= tokens.Count || tokens[j] is not { Kind: RedactTokenKind.Punct or RedactTokenKind.Other, Text: "+" or "||" or "&" }) return;
        }
    }

    /// <summary>The literals between two brackets, or only those of the arguments <paramref name="positions"/>; a query in them gives none. Returns the place behind.</summary>
    static int Call(IReadOnlyList<RedactToken> tokens, int open, int[]? positions, SortedSet<int> secret)
    {
        var query = open + 1 < tokens.Count && (tokens[open + 1].Is("SELECT") || tokens[open + 1].Is("WITH"));
        var (depth, position) = (0, 0);
        for (var k = open; k < tokens.Count && k < open + MostTokens && !tokens[k].IsP(";"); k++)
        {
            if (Opens(tokens[k])) depth++;
            else if (Closes(tokens[k])) { if (--depth == 0) return k + 1; }
            else if (depth == 1 && tokens[k].IsP(",")) position++;
            else if (!query && tokens[k].Kind == RedactTokenKind.String && positions?.Contains(position) != false) secret.Add(k);
        }
        return tokens.Count;
    }

    /// <summary>
    /// The string after a secret's name: <c>name 'x'</c>, <c>name = 'x'</c>, <c>name := 'x'</c>, a named argument
    /// <c>name =&gt; 'x'</c> (PL/SQL, PostgreSQL), or (a declared variable) <c>@v type(n) = 'x'</c>.
    /// </summary>
    static int ValueAfterName(IReadOnlyList<RedactToken> tokens, int i)
    {
        var j = i + 1;
        if (j < tokens.Count && (tokens[j].IsP("=") || tokens[j].IsP(":=") || tokens[j].IsP("=>"))) j++;
        else if (tokens[i].Kind == RedactTokenKind.Variable)
        {
            // DECLARE @pwd [AS] nvarchar(100) = N'…': skip the type (words and one parenthesized size) up to "=".
            var k = j;
            for (var steps = 0; k < tokens.Count && steps < 8; steps++, k++)
            {
                if (tokens[k].IsP("=")) { j = k + 1; break; }
                if (tokens[k].IsP("(")) { while (k < tokens.Count && !tokens[k].IsP(")")) k++; continue; }
                if (tokens[k].Kind != RedactTokenKind.Word) break;
            }
        }
        return LiteralAt(tokens, j);
    }

    /// <summary>MySQL / MariaDB account syntax: the string after BY / AS / USING / REPLACE within the IDENTIFIED clause, and SET PASSWORD [FOR u] = 'x'.</summary>
    static void Identified(IReadOnlyList<RedactToken> tokens, int i, SortedSet<int> secret)
    {
        var t = tokens[i];
        if (t.Is("IDENTIFIED"))
        {
            for (var k = i + 1; k < tokens.Count && k <= i + 7; k++)
            {
                if (tokens[k].IsP(",") || tokens[k].IsP(";")) break;
                if ((tokens[k].Is("BY") || tokens[k].Is("AS") || tokens[k].Is("USING") || tokens[k].Is("REPLACE"))
                    && LiteralAt(tokens, k + 1) is var v and >= 0)
                    AddRun(tokens, v, secret);
            }
        }
        else if (t.Is("PASSWORD") && i > 0 && tokens[i - 1].Is("SET"))
        {
            for (var k = i + 1; k < tokens.Count && k <= i + 8; k++)
            {
                if (tokens[k].IsP(";") || tokens[k].IsP(",")) break;
                if (!tokens[k].IsP("=")) continue;
                if (LiteralAt(tokens, k + 1) is var v and >= 0) AddRun(tokens, v, secret);
                break; // SET password = MD5('x'), name = 'y' is an UPDATE's
            }
        }
    }

    /// <param name="Start">The argument's first token (its end when the argument is empty).</param>
    readonly record struct Argument(int Position, string? Parameter, int? Single, int Start);

    /// <summary>
    /// The arguments from <paramref name="start"/>: comma-separated at depth 0, up to <paramref name="close"/> (a call) or,
    /// for a procedure called without parentheses, up to ";" or a word where no argument can continue. An argument that is
    /// string literal (possibly after <c>@name =</c>), or adjacent literals the engine joins, carries the first one's index.
    /// </summary>
    static IEnumerable<Argument> Arguments(IReadOnlyList<RedactToken> tokens, int start, string? close)
    {
        var position = 0;
        var begin = start;
        var depth = 0;
        for (var k = start; k <= tokens.Count; k++)
        {
            var end = k == tokens.Count || (depth == 0 && (close != null ? tokens[k].IsP(close) : tokens[k].IsP(";")));
            if (!end && close == null && depth == 0 && k > begin && tokens[k].Kind == RedactTokenKind.Word && !tokens[k].Is("OUTPUT") && !tokens[k].Is("OUT")
                && !tokens[k - 1].IsP("=") && !tokens[k - 1].IsP(",")) end = true; // the next statement starts
            if (end || (depth == 0 && tokens[k].IsP(",")))
            {
                string? parameter = null;
                var from = begin;
                if (k - begin >= 2 && tokens[begin].Kind == RedactTokenKind.Variable && tokens[begin + 1].IsP("=")) { parameter = tokens[begin].Name; from = begin + 2; }
                var literals = k > from;
                for (var m = from; m < k && literals; m++) literals = tokens[m].Kind == RedactTokenKind.String;
                yield return new Argument(position++, parameter, literals ? from : null, Math.Min(from, tokens.Count - 1));
                if (end) yield break;
                begin = k + 1;
                continue;
            }
            if (tokens[k].IsP("(")) depth++;
            else if (tokens[k].IsP(")")) depth--;
            if (depth < 0) yield break;
        }
    }

    /// <summary>A literal's text between its quotes, as typed and with doubled quotes undone (servers echo either in errors).</summary>
    static IEnumerable<string> Inner(string literal)
    {
        // A T-SQL name standing for a value ([Tr0ub4dor&3], a bare Summer2026): its text, so an error quoting it is masked too.
        if (literal.Length >= 2 && literal[0] == '[' && literal[^1] == ']')
        {
            var name = literal[1..^1];
            yield return name;
            if (name.Contains("]]", StringComparison.Ordinal)) yield return name.Replace("]]", "]", StringComparison.Ordinal);
            yield break;
        }
        if (literal.Length > 0 && (char.IsLetterOrDigit(literal[0]) || literal[0] == '_') && literal.IndexOfAny(['\'', '"', '$']) < 0)
        {
            yield return literal;
            yield break;
        }
        // $$pw$$ (CQL), $tag$pw$tag$ (PostgreSQL): what stands between the two delimiters, quotes and all.
        if (literal.Length > 1 && literal[0] == '$' && literal.IndexOf('$', 1) is var tagEnd and > 0)
        {
            var delimiter = literal[..(tagEnd + 1)];
            yield return literal.Length >= 2 * delimiter.Length && literal.EndsWith(delimiter, StringComparison.Ordinal)
                ? literal[delimiter.Length..^delimiter.Length] : literal[delimiter.Length..];
            yield break;
        }
        var open = literal.IndexOfAny(['\'', '"']);
        if (open < 0 || literal.Length - open < 2) yield break;
        var q = literal[open];
        var close = literal[^1] == q ? literal.Length - 1 : literal.Length;
        var raw = literal[(open + 1)..close];
        yield return raw;
        var doubled = new string(q, 2);
        if (raw.Contains(doubled, StringComparison.Ordinal)) yield return raw.Replace(doubled, q.ToString(), StringComparison.Ordinal);
    }
}
