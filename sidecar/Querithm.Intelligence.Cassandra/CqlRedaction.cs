using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// L4 for CQL (plan §8): what a script's secrets look like. The shared rules cover <c>PASSWORD = 'x'</c>,
/// <c>HASHED PASSWORD = 'x'</c> and <c>CREATE USER u WITH PASSWORD 'x'</c>; here come the map form
/// (<c>OPTIONS = {'password': 'x'}</c>, where a number or a uuid is a value too) and its element
/// (<c>SET settings['password'] = 'x'</c>, also compared: <c>!= 'x'</c>, <c>IN ('x', 'y')</c>, <c>= (text)'x'</c>), a role's password typed without single
/// quotes (the server refuses it, and the text is still kept in the history), and cqlsh's <c>LOGIN user 'x'</c>. LOGIN at
/// the start of a statement is refused before anything is sent or kept; behind a statement that has no ';' it goes along
/// with it, into the history too.
/// </summary>
internal static class CqlRedaction
{
    static readonly SecretRules Rules = new()
    {
        SecretNames = new HashSet<string> { "CREDENTIAL", "CREDENTIALS" }, IdentifiedBy = true, Extra = ExtraSecret, Triggers = ["TOKEN", "CREDENTIAL", "KEY", "LOGIN", "PASS"],
    };

    /// <summary>What <see cref="RedactToken.Name"/> of a string holds when <see cref="Tokens"/> knows it for a secret: what <see cref="Secret"/> added, and a string of an IN list.</summary>
    const string Known = "secret";

    public static Redaction Apply(string text)
    {
        if (!SecretRedaction.MayContainSecrets(text, Rules)) return new Redaction(text, []);
        var typed = new List<string>();
        var redaction = SecretRedaction.Apply(text, Tokens(CqlTokenizer.Tokenize(text), typed), Rules);
        return typed.Count == 0 ? redaction
            : redaction with { Secrets = redaction.Secrets.Concat(typed.Where(s => s.Length >= 3)).Distinct().OrderByDescending(s => s.Length).ToArray() };
    }

    /// <summary>
    /// Whether a statement may take a secret to a place where it stays, in its text or in <paramref name="values"/>, its parameters:
    /// what a trace keeps on the server. Wider than <see cref="Apply"/>: a secret's name anywhere, together with a value or a marker,
    /// is enough, and so is a comment, a string or a parameter that holds a credential.
    /// </summary>
    public static bool MayCarrySecret(string text, params IEnumerable<string?> values)
    {
        if (values.Any(v => v != null && HoldsSecret(v))) return true;
        bool named = false, value = false;
        var tokens = CqlTokenizer.Tokenize(text);
        PgToken? before = null;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var isString = t.Kind is PgTokenKind.String or PgTokenKind.DollarString;
            if ((isString || t.IsTrivia) && HoldsSecret(t.Text)) return true;
            if (t.IsTrivia) continue;
            value |= isString || t.Kind is PgTokenKind.Param or PgTokenKind.Number || t.Text == ":";
            if (HoldsSecretName(Token(t)) && !(t.Is("TOKEN") && IsCall(tokens, i, before)))
            {
                named = true;
                value |= NextText(tokens, i) == "="; // SET password = x: the server refuses it, and the trace has its text
            }
            before = t;
        }
        return (named && value) || Apply(text).Text != text;
    }

    /// <summary>A secret's name, also inside a longer one: api_tokens, "apiKeys", userpass, db_pwd_old. Not passenger or passed.</summary>
    static bool HoldsSecretName(RedactToken t)
    {
        if (IsSecretKey(t)) return true;
        if (!t.Named) return false;
        var words = t.Name.ToUpperInvariant().Split('_', '-');
        var name = string.Concat(words);
        return words.Contains("PASS") || name.TrimEnd("0123456789".ToCharArray()).EndsWith("PASS", StringComparison.Ordinal) || InName.Any(n => name.Contains(n, StringComparison.Ordinal));
    }

    static readonly string[] InName =
        ["TOKEN", "CREDENTIAL", "APIKEY", "ACCESSKEY", "PRIVATEKEY", "ENCRYPTIONKEY", "SIGNINGKEY", "SSHKEY", "CLIENTKEY", "PWD", "PASSCODE", "PASSHASH", "PASSKEY", "PWHASH", "SALTEDHASH", "JWT"];

    /// <summary>token(id): the function, and not a table: INSERT INTO [ks.]token (id, …).</summary>
    static bool IsCall(List<PgToken> tokens, int i, PgToken? before)
    {
        if (before is { } b && (b.Is("INTO") || b.Text == ".")) return false;
        return NextText(tokens, i) == "(";
    }

    /// <summary>The text of the next token that is no blank and no comment.</summary>
    static string NextText(List<PgToken> tokens, int i)
    {
        do i++; while (i < tokens.Count && tokens[i].IsTrivia);
        return i < tokens.Count ? tokens[i].Text : "";
    }

    /// <summary>
    /// A text with a credential in it, JSON with a secret's name ('{"apiToken": "x"}'), or such a name and its value: the map
    /// {'api_token': 'x'} of a parameter, token=x in a comment.
    /// </summary>
    static bool HoldsSecret(string text)
    {
        var json = text.Contains('"');
        return SecretRedaction.HoldsCredential(text) || InText.Any(n => json ? text.Contains(n, StringComparison.OrdinalIgnoreCase) : HasValue(text, n));
    }

    /// <summary>Whether a name that holds <paramref name="name"/> stands before = or : in the text.</summary>
    static bool HasValue(string text, string name)
    {
        for (var at = 0; (at = text.IndexOf(name, at, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            // The rest of the name, the quote that closes it, then = or :.
            for (at += name.Length; at < text.Length && (char.IsLetterOrDigit(text[at]) || text[at] is '_' or '-');) at++;
            while (at < text.Length && (char.IsWhiteSpace(text[at]) || text[at] is '\'' or '\\')) at++;
            if (at < text.Length && text[at] is '=' or ':') return true;
        }
        return false;
    }

    static readonly string[] InText =
        ["PASS", "SECRET", "TOKEN", "CREDENTIAL", "API_KEY", "API-KEY", "APIKEY", "ACCESS_KEY", "ACCESS-KEY", "ACCESSKEY", "PRIVATE_KEY", "PRIVATE-KEY", "PRIVATEKEY",
            "ENCRYPTION_KEY", "ENCRYPTIONKEY", "SIGNING_KEY", "SIGNINGKEY", "SSH_KEY", "SSHKEY", "PWHASH", "PW_HASH", "SALTED_HASH", "SALTEDHASH", "JWT"];

    /// <summary>The words that can stand between a table, column or role called login and a string.</summary>
    static readonly HashSet<string> AfterName = new(["LIKE", "CONTAINS", "BETWEEN", "AS", "USING", "TO", "FROM", "OF"], StringComparer.OrdinalIgnoreCase);

    static int ExtraSecret(IReadOnlyList<RedactToken> t, int i)
    {
        if (t[i].Kind != RedactTokenKind.String) return -1;
        if (t[i].Name == Known) return i;
        if (i < 2) return -1;
        if (IsMapValue(t, i)) return i;
        // LOGIN user 'x' in the middle of a line: no command to cqlsh, and still a password. Not a column's login LIKE 'x%'.
        return t[i - 2].Is("LOGIN") && (t[i - 1].Named || t[i - 1].Kind == RedactTokenKind.String)
            && !(t[i - 1].Kind == RedactTokenKind.Word && AfterName.Contains(t[i - 1].Name))
            // INSERT INTO [ks.]login JSON '…': elsewhere json is a user like any other.
            && !(t[i - 1].Is("JSON") && i > 2 && (t[i - 3].Is("INTO") || t[i - 3].IsP("."))) ? i : -1;
    }

    /// <summary>
    /// A map key whose value signs someone in: {'password': 'x'}, and a type literal's {password: 'x'}. Wider than a column's
    /// name may be (<see cref="SecretRedaction.NamesSecret"/>): what a role manager takes in OPTIONS is up to the plugin. An
    /// ordinary option (<c>class</c>, <c>case_sensitive</c>) stays, and so do <c>key</c> and <c>sort_key</c>, which any map
    /// may have.
    /// </summary>
    static bool IsSecretKey(RedactToken t)
    {
        if ((t.Named ? t.Name : t.Kind == RedactTokenKind.String ? t.Text.Trim('\'', '$', ' ') : null) is not { } key) return false;
        if (SecretRedaction.NamesSecret(key, Rules)) return true;
        var k = key.ToUpperInvariant().Replace('-', '_');
        if (k is "PASS" || k.EndsWith("_PASS", StringComparison.Ordinal)) return true;
        k = k.Replace("_", "", StringComparison.Ordinal);
        return SecretEndings.Any(e => k.EndsWith(e, StringComparison.Ordinal));
    }

    static readonly string[] SecretEndings = ["TOKEN", "CREDENTIAL", "CREDENTIALS", "APIKEY", "ACCESSKEY", "PRIVATEKEY"];

    /// <summary>The significant tokens as the redactor reads them.</summary>
    /// <param name="typed">Takes what a server error may quote of a secret that is no string (<see cref="Secret"/>).</param>
    static List<RedactToken> Tokens(List<PgToken> tokens, List<string> typed)
    {
        var list = new List<RedactToken>(tokens.Count);
        var statement = 0; // the place of the statement's first token in the list
        var depth = 0;
        var role = false; // a CREATE or ALTER of a ROLE or USER stands before
        var secrets = 0; // the depth inside m['password'] IN ( … ), else 0
        var wrapped = -1; // the depth at which a secret's value began that is a call or stands in brackets, -textAsBlob('x'), else -1
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.IsTrivia) continue;
            var value = IsMapValue(list, list.Count);
            // The value is missing, and the next line is a LOGIN with a user and a password.
            var missing = (value || (role && IsRolePassword(list))) && IsLoginLine(tokens, i);
            // In the list, not a marker's name (:old), nor a reserved word: a list without its ')' would take the rest of the statement.
            if ((missing ? -1 : value || (secrets > 0 && depth == secrets && !list[^1].IsP(":") && !(t.Kind == PgTokenKind.Word && CqlKeywords.IsReserved(t.Text))) ? MapValueEnd(tokens, i) : role && IsRolePassword(list) ? RolePasswordEnd(tokens, i) : -1) is var end and > 0)
            {
                Secret(tokens, i, end, list, typed);
                if (secrets > 0) depth += Open(tokens, i, end); // its brackets close later: that is not the end of the list
                i = end - 1;
                continue;
            }
            if (wrapped >= 0 && depth <= wrapped && EndsValue(t)) wrapped = -1;
            else if (value && !missing && wrapped < 0 && (t.Text is "(" or "[" or "{" || t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent or PgTokenKind.Operator)) wrapped = depth;
            var command = missing || t.Is("LOGIN") && (list.Count == statement || (depth == 0 && StartsLine(tokens, i) && IsCommand(list, statement, tokens, i)));
            role |= (t.Is("ROLE") || t.Is("USER")) && list.Count > 0 && (list[^1].Is("CREATE") || list[^1].Is("ALTER"));
            var opensSecrets = secrets == 0 && t.Text == "(" && list.Count > 0 && list[^1].Is("IN") && IsSecretElement(list, list.Count - (list.Count > 1 && list[^2].Is("NOT") ? 3 : 2));
            list.Add(t.Kind is PgTokenKind.String or PgTokenKind.DollarString && (secrets > 0 || (wrapped >= 0 && !IsKey(tokens, i, list)) || IsCompared(list, list.Count)) ? Token(t) with { Name = Known } : Token(t));
            if (command) i = Login(tokens, i, list, typed);
            if (t.Kind != PgTokenKind.Punct) continue;
            if (t.Text is "(" or "[" or "{") depth++;
            else if (t.Text is ")" or "]" or "}") depth = Math.Max(0, depth - 1);
            else if (t.Text == ";") (statement, depth, role, wrapped) = (list.Count, 0, false, -1);
            secrets = opensSecrets ? depth : depth < secrets ? 0 : secrets;
        }
        return list;
    }

    /// <summary>Behind a value at its own depth: the next one, the bracket around it, or the clause that follows.</summary>
    static bool EndsValue(PgToken t) =>
        t.Kind == PgTokenKind.Punct && t.Text is "," or ")" or "]" or "}" or ";" || t.Kind == PgTokenKind.Word && CqlKeywords.IsReserved(t.Text) || t.Is("LOGIN");

    /// <summary>The string is a map's key, <c>'token': …</c> or <c>m['token']</c>, and no value.</summary>
    static bool IsKey(List<PgToken> tokens, int i, List<RedactToken> before) =>
        NextText(tokens, i) == ":" || before.Count > 1 && before[^1].IsP("[") && before[^2].Named && NextText(tokens, i) == "]";

    /// <summary>What comes at <paramref name="i"/> is what a secret element is compared with by a word: <c>m['password'] LIKE 'x%'</c>, <c>BETWEEN 'a' AND 'b'</c>.</summary>
    static bool IsCompared(List<RedactToken> t, int i) =>
        i > 3 && ((t[i - 1].Is("LIKE") || t[i - 1].Is("BETWEEN") || t[i - 1].Is("CONTAINS")) && IsSecretElement(t, i - 2)
                  || i > 5 && t[i - 1].Is("AND") && t[i - 3].Is("BETWEEN") && IsSecretElement(t, i - 4));

    static RedactToken Token(PgToken t)
    {
        var kind = t.Kind switch
        {
            PgTokenKind.Word => RedactTokenKind.Word,
            PgTokenKind.QuotedIdent => RedactTokenKind.QuotedName,
            PgTokenKind.String or PgTokenKind.DollarString => RedactTokenKind.String,
            PgTokenKind.Number => RedactTokenKind.Number,
            PgTokenKind.Operator or PgTokenKind.Punct => RedactTokenKind.Punct,
            _ => RedactTokenKind.Other,
        };
        return new RedactToken(kind, t.Offset, t.Length, t.Text, kind switch { RedactTokenKind.Word => t.Text, RedactTokenKind.QuotedName => CqlTokenizer.NameOf(t), _ => "" });
    }

    /// <summary>
    /// Adds the tokens from <paramref name="from"/> up to <paramref name="to"/> as one string, which is all the redactor
    /// masks. To the server they are several tokens (Summer2026-prod is three), and its error puts brackets around the one it
    /// stopped at: each goes to <paramref name="typed"/>, a comment too (Hunter2--Xy99 holds one to the server), except CQL's
    /// reserved words, which say nothing about the password.
    /// </summary>
    static void Secret(List<PgToken> tokens, int from, int to, List<RedactToken> list, List<string> typed)
    {
        var run = tokens.GetRange(from, to - from);
        var text = string.Concat(run.Select(t => t.Text));
        list.Add(new RedactToken(RedactTokenKind.String, tokens[from].Offset, text.Length, text, Known));
        typed.Add(text);
        foreach (var t in run)
            if (t.Kind != PgTokenKind.Whitespace && !(t.Kind == PgTokenKind.Word && CqlKeywords.IsReserved(t.Text))) typed.Add(t.Text.Trim('\'', '"', '$'));
    }

    // ---- values that are no string: {'password': 123}, PASSWORD = "x" ----

    /// <summary>
    /// What stands at <paramref name="i"/> is the value of a secret key, or is compared with it: {'password': _},
    /// m['password'] = _, m['password'] != _; each also behind a cast, (text)_. Up to three operators: the server refuses &lt;&gt;
    /// and ==, two tokens each, and a password without quotes that begins like one, and the text is still kept.
    /// </summary>
    static bool IsMapValue(IReadOnlyList<RedactToken> t, int i)
    {
        if (i > 2 && t[i - 1].IsP(")") && t[i - 2].Named && t[i - 3].IsP("(")) i -= 3;
        var at = i - 1;
        while (at > 1 && at > i - 4 && t[at] is { Kind: RedactTokenKind.Punct, Text: "=" or "!=" or "<" or ">" or "<=" or ">=" or "+=" or "-=" }) at--;
        return at > 0 && ((t[at].IsP(":") && IsSecretKey(t[at - 1])) || (at < i - 1 && IsSecretElement(t, at)));
    }

    /// <summary>The ']' at <paramref name="at"/> ends the element of a secret key: m['password'].</summary>
    static bool IsSecretElement(IReadOnlyList<RedactToken> t, int at) => at > 1 && t[at].IsP("]") && t[at - 2].IsP("[") && IsSecretKey(t[at - 1]);

    /// <summary>
    /// The end of a number, a uuid, a quoted name or a bare word that is a whole map value, or of what starts with a sign or a
    /// character CQL refuses, a blank behind it or not; -1 for anything else: a string, a marker, a call, true and false,
    /// <c>&lt;redacted&gt;</c> (a statement from the history is masked again). Up to the next blank: a comment without one
    /// before it is a part of what was typed (Hunter2--Xy99).
    /// </summary>
    static int MapValueEnd(List<PgToken> tokens, int i)
    {
        string At(int k) => k >= 0 && k < tokens.Count ? tokens[k].Text : "";
        bool IsCall(int k) => tokens[k].Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent && (At(k + 1) == "(" || (At(k + 1) == "." && At(k + 3) == "(")); // uuid(), system.uuid()
        var t = tokens[i];
        var start = i;
        if (t.Kind == PgTokenKind.Operator && (t.Text is "-" or "+" or "*" or "/" or "%" || CqlTokenizer.IsRefused(t)))
        {
            var next = i + 1;
            while (next < tokens.Count && tokens[next].IsTrivia) next++;
            if (next < tokens.Count)
            {
                if (IsNextSecret(tokens, next)) return -1;
                if (IsLoginLine(tokens, next)) return i + 1;
                if (t.Text == "-" && (tokens[next].Kind == PgTokenKind.Param || tokens[next].Text == ":" || IsCall(next))) return -1; // CQL has a minus before these
                if (tokens[next].Kind is PgTokenKind.Number or PgTokenKind.QuotedIdent or PgTokenKind.String or PgTokenKind.DollarString
                    || (tokens[next].Kind == PgTokenKind.Word && !CqlKeywords.IsReserved(tokens[next].Text))) start = next;
            }
        }
        else if (t.Kind is not (PgTokenKind.Number or PgTokenKind.QuotedIdent or PgTokenKind.Word) || IsCall(i) || IsNextSecret(tokens, i) || t.Is("TRUE") || t.Is("FALSE") || t.Is("NULL")
            || (t.Is("redacted") && At(i - 1) == "<" && At(i + 1) is ">" or ">=")) return -1;
        var end = start + 1;
        for (var open = 0; end < tokens.Count && tokens[end].Kind != PgTokenKind.Whitespace && tokens[end].Text != ";"; end++)
        {
            if (open == 0 && tokens[end].Text is "," or "}" or ")") break;
            open = Math.Max(0, open + Bracket(tokens[end]));
        }
        return end;
    }

    /// <summary>
    /// At <paramref name="k"/> stands the name of the next secret, <c>token: …</c> or <c>m['token'] = …</c>, and not a value: the one
    /// before is missing. Taken for it, the name would be masked and the secret behind it not.
    /// </summary>
    static bool IsNextSecret(List<PgToken> tokens, int k)
    {
        int After(int j) { do j++; while (j < tokens.Count && tokens[j].IsTrivia); return j; }
        string At(int j) => j < tokens.Count ? tokens[j].Text : "";
        var next = After(k);
        if (At(next) == ":") return IsSecretKey(Token(tokens[k]));
        if (At(next) != "[") return false;
        var key = After(next);
        var close = After(key);
        return At(close) == "]" && At(After(close)).ToUpperInvariant() is "=" or "!=" or "<" or ">" or "<=" or ">=" or "IN" or "NOT" && IsSecretKey(Token(tokens[key]));
    }

    static int Bracket(PgToken t) => t.Kind != PgTokenKind.Punct ? 0 : t.Text is "(" or "[" or "{" ? 1 : t.Text is ")" or "]" or "}" ? -1 : 0;

    /// <summary>How many brackets that open in the tokens from <paramref name="from"/> up to <paramref name="to"/> do not close there.</summary>
    static int Open(List<PgToken> tokens, int from, int to)
    {
        var open = 0;
        for (var k = from; k < to; k++) open = Math.Max(0, open + Bracket(tokens[k]));
        return open;
    }

    /// <summary>
    /// The value of a role's PASSWORD option comes next, or of PostgreSQL's IDENTIFIED BY, which the server refuses. A role can be
    /// called password, and GENERATED PASSWORD has no value; the '=' after the word may be missing, and WITH or AND before it.
    /// </summary>
    static bool IsRolePassword(List<RedactToken> before)
    {
        var at = before.Count - (before.Count > 0 && before[^1].IsP("=") ? 2 : 1);
        if (at < 1) return false;
        var word = before[at - 1];
        return before[at].Is("PASSWORD") ? !(word.Is("ROLE") || word.Is("USER") || word.Is("EXISTS") || word.Is("GENERATED")) : before[at].Is("BY") && word.Is("IDENTIFIED");
    }

    /// <summary>
    /// The end of a password typed without single quotes: up to the next option (AND, SUPERUSER), the line's end or a ';', since it
    /// may hold blanks. -1 for a string, a marker, a word that begins what follows, and the '=' before the value.
    /// </summary>
    static int RolePasswordEnd(List<PgToken> tokens, int i)
    {
        if (tokens[i].Kind is PgTokenKind.String or PgTokenKind.DollarString or PgTokenKind.Param || tokens[i].Text is "=" or ":" or ";" || EndsRolePassword(tokens[i])) return -1;
        // Masked already: what follows may stay. "<redacted>" and '=' before it can be one token, "=<".
        if (tokens[i].Text.EndsWith('<') ? i + 1 < tokens.Count && tokens[i + 1].Is("redacted") : tokens[i].Is("redacted") && i > 0 && tokens[i - 1].Text.EndsWith('<')) return -1;
        var end = i + 1;
        for (var k = end; k < tokens.Count && tokens[k].Text != ";" && !EndsLine(tokens[k]) && !(tokens[k - 1].Kind == PgTokenKind.Whitespace && EndsRolePassword(tokens[k])); k++)
            if (tokens[k].Kind != PgTokenKind.Whitespace) end = k + 1;
        return end;
    }

    static bool EndsRolePassword(PgToken t) => t.Is("AND") || t.Is("WITH") || t.Is("SUPERUSER") || t.Is("NOSUPERUSER");

    // ---- LOGIN user password, a line of its own to cqlsh ----

    static bool EndsLine(PgToken t) => t.IsTrivia && t.Text.AsSpan().IndexOfAny('\n', '\r') >= 0;

    static bool StartsLine(List<PgToken> tokens, int i)
    {
        for (i--; i >= 0 && tokens[i].IsTrivia; i--)
            if (EndsLine(tokens[i])) return true;
        return i < 0;
    }

    /// <summary>The words that a name must follow: a LOGIN behind one is a column, a role or the role option, not a command.</summary>
    static readonly HashSet<string> BeforeName = new(
        ["SELECT", "DISTINCT", "JSON", "AS", "BY", "WHERE", "AND", "ADD", "DROP", "ALTER", "RENAME", "TO", "SET", "IF", "WITH", "FROM", "INTO", "UPDATE", "TABLE", "ROLE", "USER", "ON", "OF", "DELETE", "IN", "IS", "NOT"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a LOGIN that starts a line inside a statement is the command and not a column of that name or the role option:
    /// what stands before it can end a statement, and what follows can be a user.
    /// </summary>
    static bool IsCommand(List<RedactToken> list, int statement, List<PgToken> tokens, int i)
    {
        var before = list[^1];
        // A '>' ends a type: ALTER TABLE t ADD tags set<text>.
        if (before.Kind == RedactTokenKind.Punct && before.Text is not (")" or "]" or "}" or "*" or ">")) return false;
        if (before.Kind == RedactTokenKind.Word && BeforeName.Contains(before.Name)) return false;
        // IF EXISTS ends a write, and stands before the name in a CREATE, ALTER or DROP.
        if (before.Is("EXISTS") && (list[statement].Is("CREATE") || list[statement].Is("ALTER") || list[statement].Is("DROP"))) return false;
        for (i++; i < tokens.Count && !EndsLine(tokens[i]); i++)
        {
            var next = tokens[i];
            if (next.IsTrivia) continue;
            return CanBeUser(next);
        }
        return false; // nothing after it on the line
    }

    static bool CanBeUser(PgToken t) => t.Kind switch
    {
        PgTokenKind.Operator => t.Text == "-" || CqlTokenizer.IsRefused(t),
        PgTokenKind.Punct => false,
        PgTokenKind.Word => !CqlKeywords.IsReserved(t.Text),
        _ => true,
    };

    /// <summary>
    /// A line that starts at <paramref name="i"/> with LOGIN, a blank, a user without quotes, and more: a blank and something, or a
    /// string. Anything else may be a value: <c>login-x9</c>, <c>LOGIN 'x', 'realm': 5</c>.
    /// </summary>
    static bool IsLoginLine(List<PgToken> tokens, int i)
    {
        if (!tokens[i].Is("LOGIN") || !StartsLine(tokens, i)) return false;
        bool Blank(int k) => k < tokens.Count && tokens[k].Kind == PgTokenKind.Whitespace && !EndsLine(tokens[k]);
        bool IsString(int k) => tokens[k].Kind is PgTokenKind.String or PgTokenKind.DollarString;
        bool Ends(int k) => k >= tokens.Count || tokens[k].Text is "," or ")" or "}" or "]" or ";";
        var end = i + 2;
        if (!Blank(i + 1) || Ends(end) || IsString(end) || !CanBeUser(tokens[end])) return false;
        for (end++; !Ends(end) && !tokens[end].IsTrivia; end++)
            if (IsString(end)) return true;
        return Blank(end) && !Ends(end + 1);
    }

    /// <summary>
    /// Adds what follows the LOGIN at <paramref name="i"/> on its line: the user, and the rest up to the line's end or a ';'
    /// as one secret, comment marks and all (<c>LOGIN app ab--cd</c>: cqlsh wants quotes, but what was typed is a password with
    /// or without them). Returns the last token taken.
    /// </summary>
    static int Login(List<PgToken> tokens, int i, List<RedactToken> list, List<string> typed)
    {
        bool More(int k) => k < tokens.Count && !(tokens[k].Kind == PgTokenKind.Whitespace && EndsLine(tokens[k])) && tokens[k] is not { Kind: PgTokenKind.Punct, Text: ";" };
        var at = i + 1;
        while (More(at) && tokens[at].Kind == PgTokenKind.Whitespace) at++;
        for (var user = at; More(at) && (at == user || !(tokens[at].IsTrivia || tokens[at].Kind is PgTokenKind.String or PgTokenKind.DollarString)); at++)
            if (!tokens[at].IsTrivia) list.Add(Token(tokens[at]));
        while (More(at) && tokens[at].Kind == PgTokenKind.Whitespace) at++;
        if (!More(at)) return at - 1;
        var end = at + 1;
        while (More(end)) end++;
        while (tokens[end - 1].Kind == PgTokenKind.Whitespace) end--;
        // LOGIN app 'x' -- a comment: the string is the password, the comment stays.
        if (tokens[at].Kind is PgTokenKind.String or PgTokenKind.DollarString && tokens.GetRange(at + 1, end - at - 1).TrueForAll(t => t.IsTrivia)) end = at + 1;
        Secret(tokens, at, end, list, typed);
        return end - 1;
    }
}
