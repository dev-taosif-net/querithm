using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// L4 for CQL (plan §8): what a script's secrets look like. The shared rules cover <c>PASSWORD = 'x'</c>,
/// <c>HASHED PASSWORD = 'x'</c> and <c>CREATE USER u WITH PASSWORD 'x'</c>; here come the map form
/// (<c>OPTIONS = {'password': 'x'}</c>) and cqlsh's <c>LOGIN user 'x'</c>, which is refused but still kept as typed text.
/// </summary>
internal static class CqlRedaction
{
    static readonly SecretRules Rules = new() { Extra = ExtraSecret, Triggers = ["TOKEN", "CREDENTIAL", "KEY"] };

    public static Redaction Apply(string text) =>
        SecretRedaction.MayContainSecrets(text, Rules) ? SecretRedaction.Apply(text, Tokens(CqlTokenizer.Tokenize(text)), Rules) : new Redaction(text, []);

    static int ExtraSecret(IReadOnlyList<RedactToken> t, int i)
    {
        if (i < 2 || t[i].Kind != RedactTokenKind.String) return -1;
        // {'password': 'x'}, and a type literal's {password: 'x'}.
        if (t[i - 1].IsP(":") && (t[i - 2].Named ? t[i - 2].Name : t[i - 2].Kind == RedactTokenKind.String ? t[i - 2].Text.Trim('\'', '$', ' ') : null) is { } key && NamesCredential(key)) return i;
        // LOGIN user 'x' where a statement before it has no ';' (cqlsh ends its commands at the line).
        return t[i - 2].Is("LOGIN") && (t[i - 1].Named || t[i - 1].Kind == RedactTokenKind.String) ? i : -1;
    }

    /// <summary>
    /// A map key whose value signs someone in. Wider than a column's name may be (<see cref="SecretRedaction.NamesSecret"/>):
    /// what a role manager takes in OPTIONS is up to the plugin. An ordinary option (<c>class</c>, <c>case_sensitive</c>) stays.
    /// </summary>
    static bool NamesCredential(string key)
    {
        if (SecretRedaction.NamesSecret(key, Rules)) return true;
        var k = key.ToUpperInvariant();
        return k.EndsWith("TOKEN", StringComparison.Ordinal) || k.EndsWith("CREDENTIAL", StringComparison.Ordinal) || k.EndsWith("CREDENTIALS", StringComparison.Ordinal)
            || k.EndsWith("_KEY", StringComparison.Ordinal) || k.EndsWith("-KEY", StringComparison.Ordinal) || k.EndsWith("APIKEY", StringComparison.Ordinal);
    }

    /// <summary>The significant tokens as the redactor reads them. A LOGIN command's password is one string, quoted or not.</summary>
    static List<RedactToken> Tokens(List<PgToken> tokens)
    {
        var list = new List<RedactToken>(tokens.Count);
        var statement = 0; // the place of the statement's first token in the list
        var line = 0; // and its line
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.IsTrivia) continue;
            if (list.Count == statement) line = t.Line;
            if (list.Count == statement + 2 && list[statement].Is("LOGIN") && t.Text != ";" && t.Line == line)
            {
                // LOGIN user p@ss: cqlsh wants quotes, but what was typed is a password with or without them.
                var last = i;
                for (var k = i + 1; k < tokens.Count && tokens[k].Line == t.Line && tokens[k].Text != ";"; k++)
                    if (!tokens[k].IsTrivia) last = k;
                var text = string.Concat(tokens.GetRange(i, last - i + 1).Select(x => x.Text));
                list.Add(new RedactToken(RedactTokenKind.String, t.Offset, text.Length, text, ""));
                i = last;
                continue;
            }
            var kind = t.Kind switch
            {
                PgTokenKind.Word => RedactTokenKind.Word,
                PgTokenKind.QuotedIdent => RedactTokenKind.QuotedName,
                PgTokenKind.String or PgTokenKind.DollarString => RedactTokenKind.String,
                PgTokenKind.Number => RedactTokenKind.Number,
                PgTokenKind.Operator or PgTokenKind.Punct => RedactTokenKind.Punct,
                _ => RedactTokenKind.Other,
            };
            var name = kind switch { RedactTokenKind.Word => t.Text, RedactTokenKind.QuotedName => CqlTokenizer.NameOf(t), _ => "" };
            list.Add(new RedactToken(kind, t.Offset, t.Length, t.Text, name));
            if (t is { Kind: PgTokenKind.Punct, Text: ";" }) statement = list.Count;
        }
        return list;
    }
}
