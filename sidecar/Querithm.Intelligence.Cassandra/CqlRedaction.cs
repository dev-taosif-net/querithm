using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// L4 for CQL (plan §8): what a script's secrets look like. The shared rules cover <c>PASSWORD = 'x'</c>,
/// <c>HASHED PASSWORD = 'x'</c> and <c>CREATE USER u WITH PASSWORD 'x'</c>; here come the map form
/// (<c>OPTIONS = {'password': 'x'}</c>, where a number or a uuid is a value too) and its element
/// (<c>SET settings['password'] = 'x'</c>), a role's password typed without single
/// quotes (the server refuses it, and the text is still kept in the history), and cqlsh's <c>LOGIN user 'x'</c>. LOGIN at
/// the start of a statement is refused before anything is sent or kept; behind a statement that has no ';' it goes along
/// with it, into the history too.
/// </summary>
internal static class CqlRedaction
{
    static readonly SecretRules Rules = new() { Extra = ExtraSecret, Triggers = ["TOKEN", "CREDENTIAL", "KEY", "LOGIN", "PASS"] };

    /// <summary>What <see cref="RedactToken.Name"/> of a string holds when it is a LOGIN command's password.</summary>
    const string LoginPassword = "LOGIN";

    public static Redaction Apply(string text)
    {
        if (!SecretRedaction.MayContainSecrets(text, Rules)) return new Redaction(text, []);
        var typed = new List<string>();
        var redaction = SecretRedaction.Apply(text, Tokens(CqlTokenizer.Tokenize(text), typed), Rules);
        return typed.Count == 0 ? redaction
            : redaction with { Secrets = redaction.Secrets.Concat(typed.Where(s => s.Length >= 3)).Distinct().OrderByDescending(s => s.Length).ToArray() };
    }

    /// <summary>The words that can stand between a table, column or role called login and a string.</summary>
    static readonly HashSet<string> AfterName = new(["LIKE", "CONTAINS", "BETWEEN", "AS", "JSON", "USING", "TO", "FROM", "OF"], StringComparer.OrdinalIgnoreCase);

    static int ExtraSecret(IReadOnlyList<RedactToken> t, int i)
    {
        if (t[i].Kind != RedactTokenKind.String) return -1;
        if (t[i].Name == LoginPassword) return i;
        if (i < 2) return -1;
        if (IsMapValue(t, i)) return i;
        // LOGIN user 'x' in the middle of a line: no command to cqlsh, and still a password. Not a column's login LIKE 'x%'.
        return t[i - 2].Is("LOGIN") && (t[i - 1].Named || t[i - 1].Kind == RedactTokenKind.String)
            && !(t[i - 1].Kind == RedactTokenKind.Word && AfterName.Contains(t[i - 1].Name)) ? i : -1;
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
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.IsTrivia) continue;
            if ((IsMapValue(list, list.Count) ? MapValueEnd(tokens, i) : role && IsRolePassword(list) ? RolePasswordEnd(tokens, i) : -1) is var end and > 0)
            {
                Secret(tokens, i, end, "", list, typed);
                i = end - 1;
                continue;
            }
            var command = t.Is("LOGIN") && (list.Count == statement || (depth == 0 && StartsLine(tokens, i) && IsCommand(list, statement, tokens, i)));
            role |= (t.Is("ROLE") || t.Is("USER")) && list.Count > 0 && (list[^1].Is("CREATE") || list[^1].Is("ALTER"));
            list.Add(Token(t));
            if (command) i = Login(tokens, i, list, typed);
            if (t.Kind != PgTokenKind.Punct) continue;
            if (t.Text is "(" or "[" or "{") depth++;
            else if (t.Text is ")" or "]" or "}") depth = Math.Max(0, depth - 1);
            else if (t.Text == ";") (statement, depth, role) = (list.Count, 0, false);
        }
        return list;
    }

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
    /// stopped at: each goes to <paramref name="typed"/>, except CQL's reserved words, which say nothing about the password.
    /// </summary>
    static void Secret(List<PgToken> tokens, int from, int to, string name, List<RedactToken> list, List<string> typed)
    {
        var run = tokens.GetRange(from, to - from);
        var text = string.Concat(run.Select(t => t.Text));
        list.Add(new RedactToken(RedactTokenKind.String, tokens[from].Offset, text.Length, text, name));
        typed.Add(text);
        foreach (var t in run)
            if (!t.IsTrivia && !(t.Kind == PgTokenKind.Word && CqlKeywords.IsReserved(t.Text))) typed.Add(t.Text.Trim('\'', '"', '$'));
    }

    // ---- values that are no string: {'password': 123}, PASSWORD = "x" ----

    /// <summary>What stands at <paramref name="i"/> is the value of a secret key: {'password': _} or m['password'] = _.</summary>
    static bool IsMapValue(IReadOnlyList<RedactToken> t, int i) =>
        (i > 1 && t[i - 1].IsP(":") && IsSecretKey(t[i - 2]))
        || (i > 3 && t[i - 1].IsP("=") && t[i - 2].IsP("]") && t[i - 4].IsP("[") && IsSecretKey(t[i - 3]));

    /// <summary>The end of a number, a uuid, a quoted name or a bare word that is a whole map value; -1 for anything else (a string, a marker, a call, true and false).</summary>
    static int MapValueEnd(List<PgToken> tokens, int i)
    {
        var t = tokens[i];
        if (t.Kind is not (PgTokenKind.Number or PgTokenKind.QuotedIdent or PgTokenKind.Word) || t.Is("TRUE") || t.Is("FALSE") || t.Is("NULL")) return -1;
        string At(int k) => k < tokens.Count ? tokens[k].Text : "";
        if (At(i + 1) == "(" || (At(i + 1) == "." && At(i + 3) == "(")) return -1; // uuid(), system.uuid()
        var end = i + 1;
        while (end < tokens.Count && !tokens[end].IsTrivia && tokens[end].Text is not ("," or "}" or ")" or ";")) end++;
        return end;
    }

    /// <summary>
    /// The value of a role's PASSWORD option comes next: WITH, AND or HASHED stands before the word (a role can be called
    /// password, and GENERATED PASSWORD has no value), the '=' after it may be missing.
    /// </summary>
    static bool IsRolePassword(List<RedactToken> before)
    {
        var at = before.Count - (before.Count > 0 && before[^1].IsP("=") ? 2 : 1);
        return at > 0 && before[at].Is("PASSWORD") && (before[at - 1].Is("WITH") || before[at - 1].Is("AND") || before[at - 1].Is("HASHED"));
    }

    /// <summary>The end of a password typed without single quotes: up to the next blank or ';'. -1 for a string, a marker and the '=' before the value.</summary>
    static int RolePasswordEnd(List<PgToken> tokens, int i)
    {
        if (tokens[i].Kind is PgTokenKind.String or PgTokenKind.DollarString or PgTokenKind.Param || tokens[i].Text is "=" or ":" or ";") return -1;
        var end = i + 1;
        while (end < tokens.Count && tokens[end].Kind != PgTokenKind.Whitespace && tokens[end].Text != ";") end++;
        return end;
    }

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
            return next.Kind switch
            {
                PgTokenKind.Operator => next.Text == "-" || CqlTokenizer.IsRefused(next),
                PgTokenKind.Punct => false,
                PgTokenKind.Word => !CqlKeywords.IsReserved(next.Text),
                _ => true,
            };
        }
        return false; // nothing after it on the line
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
        Secret(tokens, at, end, LoginPassword, list, typed);
        return end - 1;
    }
}
