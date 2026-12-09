using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql;

/// <summary>
/// L4 on CockroachDB (Phase D6, §13 rule 1): PostgreSQL's rules (<c>PASSWORD '…'</c>, and every name holding PASSWORD,
/// SECRET or PASSPHRASE, so <c>WITH encryption_passphrase = '…'</c>), plus the external-storage URIs of BACKUP, RESTORE,
/// IMPORT, EXPORT, changefeeds, schedules and external connections, whose query string carries the cloud credential
/// (<c>s3://b?AWS_SECRET_ACCESS_KEY=…</c>, <c>azure-blob://…?AZURE_ACCOUNT_KEY=…</c>, <c>gs://…?CREDENTIALS=…</c>,
/// <c>kafka://…?sasl_password=…</c>): such a literal is masked whole before the text reaches history or a log.
/// </summary>
public static class CockroachDbRedaction
{
    /// <summary>Query-string words that name a credential in CockroachDB's external storage and sink URIs (case-insensitive).</summary>
    static readonly string[] UriCredentialWords =
        ["SECRET", "KEY", "CREDENTIALS", "TOKEN", "PASSWORD", "SIGNATURE", "SIG", "SAS", "ASSUME_ROLE", "CLIENT_CERT", "CLIENT_KEY", "AUTH",
         "SSLKEY", "SSLPASSWORD", "SSLCERT"];

    /// <summary>
    /// Setting names (the last part of a dotted cluster-setting name) whose value is a secret beyond PostgreSQL's
    /// PASSWORD / SECRET / PASSPHRASE words: license keys, a changefeed's bearer header, TLS private keys.
    /// </summary>
    static readonly HashSet<string> SecretSettingNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "LICENSE", "WEBHOOK_AUTH_HEADER", "TLS_KEY", "CLIENT_KEY", "SSLKEY", "PRIVATE_KEY",
    };

    static readonly SecretRules Rules = new()
    {
        // enterprise.license (SET CLUSTER SETTING enterprise.license = '…') is a license key; a changefeed's
        // webhook_auth_header carries a bearer token.
        SecretNames = new HashSet<string>(PgRedaction.Rules.SecretNames) { "LICENSE", "WEBHOOK_AUTH_HEADER", "TLS_KEY", "CLIENT_KEY", "SSLKEY", "PRIVATE_KEY" },
        Triggers = [.. PgRedaction.Rules.Triggers, "://", "LICENSE", "WEBHOOK_AUTH_HEADER", "LDAPBIND", "_KEY", "SSLKEY"],
        ConnectionArguments = PgRedaction.Rules.ConnectionArguments,
        SecretArguments = PgRedaction.Rules.SecretArguments,
        Extra = CockroachExtra,
    };

    /// <summary>
    /// CockroachDB's own forms: a URI or HBA literal holding a credential (anywhere), and a cluster setting whose name says
    /// secret set with <c>TO</c> (<c>SET CLUSTER SETTING x.client_secret TO '…'</c>; PostgreSQL's rule reads only <c>=</c>) or
    /// named quoted and dotted (<c>"enterprise.license" = '…'</c>).
    /// </summary>
    static int CockroachExtra(IReadOnlyList<RedactToken> tokens, int i)
    {
        var t = tokens[i];
        if (t.Kind == RedactTokenKind.String && (HoldsUriCredential(t.Text) || HoldsLdapBindPassword(t.Text))) return i;
        if (!t.Named) return -1;
        var last = t.Name[(t.Name.LastIndexOf('.') + 1)..];
        var secret = SecretRedaction.NamesSecret(last, Rules) || SecretSettingNames.Contains(last);
        if (!secret || i + 2 >= tokens.Count || tokens[i + 2].Kind != RedactTokenKind.String) return -1;
        var op = tokens[i + 1];
        return op.Is("TO") || (t.Kind == RedactTokenKind.QuotedName && op.IsP("=")) ? i + 2 : -1;
    }

    /// <summary>A literal that is a URI with a query string naming a credential, or with <c>user:password@</c>.</summary>
    internal static bool HoldsUriCredential(string literal)
    {
        var scheme = literal.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return false;
        if (SecretRedaction.HoldsCredential(literal)) return true;
        var query = literal.IndexOf('?', scheme);
        if (query < 0) return false;
        // Whole parts of the parameter names only (`AWS_SECRET_ACCESS_KEY` → AWS, SECRET, ACCESS, KEY): a value, a path, or a
        // name like `monkey` or `author` that merely holds the letters is not a credential.
        foreach (var pair in literal[(query + 1)..].Split('&'))
        {
            var eq = pair.IndexOf('=');
            // The server decodes the name (`AZURE%5FACCOUNT%5FKEY`), so it is read decoded.
            var name = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
            foreach (var w in UriCredentialWords)
                if (name.Equals(w, StringComparison.OrdinalIgnoreCase) || name.EndsWith("_" + w, StringComparison.OrdinalIgnoreCase)
                    || name.Split('_', '-', '.').Any(part => part.Equals(w, StringComparison.OrdinalIgnoreCase)))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// A host-based authentication rule set (<c>server.host_based_authentication.configuration</c>) with an LDAP bind
    /// password (<c>ldapbindpasswd=…</c>): the literal is masked whole.
    /// </summary>
    internal static bool HoldsLdapBindPassword(string literal) => literal.Contains("ldapbindpasswd", StringComparison.OrdinalIgnoreCase);

    public static Redaction Redact(string text) => PgRedaction.Redact(text, Rules);
}
