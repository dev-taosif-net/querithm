using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// The TLS handshake (§13 rule 2). It either ends with the server's certificate checked by the profile's rule, or the
/// connection is not made: there is no way from here to plain text. Nothing but the handshake is sent before it ends.
/// </summary>
internal static class CassandraTls
{
    public static async Task<SslStream> HandshakeAsync(Stream network, CassandraEndpoint endpoint, CancellationToken ct)
    {
        TlsCertReason? refused = null;
        var watched = new FirstByteStream(network);
        var tls = new SslStream(watched, leaveInnerStreamOpen: false);
        try
        {
            await tls.AuthenticateAsClientAsync(Options(endpoint, reason => refused = reason), ct).ConfigureAwait(false);
            return tls;
        }
        catch (Exception ex)
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested) throw;
            if (refused is { } reason) throw new CassandraTlsException(reason, ex);
            if (watched.First is null && endpoint.Dial != null) throw new CassandraConnectException(NoAnswerThroughTunnel(endpoint), ex);
            // A TLS server's first byte is a record type (20 to 23); Cassandra without encryption answers with an error frame or
            // hangs up. Read from the wire, so the answer does not depend on how each system's TLS library words it.
            throw watched.First is null or < 20 or > 23
                ? new CassandraConnectException(CassandraErrors.NoTls, ex)
                : new CassandraConnectException($"The TLS connection could not be set up: {TlsCertificateClassifier.CleanDetail(TlsCertificateClassifier.DeepestInnerMessage(ex) ?? ex.Message)}", ex);
        }
    }

    /// <summary>
    /// An SSH forward accepts every connection and then closes it when the SSH server cannot reach the address, so a node that is
    /// down looks like one that hangs up. That says nothing about encryption, and no other mode is suggested for it.
    /// </summary>
    internal static string NoAnswerThroughTunnel(CassandraEndpoint endpoint) =>
        $"The connection closed before {endpoint} answered. The SSH server may not reach that address: check the host and the port as the SSH server knows them, and that the server is running.";

    /// <summary>What the handshake is told; <paramref name="refused"/> hears why the certificate failed the profile's rule.</summary>
    internal static SslClientAuthenticationOptions Options(CassandraEndpoint endpoint, Action<TlsCertReason> refused) => new()
    {
        TargetHost = endpoint.Host,
        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        // A certificate can name an address to fetch its unknown issuer from. The server chose that address and nothing is trusted
        // yet, so nobody goes there: only the profile's address is dialled (D2). The server has to send its intermediate
        // certificates itself, as TLS asks of it. .NET has one switch for both, so Windows does not fetch a public root it does not
        // have yet either: such a certificate is refused, and the profile can name its CA file.
        CertificateChainPolicy = new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true },
        RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
        {
            if (ServerCertificate.Problem(certificate, chain, errors, endpoint.Rule, endpoint.Host, endpoint.Roots) is not { } reason) return true;
            refused(reason);
            return false;
        },
    };

    /// <summary>Passes everything through and remembers the first byte the server sent.</summary>
    sealed class FirstByteStream(Stream inner) : Stream
    {
        public byte? First { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n > 0) First ??= buffer.Span[0];
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            var n = inner.Read(buffer);
            if (n > 0) First ??= buffer[0];
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.WriteAsync(buffer, offset, count, ct);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
