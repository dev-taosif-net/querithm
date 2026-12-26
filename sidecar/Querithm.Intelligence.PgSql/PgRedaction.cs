using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql;

/// <summary>
/// L4 on PostgreSQL tokens: <c>[ENCRYPTED] PASSWORD '…'</c> (CREATE / ALTER ROLE and USER, in single quotes or not), <c>password '…'</c> in
/// user-mapping and server options, a subscription's <c>CONNECTION '…'</c> (its conninfo carries the password), and the
/// pgcrypto functions' password arguments, and a dblink conninfo that holds a credential. DuckDB reuses the token mapping with its own rules.
/// </summary>
public static class PgRedaction
{
    internal static readonly SecretRules Rules = new()
    {
        SecretNames = new HashSet<string> { "CONNECTION" },
        Triggers = ["CONNECTION", "DBLINK"],
        // dblink's conninfo (or a connection name: the first argument may be either).
        ConnectionArguments = new Dictionary<string, int[]>
        {
            ["DBLINK_CONNECT"] = [0, 1], ["DBLINK_CONNECT_U"] = [0, 1], ["DBLINK"] = [0], ["DBLINK_EXEC"] = [0],
        },
        SecretArguments = new Dictionary<string, int[]>
        {
            ["CRYPT"] = [0], ["PGP_SYM_ENCRYPT"] = [1], ["PGP_SYM_DECRYPT"] = [1], ["PGP_SYM_ENCRYPT_BYTEA"] = [1], ["PGP_SYM_DECRYPT_BYTEA"] = [1],
        },
    };

    public static Redaction Redact(string text) => Redact(text, Rules);

    internal static Redaction Redact(string text, SecretRules rules)
    {
        if (!SecretRedaction.MayContainSecrets(text, rules)) return new Redaction(text, []);
        var typed = new List<string>();
        var redaction = SecretRedaction.Apply(text, TypedPasswords(text, Tokens(PgTokenizer.Script(text)), typed), rules);
        return typed.Count == 0 ? redaction
            : redaction with { Secrets = redaction.Secrets.Concat(typed.Where(s => s.Length >= 3)).Distinct().OrderByDescending(s => s.Length).ToArray() };
    }

    /// <summary>What PASSWORD follows as a name, not as the word of the option: a role, a schema or a server can be called password.</summary>
    static readonly string[] BeforeName = ["ROLE", "USER", "GROUP", "EXISTS", "FOR", "SERVER", "TO", "IN", "DATABASE", "WRAPPER"];

    /// <summary>
    /// The password of a role, a user mapping or a server that stands in no single quotes: <c>PASSWORD "x"</c>, <c>PASSWORD x</c>,
    /// <c>OPTIONS (password "x")</c>. The server refuses it, and the text is kept in the history all the same. One token takes its
    /// place, a string, up to the quote that closes it, the next blank or a ';'. Only behind CREATE | ALTER ROLE and its like:
    /// a column may be called password, and <c>SELECT password "Alias"</c> stays.
    /// </summary>
    /// <param name="typed">Takes its parts: the server's error names the one it stopped at.</param>
    static List<RedactToken> TypedPasswords(string text, List<RedactToken> t, List<string> typed)
    {
        var list = new List<RedactToken>(t.Count);
        var gives = false; // the statement can give a password
        var brackets = 0;
        for (var i = 0; i < t.Count; i++)
        {
            list.Add(t[i]);
            if (t[i].IsP("(")) brackets++;
            else if (t[i].IsP(")")) brackets--;
            else if (t[i].IsP(";")) (gives, brackets) = (false, 0);
            else if (t[i].Is("SELECT") || t[i].Is("INSERT") || t[i].Is("UPDATE") || t[i].Is("DELETE")) gives = false; // the next statement, without a ';'
            else if ((t[i].Is("CREATE") || t[i].Is("ALTER")) && i + 1 < t.Count)
                (gives, brackets) = (t[i + 1].Is("ROLE") || t[i + 1].Is("USER") || t[i + 1].Is("GROUP") || t[i + 1].Is("SERVER") || t[i + 1].Is("SUBSCRIPTION"), 0);
            if (!gives || !t[i].Is("PASSWORD") || t[i - 1].IsP(".") || BeforeName.Any(t[i - 1].Is)) continue;
            var at = i + 1 < t.Count && t[i + 1].IsP("=") ? i + 2 : i + 1;
            if (at >= t.Count || t[at].Kind is RedactTokenKind.String or RedactTokenKind.Variable or RedactTokenKind.Other || t[at].Is("NULL")
                || t[at] is { Kind: RedactTokenKind.Punct, Text: "," or ";" or "." or ":" or "(" or ")" or "=" or "<" or "=<" }) continue;
            int from = t[at].Offset, to = from + t[at].Length;
            if (t[at].Kind != RedactTokenKind.QuotedName)
                while (to < text.Length && !char.IsWhiteSpace(text[to]) && text[to] != ';' && !(brackets > 0 && text[to] is ',' or ')')) to++;
            var last = at;
            while (last + 1 < t.Count && t[last + 1].Offset < to) last++;
            to = Math.Max(to, t[last].Offset + t[last].Length); // a string that begins inside it
            if (last > at) typed.AddRange(t.GetRange(at, last + 1 - at).Select(part => part.Text.Trim('\'', '"', '$')));
            var value = text[from..to];
            if (at > i + 1) list.Add(t[i + 1]);
            list.Add(new RedactToken(RedactTokenKind.String, from, to - from, value.StartsWith('"') ? value : "\"" + value + "\"", ""));
            i = last;
        }
        return list;
    }

    /// <summary>The significant tokens as the redactor reads them (PostgreSQL and DuckDB share the lexer).</summary>
    public static List<RedactToken> Tokens(List<PgToken> tokens)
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
                RedactTokenKind.QuotedName when t.Text.Length >= 2 => t.Text[1..^1].Replace("\"\"", "\""),
                _ => "",
            };
            list.Add(new RedactToken(k, t.Offset, t.Length, t.Text, name));
        }
        return list;
    }
}
