using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Querithm.Contract.Providers;

/// <summary>What a TLS mode asks of the server's certificate: nothing (Require, Disable), a trusted chain (Verify CA), or the chain and the server's name (Verify full).</summary>
public enum CertificateRule { None, Chain, ChainAndName }

/// <summary>
/// The certificate check of the providers that make their own TLS connections (ClickHouse since Phase D5, Cassandra since
/// Phase D8, Oracle's check through a tunnel) or answer for their driver's (MySQL, TiDB), so §13 rule 2 is decided in one
/// place for them. What it does not look at is written there too: revocation, SHA-1 and short keys.
/// </summary>
public static class ServerCertificate
{
    /// <summary>
    /// The chain policy of a handshake that Querithm sets up. A certificate can name an address to fetch its unknown issuer
    /// from. The server chose that address and nothing is trusted yet, so nobody goes there: only the profile's address is
    /// dialled (D2). The server has to send its intermediate certificates itself, as TLS asks of it. .NET has one switch for
    /// both, so Windows does not fetch a public root it does not have yet either: such a certificate is refused, and the
    /// profile can name its CA file.
    /// </summary>
    public static X509ChainPolicy HandshakePolicy(X509RevocationMode revocation = X509RevocationMode.NoCheck) =>
        new() { RevocationMode = revocation, DisableCertificateDownloads = true };

    /// <summary>The profile's CA file (PEM, or one DER certificate), or null for the system's trusted CAs.</summary>
    public static X509Certificate2Collection? Roots(string? caPath)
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
    /// and, for Verify full, a certificate issued for <paramref name="host"/> (DNS name or IP address; null: the name the
    /// handshake was made with, which <paramref name="errors"/> answers for). Null when it passes, else what failed.
    /// </summary>
    public static TlsCertReason? Problem(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, CertificateRule rule, string? host, X509Certificate2Collection? roots)
    {
        if (rule == CertificateRule.None) return null;
        if (certificate == null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return TlsCertReason.Other;
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var now = DateTime.Now;
        if (leaf.NotAfter < now || leaf.NotBefore > now) return TlsCertReason.Expired;
        if (!IsTrusted(leaf, chain, errors, roots)) return TlsCertReason.UntrustedRoot;
        if (rule != CertificateRule.ChainAndName) return null;
        return (host == null ? (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0 : IsIssuedFor(leaf, host)) ? null : TlsCertReason.NameMismatch;
    }

    /// <summary>
    /// A chain for server authentication ends at one of <paramref name="roots"/>, or for null at a CA of the system: the
    /// handshake built that one already and says so in <paramref name="errors"/>.
    /// </summary>
    public static bool IsTrusted(X509Certificate2 leaf, X509Chain? handshake, SslPolicyErrors errors, X509Certificate2Collection? roots)
    {
        if (roots == null) return (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0;
        using var chain = ChainFor(handshake, HandshakePolicy());
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        return chain.Build(leaf);
    }

    /// <summary>A chain that knows the certificates the server sent, for a server's certificate.</summary>
    public static X509Chain ChainFor(X509Chain? handshake, X509ChainPolicy policy)
    {
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // server authentication
        if (handshake != null)
            foreach (var e in handshake.ChainElements) policy.ExtraStore.Add(e.Certificate);
        return new X509Chain { ChainPolicy = policy };
    }

    /// <summary>
    /// The certificate names <paramref name="host"/>. A name outside ASCII stands in a certificate in its <c>xn--</c> form, the
    /// one the handshake asks for too, and .NET compares what it is given.
    /// </summary>
    public static bool IsIssuedFor(X509Certificate2 leaf, string host)
    {
        if (!System.Text.Ascii.IsValid(host))
            try { host = new System.Globalization.IdnMapping().GetAscii(host); }
            catch (ArgumentException) { return false; } // no host name
        return leaf.MatchesHostname(host);
    }
}
