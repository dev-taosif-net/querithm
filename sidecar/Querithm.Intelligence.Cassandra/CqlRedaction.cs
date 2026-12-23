using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// L4 for CQL (plan §8): what a script's secrets look like. The shared rules cover <c>PASSWORD = 'x'</c>,
/// <c>HASHED PASSWORD = 'x'</c> and <c>CREATE USER u WITH PASSWORD 'x'</c>; here come the map form
/// (<c>OPTIONS = {'password': 'x'}</c>), a password in double quotes (the server refuses it, and the text is still kept in
/// the history), and cqlsh's <c>LOGIN user 'x'</c>. LOGIN at the start of a statement is refused before anything is sent or
/// kept; behind a statement that has no ';' it goes along with it, into the history too.
/// </summary>
internal static class CqlRedaction
{
    static readonly SecretRules Rules = new() { Extra = ExtraSecret, Triggers = ["TOKEN", "CREDENTIAL", "KEY", "LOGIN", "PASS"] };

    /// <summary>What <see cref="RedactToken.Name"/> of a string holds when it is a LOGIN command's password.</summary>
    const string LoginPassword = "LOGIN";

    public static Redaction Apply(string text) =>
        SecretRedaction.MayContainSecrets(text, Rules) ? SecretRedaction.Apply(text, Tokens(CqlTokenizer.Tokenize(text)), Rules) : new Redaction(text, []);

    static int ExtraSecret(IReadOnlyList<RedactToken> t, int i)
    {
        if (t[i].Kind != RedactTokenKind.String) return -1;
        if (t[i].Name == LoginPassword) return i;
        if (i < 2) return -1;
        if (t[i - 1].IsP(":") && IsSecretKey(t[i - 2])) return i;
        // LOGIN user 'x' in the middle of a line: no command to cqlsh, and still a password.
        return t[i - 2].Is("LOGIN") && (t[i - 1].Named || t[i - 1].Kind == RedactTokenKind.String) ? i : -1;
    }

    /// <summary>
    /// A map key whose value signs someone in: {'password': 'x'}, and a type literal's {password: 'x'}. Wider than a column's
    /// name may be (<see cref="SecretRedaction.NamesSecret"/>): what a role manager takes in OPTIONS is up to the plugin. An
    /// ordinary option (<c>class</c>, <c>case_sensitive</c>) stays, and so does a bare <c>key</c>, which any map may have.
    /// </summary>
    static bool IsSecretKey(RedactToken t)
    {
        if ((t.Named ? t.Name : t.Kind == RedactTokenKind.String ? t.Text.Trim('\'', '$', ' ') : null) is not { } key) return false;
        if (SecretRedaction.NamesSecret(key, Rules)) return true;
        var k = key.ToUpperInvariant();
        return k is "PASS" || SecretEndings.Any(e => k.EndsWith(e, StringComparison.Ordinal));
    }

    static readonly string[] SecretEndings = ["TOKEN", "CREDENTIAL", "CREDENTIALS", "_PASS", "_KEY", "-KEY", "APIKEY", "ACCESSKEY", "PRIVATEKEY"];

    /// <summary>The significant tokens as the redactor reads them.</summary>
    static List<RedactToken> Tokens(List<PgToken> tokens)
    {
        var list = new List<RedactToken>(tokens.Count);
        var statement = 0; // the place of the statement's first token in the list
        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.IsTrivia) continue;
            var command = t.Is("LOGIN") && (list.Count == statement || (depth == 0 && StartsLine(tokens, i) && IsCommand(list[^1], tokens, i)));
            list.Add(Token(t, list));
            if (command) i = Login(tokens, i, list);
            if (t.Kind != PgTokenKind.Punct) continue;
            if (t.Text is "(" or "[" or "{") depth++;
            else if (t.Text is ")" or "]" or "}") depth = Math.Max(0, depth - 1);
            else if (t.Text == ";") (statement, depth) = (list.Count, 0);
        }
        return list;
    }

    static RedactToken Token(PgToken t, List<RedactToken> before)
    {
        var kind = t.Kind switch
        {
            PgTokenKind.Word => RedactTokenKind.Word,
            PgTokenKind.QuotedIdent => IsValueOfSecret(before) ? RedactTokenKind.String : RedactTokenKind.QuotedName,
            PgTokenKind.String or PgTokenKind.DollarString => RedactTokenKind.String,
            PgTokenKind.Number => RedactTokenKind.Number,
            PgTokenKind.Operator or PgTokenKind.Punct => RedactTokenKind.Punct,
            _ => RedactTokenKind.Other,
        };
        return new RedactToken(kind, t.Offset, t.Length, t.Text, kind switch { RedactTokenKind.Word => t.Text, RedactTokenKind.QuotedName => CqlTokenizer.NameOf(t), _ => "" });
    }

    /// <summary>What comes next is a secret's value: PASSWORD "x", PASSWORD = "x", {'password': "x"}. MySQL takes a string in double quotes, so people type one here.</summary>
    static bool IsValueOfSecret(List<RedactToken> before)
    {
        if (before.Count == 0) return false;
        if (before[^1].Named) return SecretRedaction.NamesSecret(before[^1].Name, Rules);
        if (before.Count < 2) return false;
        return before[^1].IsP("=") ? before[^2].Named && SecretRedaction.NamesSecret(before[^2].Name, Rules) : before[^1].IsP(":") && IsSecretKey(before[^2]);
    }

    // ---- LOGIN user password, a line of its own to cqlsh ----

    static bool EndsLine(PgToken t) => t.IsTrivia && t.Text.AsSpan().IndexOfAny('\n', '\r') >= 0;

    static bool StartsLine(List<PgToken> tokens, int i)
    {
        for (i--; i >= 0 && tokens[i].IsTrivia; i--)
            if (EndsLine(tokens[i])) return true;
        return i < 0;
    }

    /// <summary>
    /// Whether a LOGIN that starts a line inside a statement is the command and not a column of that name or the role option:
    /// what stands before it can end a statement, and what follows can be a user.
    /// </summary>
    static bool IsCommand(RedactToken before, List<PgToken> tokens, int i)
    {
        if (before.Kind == RedactTokenKind.Punct && before.Text is not (")" or "]" or "}" or "*")) return false;
        if (before.Kind == RedactTokenKind.Word && (before.Is("DISTINCT") || before.Is("JSON") || before.Is("AS")
            || (CqlKeywords.IsReserved(before.Name) && !(before.Is("BATCH") || before.Is("DESC") || before.Is("ASC") || before.Is("NULL"))))) return false;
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
    static int Login(List<PgToken> tokens, int i, List<RedactToken> list)
    {
        bool More(int k) => k < tokens.Count && !(tokens[k].Kind == PgTokenKind.Whitespace && EndsLine(tokens[k])) && tokens[k] is not { Kind: PgTokenKind.Punct, Text: ";" };
        var at = i + 1;
        while (More(at) && tokens[at].Kind == PgTokenKind.Whitespace) at++;
        for (var user = at; More(at) && (at == user || !(tokens[at].IsTrivia || tokens[at].Kind is PgTokenKind.String or PgTokenKind.DollarString)); at++)
            if (!tokens[at].IsTrivia) list.Add(Token(tokens[at], list));
        while (More(at) && tokens[at].Kind == PgTokenKind.Whitespace) at++;
        if (!More(at)) return at - 1;
        var end = at + 1;
        while (More(end)) end++;
        while (tokens[end - 1].Kind == PgTokenKind.Whitespace) end--;
        // LOGIN app 'x' -- a comment: the string is the password, the comment stays.
        if (tokens[at].Kind is PgTokenKind.String or PgTokenKind.DollarString && tokens.GetRange(at + 1, end - at - 1).TrueForAll(t => t.IsTrivia)) end = at + 1;
        var text = string.Concat(tokens.GetRange(at, end - at).Select(t => t.Text));
        list.Add(new RedactToken(RedactTokenKind.String, tokens[at].Offset, text.Length, text, LoginPassword));
        return end - 1;
    }
}
