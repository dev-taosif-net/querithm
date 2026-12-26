using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.ClickHouse;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests.Security;

/// <summary>
/// §13 rule 2: a server's certificate can name an address for its issuer, and nobody goes there, since the server chose it.
/// Cassandra's own test is <see cref="CassandraSecurityTests.An_address_inside_the_certificate_is_never_dialled"/>. MySQL's,
/// Oracle's (without a tunnel) and SQL Server's drivers make their handshake themselves, and do go there (OPEN-ITEMS 2026-12-23).
/// </summary>
public sealed class CertificateAddressTests : IAsyncLifetime
{
    readonly string _dir = Directory.CreateTempSubdirectory("qaia-").FullName;
    readonly TcpListener _web = new(IPAddress.Loopback, 0), _server = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(60));
    readonly Dictionary<string, byte[]> _files = [];
    readonly List<string> _asked = [];
    Task _running = Task.CompletedTask;
    SslStreamCertificateContext _certificate = null!;
    string _ca = "";
    volatile string _read = "";
    bool _postgres;

    public async Task InitializeAsync()
    {
        _web.Start();
        _server.Start();
        var (ca, leaf) = Issue(WebUrl("issuer.crt"), null);
        _ca = Path.Combine(_dir, "ca.pem");
        await File.WriteAllTextAsync(_ca, ca.ExportCertificatePem());
        _certificate = SslStreamCertificateContext.Create(leaf, null, offline: true);
        _running = Task.WhenAll(Loop(_web, Answer), Loop(_server, Serve));
        // Windows goes to the address for the server too, the first time it uses the certificate.
        await Own(ServerCertificate.HandshakePolicy());
        await Asked();
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        _web.Stop();
        _server.Stop();
        await _running;
        _stop.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    [Theory]
    [InlineData(Engine.Pg, TlsMode.Require, false)]
    [InlineData(Engine.Pg, TlsMode.VerifyFull, false)]
    [InlineData(Engine.Pg, TlsMode.VerifyFull, true)]
    [InlineData(Engine.CockroachDb, TlsMode.VerifyFull, true)]
    [InlineData(Engine.ClickHouse, TlsMode.Require, false)]
    [InlineData(Engine.ClickHouse, TlsMode.VerifyFull, false)]
    [InlineData(Engine.ClickHouse, TlsMode.VerifyFull, true)]
    [InlineData(Engine.Oracle, TlsMode.VerifyFull, false)]
    [InlineData(Engine.Oracle, TlsMode.VerifyFull, true)]
    public async Task An_address_inside_the_certificate_is_never_dialled(Engine engine, TlsMode mode, bool caFile)
    {
        _postgres = engine is Engine.Pg or Engine.CockroachDb;
        var profile = new Profile
        {
            Id = $"aia-{Guid.NewGuid():N}", Name = "aia", Engine = engine, Host = "localhost", Port = ((IPEndPoint)_server.LocalEndpoint).Port, Auth = AuthKind.Password, Username = "u",
            TlsMode = mode, CaPath = caFile ? _ca : null, TimeoutS = 10,
        };
        // Each server hangs up after the handshake.
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            switch (engine)
            {
                case Engine.Oracle:
                    await OracleTunnelTls.ServerSubjectAsync("127.0.0.1", profile.Port!.Value, "localhost", profile.CaPath, 10, _stop.Token);
                    throw new IOException("read"); // the handshake is all of it
                case Engine.ClickHouse: await using (await new ClickHouseProvider().OpenAsync(profile, "pw", null, null, _stop.Token)) return;
                case Engine.CockroachDb: await using (await new CockroachDbProvider().OpenAsync(profile, "pw", null, null, _stop.Token)) return;
                default: await using (await new PostgresProvider().OpenAsync(profile, "pw", null, null, _stop.Token)) return;
            }
        });
        Assert.Empty(await Asked());

        // The control: a handshake that is not told so does go there.
        _postgres = false;
        if (OperatingSystem.IsMacOS()) return; // its own trust service fetches, in its own way
        await Own(new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck });
        Assert.NotEmpty(await Asked());
    }

    /// <summary>What the connection dialog says under Require (<c>engineNotes.ts</c>): ClickHouse's sign-in is the password, in each request.</summary>
    [Fact]
    public async Task ClickHouse_gives_the_password_to_whoever_answers_under_require()
    {
        var profile = new Profile { Id = "require", Name = "require", Engine = Engine.ClickHouse, Host = "localhost", Port = ((IPEndPoint)_server.LocalEndpoint).Port, Auth = AuthKind.Password, Username = "u", TlsMode = TlsMode.Require, TimeoutS = 10 };
        await Assert.ThrowsAnyAsync<Exception>(() => new ClickHouseProvider().OpenAsync(profile, "pw-of-the-test", null, null, _stop.Token));
        Assert.Contains(Convert.ToBase64String("u:pw-of-the-test"u8), _read, StringComparison.Ordinal);
    }

    /// <summary>TiDB under Verify full with the system's CAs: the driver asked whether the certificate was revoked, and Querithm asks in its place.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_revoked_certificate_is_told_from_a_good_one(bool revoked)
    {
        if (OperatingSystem.IsMacOS()) return; // its own trust service, with rules of its own
        var name = $"{Guid.NewGuid():N}.crl";
        var (ca, leaf) = Issue(null, WebUrl(name));
        var list = new CertificateRevocationListBuilder();
        if (revoked) list.AddEntry(leaf);
        lock (_files) _files["/" + name] = list.Build(ca, 1, DateTimeOffset.UtcNow.AddDays(1), HashAlgorithmName.SHA256, thisUpdate: DateTimeOffset.UtcNow.AddHours(-1));
        Assert.Equal(!revoked, await Task.Run(() => MySqlProvider.IsNotRevoked(leaf, null, [ca])));
        Assert.Contains("/" + name, await Asked());
        // Nobody answers for this one: refused, as the driver does.
        var (another, unknown) = Issue(null, WebUrl("none.crl"));
        Assert.False(await Task.Run(() => MySqlProvider.IsNotRevoked(unknown, null, [another])));
    }

    string WebUrl(string file) => $"http://127.0.0.1:{((IPEndPoint)_web.LocalEndpoint).Port}/{file}";

    static (X509Certificate2 Ca, X509Certificate2 Leaf) Issue(string? issuerUrl, string? revocationUrl)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var root = new CertificateRequest($"CN=Querithm Test CA {Guid.NewGuid():N}", key, HashAlgorithmName.SHA256);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        root.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        root.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(root.PublicKey, false));
        var ca = root.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        using var own = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", own, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        if (issuerUrl != null) request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension([], [issuerUrl]));
        if (revocationUrl != null) request.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([revocationUrl]));
        using var signed = request.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(own);
        return (ca, X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null)); // SChannel needs a key it can reach
    }

    /// <summary>What was asked of the web server since the last call. The question asked here is answered last, so nothing is still on its way.</summary>
    async Task<List<string>> Asked()
    {
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)_web.LocalEndpoint, _stop.Token);
        await client.GetStream().WriteAsync("GET /last HTTP/1.1\r\n\r\n"u8.ToArray(), _stop.Token);
        await client.GetStream().CopyToAsync(Stream.Null, _stop.Token);
        lock (_asked)
        {
            var all = _asked.Where(p => p != "/last").ToList();
            _asked.Clear();
            return all;
        }
    }

    async Task Own(X509ChainPolicy policy)
    {
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)_server.LocalEndpoint, _stop.Token);
        await using var tls = new SslStream(client.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", CertificateChainPolicy = policy, RemoteCertificateValidationCallback = (_, _, _, _) => true }, _stop.Token);
        await tls.WriteAsync(new byte[8], _stop.Token);
    }

    async Task Loop(TcpListener listener, Func<NetworkStream, Task> one)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(_stop.Token);
                await one(client.GetStream());
            }
            catch (Exception) { /* the client hung up, or the test is over */ }
        }
    }

    async Task Answer(NetworkStream s)
    {
        var buffer = new byte[4096];
        var n = await s.ReadAsync(buffer, _stop.Token);
        var path = System.Text.Encoding.ASCII.GetString(buffer, 0, n).Split(' ')[1];
        lock (_asked) _asked.Add(path);
        byte[]? body;
        lock (_files) body = _files.GetValueOrDefault(path);
        await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 {(body == null ? "404 Not Found" : "200 OK")}\r\nContent-Length: {body?.Length ?? 0}\r\nConnection: close\r\n\r\n"), _stop.Token);
        if (body != null) await s.WriteAsync(body, _stop.Token);
    }

    async Task Serve(NetworkStream s)
    {
        var head = new byte[8];
        while (_postgres)
        {
            await s.ReadExactlyAsync(head, _stop.Token);
            var tls = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(4)) == 80877103; // else a GSSENCRequest: no
            await s.WriteAsync(tls ? "S"u8.ToArray() : "N"u8.ToArray(), _stop.Token);
            if (tls) break;
        }
        await using var over = new SslStream(s);
        await over.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = _certificate }, _stop.Token);
        var buffer = new byte[4096];
        _read += System.Text.Encoding.ASCII.GetString(buffer, 0, await over.ReadAsync(buffer, _stop.Token));
    }
}
