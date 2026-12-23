using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Querithm.Contract.Providers;

/// <summary>What a TLS mode asks of the server's certificate: nothing (Require, Disable), a trusted chain (Verify CA), or the chain and the server's name (Verify full).</summary>
public enum CertificateRule { None, Chain, ChainAndName }

/// <summary>
/// The certificate check of the providers that make their own TLS connections (ClickHouse since Phase D5, Cassandra since
/// Phase D8), so §13 rule 2 is decided in one place for them.
/// </summary>
public static class ServerCertificate
{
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
    /// and, for Verify full, a certificate issued for <paramref name="host"/> (DNS name or IP address). Null when it passes,
    /// else what failed.
    /// </summary>
    public static TlsCertReason? Problem(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, CertificateRule rule, string host, X509Certificate2Collection? roots)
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
            custom.ChainPolicy.DisableCertificateDownloads = chain?.ChainPolicy.DisableCertificateDownloads ?? false; // as the handshake was told
            custom.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // server authentication
            if (chain != null)
                foreach (var e in chain.ChainElements) custom.ChainPolicy.ExtraStore.Add(e.Certificate);
            if (!custom.Build(leaf)) return TlsCertReason.UntrustedRoot;
        }
        return rule == CertificateRule.ChainAndName && !leaf.MatchesHostname(host) ? TlsCertReason.NameMismatch : null;
    }
}
