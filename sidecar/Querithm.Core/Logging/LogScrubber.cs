using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Querithm.Core.Logging;

/// <summary>
/// §13 rule 1: replaces any known secret, Password=..., pwd=..., passphrase: ..., token=..., api_key: ..., --password x,
/// scheme://user:password@, Authorization: ..., JSON secret fields and a CQL map's ('password': 'x') with *** before a
/// message leaves the sidecar. Regex here runs over log text, not query text.
/// </summary>
public static partial class LogScrubber
{
    static readonly ConcurrentDictionary<string, byte> KnownSecrets = new();
    static readonly ConcurrentDictionary<string, byte> KnownPaths = new();

    /// <summary>
    /// A registered secret shorter than this is not masked on its own (PT6-7, accepted): "q7" or "ab" would turn every
    /// such word in every line into ***. A short password is still masked in a key=value pair.
    /// </summary>
    public const int MinRegisteredLength = 3;

    /// <summary>The characters of a text that are looked through and kept: a server's error may have millions, which nobody reads.</summary>
    public const int MaxChars = 1_000_000;

    // A key that ends in password / passphrase / pwd / secret / token / api key (SslPassword, SSH_PASSPHRASE, AccessToken,
    // x-api-key, ...) with "=" or ":". Quoted and braced values follow the connection-string rules: a doubled quote or "}}"
    // stays in the value; an unclosed one is masked up to the next ";". An unquoted value after "=" runs, spaces and all,
    // to the next ";" on the line (PT6-2: ADO.NET keeps inner spaces, "Password=a b c;Port=1"). With no ";" after it, or
    // after ":" ("Passphrase: x and more", "Password=x failed"), it ends at an ASCII space, so the rest of the log line is
    // kept; a no-break space (U+00A0) does not end it.
    // The end of a value is looked for over 1,000 characters. A braced value that is longer hides the rest of the text, and one
    // after "=" without quotes the rest of its line: looked for to the end, from every key, it took time with the square of the text.
    // MySQL's "(using password: YES)" says whether a password was sent, not what it was, so it is kept (group "keep"):
    // only with "(using " before the key, ":" as the separator and the ")" ending the word (PT6-3).
    const string KeyAndValue = @"(?<key>[a-z_\-]*?(?:password|passphrase|pwd|secret|token|api[_\-]?key))\s*(?<sep>(?<eq>=)|:)(?>\s*)(?<value>(?<keep>(?<=\(using\s+password\s*:\s*)(?:yes|no)\)(?![^\s.,;]))|""(?:[^""]|"""")*""|'(?:[^']|'')*'|\{(?>(?:[^}]|\}\}){0,1000})\}(?!\})|\{(?:[^}]|\}\}){1001}[\s\S]*|\{(?:[^}]|\}\})*\}|[""'{][^;]*|(?(eq)(?:(?>[^;\r\n]{1,1000})(?=;)|[^;\r\n]{1001,}|(?<=\s)(?=;))|(?!))|[^;""' \t\r\n\f\v]+)";

    // A key starts where a run of its characters starts, not at every word in it: tried at each, a server's error "-_-_-_…"
    // of 20,000 characters took 39 s (Phase D8 S10). Behind a digit or a letter of another alphabet the run's first word is no
    // key here ("1password=x"): KeyInWord looks for those when everything else is masked, since the value of such a key may be
    // the name of the next one ("1password: --password x").
    [GeneratedRegex(@"(?i)(?<![a-z_\-])(?<before>(?(?<=\w)[a-z_]*(?=-)))" + KeyAndValue)]
    private static partial Regex KeyValueSecret();

    [GeneratedRegex(@"(?i)(?<=\w)(?<![a-z_\-])" + KeyAndValue)]
    private static partial Regex KeyInWord();

    // scheme://user:password@host (postgresql://, mysql://, ssh://, ...): the password part, from the userinfo colon to the
    // token's last "@" (PT6-4: a raw "/" or "@" in the password). Not when a port and a path follow the colon
    // (https://h:8443/path@x has no userinfo). Of the scheme only its last character is looked at.
    [GeneratedRegex(@"(?i)(?<=[a-z0-9+.\-])://[^:/@\s]*:(?!\d+/)")]
    private static partial Regex UriUser();

    [GeneratedRegex(@"(?i)\b(authorization)\s*:\s*(bearer\s+|basic\s+)?\S+")]
    private static partial Regex AuthorizationHeader();

    const string JsonKeys = "secret|sshSecret|passphrase|sshPassphrase|password|pwd|accessToken|access_token|refreshToken|refresh_token|id_token|client_secret|apiKey|api_key|token";

    [GeneratedRegex(@"(?i)(""(?:" + JsonKeys + @")""\s*:\s*)""(?:[^""\\]|\\.)*""")]
    private static partial Regex JsonSecretField();

    // A CQL map (Phase D8): OPTIONS = {'password': 'x'}, its value in quotes (doubled inside), between $$, a number or a
    // uuid; and the map's element: m['password'] = 'x', m['password'] != 'x'.
    [GeneratedRegex(@"(?i)('(?:[a-z0-9_\-]*?(?:password|passphrase|pwd|secret|token|credentials?|(?:api|access|private)[_\-]?key)|(?:[a-z0-9_\-]*[_\-])?pass)'\s*(?::|\]\s*!?=)\s*)(?:'((?:[^']|'')*)'?|\$\$((?:(?!\$\$).)*)(?:\$\$)?|""((?:[^""]|"""")*)""?|([0-9][^\s,;)\]}]*|[0-9a-f]{8}-[^\s,;)\]}]*))", RegexOptions.Singleline)]
    private static partial Regex QuotedMapField();

    // A secret field holding an array (PT6-5): {"password":["x"]}. One without an end hides the rest of the text.
    [GeneratedRegex(@"(?i)(""(?:" + JsonKeys + @")""\s*:\s*)\[[^\]]*\]?")]
    private static partial Regex JsonSecretArray();

    // JSON inside a JSON string (PT6-5): \"password\":\"x\" (any depth of backslashes).
    [GeneratedRegex(@"(?i)((?<!\\)\\+""(?:" + JsonKeys + @")\\+""\s*:\s*)\\+""(?:[^""\\]|\\+(?![""\\]))*\\+""")]
    private static partial Regex EscapedJsonSecretField();

    // Command-line arguments (PT6-5): ["--password","x"] and --password x.
    [GeneratedRegex(@"(?i)(""--?[a-z0-9_\-]*?(?:password|passphrase|pwd|secret|token|api[_\-]?key)""\s*,\s*"")(?:[^""\\]|\\.)*""")]
    private static partial Regex ArgvJson();

    [GeneratedRegex(@"(?i)((?<![\w\-])--?[a-z0-9_\-]*?(?:password|passphrase|pwd|secret|token|api[_\-]?key)[ \t]+)(?!-)\S+")]
    private static partial Regex ArgvBare();

    [GeneratedRegex(@"(?i)\b(access\s*token)\s*=\s*[^;]+")]
    private static partial Regex AccessToken();

    /// <summary>Registers a secret value so any occurrence is masked (called when a secret enters the sidecar).</summary>
    public static void RegisterSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < MinRegisteredLength) return;
        KnownSecrets.TryAdd(secret, 0);
        // Its URL and base64 encodings too (PT6-6): a driver or a URI may echo the secret encoded.
        var escaped = Uri.EscapeDataString(secret);
        if (escaped != secret) KnownSecrets.TryAdd(escaped, 0);
        KnownSecrets.TryAdd(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)), 0);
    }

    /// <summary>
    /// Registers a granted database file's path (Phase D0c): paths are user data, so the file and its folder are replaced
    /// by "&lt;file&gt;" / "&lt;folder&gt;" in logs and in driver errors shown or logged by the sidecar.
    /// </summary>
    public static void RegisterPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 3) return;
        KnownPaths.TryAdd(path, 0);
    }

    /// <summary>
    /// What a log line says about a failure (M21): a server error by its type and code only — its message may quote a row
    /// value (SQL Server and MySQL name the duplicate key) — anything else by its message.
    /// </summary>
    public static string Describe(Exception ex) => ex is System.Data.Common.DbException db
        ? $"{db.GetType().Name} {db.SqlState ?? db.ErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
        : ex.Message;

    public static string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        if (text.Length > MaxChars)
        {
            // Cut only after it was looked through a little further: a secret at the cut is then still whole, or one a pattern knows.
            var further = KnownSecrets.Keys.Concat(KnownPaths.Keys).Aggregate(1_000, (most, s) => Math.Max(most, s.Length));
            var cut = text.Length > MaxChars + further;
            var start = Whole(cut ? text[..(MaxChars + further)] : text);
            // What stands at the cut may be the start of a secret, which nothing knows: it never comes with the text, however short the
            // rest became.
            var most = Math.Min(MaxChars, cut ? Math.Max(0, start.Length - further) : start.Length);
            return !cut && most == start.Length ? start : string.Concat(start.AsSpan(0, most), "…");
        }
        return Whole(text);
    }

    static string Whole(string text)
    {
        // Known secrets first (PT6-1), longest first: a pattern below could cut a registered secret (one with a space) so
        // it is no longer found whole, and a secret that contains a shorter one ("x-s3cret" and "s3cret") is masked whole.
        // The pattern values are found in the text as given: a short registered secret masked inside a key name
        // ("fresh" in "refresh_token") would otherwise hide that key's value from the patterns below.
        var values = new List<string>();
        Patterns(text, values);
        // URL-encoded pairs (PT6-6: password%3Dx): find the values in a decoded copy, then mask them as they stand here.
        if (text.Contains('%')) Patterns(Unescape(text), values);
        var s = MaskValues(MaskRegistered(text), values);
        s = KeyInWord().Replace(Patterns(s, null), m => MaskPair(m, null));
        foreach (var path in KnownPaths.Keys)
        {
            if (s.Contains(path, StringComparison.Ordinal)) s = s.Replace(path, "<file>", StringComparison.Ordinal);
            var dir = System.IO.Path.GetDirectoryName(path);
            if (dir is { Length: > 1 } && s.Contains(dir, StringComparison.Ordinal)) s = s.Replace(dir, "<folder>", StringComparison.Ordinal);
        }
        return s;
    }

    /// <summary>The secrets the sidecar was given, for a caller that masks them together with others.</summary>
    internal static IEnumerable<string> Registered => KnownSecrets.Keys;

    /// <summary>The secrets the sidecar was given (<see cref="RegisterSecret"/>) wherever they stand, longest first; the rest stays as it is.</summary>
    public static string MaskRegistered(string s)
    {
        foreach (var secret in KnownSecrets.Keys.OrderByDescending(x => x.Length))
            if (s.Contains(secret, StringComparison.Ordinal)) s = s.Replace(secret, "***", StringComparison.Ordinal);
        return s;
    }

    /// <summary>
    /// Each of <paramref name="values"/> wherever it stands, URL-encoded too; places that overlap become one ***. All of them in one
    /// pass (<see cref="ValueFinder"/>): a text can hold thousands (<c>password=v1;password=v2;…</c>).
    /// </summary>
    internal static string MaskValues(string s, List<string> values)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal);
        var escapes = s.Contains('%');
        foreach (var value in values)
        {
            // A blank at its end may be the one that parts "--password x" from what follows.
            var v = value.Trim() is { Length: >= MinRegisteredLength } trimmed ? trimmed : value;
            if (v.Length < MinRegisteredLength || v == "***") continue;
            forms.Add(v);
            if (escapes && Uri.EscapeDataString(v) is { } escaped && escaped.Length <= s.Length) forms.Add(escaped);
        }
        if (forms.Count == 0) return s;
        var places = new ValueFinder(forms).Places(s);
        if (places.Count == 0) return s;
        var sb = new StringBuilder(s.Length);
        var copied = 0;
        foreach (var (from, to) in places)
        {
            sb.Append(s, copied, from - copied).Append("***");
            copied = to;
        }
        return sb.Append(s, copied, s.Length - copied).ToString();
    }

    static string Unescape(string s)
    {
        try { return Uri.UnescapeDataString(s); }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException) { return s; }
    }

    /// <summary>The key / value patterns; <paramref name="masked"/> (if given) collects each value they mask.</summary>
    static string Patterns(string s, List<string>? masked)
    {
        s = KeyValueSecret().Replace(s, m => MaskPair(m, masked));
        s = MaskUris(s, masked);
        s = AuthorizationHeader().Replace(s, m => { Collect(masked, m); return $"{m.Groups[1].Value}: ***"; });
        s = JsonSecretField().Replace(s, m => { Collect(masked, m); return $"{m.Groups[1].Value}\"***\""; });
        s = JsonSecretArray().Replace(s, m => $"{m.Groups[1].Value}[\"***\"]");
        s = EscapedJsonSecretField().Replace(s, m =>
        {
            var key = m.Groups[1].Value;
            var quote = key[..(key.IndexOf('"') + 1)]; // the backslashes and quote this depth uses
            return $"{key}{quote}***{quote}";
        });
        s = ArgvJson().Replace(s, m => { Collect(masked, m); return $"{m.Groups[1].Value}***\""; });
        s = ArgvBare().Replace(s, m => { Collect(masked, m); return $"{m.Groups[1].Value}***"; });
        s = AccessToken().Replace(s, m => { Collect(masked, m); return $"{m.Groups[1].Value}=***"; });
        // Last: a value nothing closes runs to the end of the text, and must not take a bracket or quote the patterns above need.
        s = QuotedMapField().Replace(s, m =>
        {
            if (m.Groups[2].Value + m.Groups[3].Value + m.Groups[4].Value + m.Groups[5].Value is { Length: > 0 } value) masked?.Add(value);
            return $"{m.Groups[1].Value}'***'";
        });
        return s;
    }

    static string MaskPair(Match m, List<string>? masked)
    {
        if (m.Groups["keep"].Success) return m.Value;
        masked?.Add(m.Groups["value"].Value.Trim());
        return $"{m.Groups["before"].Value}{m.Groups["key"].Value}{(m.Groups["eq"].Success ? "=" : ": ")}***";
    }

    /// <summary>The password of each URI. The end of a token is looked for once: it may hold thousands of "a://b:".</summary>
    static string MaskUris(string s, List<string>? masked)
    {
        if (!s.Contains("://", StringComparison.Ordinal) || !s.Contains('@')) return s;
        StringBuilder? sb = null;
        int copied = 0, tokenEnd = 0, at = -1; // the token's last "@"
        for (var m = UriUser().Match(s); m.Success;)
        {
            var from = m.Index + m.Length;
            if (from > tokenEnd)
            {
                for (tokenEnd = from; tokenEnd < s.Length && !char.IsWhiteSpace(s[tokenEnd]);) tokenEnd++;
                at = s.LastIndexOf('@', tokenEnd - 1, tokenEnd - from);
            }
            if (at < from) { m = m.NextMatch(); continue; }
            masked?.Add(s[from..at]);
            (sb ??= new StringBuilder(s.Length)).Append(s, copied, from - copied).Append("***");
            copied = at;
            m = UriUser().Match(s, at);
        }
        return sb == null ? s : sb.Append(s, copied, s.Length - copied).ToString();
    }

    /// <summary>The masked part of a match: what follows its kept prefix (group 1), without separators and quotes.</summary>
    static void Collect(List<string>? masked, System.Text.RegularExpressions.Match m)
    {
        if (masked == null) return;
        var value = m.Value[m.Groups[1].Length..].Trim().TrimStart('=', ':').Trim().Trim('"');
        if (value.Length > 0) masked.Add(value);
    }
}
