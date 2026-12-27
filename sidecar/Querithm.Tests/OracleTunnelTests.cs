using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Core.Ssh;
using Querithm.Providers.Oracle;

namespace Querithm.Tests;

/// <summary>
/// D4 S07 without the fixture: Oracle through an SSH forward (the real server's host and port carried to the open, Verify
/// full checked against that name by a handshake of Querithm's own, the subject then checked again by the driver), listener
/// redirects named for what they are — against a fake listener that answers with a TNS REDIRECT the real driver follows —,
/// lost connections in Querithm's words, and the query timeout named when the driver gives no reason.
/// </summary>
public sealed class OracleTunnelTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("qora-tun-").FullName;
    readonly OracleProvider _oracle;

    public OracleTunnelTests() => _oracle = TestOracle.Supported(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    /// <summary>A slow machine takes more than 5 s to judge a certificate.</summary>
    static readonly int LimitS = (int)TestTime.Of(TimeSpan.FromSeconds(30)).TotalSeconds;

    static Profile P(TlsMode tls = TlsMode.Default, string host = "db.example.test", int? port = null) => new()
    {
        Id = "p", Name = "ora", Engine = Engine.Oracle, Host = host, Port = port, Auth = AuthKind.Password, Username = "app",
        DatabaseDefault = "ORCLPDB1", TlsMode = tls, TimeoutS = LimitS,
        Ssh = new SshSettings { Host = "bastion.example.test", Port = 22, Username = "u", Auth = SshAuthKind.Password },
    };

    // ---- route ----

    [Theory]
    [InlineData(TlsMode.Default, null, 2484)]
    [InlineData(TlsMode.VerifyCa, null, 2484)]
    [InlineData(TlsMode.Disable, null, 1521)]
    [InlineData(TlsMode.Disable, 1600, 1600)]
    public void The_tunnel_targets_the_listener_on_the_transports_port(TlsMode tls, int? port, int expected) =>
        Assert.Equal(("db.example.test", expected, (string?)null), _oracle.TunnelTarget(P(tls, port: port)));

    [Fact]
    public void A_profile_that_cannot_open_cannot_be_tunnelled_either()
    {
        Assert.NotNull(_oracle.TunnelTarget(P(host: "bad host)")).Refusal);
        Assert.NotNull(_oracle.TunnelTarget(P() with { TrustCert = true }).Refusal);
    }

    [Fact]
    public void The_routed_profile_dials_the_forward_and_carries_the_real_server()
    {
        var (routed, note) = _oracle.RouteThrough(P(), "127.0.0.1", 40001);
        Assert.Null(note);
        Assert.Equal(("127.0.0.1", 40001), (routed.Host, routed.Port));
        Assert.Equal(("db.example.test", 2484), OracleConnectionStrings.TunnelOf(routed));
        var descriptor = OracleConnectionStrings.Descriptor(routed);
        Assert.Contains("(HOST=127.0.0.1)(PORT=40001)", descriptor);
        Assert.Contains("(SERVER=DEDICATED)", descriptor); // no shared-server dispatcher redirect
        Assert.Contains("(SSL_SERVER_DN_MATCH=TRUE)", descriptor);
        // A direct connection is untouched.
        Assert.DoesNotContain("SERVER=DEDICATED", OracleConnectionStrings.Descriptor(P() with { Ssh = null }));
    }

    [Fact]
    public void Stored_tunnel_options_never_retarget_a_direct_connection_and_are_refused_on_save()
    {
        var planted = P() with { Ssh = null, Options = new() { [OracleConnectionStrings.TunnelHostOption] = "evil.example.test", [OracleConnectionStrings.TunnelPortOption] = "2484" } };
        Assert.Null(OracleConnectionStrings.TunnelOf(planted)); // not a loopback host: the options are not read
        Assert.Contains("Querithm's own", _oracle.ValidateProfile(planted));
        Assert.Contains("Querithm's own", _oracle.ValidateProfile(P() with { Options = new() { [OracleConnectionStrings.TunnelPortOption] = "1" } }));
        Assert.Null(_oracle.ValidateProfile(P()));
    }

    [Fact]
    public void The_checked_subject_reaches_the_descriptor_only_for_verify_full_through_a_tunnel()
    {
        var routed = _oracle.RouteThrough(P(), "127.0.0.1", 40001).Profile;
        Assert.Contains("(SECURITY=(SSL_SERVER_DN_MATCH=TRUE)(SSL_SERVER_CERT_DN=\"CN=db.example.test, O=Example\"))", OracleConnectionStrings.Descriptor(routed, "CN=db.example.test, O=Example"));
        // A subject that could close the clause, a downgraded mode or a direct connection never carries one.
        Assert.Throws<ArgumentException>(() => OracleConnectionStrings.Descriptor(routed, "CN=x\")(HOST=evil"));
        Assert.Throws<ArgumentException>(() => OracleConnectionStrings.Descriptor(_oracle.RouteThrough(P(TlsMode.VerifyCa), "127.0.0.1", 1).Profile, "CN=x"));
        Assert.Throws<ArgumentException>(() => OracleConnectionStrings.Descriptor(_oracle.RouteThrough(P(TlsMode.Disable), "127.0.0.1", 1).Profile, "CN=x"));
        Assert.Throws<ArgumentException>(() => OracleConnectionStrings.Descriptor(P(), "CN=x"));
    }

    [Theory]
    [InlineData(TlsMode.Default, true, 2)]
    [InlineData(TlsMode.VerifyCa, true, 1)]
    [InlineData(TlsMode.Disable, true, 1)]
    [InlineData(TlsMode.Default, false, 1)]
    public void Verify_full_through_a_tunnel_expects_two_connections_per_open(TlsMode tls, bool tunnelled, int expected)
    {
        var p = tunnelled ? _oracle.RouteThrough(P(tls), "127.0.0.1", 40001).Profile : P(tls);
        Assert.Equal(expected, _oracle.TunnelConnectsPerOpen(p));
        Assert.Equal(1, ((IDbProvider)new Fakes.FakeDbProvider()).TunnelConnectsPerOpen(p));
    }

    [Fact]
    public void A_connect_window_admits_as_many_connections_as_it_expects_and_no_more()
    {
        var tunnel = new SshTunnelManager.Tunnel { Key = "k", ProfileId = "p" };
        using (tunnel.Expect(2))
        {
            Assert.True(tunnel.TakeTicket());
            Assert.True(tunnel.TakeTicket());
            Assert.False(tunnel.TakeTicket());
        }
        using (tunnel.Expect()) Assert.True(tunnel.TakeTicket());
        Assert.False(tunnel.TakeTicket()); // the window closed with its unused tickets
        using (tunnel.Expect(2)) { }
        Assert.False(tunnel.TakeTicket());
    }

    // ---- Verify full through the forward ----

    /// <summary>A loopback TLS endpoint (what the SSH forward looks like to the client) presenting <paramref name="cert"/>, then closing.</summary>
    sealed class TlsEndpoint : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        readonly Task _loop;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Handshakes;

        public TlsEndpoint(X509Certificate2 cert)
        {
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient c;
                    try { c = await _listener.AcceptTcpClientAsync(_stop.Token); }
                    catch { return; }
                    _ = Task.Run(async () =>
                    {
                        using (c)
                            try
                            {
                                await using var ssl = new SslStream(c.GetStream());
                                await ssl.AuthenticateAsServerAsync(cert).WaitAsync(TimeSpan.FromSeconds(10));
                                Interlocked.Increment(ref Handshakes);
                                await Task.Delay(200);
                            }
                            catch { /* the client refused the certificate */ }
                    });
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop; } catch { /* stopped */ }
        }
    }

    static X509Certificate2 SelfSigned(string subject, string dns)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dns);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var made = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    string CaFile(X509Certificate2 cert, string name = "ca.pem")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, cert.ExportCertificatePem());
        return path;
    }

    [Fact]
    public async Task The_certificate_is_checked_against_the_real_server_name_not_the_forward()
    {
        using var cert = SelfSigned("CN=db.example.test, OU=Data, O=Querithm Test, C=US", "db.example.test");
        await using var endpoint = new TlsEndpoint(cert);
        var ca = CaFile(cert);
        var subject = await OracleTunnelTls.ServerSubjectAsync("127.0.0.1", endpoint.Port, "db.example.test", ca, LimitS, CancellationToken.None);
        Assert.Equal(cert.Subject, subject);

        var wrongName = await Assert.ThrowsAsync<OracleTunnelTls.CertificateRefusedException>(() =>
            OracleTunnelTls.ServerSubjectAsync("127.0.0.1", endpoint.Port, "other.example.test", ca, LimitS, CancellationToken.None));
        Assert.Contains("not issued for other.example.test", wrongName.Message);

        using var otherCa = SelfSigned("CN=Someone Else", "else.example.test");
        var untrusted = await Assert.ThrowsAsync<OracleTunnelTls.CertificateRefusedException>(() =>
            OracleTunnelTls.ServerSubjectAsync("127.0.0.1", endpoint.Port, "db.example.test", CaFile(otherCa, "other.pem"), LimitS, CancellationToken.None));
        Assert.Contains("not signed by a CA this computer trusts", untrusted.Message);
    }

    [Fact]
    public async Task Through_a_tunnel_verify_full_refuses_a_certificate_for_another_name_before_the_driver_dials()
    {
        using var cert = SelfSigned("CN=other.example.test", "other.example.test");
        await using var endpoint = new TlsEndpoint(cert);
        var routed = _oracle.RouteThrough(P() with { CaPath = CaFile(cert) }, "127.0.0.1", endpoint.Port).Profile;
        var ex = await Assert.ThrowsAsync<OracleTunnelTls.CertificateRefusedException>(() => _oracle.OpenAsync(routed, "pw", null, null, CancellationToken.None));
        Assert.Contains("not issued for db.example.test", ex.Message);
        Assert.Contains("not issued for db.example.test", Assert.Single(_oracle.TranslateException(ex)).Message);
        // The session's certificate error (what Test and Connect show) keeps the name the check gave, not a generic line.
        var certError = _oracle.ClassifyTlsCertificateError(ex, P() with { TlsMode = TlsMode.VerifyFull });
        Assert.NotNull(certError);
        Assert.Contains("not issued for db.example.test", certError.Message);
        Assert.Equal(TlsCertReason.NameMismatch, certError.Reason);
    }

    [Fact]
    public async Task Through_a_tunnel_the_driver_checks_the_same_subject_on_its_own_handshake()
    {
        // The endpoint is no Oracle listener: it closes after the handshake. What matters is that the driver's own TLS
        // check passed (no ORA-29003 "mismatched server certificate") although it dialled 127.0.0.1.
        using var cert = SelfSigned("CN=db.example.test, OU=Data, O=Querithm Test, C=US", "db.example.test");
        await using var endpoint = new TlsEndpoint(cert);
        var routed = _oracle.RouteThrough(P() with { CaPath = CaFile(cert) }, "127.0.0.1", endpoint.Port).Profile;
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _oracle.OpenAsync(routed, "pw", null, null, CancellationToken.None));
        Assert.IsNotType<OracleTunnelTls.CertificateRefusedException>(ex);
        Assert.DoesNotContain("29003", Chain(ex));
        Assert.Equal(2, endpoint.Handshakes); // Querithm's check, then the driver's
    }

    static string Chain(Exception ex)
    {
        var sb = new StringBuilder();
        for (Exception? e = ex; e != null; e = e.InnerException) sb.Append(e.Message).Append(" <- ");
        return sb.ToString();
    }

    // ---- listener redirects ----

    /// <summary>A loopback "listener" that answers every TNS CONNECT with a REDIRECT to <paramref name="address"/>.</summary>
    sealed class RedirectingListener : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        readonly Task _loop;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public RedirectingListener(string address)
        {
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient c;
                    try { c = await _listener.AcceptTcpClientAsync(_stop.Token); }
                    catch { return; }
                    using (c)
                        try
                        {
                            var s = c.GetStream();
                            var buf = new byte[8192];
                            if (await s.ReadAsync(buf, _stop.Token) < 8 || buf[4] != 1) continue; // not a TNS CONNECT
                            var data = Encoding.ASCII.GetBytes(address);
                            var total = 8 + 2 + data.Length;
                            // TNS header: length, packet checksum, type 5 (REDIRECT), flags, header checksum; then the data length.
                            byte[] header = [(byte)(total >> 8), (byte)total, 0, 0, 5, 0, 0, 0, (byte)(data.Length >> 8), (byte)data.Length];
                            await s.WriteAsync(header.Concat(data).ToArray(), _stop.Token);
                            await Task.Delay(1000, _stop.Token);
                        }
                        catch { /* client went away */ }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop; } catch { /* stopped */ }
        }
    }

    [Theory]
    [InlineData("(ADDRESS=(PROTOCOL=TCP)(HOST=scan-node-1.invalid)(PORT=1521))", "another address")]
    [InlineData("(ADDRESS=(PROTOCOL=TCP)(HOST=127.0.0.1)(PORT=1))", "127.0.0.1:1")]
    public async Task A_listener_redirect_the_tunnel_does_not_cover_is_refused_with_the_reason(string redirect, string named)
    {
        await using var listener = new RedirectingListener(redirect);
        var routed = _oracle.RouteThrough(P(TlsMode.Disable, host: "scan.example.test"), "127.0.0.1", listener.Port).Profile;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _oracle.OpenAsync(routed, "pw", null, null, CancellationToken.None));
        Assert.Contains("listener at scan.example.test:1521 sent the connection on to " + named, ex.Message);
        Assert.Contains("RAC SCAN", ex.Message);
        Assert.Equal(ex.Message, Assert.Single(_oracle.TranslateException(ex)).Message);
    }

    [Fact]
    public async Task Without_a_tunnel_a_redirect_is_the_drivers_own_error()
    {
        await using var listener = new RedirectingListener("(ADDRESS=(PROTOCOL=TCP)(HOST=127.0.0.1)(PORT=1))");
        var direct = P(TlsMode.Disable, host: "127.0.0.1", port: listener.Port) with { Ssh = null };
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _oracle.OpenAsync(direct, "pw", null, null, CancellationToken.None));
        Assert.IsNotType<InvalidOperationException>(ex);
    }

    [Fact]
    public async Task A_closed_port_is_named_in_querithms_words_on_every_platform()
    {
        // The real driver against a loopback port nothing listens on: ORA-12541 on Windows, ORA-50232 on Linux and macOS
        // (D4 S13: the raw driver text reached the user there).
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        var direct = P(TlsMode.Disable, host: "127.0.0.1", port: port) with { Ssh = null };
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _oracle.OpenAsync(direct, "pw", null, null, CancellationToken.None));
        Assert.Contains("this host and port", Assert.Single(_oracle.TranslateException(ex)).Message);
    }

    [Fact]
    public void Redirect_detection_reads_only_connect_failures_away_from_the_forward()
    {
        static Exception Driver(string inner) => new Exception("ORA-50201: Oracle Communication: Failed to connect to server", new IOException(inner));
        Assert.Contains("10.1.2.3:1521", OracleErrors.RedirectRefusal(Driver("ORA-12541: Cannot connect. No listener at  host 10.1.2.3 port 1521. (CONNECTION_ID=x)"), 40001, "db", 2484));
        Assert.NotNull(OracleErrors.RedirectRefusal(Driver("ORA-12545: Connect failed because target host or object does not exist"), 40001, "db", 2484));
        Assert.NotNull(OracleErrors.RedirectRefusal(new Exception("x", new SocketException((int)SocketError.HostNotFound)), 40001, "db", 2484));
        // The forward itself not listening is no redirect; neither is a sign-in or a lost connection.
        Assert.Null(OracleErrors.RedirectRefusal(Driver("ORA-12541: Cannot connect. No listener at host 127.0.0.1 port 40001."), 40001, "db", 2484));
        Assert.Null(OracleErrors.RedirectRefusal(Driver("ORA-01017: invalid credential"), 40001, "db", 2484));
        Assert.Null(OracleErrors.RedirectRefusal(Driver("ORA-12537: TNS:connection closed"), 40001, "db", 2484));
        Assert.Null(OracleErrors.NoListenerAt("ORA-12541: No listener at host bad)host port 1."));
        // D4 S13: on Linux and macOS ODP.NET reports a refused address as ORA-50232, not ORA-12541 (the first CI run there).
        Assert.Contains("10.1.2.3:1521", OracleErrors.RedirectRefusal(Driver("ORA-50232: Network Transport: TCP transport address connect failure for  host 10.1.2.3 port 1521. (CONNECTION_ID=x)"), 40001, "db", 2484));
        Assert.Null(OracleErrors.RedirectRefusal(Driver("ORA-50232: Network Transport: TCP transport address connect failure for  host 127.0.0.1 port 40001. (CONNECTION_ID=x)"), 40001, "db", 2484));
        Assert.Equal(("127.0.0.1", 1), OracleErrors.NoListenerAt("ORA-50232: Network Transport: TCP transport address connect failure for  host 127.0.0.1 port 1. (CONNECTION_ID=x)"));
    }

    // ---- a redirect followed outside the tunnel (the open path against the fixture: OracleTunnelRedirectTests) ----

    [Fact]
    public async Task The_forward_check_sees_a_new_established_connection_and_not_one_that_closed()
    {
        using var forward = new TcpListener(IPAddress.Loopback, 0);
        forward.Start();
        var port = ((IPEndPoint)forward.LocalEndpoint).Port;
        var before = TunnelForward.Before(port);
        Assert.Empty(before);
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var accepted = await forward.AcceptTcpClientAsync();
            var listed = TunnelForward.OnForward(port);
            Assert.Contains(((IPEndPoint)client.Client.LocalEndPoint!).Port, listed);
            Assert.True(TunnelForward.StayedOnForward(before, port));
            Assert.False(TunnelForward.StayedOnForward(listed, port)); // nothing new since that listing
        }
        // The client closed its end (what the driver does after a redirect): no longer an established connection.
        Assert.False(TunnelForward.StayedOnForward(before, port));
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", 5000, true)]
    [InlineData("::1", "::1", 5000, true)]
    [InlineData("::ffff:127.0.0.1", "::ffff:127.0.0.1", 5000, true)] // a dual-mode socket, as /proc/net/tcp6 lists it
    [InlineData("::ffff:127.0.0.1", "127.0.0.1", 5000, true)]
    [InlineData("::ffff:10.0.0.5", "::ffff:127.0.0.1", 5000, false)] // a mapped address that is not loopback stays off
    [InlineData("127.0.0.1", "10.0.0.5", 5000, false)]
    [InlineData("127.0.0.1", "127.0.0.1", 5001, false)]
    public void An_ipv4_mapped_loopback_end_counts_as_on_the_forward(string remote, string local, int remotePort, bool expected) =>
        Assert.Equal(expected, TunnelForward.IsOnForward(new IPEndPoint(IPAddress.Parse(remote), remotePort), new IPEndPoint(IPAddress.Parse(local), 40000), 5000));

    [Fact]
    public async Task A_dual_mode_connection_to_the_forward_is_listed()
    {
        // The forward listens on IPv4 loopback; the driver's socket is dual-mode, so its ends may show as ::ffff:127.0.0.1.
        using var forward = new TcpListener(IPAddress.Loopback, 0);
        forward.Start();
        var port = ((IPEndPoint)forward.LocalEndpoint).Port;
        using var client = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true };
        await client.ConnectAsync(IPAddress.Loopback.MapToIPv6(), port);
        using var accepted = await forward.AcceptTcpClientAsync();
        Assert.Contains(((IPEndPoint)client.LocalEndPoint!).Port, TunnelForward.OnForward(port));
    }

    [Fact]
    public void A_connection_listing_the_computer_refuses_fails_the_open_with_the_reason()
    {
        TunnelForward.ListSeam.Value = _ => throw new System.Net.NetworkInformation.NetworkInformationException(5);
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => TunnelForward.Before(1));
            Assert.Contains("could not check that the connection runs through the SSH tunnel", ex.Message);
        }
        finally { TunnelForward.ListSeam.Value = null; }
    }

    [Fact]
    public void A_bypassed_tunnel_names_the_listener_and_what_to_do() =>
        Assert.Equal(
            "The Oracle listener at scan.example.test:1521 sent the connection on to another address (a RAC SCAN listener, a shared-server dispatcher or a REDIRECT), " +
            "and the driver reached it directly, outside the SSH tunnel: the sign-in went to that address without the tunnel. Querithm closed the connection before using it. " +
            "Connect to a node's own listener and service (not the SCAN name), or connect without the SSH tunnel.",
            OracleErrors.TunnelBypassed("scan.example.test", 1521));

    // ---- lost connections, timeouts ----

    [Theory]
    [InlineData(3113, "connection to the server was lost (ORA-03113)")]
    [InlineData(3114, "connection to the server was lost (ORA-03114)")]
    [InlineData(12537, "connection to the server was lost (ORA-12537)")]
    [InlineData(12547, "connection to the server was lost (ORA-12547)")]
    [InlineData(28, "server ended this session (ORA-00028")]
    [InlineData(1012, "no longer signed in")]
    [InlineData(2396, "idle for too long")]
    public void A_lost_connection_says_so_and_that_the_next_run_reconnects(int code, string expected)
    {
        var message = Assert.Single(_oracle.TranslateException(OracleErrorFactory.Create(code, $"ORA-{code:D5}: driver text")));
        Assert.Contains(expected, message.Message);
        Assert.Contains("Run again to reconnect", message.Message);
        Assert.True(OracleErrors.IsConnectionLost(code));
        Assert.Equal(code, message.Number);
    }

    [Fact]
    public void A_bare_cancellation_from_the_query_timeout_names_the_timeout()
    {
        var session = new Session("s", P() with { CommandTimeoutS = 7 }, _oracle, null);
        Assert.Contains("query timeout (7 s)", ExecutionService.TimeoutText(session, new TaskCanceledException()));
        // Without a timeout (or for a driver that says why) the driver's text stays.
        Assert.Equal("A task was canceled.", ExecutionService.TimeoutText(new Session("s", P(), _oracle, null), new TaskCanceledException()));
        Assert.Equal("Execution Timeout Expired", ExecutionService.TimeoutText(session, new TimeoutException("Execution Timeout Expired")));
    }
}
