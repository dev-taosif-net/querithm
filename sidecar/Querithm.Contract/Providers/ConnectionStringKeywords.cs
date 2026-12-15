using System.Data.Common;

namespace Querithm.Contract.Providers;

/// <summary>A connection string read with one driver's keyword rules: the populated builder plus which canonical keywords it named.</summary>
public sealed class ParsedKeywords<T>(T builder, HashSet<string> named, List<string> unknown) where T : DbConnectionStringBuilder
{
    public T Builder { get; } = builder;
    /// <summary>Canonical (driver-spelled) keywords present in the string, so synonyms such as Server/Data Source match once.</summary>
    public HashSet<string> Named { get; } = named;
    public List<string> Unknown { get; } = unknown;
    public bool Has(string canonical) => Named.Contains(canonical);
}

/// <summary>
/// Signals that a connection string was written for one engine (<see cref="IDbProvider.ConnectionStringAffinity"/>).
/// <see cref="Distinctive"/>: things only this engine's strings carry (its own keyword spelling where the other drivers
/// use another, its default port, SQL Server's "host,port"); it outranks the editor's engine. <see cref="Conventional"/>:
/// spellings this engine's documentation uses that another engine shares (Server, User ID); it ranks below the editor's
/// engine and only separates engines the editor did not pick.
/// </summary>
public readonly record struct ConnectionStringAffinity(int Distinctive, int Conventional);

public static class ConnectionStringKeywords
{
    /// <summary>
    /// The string's keywords and values split with ADO.NET quoting rules (keys case-insensitive), or an empty map when it
    /// is not a keyword string (malformed). A postgres:// URI gives only its explicit port, as <c>Port</c>: the one hint it
    /// carries about the engine (PostgreSQL's 5432 or CockroachDB's 26257, whose console hands out such URIs). Values are
    /// secrets in places: callers compare them, never echo them.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Tokenize(string connectionString)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var text = connectionString.Trim();
        if (text.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            if (PostgresUri(text) is not { } uri) return map;
            // An unknown scheme has no default port: Port is -1 unless the URI names one.
            if (uri.Port > 0) map["Port"] = uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // A port= query parameter overrides it, the last one winning, read as the PostgreSQL provider reads it.
            foreach (var (name, value) in PostgresUriQuery(uri))
                if (string.Equals(name, "port", StringComparison.OrdinalIgnoreCase) && PostgresUriPort(value) is { } port)
                    map["Port"] = port;
            return map;
        }
        try
        {
            var raw = new DbConnectionStringBuilder { ConnectionString = connectionString };
            foreach (string key in raw.Keys) map[key.Trim()] = raw[key]?.ToString()?.Trim() ?? "";
        }
        catch (ArgumentException) { map.Clear(); }
        return map;
    }

    /// <summary>The host <see cref="PostgresUri"/> puts where the URI names none; never a server (RFC 2606 "invalid").</summary>
    public const string NoHost = "no-host.invalid";

    /// <summary>
    /// The postgres:// URI, or null when it is none. .NET refuses user info before an empty host
    /// (<c>postgresql://user@/db?host=h</c>), which libpq allows: such a URI is read with <see cref="NoHost"/> in its place.
    /// </summary>
    public static Uri? PostgresUri(string text)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri)) return uri;
        var start = text.IndexOf("://", StringComparison.Ordinal) + 3;
        if (start < 3) return null;
        var end = text.IndexOfAny(['/', '?', '#'], start);
        if (end < 0) end = text.Length;
        var at = text.LastIndexOf('@', end - 1, end - start);
        // Only an empty host, or a port alone: anything else .NET refused is malformed (a list of hosts, a bad port).
        return at >= 0 && (at + 1 == end || text[at + 1] == ':') && Uri.TryCreate(text.Insert(at + 1, NoHost), UriKind.Absolute, out uri) ? uri : null;
    }

    /// <summary>
    /// A postgres:// URI's query parameters as libpq reads them, in order: names and values only percent-decoded (a "+" is
    /// a plus sign, not a space). A parameter without "=" has a null value: libpq refuses it, so it is never applied. Shared
    /// by the PostgreSQL provider's reading and <see cref="Tokenize"/>, so the profile and the ranking read the same URI.
    /// </summary>
    public static IEnumerable<(string Name, string? Value)> PostgresUriQuery(Uri uri)
    {
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            yield return eq < 0 ? (Uri.UnescapeDataString(pair), null) : (Uri.UnescapeDataString(pair[..eq]), Uri.UnescapeDataString(pair[(eq + 1)..]));
        }
    }

    /// <summary>
    /// A port query parameter's value as a port number in canonical form ("+26257" and " 26257 " read as 26257, as libpq and
    /// Npgsql read them), or null when it is missing or not a port (1-65535): such a value is not applied.
    /// </summary>
    public static string? PostgresUriPort(string? value) =>
        int.TryParse(value, System.Globalization.NumberStyles.AllowLeadingWhite | System.Globalization.NumberStyles.AllowTrailingWhite | System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 65535
            ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    /// <summary>Counts the keys of <paramref name="keywords"/> that are in <paramref name="names"/>.</summary>
    public static int CountKeys(IReadOnlyDictionary<string, string> keywords, IReadOnlySet<string> names) => keywords.Keys.Count(names.Contains);

    /// <summary>True when the string's Port keyword is the number <paramref name="port"/>.</summary>
    public static bool HasPort(IReadOnlyDictionary<string, string> keywords, int port) =>
        keywords.TryGetValue("Port", out var v) && int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n == port;

    /// <summary>
    /// Splits <paramref name="connectionString"/> with ADO.NET quoting rules and applies each keyword to a driver
    /// builder. Unknown keywords and rejected values are collected rather than thrown, so the caller can report
    /// them. Throws ArgumentException when the string is malformed or names nothing the driver knows.
    /// </summary>
    /// <param name="knows">
    /// Whether the driver has the keyword. By default the builder's ContainsKey, which is right for SqlClient and Npgsql;
    /// MySqlConnector's ContainsKey is true only for keywords already set, so it passes its own test.
    /// </param>
    public static ParsedKeywords<T> Apply<T>(string connectionString, Func<T> create, Func<string, bool>? knows = null) where T : DbConnectionStringBuilder
    {
        var raw = new DbConnectionStringBuilder { ConnectionString = connectionString };
        var target = create();
        knows ??= target.ContainsKey;
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        foreach (string key in raw.Keys)
        {
            var value = raw[key];
            if (!knows(key))
            {
                unknown.Add(AsTyped(connectionString, key));
                continue;
            }
            try
            {
                // A one-key builder echoes the keyword back in the driver's own spelling ("Key=value").
                var one = create();
                one[key] = value;
                var echoed = one.ConnectionString;
                var eq = echoed.IndexOf('=');
                target[key] = value;
                named.Add(eq > 0 ? echoed[..eq].Trim() : key);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException or OverflowException)
            {
                unknown.Add($"{AsTyped(connectionString, key)} (invalid value)");
            }
        }
        if (named.Count == 0) throw new ArgumentException("No connection settings were recognised.");
        return new ParsedKeywords<T>(target, named, unknown);
    }

    // The keyword builder lowercases keys; show the user's own spelling where it can be found.
    static string AsTyped(string connectionString, string key)
    {
        var at = connectionString.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? key : connectionString.Substring(at, key.Length);
    }
}

/// <summary>
/// M3: the editor's warning for a TLS setting a pasted connection string names that is weaker than the engine's default
/// (§13 rule 2). <paramref name="setting"/> is the keyword and value as the user would recognise them ("SslMode=Required").
/// </summary>
public static class WeakTls
{
    public static string NotEncrypted(string setting) =>
        $"{setting}: the connection is not encrypted, so the password and every result cross the network in clear text.";
    public static string Downgradable(string setting) =>
        $"{setting}: TLS is used only when the server offers it and its certificate is not checked, so anyone on the network path can turn it off.";
    public static string CertNotChecked(string setting) =>
        $"{setting}: the connection is encrypted, but the server's certificate is not checked, so it does not prove which server answered.";
    public static string HostNotChecked(string setting) =>
        $"{setting}: the certificate chain is checked, but not the server's host name.";
}
