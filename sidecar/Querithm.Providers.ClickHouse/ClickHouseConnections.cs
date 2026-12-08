using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// Profile → ClickHouse HTTP(S) settings (Phase D5). TLS is on by default: Default / Verify full / Strict check the chain
/// (the system's CAs, or the profile's CA file) and that the certificate is issued for the server name; Verify CA checks the
/// chain only; Require (or Trust server certificate) encrypts without checking — an explicit, warned downgrade; Disable is
/// plain HTTP. HTTP and HTTPS are separate ports, so there is no "prefer TLS" mode. Through an SSH forward the URL keeps the
/// real server name and only the sockets go to the forward, so the certificate is checked against the real name.
/// </summary>
internal static class ClickHouseConnections
{
    public const int HttpsPort = 8443;
    public const int HttpPort = 8123;

    /// <summary>Set by <see cref="ClickHouseProvider.RouteThrough"/> only: the server name and port the bastion dials.</summary>
    internal const string TunnelHostOption = "tunnelTlsHost";
    internal const string TunnelPortOption = "tunnelPort";

    public static bool UsesTls(Profile p) => p.TlsMode != TlsMode.Disable;

    public static int PortOf(Profile p) => p.Port ?? (UsesTls(p) ? HttpsPort : HttpPort);

    public static CertificateRule RuleOf(Profile p) =>
        !UsesTls(p) ? CertificateRule.None
        : p.TrustCert || p.TlsMode is TlsMode.Require or TlsMode.Mandatory ? CertificateRule.None
        : p.TlsMode == TlsMode.VerifyCa ? CertificateRule.Chain
        : CertificateRule.ChainAndName;

    /// <summary>The real server name a routed profile keeps for TLS, read only when the profile dials a loopback address (a stored option cannot retarget a direct connection).</summary>
    static (string Host, int Port)? Tunnelled(Profile p) =>
        p.Options?.GetValueOrDefault(TunnelHostOption) is { Length: > 0 } h && IPAddress.TryParse(p.Host, out var ip) && IPAddress.IsLoopback(ip)
            ? (h, int.TryParse(p.Options.GetValueOrDefault(TunnelPortOption), out var port) && port is > 0 and <= 65535 ? port : PortOf(p))
            : null;

    public static Endpoint EndpointOf(Profile p)
    {
        var host = string.IsNullOrWhiteSpace(p.Host) ? "localhost" : p.Host.Trim();
        var port = PortOf(p);
        var scheme = UsesTls(p) ? "https" : "http";
        var roots = RuleOf(p) == CertificateRule.None ? null : Roots(p.CaPath);
        return Tunnelled(p) is { } real
            ? new Endpoint(scheme, real.Host, real.Port, (host, port), RuleOf(p), roots)
            : new Endpoint(scheme, host, port, null, RuleOf(p), roots);
    }

    /// <summary>The profile's CA file (PEM, or one DER certificate), or null for the system's trusted CAs.</summary>
    internal static X509Certificate2Collection? Roots(string? caPath)
    {
        if (string.IsNullOrEmpty(caPath)) return null;
        var roots = new X509Certificate2Collection();
        try
        {
            roots.ImportFromPemFile(caPath);
            if (roots.Count == 0) roots.Add(X509CertificateLoader.LoadCertificateFromFile(caPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new InvalidOperationException($"The CA file {Path.GetFileName(caPath)} could not be read as a certificate: {ex.Message}", ex);
        }
        return roots;
    }

    /// <summary>
    /// The certificate check of <paramref name="rule"/>: a server-auth chain to a trusted root (the CA file's, else the system's)
    /// and, for Verify full, a certificate issued for <paramref name="host"/> (DNS name or IP address). Null when it passes,
    /// else what failed.
    /// </summary>
    internal static TlsCertReason? CertificateProblem(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, CertificateRule rule, string host, X509Certificate2Collection? roots)
    {
        if (rule == CertificateRule.None) return null;
        if (certificate == null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return TlsCertReason.Other;
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var now = DateTime.Now;
        if (leaf.NotAfter < now || leaf.NotBefore > now) return TlsCertReason.Expired;
        if (roots == null)
        {
            if ((errors & SslPolicyErrors.RemoteCertificateChainErrors) != 0) return TlsCertReason.UntrustedRoot;
        }
        else
        {
            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.CustomTrustStore.AddRange(roots);
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            custom.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // server authentication
            if (chain != null)
                foreach (var e in chain.ChainElements) custom.ChainPolicy.ExtraStore.Add(e.Certificate);
            if (!custom.Build(leaf)) return TlsCertReason.UntrustedRoot;
        }
        return rule == CertificateRule.ChainAndName && !leaf.MatchesHostname(host) ? TlsCertReason.NameMismatch : null;
    }

    /// <summary>The driver's settings for a profile: Querithm builds them itself, so nothing from a profile's extras reaches the driver.</summary>
    public static ClickHouseClientSettings Settings(Profile p, Endpoint endpoint, string? secret, string? database)
    {
        var b = new ClickHouseConnectionStringBuilder
        {
            Host = endpoint.Host, Port = (ushort)endpoint.Port, Protocol = endpoint.Scheme,
            Username = string.IsNullOrEmpty(p.Username) ? "default" : p.Username, Password = secret ?? "",
            Database = database ?? p.DatabaseDefault ?? "",
            Compression = true,
            UseSession = false,
            // Exact decimals: ClickHouseDecimal holds Decimal256's 76 digits.
            UseCustomDecimals = true,
            // The driver sends no input-format setting: a readonly = 1 user may change none (measured: every query failed).
            JsonWriteMode = JsonWriteMode.None,
            JsonReadMode = JsonReadMode.Binary,
        };
        // The driver's Timeout sizes only an HTTP client it makes itself; Querithm's own client has none (InfiniteTimeSpan):
        // a run is bounded by the profile's command timeout (max_execution_time) and Querithm's cancel.
        return new ClickHouseClientSettings(b);
    }

    /// <summary>A connection for the profile; nothing is sent until the first query.</summary>
    public static ClickHouseHttpConnection Create(Profile p, string? secret, string? database)
    {
        var endpoint = EndpointOf(p);
        return ClickHouseHttpConnection.Create(Settings(p, endpoint, secret, database), endpoint, p.TimeoutS ?? 15);
    }

    /// <summary>
    /// The connection string shown for a profile (Copy connection string): the driver's keywords, the password left out
    /// unless given. Querithm never connects from it.
    /// </summary>
    public static string ConnectionString(Profile p, string? secret, string? database)
    {
        var endpoint = EndpointOf(p);
        var b = new ClickHouseConnectionStringBuilder
        {
            Host = endpoint.Host, Port = (ushort)endpoint.Port, Protocol = endpoint.Scheme,
            Username = string.IsNullOrEmpty(p.Username) ? "default" : p.Username,
            Database = database ?? p.DatabaseDefault ?? "",
        };
        if (!string.IsNullOrEmpty(secret)) b.Password = secret;
        return b.ConnectionString;
    }
}
