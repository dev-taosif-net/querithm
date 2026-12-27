using System.Data.Common;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// Where one connection goes: <see cref="Host"/> and <see cref="Port"/> are the server's own, which TLS checks and errors
/// name; <see cref="Dial"/> is the SSH forward's end when there is one. Nothing else is ever dialled (D2): no peer the
/// server names, no other contact point.
/// </summary>
internal sealed class CassandraEndpoint
{
    public required string Host { get; init; }
    public int Port { get; init; } = CassandraConnections.DefaultPort;
    public (string Host, int Port)? Dial { get; init; }
    public bool Tls { get; init; } = true;
    public CertificateRule Rule { get; init; } = CertificateRule.ChainAndName;
    /// <summary>The profile's CA file; null for the system's trusted CAs.</summary>
    public X509Certificate2Collection? Roots { get; init; }

    /// <summary>"host:port" as messages name it.</summary>
    public override string ToString() => TlsCertificateClassifier.FormatEndpoint(Host, Port, null);
}

/// <summary>What a connection needs to open. A class, not a record: a record's text would print the password.</summary>
internal sealed class CassandraSettings
{
    public required CassandraEndpoint Endpoint { get; init; }
    /// <summary>The profile it was made from: two bastions may each have another server behind the same private address.</summary>
    public string ProfileId { get; init; } = "";
    /// <summary>Empty: no sign-in (D9). A server that asks for one then refuses the connection.</summary>
    public string? Username { get; init; }
    public string? Password { get; init; }
    /// <summary>The keyspace to <c>USE</c> after sign-in.</summary>
    public string? Keyspace { get; init; }
    /// <summary>For the whole open: connect, TLS, sign-in, the first reads.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>What the user's statements run with (O4). Querithm's own reads always use LOCAL_ONE.</summary>
    public CqlConsistency Consistency { get; init; } = CqlConsistency.LocalOne;
}

/// <summary>
/// Profile → connection settings (Phase D8). TLS is on by default: Default / Verify full / Strict check the chain and that
/// the certificate is issued for the server name; Verify CA checks the chain only; Require encrypts without checking — an
/// explicit, warned downgrade; Disable is plain text. A Cassandra port speaks TLS or it does not, so "prefer TLS" is refused.
/// </summary>
internal static class CassandraConnections
{
    public const int DefaultPort = 9042;

    /// <summary>The profile option that holds the consistency level's name; missing is LOCAL_ONE.</summary>
    public const string ConsistencyOption = "cassandraConsistency";

    /// <summary>The levels a profile may choose. SERIAL and LOCAL_SERIAL are not among them: the server refuses them for writes.</summary>
    public static readonly string[] ConsistencyNames = ["LOCAL_ONE", "ONE", "TWO", "THREE", "LOCAL_QUORUM", "QUORUM", "EACH_QUORUM", "ALL", "ANY"];

    /// <summary>Set by <see cref="RouteThrough"/> only: the server name and port the bastion dials.</summary>
    const string TunnelHostOption = "tunnelTlsHost";
    const string TunnelPortOption = "tunnelPort";

    public const string OneNode = "Querithm connects to one node. Enter one address.";
    public const string NoPreferTls = "There is no \"prefer TLS\" for Cassandra: choose Verify full, Verify CA, Require or Disable.";

    /// <summary>The real server a routed profile keeps, read only when the profile dials a loopback address: a stored option cannot retarget a direct connection.</summary>
    static (string Host, int Port)? Tunnelled(Profile p) =>
        p.Options?.GetValueOrDefault(TunnelHostOption) is { Length: > 0 } h && IPAddress.TryParse(p.Host, out var ip) && IPAddress.IsLoopback(ip)
            ? (h, int.TryParse(p.Options.GetValueOrDefault(TunnelPortOption), out var port) && port is > 0 and <= 65535 ? port : p.Port ?? DefaultPort)
            : null;

    static string HostOf(Profile p) => string.IsNullOrWhiteSpace(p.Host) ? "localhost" : p.Host.Trim();

    public static CassandraSettings SettingsOf(Profile p, string? secret, string? keyspace)
    {
        var tls = p.TlsMode != TlsMode.Disable;
        var rule = !tls || p.TlsMode == TlsMode.Require ? CertificateRule.None : p.TlsMode == TlsMode.VerifyCa ? CertificateRule.Chain : CertificateRule.ChainAndName;
        var dial = (Host: HostOf(p), Port: p.Port ?? DefaultPort);
        var real = Tunnelled(p);
        var level = p.Options?.GetValueOrDefault(ConsistencyOption);
        return new CassandraSettings
        {
            Endpoint = new CassandraEndpoint
            {
                Host = real?.Host ?? dial.Host, Port = real?.Port ?? dial.Port, Dial = real != null ? dial : null,
                Tls = tls, Rule = rule, Roots = rule == CertificateRule.None ? null : ServerCertificate.Roots(p.CaPath),
            },
            // None: a server that asks for a sign-in after all is told of; nothing left in the profile is sent to it.
            ProfileId = p.Id, Username = p.Auth == AuthKind.None ? null : p.Username, Password = p.Auth == AuthKind.None ? null : secret,
            Keyspace = string.IsNullOrEmpty(keyspace) ? p.DatabaseDefault : keyspace,
            ConnectTimeout = TimeSpan.FromSeconds(p.TimeoutS is > 0 and var s ? s : 15),
            Consistency = string.IsNullOrEmpty(level) ? CqlConsistency.LocalOne
                : CqlConsistencies.Parse(level) ?? throw new InvalidOperationException("The connection's consistency level is not one Cassandra has."),
        };
    }

    /// <summary>A connection for the profile; nothing is sent before <see cref="CassandraConnection.OpenAsync"/>.</summary>
    public static CassandraConnection Create(Profile p, string? secret, string? keyspace) => new(SettingsOf(p, secret, keyspace));

    /// <summary>Why the profile cannot be used, or null (§5.2 of the plan).</summary>
    public static string? Validate(Profile p)
    {
        if ((p.Location ?? LocationKind.Server) != LocationKind.Server) return "A Cassandra profile connects to a server.";
        if (p.Auth is not (AuthKind.Password or AuthKind.Sql or AuthKind.None)) return "Cassandra signs in with a user name and password, or without a sign-in.";
        if (p.TlsMode == TlsMode.Mandatory || p.TrustCert)
            return "For Cassandra, encryption without checking the certificate is the Require mode: choose it under Encryption (Mandatory and Trust server certificate are SQL Server settings).";
        if (p.TlsMode is TlsMode.Prefer or TlsMode.Optional) return NoPreferTls;
        return HostOf(p).AsSpan().IndexOfAny(", ;\t") >= 0 ? OneNode : null;
    }

    /// <summary>The server as an SSH bastion must reach it.</summary>
    public static (string Host, int Port, string? Refusal) TunnelTarget(Profile p) => (HostOf(p), p.Port ?? DefaultPort, null);

    /// <summary>The profile sent through an SSH forward: only the sockets go there, the certificate is still checked against the real name.</summary>
    public static Profile RouteThrough(Profile p, string host, int port)
    {
        var (realHost, realPort, _) = TunnelTarget(p);
        var options = p.Options == null ? [] : new Dictionary<string, string>(p.Options);
        options[TunnelHostOption] = realHost;
        options[TunnelPortOption] = realPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return p with { Host = host, Port = port, Options = options };
    }

    // ---------------------------------------------------------------- connection strings: the DataStax C# driver's keys

    const string ContactPoints = "Contact Points", PortKey = "Port", KeyspaceKey = "Default Keyspace", UserKey = "Username", PasswordKey = "Password", ClusterKey = "Cluster Name";
    static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase) { ContactPoints, PortKey, KeyspaceKey, UserKey, PasswordKey, ClusterKey };

    /// <summary>Only a string with <c>Contact Points</c> is Cassandra's: the other keys are MySQL's and PostgreSQL's too.</summary>
    public static ConnectionStringAffinity Affinity(IReadOnlyDictionary<string, string> keywords) => new(keywords.ContainsKey(ContactPoints) ? 1 : 0, 0);

    /// <summary>The string shown for a profile (Copy connection string); the password only when given. Querithm never connects from it.</summary>
    public static string ConnectionString(Profile p, string? secret, string? keyspace)
    {
        var (host, port, _) = Tunnelled(p) is { } real ? (real.Host, real.Port, null) : TunnelTarget(p);
        var b = new DbConnectionStringBuilder { [ContactPoints] = host, [PortKey] = port };
        if ((string.IsNullOrEmpty(keyspace) ? p.DatabaseDefault : keyspace) is { Length: > 0 } ks) b[KeyspaceKey] = ks;
        if (p.Auth == AuthKind.None) return b.ConnectionString;
        if (!string.IsNullOrEmpty(p.Username)) b[UserKey] = p.Username;
        if (!string.IsNullOrEmpty(secret)) b[PasswordKey] = secret;
        return b.ConnectionString;
    }

    /// <summary>
    /// The hosts in a pasted list. What someone put around one (<c>cassandra://user:password@host/ks</c>) is left out: the host is
    /// saved in plain text. A password can hold a comma, so what stands before an '@' is one with it.
    /// </summary>
    static string[] Points(string list, out bool more)
    {
        more = list.Contains('@') || list.Contains("://", StringComparison.Ordinal);
        if (!more) return list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hosts = new List<string>();
        for (var rest = list; rest.Length > 0;)
        {
            var at = rest.IndexOf('@');
            var scheme = rest.IndexOf("://", StringComparison.Ordinal);
            var from = at >= 0 ? at + 1 : scheme >= 0 ? scheme + 3 : 0;
            var end = rest.IndexOf(',', from);
            if (at >= 0) from = (end < 0 ? rest : rest[..end]).LastIndexOf('@') + 1; // the password may hold one too
            var host = (end < 0 ? rest[from..] : rest[from..end]).Split('/', '?', '#')[0].Trim();
            if (host.Length > 0) hosts.Add(host);
            rest = end < 0 ? "" : rest[(end + 1)..];
        }
        return [.. hosts];
    }

    /// <summary>Reads a pasted string into <paramref name="basis"/> (whose engine the caller sets).</summary>
    public static ParseConnectionStringResult ParseConnectionString(string connectionString, Profile basis)
    {
        var k = ConnectionStringKeywords.Apply(connectionString, () => new DbConnectionStringBuilder(), Known.Contains);
        string? Of(string key) => k.Has(key) && k.Builder[key]?.ToString()?.Trim() is { Length: > 0 } v ? v : null;
        var unknown = new List<string>(k.Unknown);
        var notes = new List<string>();
        var points = Points(Of(ContactPoints) ?? "", out var more);
        if (points.Length > 1) notes.Add($"Querithm connects to one node: {points[0]} is used, and not {string.Join(", ", points[1..])}.");
        if (more) notes.Add("Contact Points held more than hosts, such as a user name and a password: only the host was taken. Fill in the rest yourself.");
        var port = basis.Port;
        if (Of(PortKey) is { } text)
        {
            if (int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 65535) port = n;
            else unknown.Add(PortKey + " (invalid value)");
        }
        // Neither a name nor a password: the driver signs in with none, and the string of a connection without a sign-in reads so.
        // A saved connection keeps the sign-in it has, as every setting the string does not name: a save would delete its password.
        var signsIn = k.Has(UserKey) || k.Has(PasswordKey) || more || basis is { Id.Length: > 0, Auth: AuthKind.Password, Username.Length: > 0 };
        if (!signsIn) notes.Add("The connection string has no user name: the sign-in is set to None. Choose user name and password if the server asks for them.");
        return new ParseConnectionStringResult
        {
            Profile = basis with
            {
                Auth = signsIn ? AuthKind.Password : AuthKind.None, Host = points.Length > 0 ? points[0] : basis.Host, Port = port,
                Username = Of(UserKey) ?? basis.Username, DatabaseDefault = Of(KeyspaceKey) ?? basis.DatabaseDefault,
            },
            // The password as it was written, blanks included.
            Secret = k.Has(PasswordKey) && k.Builder[PasswordKey]?.ToString() is { Length: > 0 } password ? password : null,
            Unknown = [.. unknown], NotApplied = k.Has(ClusterKey) ? [ClusterKey] : [], Notes = [.. notes],
        };
    }
}
