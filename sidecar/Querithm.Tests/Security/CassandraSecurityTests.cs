using System.Data;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using static Querithm.Tests.CassandraConnectionTests;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests.Security;

/// <summary>
/// §13 for the Cassandra client (Phase D8, docs/plans/cassandra.md §8): only the given address is dialled, TLS is on by
/// default and never given up, the password goes only to a password sign-in and only after TLS is settled, everything the
/// server sends has a limit, and no error repeats a statement, a value or a secret.
/// </summary>
public sealed class CassandraSecurityTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("querithm-cassandra-").FullName;
    public void Dispose() => Assert.True(TestFolder.Delete(_dir), "a file was left open");

    static Profile Profile(FakeCassandraServer server, Func<Profile, Profile>? with = null) => (with ?? (p => p))(new Profile
    { Id = "p", Name = "p", Engine = Engine.Cassandra, Host = "localhost", Port = server.Port, Auth = AuthKind.Password, Username = "tester", TimeoutS = 20 });

    string Pem(X509Certificate2 ca)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pem");
        File.WriteAllText(path, ca.ExportCertificatePem());
        return path;
    }

    static async Task<Exception?> Open(Profile p, string? secret = FakeCassandraServer.Password)
    {
        await using var c = CassandraConnections.Create(p, secret, null);
        var ex = await Record.ExceptionAsync(() => c.OpenAsync(Bound()));
        Assert.Equal(ex == null ? ConnectionState.Open : ConnectionState.Closed, c.State);
        return ex;
    }

    // ---------------------------------------------------------------- D2: only the given address

    [Fact]
    public async Task An_address_the_server_advertises_is_never_dialled()
    {
        await using var server = new FakeCassandraServer();
        // Another node's address: a loopback alias with the same port, where a driver that follows system.peers would go.
        using var peer = new TcpListener(IPAddress.Parse("127.0.0.2"), server.Port);
        try { peer.Start(); } catch (SocketException) { /* macOS has no 127.0.0.2: only the count of the server's own connections is left there */ }
        server.Peers.Add((IPAddress.Parse("127.0.0.2"), server.SchemaVersion));
        server.Local["broadcast_address"] = server.Local["rpc_address"] = server.Local["listen_address"] = "127.0.0.2";
        server.Supports["PEERS"] = ["127.0.0.2"];
        server.Respond = async (q, p) => { if (!q.Text.StartsWith("CREATE", StringComparison.Ordinal)) return false; await p.SchemaChangeAsync(); return true; };
        var (c, _) = await OpenAsync(server, Settings(server, keyspace: "ks"));
        await ReadAsync(Command(c, "CREATE TABLE t (k int PRIMARY KEY)"));
        await ReadAsync(Command(c, "SELECT 1"));
        await c.ChangeDatabaseAsync("other", Bound());
        await c.ValidateAsync(Bound());
        await c.DisposeAsync();
        Assert.Equal(1, server.Connections);
        Assert.False(peer.Server.IsBound && peer.Pending());
        // No events are asked for either: they would name other nodes.
        Assert.DoesNotContain(server.Requests, q => q.Opcode == 0x0B);
    }

    // ---------------------------------------------------------------- TLS

    [Fact]
    public void Tls_is_on_and_checked_unless_the_profile_says_otherwise()
    {
        CassandraEndpoint Of(TlsMode mode, Dictionary<string, string>? options = null) => CassandraConnections.SettingsOf(new Profile
        { Id = "p", Name = "p", Engine = Engine.Cassandra, Host = "db.example.com", Auth = AuthKind.Password, TlsMode = mode, Options = options }, null, null).Endpoint;
        Assert.Equal((true, CertificateRule.ChainAndName), (new CassandraEndpoint { Host = "h" }.Tls, new CassandraEndpoint { Host = "h" }.Rule));
        Assert.All(new[] { TlsMode.Default, TlsMode.Strict, TlsMode.VerifyFull, TlsMode.Prefer, TlsMode.Optional }, m => Assert.Equal((true, CertificateRule.ChainAndName), (Of(m).Tls, Of(m).Rule)));
        Assert.Equal((true, CertificateRule.Chain), (Of(TlsMode.VerifyCa).Tls, Of(TlsMode.VerifyCa).Rule));
        Assert.Equal((true, CertificateRule.None), (Of(TlsMode.Require).Tls, Of(TlsMode.Require).Rule));
        Assert.False(Of(TlsMode.Disable).Tls);
        // Options in a stored profile change none of it, and cannot send a direct connection elsewhere.
        var forged = Of(TlsMode.Default, new() { ["tls"] = "false", ["ssl"] = "false", ["tunnelTlsHost"] = "evil.example.com", ["tunnelPort"] = "1" });
        Assert.Equal((true, CertificateRule.ChainAndName, "db.example.com", 9042, null), (forged.Tls, forged.Rule, forged.Host, forged.Port, forged.Dial));
    }

    [Fact]
    public async Task The_certificate_is_checked_by_the_profiles_rule_before_anything_is_sent()
    {
        var (ca, certificate) = Certificates("localhost");
        var (otherCa, _) = Certificates();
        await using var server = new FakeCassandraServer { Certificate = certificate, Authenticator = PasswordAuthenticator, Account = ("tester", FakeCassandraServer.Password) };
        async Task Refused(TlsCertReason reason, Func<Profile, Profile> with)
        {
            var before = server.Requests.Count;
            var ex = await Open(Profile(server, with));
            Assert.Equal(reason, Assert.IsType<CassandraTlsException>(ex).Reason);
            Assert.Equal(before, server.Requests.Count); // not even OPTIONS
            var error = CassandraErrors.CertificateError(ex, Profile(server, with), Engine.Cassandra)!;
            Assert.Equal((reason, true, false, true), (error.Reason, error.CanSwitchToRequire, error.CanTrustCert, error.SupportsCaPath));
            Assert.Contains("certificate could not be verified", Assert.Single(CassandraErrors.Translate(ex)).Message);
        }
        async Task Fine(Func<Profile, Profile> with) => Assert.Null(await Open(Profile(server, with)));

        await Refused(TlsCertReason.UntrustedRoot, p => p);
        await Refused(TlsCertReason.UntrustedRoot, p => p with { TlsMode = TlsMode.VerifyFull, CaPath = Pem(otherCa) });
        await Refused(TlsCertReason.UntrustedRoot, p => p with { TlsMode = TlsMode.VerifyCa, CaPath = Pem(otherCa) });
        await Refused(TlsCertReason.NameMismatch, p => p with { CaPath = Pem(ca), Host = "127.0.0.1" });
        await Fine(p => p with { CaPath = Pem(ca) });
        await Fine(p => p with { TlsMode = TlsMode.VerifyCa, CaPath = Pem(ca), Host = "127.0.0.1" });
        await Fine(p => p with { TlsMode = TlsMode.Require });
        Assert.Null(CassandraErrors.CertificateError(new InvalidOperationException(), Profile(server), Engine.Cassandra));
    }

    /// <summary>
    /// A certificate can name an address to fetch its unknown issuer from. The server chose it, and nothing is trusted yet, so
    /// nobody goes there (D2 of the plan): neither the handshake's own check nor the one against a CA file. Without a TLS server
    /// here: Windows' own server side looks for its issuer too, and would be counted.
    /// </summary>
    [Theory]
    [InlineData(TlsMode.VerifyFull, false)]
    [InlineData(TlsMode.VerifyFull, true)]
    [InlineData(TlsMode.VerifyCa, true)]
    [InlineData(TlsMode.Require, false)]
    public void An_address_inside_the_certificate_is_never_dialled(TlsMode mode, bool caFile)
    {
        using var elsewhere = new TcpListener(IPAddress.Loopback, 0);
        elsewhere.Start();
        var (_, certificate) = Certificates(issuerUrl: $"http://127.0.0.1:{((IPEndPoint)elsewhere.LocalEndpoint).Port}/{Guid.NewGuid():N}.crt");
        var refused = new List<TlsCertReason>();
        var options = CassandraTls.Options(CassandraConnections.SettingsOf(new Profile
        { Id = "p", Name = "p", Engine = Engine.Cassandra, Host = "localhost", Auth = AuthKind.Password, TlsMode = mode, CaPath = caFile ? Pem(Certificates(caName: "Another CA").Ca) : null }, null, null).Endpoint, refused.Add);
        // As SslStream does it: the chain with the policy it was given, and then the callback.
        using var chain = new X509Chain { ChainPolicy = options.CertificateChainPolicy! };
        Assert.False(chain.Build(certificate));
        Assert.Equal(mode == TlsMode.Require, options.RemoteCertificateValidationCallback!(this, certificate, chain, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Equal(mode == TlsMode.Require ? [] : [TlsCertReason.UntrustedRoot], refused);
        Assert.False(elsewhere.Pending());
        // The control: a chain that is not told so does go there.
        if (OperatingSystem.IsMacOS()) return; // its own trust service fetches, in its own way
        using var usual = new X509Chain();
        usual.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        usual.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(1);
        Assert.False(usual.Build(certificate));
        Assert.True(elsewhere.Pending());
    }

    [Fact]
    public async Task An_expired_certificate_is_refused()
    {
        var (ca, certificate) = Certificates(until: DateTimeOffset.UtcNow.AddDays(-1));
        await using var server = new FakeCassandraServer { Certificate = certificate };
        Assert.Equal(TlsCertReason.Expired, Assert.IsType<CassandraTlsException>(await Open(Profile(server, p => p with { CaPath = Pem(ca) }))).Reason);
        Assert.Empty(server.Requests);
    }

    /// <summary>Through an SSH forward the sockets go to the loopback end, and the certificate must still be the real server's.</summary>
    [Fact]
    public async Task Through_a_tunnel_the_certificate_is_checked_against_the_real_name()
    {
        var (ca, certificate) = Certificates("db.internal");
        await using var server = new FakeCassandraServer { Certificate = certificate };
        var real = Profile(server, p => p with { Host = "db.internal", Port = 9142, CaPath = Pem(ca) });
        var (host, port, refusal) = CassandraConnections.TunnelTarget(real);
        Assert.Equal(("db.internal", 9142, null), (host, port, refusal));
        var routed = CassandraConnections.RouteThrough(real, "127.0.0.1", server.Port);
        await using (var c = CassandraConnections.Create(routed, null, null))
        {
            await c.OpenAsync(Bound());
            Assert.Equal("db.internal:9142", c.DataSource);
        }
        Assert.Equal(TlsCertReason.NameMismatch, Assert.IsType<CassandraTlsException>(await Open(CassandraConnections.RouteThrough(real with { Host = "db.other" }, "127.0.0.1", server.Port))).Reason);
        Assert.Contains("db.internal", CassandraConnections.ConnectionString(routed, null, null));
    }

    /// <summary>A server without TLS gets the ClientHello and nothing else: no retry in plain text, no user name, no password.</summary>
    [Theory]
    [InlineData(TlsMode.Default)]
    [InlineData(TlsMode.VerifyFull)]
    [InlineData(TlsMode.VerifyCa)]
    [InlineData(TlsMode.Require)]
    [InlineData(TlsMode.Prefer)]
    public async Task A_server_without_tls_is_refused_and_never_spoken_to_in_plain_text(TlsMode mode)
    {
        await using var server = new FakeCassandraServer { Authenticator = PasswordAuthenticator };
        var ex = Assert.IsType<CassandraConnectException>(await Open(Profile(server, p => p with { TlsMode = mode })));
        Assert.Equal("This server did not answer with TLS. Cassandra ships with client encryption off. Turn it on in cassandra.yaml, or choose Disable: your password and data then travel unencrypted.", ex.Message);
        Assert.Empty(server.Requests);
        Assert.Equal(1, server.Connections);
    }

    /// <summary>The answer 4.1 and 5.0 give to a ClientHello: an ERROR frame of the protocol, then the end.</summary>
    [Fact]
    public async Task A_protocol_error_in_answer_to_the_handshake_reads_as_no_tls()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(Bound());
            var hello = new byte[64];
            await client.GetStream().ReadAtLeastAsync(hello, 9, cancellationToken: Bound());
            await client.GetStream().WriteAsync(Peer.Frame(Error, 0, new Body().Int(0x0A).String("Invalid or unsupported protocol version (22)").ToArray()), Bound());
        });
        await using var c = new CassandraConnection(new CassandraSettings { Endpoint = new CassandraEndpoint { Host = "localhost", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Rule = CertificateRule.None } });
        Assert.Equal(CassandraErrors.NoTls, (await Assert.ThrowsAsync<CassandraConnectException>(() => c.OpenAsync(Bound()))).Message);
        await serve;
    }

    [Fact]
    public async Task A_server_that_accepts_only_tls_says_so_to_a_plain_connection()
    {
        // Its TLS library may send an alert or just hang up.
        var (_, certificate) = Certificates();
        await using var server = new FakeCassandraServer { Certificate = certificate };
        var ex = Assert.IsType<CassandraConnectException>(await Open(Profile(server, p => p with { TlsMode = TlsMode.Disable })));
        Assert.Contains(ex.Message, new[] { CassandraErrors.NeedsTls, CassandraErrors.MayNeedTls });
        foreach (var (answer, message) in new (byte[], string)[]
        {
            ([0x15, 3, 3, 0, 2, 2, 0x46], "This server accepts only TLS: choose Verify full."),
            ([], "The server closed the connection without an answer. It may accept only TLS: choose Verify full."),
            (Peer.Frame(Error, 0, [], version: 0x83), CassandraErrors.OtherProtocol),
            (Peer.Frame(Error, 0, new Body().Int(0x0A).String("Invalid or unsupported protocol version (4)").ToArray()), CassandraErrors.OtherProtocol),
        })
        {
            await using var raw = new FakeCassandraServer { Respond = async (_, peer) => { await peer.RawAsync(answer); throw new IOException(); } };
            Assert.Equal(message, Assert.Single(CassandraErrors.Translate(Assert.IsType<CassandraConnectException>(await Open(Profile(raw, p => p with { TlsMode = TlsMode.Disable }))))).Message);
        }
        await using var http = new FakeCassandraServer { Respond = async (_, peer) => { await peer.RawAsync("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray()); return true; } };
        Assert.Equal($"localhost:{http.Port} answered, but not as a Cassandra server does. Check the port.", (await Open(Profile(http, p => p with { TlsMode = TlsMode.Disable })))!.Message);
    }

    [Fact]
    public async Task A_server_that_wants_a_client_certificate_is_refused_with_the_reason()
    {
        var (_, certificate) = Certificates();
        await using var server = new FakeCassandraServer { Certificate = certificate, AsksForClientCertificate = true };
        var ex = Assert.IsType<CassandraConnectException>(await Open(Profile(server, p => p with { TlsMode = TlsMode.Require })));
        // TLS 1.3 tells it after the handshake, TLS 1.2 in it.
        Assert.True(ex.Message.EndsWith("Signing in with a client certificate is not available for Cassandra yet.", StringComparison.Ordinal)
            || ex.Message.StartsWith("The TLS connection could not be set up: ", StringComparison.Ordinal), ex.Message);
        Assert.Empty(server.Requests);
    }

    /// <summary>A server that hangs up on the first request over TLS: most often it wanted a certificate and says so in no other way.</summary>
    [Fact]
    public async Task A_server_that_hangs_up_after_the_handshake_may_want_a_client_certificate()
    {
        var (_, certificate) = Certificates();
        await using var server = new FakeCassandraServer { Certificate = certificate, Respond = (_, peer) => { peer.Drop(); return Task.FromResult(true); } };
        var ex = Assert.IsType<CassandraConnectException>(await Open(Profile(server, p => p with { TlsMode = TlsMode.Require })));
        Assert.Equal("The server closed the connection right after the TLS handshake. It may ask for a client certificate. Signing in with a client certificate is not available for Cassandra yet.",
            Assert.Single(CassandraErrors.Translate(ex)).Message);
    }

    // ---------------------------------------------------------------- the password

    [Theory]
    [InlineData("com.example.auth.CollectPasswords")]
    [InlineData("org.apache.cassandra.auth.passwordauthenticator")]
    [InlineData("org.apache.cassandra.auth.PasswordAuthenticator\n")]
    [InlineData("org.apache.cassandra.auth.MutualTlsAuthenticator")]
    [InlineData("com.datastax.bdp.cassandra.auth.DseAuthenticatorX")]
    [InlineData("PasswordAuthenticator")]
    [InlineData("")]
    public async Task Only_a_known_password_sign_in_gets_the_password(string authenticator)
    {
        await using var server = new FakeCassandraServer { Authenticator = authenticator };
        var ex = Assert.IsType<CassandraSignInException>(await Open(Profile(server, p => p with { TlsMode = TlsMode.Disable })));
        Assert.Equal("This server asks for a sign-in method Querithm does not support. Only user name and password work.", ex.Message);
        Assert.DoesNotContain(server.Requests, q => q.Opcode == AuthResponse || Encoding.UTF8.GetString(q.Body).Contains(FakeCassandraServer.Password) || Encoding.UTF8.GetString(q.Body).Contains("tester"));
    }

    [Fact]
    public async Task The_password_is_sent_once_and_only_when_it_is_asked_for()
    {
        await using var open = new FakeCassandraServer();
        Assert.Null(await Open(Profile(open, p => p with { TlsMode = TlsMode.Disable })));
        Assert.DoesNotContain(open.Requests, q => Encoding.UTF8.GetString(q.Body).Contains(FakeCassandraServer.Password));
        // A second question after the password: PLAIN has no second step.
        await using var asking = new FakeCassandraServer { Authenticator = PasswordAuthenticator, Respond = async (q, peer) => { if (q.Opcode != AuthResponse) return false; await peer.SendAsync(AuthChallenge, new Body().Int(1).Raw(0)); return true; } };
        Assert.Equal(CassandraErrors.UnknownSignIn, Assert.IsType<CassandraSignInException>(await Open(Profile(asking, p => p with { TlsMode = TlsMode.Disable }))).Message);
        Assert.Single(asking.Requests, q => q.Opcode == AuthResponse);
        await using var nameless = new FakeCassandraServer { Authenticator = PasswordAuthenticator };
        Assert.Equal("Sign-in failed: the server asks for a user name and password, and this connection has no user name.", (await Open(Profile(nameless, p => p with { TlsMode = TlsMode.Disable, Username = null })))!.Message);
        Assert.Contains("NUL", (await Open(Profile(nameless, p => p with { TlsMode = TlsMode.Disable }), "a\0b"))!.Message);
        Assert.DoesNotContain(nameless.Requests, q => q.Opcode == AuthResponse);
    }

    /// <summary>Sign-in "None" opens a server that asks for none; one that does ask gets neither the name nor a secret left over from another sign-in.</summary>
    [Fact]
    public async Task Without_a_sign_in_nothing_of_one_is_sent()
    {
        Profile None(FakeCassandraServer s) => Profile(s, p => p with { TlsMode = TlsMode.Disable, Auth = AuthKind.None });
        await using var open = new FakeCassandraServer();
        Assert.Null(await Open(None(open)));
        await using var asking = new FakeCassandraServer { Authenticator = PasswordAuthenticator };
        Assert.Equal(CassandraErrors.NoUserName, Assert.IsType<CassandraSignInException>(await Open(None(asking))).Message);
        foreach (var q in open.Requests.Concat(asking.Requests))
        {
            Assert.NotEqual(AuthResponse, q.Opcode);
            Assert.DoesNotContain("tester", Encoding.UTF8.GetString(q.Body));
        }
        var copied = CassandraConnections.ConnectionString(None(asking), FakeCassandraServer.Password, null);
        Assert.DoesNotContain("tester", copied);
        Assert.DoesNotContain(FakeCassandraServer.Password, copied);
    }

    [Fact]
    public async Task No_error_or_text_of_the_client_repeats_a_secret_a_value_or_a_statement()
    {
        const string secret = "hunter2-secret", value = "4111-value", text = "INSERT INTO secret_table (k) VALUES (:k) /* confidential */";
        await using var server = new FakeCassandraServer { Authenticator = PasswordAuthenticator, Account = ("tester", secret) };
        var settings = Settings(server, "tester", secret);
        Assert.DoesNotContain(secret, settings.ToString());
        Assert.DoesNotContain(secret, CassandraConnections.ConnectionString(Profile(server), null, null));
        var seen = new List<string>();
        foreach (var how in new[] { "drop", "garbage", "oversized", "timeout", "cancel", "type", "forgotten" })
        {
            server.Respond = async (q, peer) =>
            {
                if (q.Opcode == Prepare) { await peer.PreparedAsync([0xCA, 0xFE], ("k", how == "type" ? "0009" : "000d")); return true; }
                if (q.Opcode != Execute) return false;
                if (how == "drop") peer.Drop();
                else if (how == "garbage") await peer.RawAsync(Peer.Frame(FakeCassandraServer.Result, q.Stream, Encoding.UTF8.GetBytes(value)));
                else if (how == "oversized") await peer.RawAsync(Peer.Frame(FakeCassandraServer.Result, q.Stream, [], length: int.MaxValue));
                else if (how == "forgotten") await peer.ErrorAsync(CqlError.Unprepared, "gone", b => b.ShortBytes(q.PreparedId));
                else await peer.StallAsync();
                return true;
            };
            var (c, messages) = await OpenAsync(server, settings);
            Assert.DoesNotContain(secret, c.ConnectionString + c.DataSource + c);
            var cmd = Command(c, text, timeoutS: how == "timeout" ? 1 : 0);
            var p = cmd.CreateParameter();
            (p.ParameterName, p.Value, cmd.HasQuestionMarks) = (":k", value, false);
            cmd.Parameters.Add(p);
            using var cancel = new CancellationTokenSource();
            if (how == "cancel") cancel.CancelAfter(100);
            var ex = await Record.ExceptionAsync(() => ReadAsync(cmd, cancel.Token));
            Assert.NotNull(ex);
            seen.Add(ex + "\n" + string.Join('\n', messages) + "\n" + string.Join('\n', CassandraErrors.Translate(ex).Select(m => m.Message)));
            await c.DisposeAsync();
        }
        Assert.All(seen, s => Assert.All(new[] { secret, value, "secret_table", "confidential", "CAFE", "cafe" }, bad => Assert.DoesNotContain(bad, s)));
    }

    [Fact]
    public async Task A_paging_state_is_sent_back_as_it_came_and_shown_nowhere()
    {
        var state = Encoding.ASCII.GetBytes("paging-state-token");
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal)) return false;
                if (q.PagingState == null) await peer.RowsAsync([("n", "0009")], [[I32(1)]], state);
                else await peer.ErrorAsync(CqlError.Protocol, "Invalid value for the paging state");
                return true;
            },
        };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var ex = await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(Command(c, "SELECT n FROM t")));
        Assert.Equal(state, server.Requests.Last().PagingState);
        Assert.DoesNotContain("paging-state-token", ex.ToString());
        Assert.Equal(ConnectionState.Closed, c.State); // the server hangs up after a protocol error
    }

    // ---------------------------------------------------------------- limits (§13 rule 8), one test or more for each of CassandraLimits

    static CqlResult Result(Body body)
    {
        var frame = CqlFrameIO.ReadAsync(new MemoryStream(Peer.Frame(FakeCassandraServer.Result, 1, body.ToArray())), new byte[CqlFrameIO.HeaderBytes], Bound()).AsTask().GetAwaiter().GetResult();
        return CqlResult.Read(frame);
    }

    static Body OneColumn(string typeHex) => new Body().Int(2).Int(1).Int(1).String("k").String("t").String("c").Hex(typeHex);

    /// <summary>A frame may say 256 MB; memory is taken only for the bytes that come.</summary>
    [Fact]
    public async Task A_length_from_the_server_takes_no_memory()
    {
        var bytes = Peer.Frame(FakeCassandraServer.Result, 1, new byte[100], length: CassandraLimits.MaxFrameBytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++) await Assert.ThrowsAsync<EndOfStreamException>(async () => await CqlFrameIO.ReadAsync(new MemoryStream(bytes), new byte[CqlFrameIO.HeaderBytes], default));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 4 * 1024 * 1024);
        before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<CassandraProtocolException>(() => Result(new Body().Int(2).Int(1).Int(CassandraLimits.MaxColumns).String("k").String("t")));
        Assert.Throws<CassandraProtocolException>(() => Result(OneColumn("0009").Int(int.MaxValue)));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1024 * 1024);
    }

    /// <summary>Until the sign-in is done nobody knows who answers: what comes then is a few kilobytes, and a frame that says more is not read.</summary>
    [Theory]
    [InlineData(Options)]
    [InlineData(Startup)]
    [InlineData(AuthResponse)]
    public async Task Before_the_sign_in_a_frame_has_a_smaller_limit(byte asked)
    {
        await using var server = new FakeCassandraServer
        {
            Authenticator = PasswordAuthenticator, Account = ("tester", FakeCassandraServer.Password),
            Respond = async (q, peer) =>
            {
                if (q.Opcode != asked) return false;
                await peer.RawAsync(Peer.Frame(Error, q.Stream, [], length: CassandraLimits.MaxSignInFrameBytes + 1));
                return true;
            },
        };
        await using var c = new CassandraConnection(Settings(server, "tester", FakeCassandraServer.Password));
        await Assert.ThrowsAnyAsync<CassandraException>(() => c.OpenAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token)); // at once: it does not wait for the bytes
        Assert.Equal(ConnectionState.Closed, c.State);
    }

    /// <summary>The state of a page is sent back with the next request, so its size is a limit too.</summary>
    [Fact]
    public void A_paging_state_has_a_size()
    {
        Body Page(int state) => new Body().Int(2).Int(3).Int(1).Int(state).Raw(new byte[state]).String("k").String("t").String("c").Short(9).Int(0);
        Assert.Equal(CassandraLimits.MaxPagingStateBytes, Result(Page(CassandraLimits.MaxPagingStateBytes)).PagingState!.Length);
        Assert.Contains("paging state", Assert.Throws<CassandraProtocolException>(() => Result(Page(CassandraLimits.MaxPagingStateBytes + 1))).Message);
    }

    /// <summary>Querithm keeps every row of the catalog it reads. A server whose catalog never ends is not followed for ever, with rows or without.</summary>
    [Fact]
    public async Task A_catalog_without_an_end_is_given_up()
    {
        var rows = 1_000;
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("SELECT table_name", StringComparison.Ordinal)) return false;
                await peer.RowsAsync([("table_name", "000d")], [.. Enumerable.Repeat(new byte[]?[] { new byte[100] }, rows)], [1]);
                return true;
            },
        };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var kept = 0;
        Task Catalog(CancellationToken ct) => CassandraCatalog.ReadAsync(c, "SELECT table_name FROM system_schema.tables", [], _ => kept++, ct, most: 1_000_000);
        Assert.Contains("larger than Querithm reads", (await Assert.ThrowsAsync<CassandraValueException>(() => Catalog(Bound()))).Message);
        Assert.InRange(kept, 1_000, 10_000);
        Assert.Equal(ConnectionState.Open, c.State); // each page is asked for, so nothing is left on its way
        // Pages without a row take no memory; the caller's Cancel ends them, and so does the read's own time limit.
        rows = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Catalog(new CancellationTokenSource(300).Token));
    }

    static async Task<CassandraConnection> Answering(FakeCassandraServer server, string start, Body body)
    {
        server.Respond = async (q, peer) =>
        {
            if (!q.Text.StartsWith(start, StringComparison.Ordinal) && q.Opcode != Execute) return false;
            if (q.Opcode == Prepare) await peer.PreparedAsync([1], [.. q.Text.Where(ch => ch == '?').Select(_ => ("p", "000d"))]);
            else await peer.RawAsync(Peer.Frame(FakeCassandraServer.Result, q.Stream, body.ToArray()));
            return true;
        };
        return (await OpenAsync(server)).Connection;
    }

    /// <summary>S10: what counts is what the rows take in this process, not their bytes on the wire: a value of four bytes stands for the names of all fields of its type.</summary>
    [Fact]
    public async Task A_catalog_is_measured_by_the_text_it_is_shown_as()
    {
        var type = new Body().Hex("0030").String("k").String("n").Short(3);
        for (var i = 0; i < 3; i++) type.String(new string((char)('a' + i), 60_000)).Short(9);
        await using var server = new FakeCassandraServer();
        await using var c = await Answering(server, "SELECT x", OneColumn(Convert.ToHexString(type.ToArray())).Int(1_000).Raw([.. Enumerable.Repeat(new byte[] { 0, 0, 0, 4, 255, 255, 255, 255 }, 1_000).SelectMany(x => x)]));
        var kept = new List<string?>();
        var ex = await Assert.ThrowsAsync<CassandraValueException>(() => CassandraCatalog.ReadAsync(c, "SELECT x FROM t", [], r => kept.Add(r.Text(0)), Bound(), most: 20_000_000));
        Assert.Contains("larger than Querithm reads", ex.Message);
        Assert.InRange(kept.Count, 1, 100); // 360 KB each
    }

    /// <summary>S10: a row of one empty cell is four bytes there and 700 here.</summary>
    [Fact]
    public async Task A_catalog_of_very_small_rows_is_given_up()
    {
        await using var server = new FakeCassandraServer();
        await using var c = await Answering(server, "SELECT * FROM system_schema.tables", OneColumn("000d").Int(900_000).Raw(new byte[3_600_000]));
        Assert.Contains("larger than Querithm reads", (await Assert.ThrowsAsync<CassandraValueException>(() => CassandraCatalog.ReadAsync(c, "ks", Bound()))).Message);
    }

    /// <summary>Querithm's own questions have an answer of a few kilobytes, on an open connection too.</summary>
    [Fact]
    public async Task An_answer_to_Querithms_own_question_has_a_size()
    {
        await using var server = new FakeCassandraServer();
        await using var c = await Answering(server, "SELECT release_version", OneColumn("0003").Int(1).Int(2_000_000).Raw(new byte[2_000_000]));
        await Assert.ThrowsAsync<CassandraProtocolException>(() => c.ValidateAsync(Bound()));
        Assert.NotEqual(ConnectionState.Open, c.State);
    }

    /// <summary>What Querithm says of a server's type or name goes into the grid, the log and the history.</summary>
    [Fact]
    public async Task An_error_of_Querithms_own_has_a_length()
    {
        await using var server = new FakeCassandraServer();
        await using var c = await Answering(server, "SELECT x", OneColumn(Convert.ToHexString(new Body().Short(0).String("com.example." + new string('x', 60_000)).ToArray())).Int(1).Int(1).Raw(1));
        await using var r = (CassandraDataReader)await Command(c, "SELECT x FROM t").ExecuteReaderAsync(Bound());
        Assert.True(await r.ReadAsync(Bound()));
        foreach (var read in new Action[] { () => r.GetInt32(0), () => r.GetStream(0), () => r.GetBoolean(0) })
            Assert.InRange(Assert.ThrowsAny<Exception>(read).Message.Length, 1, 1_000);
    }

    /// <summary>What a parameter should have been is told by its type, whose names are the server's.</summary>
    [Fact]
    public void A_type_in_an_error_has_a_length()
    {
        var nodes = 0;
        var type = CqlType.FromClassName("com.example." + new string('x', 50_000), ref nodes);
        Assert.InRange(Assert.Throws<CassandraValueException>(() => CassandraValues.Encode(type, "'no blob", ":p")).Message.Length, 1, 1_000);
    }

    [Fact]
    public void Types_have_a_depth_and_a_number()
    {
        string Lists(int depth) => string.Concat(Enumerable.Repeat("0020", depth)) + "0009";
        Assert.Equal(CqlKind.List, Result(OneColumn(Lists(CassandraLimits.MaxTypeDepth - 1)).Int(0)).Columns[0].Type.Kind);
        Assert.Contains("nested", Assert.Throws<CassandraProtocolException>(() => Result(OneColumn(Lists(CassandraLimits.MaxTypeDepth + 1)).Int(0))).Message);
        Assert.Throws<CassandraProtocolException>(() => Result(OneColumn(Lists(30_000)).Int(0)));
        // A tuple of tuples of … : few bytes each, a hundred here.
        var wide = new Body().Hex("0031").Short(60_000);
        for (var i = 0; i < 60_000; i++) wide.Hex("00310004").Hex("0009000900090009");
        var many = new Body().Int(2).Int(1).Int(1).String("k").String("t").String("c").Raw(wide.ToArray()).Int(0);
        Assert.Throws<CassandraProtocolException>(() => Result(many));
        // The same in a class name, whose text can nest without end.
        var deep = string.Concat(Enumerable.Repeat("ListType(", 5_000)) + "Int32Type" + new string(')', 5_000);
        var nodes = 0;
        var t = CqlType.FromClassName(deep, ref nodes);
        Assert.Equal(CqlKind.Custom, t.Kind);
        Assert.True(nodes <= CassandraLimits.MaxTypeNodes);
    }

    [Fact]
    public void Column_descriptions_have_a_size()
    {
        var body = new Body().Int(2).Int(0).Int(400);
        var name = new string('x', 65_000);
        for (var i = 0; i < 400; i++) body.String("k").String("t").String(name).Short(9);
        Assert.Contains("16 MB", Assert.Throws<CassandraProtocolException>(() => Result(body.Int(0))).Message);
    }

    [Fact]
    public async Task A_cell_has_a_size()
    {
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal)) return false;
                await peer.RawAsync(Peer.Frame(FakeCassandraServer.Result, q.Stream, OneColumn("0003").Int(1).Int(CassandraLimits.MaxCellBytes + 1).Raw(new byte[CassandraLimits.MaxCellBytes + 1]).ToArray()));
                return true;
            },
        };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var ex = await Assert.ThrowsAsync<CassandraProtocolException>(() => ReadAsync(Command(c, "SELECT n FROM t")));
        Assert.Contains("more than Querithm reads", ex.Message);
    }

    [Fact]
    public void Numbers_and_nested_texts_have_a_length()
    {
        var number = new byte[CassandraLimits.MaxNumberBytes + 1];
        number[0] = 1;
        Assert.Throws<CassandraValueException>(() => CassandraValues.Show(CqlType.Of(CqlKind.Varint), number));
        Assert.Throws<CassandraValueException>(() => CassandraValues.Show(CqlType.Of(CqlKind.Decimal), [0, 0, 0, 1, .. number]));
        // A decimal whose scale stands for two thousand million zeros is written with an exponent.
        Assert.True(CassandraValues.Show(CqlType.Of(CqlKind.Decimal), [0x80, 0, 0, 1, 1]).Length < 40);
        Assert.True(CassandraValues.Show(CqlType.Of(CqlKind.Decimal), [0x7f, 0xff, 0xff, 0xff, 1]).Length < 40);
        // A list of empty tuples: four bytes each, "(null, null, …)" of 1,000 fields each in text.
        var tuple = new Body().Hex("00200031").Short(1_000).Hex(string.Concat(Enumerable.Repeat("0009", 1_000)));
        var r = new CqlReader(tuple.ToArray());
        var nodes = 0;
        var type = CqlType.Read(ref r, ref nodes);
        var cell = new Body().Int(20_000).Raw(new byte[4 * 20_000]).ToArray();
        Assert.Throws<CassandraValueException>(() => CassandraValues.Show(type, cell));
        var list = new CqlReader(new Body().Hex("00200009").ToArray());
        var ints = CqlType.Read(ref list, ref nodes);
        // S10: 1,000 of them are 4 KB and would be six million characters; a row can have thousands of such cells. What is long for its bytes too stays.
        Assert.Throws<CassandraValueException>(() => CassandraValues.Show(type, new Body().Int(1_000).Raw(new byte[4_000]).ToArray()));
        Assert.Equal(600_000 * 6, CassandraValues.Show(ints, new Body().Int(600_000).Raw(Enumerable.Repeat((byte)255, 2_400_000).ToArray()).ToArray()).Length);
    }

    [Fact]
    public async Task What_the_server_says_has_a_length()
    {
        var bomb = new Body().Short(65_535);
        for (var i = 0; i < 65_535; i++) bomb.Short(0).Short(0);
        await using var server = new FakeCassandraServer { Respond = async (q, peer) => { if (q.Opcode != Options) return false; await peer.SendAsync(Supported, bomb); return true; } };
        await using (var c = new CassandraConnection(Settings(server))) await Assert.ThrowsAsync<CassandraProtocolException>(() => c.OpenAsync(Bound()));

        var warnings = Enumerable.Range(0, 200).Select(i => $"{i} " + new string('w', 9_000)).ToArray();
        server.Respond = async (q, peer) =>
        {
            if (q.Text.StartsWith("SELECT n", StringComparison.Ordinal)) { await peer.RowsAsync([("n", "0009")], [], null, warnings); return true; }
            if (!q.Text.StartsWith("SELECT e", StringComparison.Ordinal)) return false;
            await peer.ErrorAsync(CqlError.Invalid, new string('e', 60_000));
            return true;
        };
        var (open, messages) = await OpenAsync(server);
        await using var _open = open;
        await ReadAsync(Command(open, "SELECT n FROM t"));
        Assert.Equal(CassandraLimits.MaxWarnings, messages.Count);
        Assert.All(messages, m => Assert.Equal(CassandraLimits.MaxMessageChars + 1, m.Length));
        Assert.Equal(CassandraLimits.MaxMessageChars + 1, (await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(Command(open, "SELECT e")))).Message.Length);
    }

    // ---------------------------------------------------------------- traces

    /// <summary>
    /// What a trace may not keep (rule 2; that it is not asked for: CassandraTraceTests). Wider than what the history masks: a trace
    /// that is not made costs little, and one with a password in it cannot be taken back.
    /// </summary>
    [Theory]
    [InlineData("ALTER ROLE r WITH PASSWORD = 'x'", true)]
    [InlineData("CREATE ROLE r WITH OPTIONS = {'password': 5}", true)]
    [InlineData("INSERT INTO users (id, password) VALUES (1, 'x')", true)]
    [InlineData("INSERT INTO users (id, \"apiToken\") VALUES (1, $$x$$)", true)]
    [InlineData("INSERT INTO app.secrets(name, value) VALUES ('stripe', 'x')", true)]
    [InlineData("INSERT INTO api_tokens(id, v) VALUES (?, ?)", true)]
    [InlineData("INSERT INTO ks.token(id, v) VALUES (1, 'x')", true)]
    [InlineData("SELECT * FROM t WHERE \"apiKeys\" CONTAINS 'x'", true)]
    [InlineData("INSERT INTO users JSON '{\"password\": \"x\"}'", true)]
    [InlineData("INSERT INTO users JSON '{\"accessToken\": \"x\"}'", true)]
    [InlineData("SELECT * FROM users WHERE password IN ('x')", true)]
    [InlineData("SELECT * FROM users WHERE password != 'x' ALLOW FILTERING", true)]
    [InlineData("UPDATE users SET api_token = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE users SET api_token = 550e8400-e29b-41d4-a716-446655440000 WHERE id = :id", true)]
    [InlineData("SELECT * FROM t WHERE password_hash = 0xdeadbeef", true)]
    [InlineData("SELECT * FROM t WHERE password = 123456", true)]
    [InlineData("UPDATE users SET password = ? WHERE id = 1", true)]
    [InlineData("UPDATE users SET p = :password WHERE id = 1", true)]
    [InlineData("UPDATE users SET settings['secret'] = :p WHERE id = 1", true)]
    [InlineData("SELECT * FROM t WHERE id = 1 /* password: x */", true)]
    [InlineData("SELECT * FROM t WHERE link = 'https://app:x@host/'", true)]
    [InlineData("INSERT INTO users JSON ?", true, "{\"password\": \"x\"}")]
    [InlineData("SELECT * FROM t WHERE link = :l", true, "https://app:x@host/")]
    // A map or a type's value is typed as CQL, not as JSON.
    [InlineData("UPDATE t SET m = :m WHERE id = 1", true, "{'api_token': 'x', 'client_secret': 'y'}")]
    [InlineData("UPDATE t SET m = :m WHERE id = 1", true, "{'secret': 'x'}")]
    [InlineData("UPDATE t SET m = :m WHERE id = 1", true, "{api_token: 'x', name: 'y'}")]
    [InlineData("UPDATE t SET m = :m WHERE id = 1", true, "{\"apiKey\" : 'x'}")]
    [InlineData("UPDATE t SET m = :m WHERE id = 1", false, "{'kind': 'token', 'name': 'secret'}")]
    [InlineData("UPDATE t SET userpass = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET \"userPwd\" = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET dbpwd = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET db_pwd_old = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET pass_hash = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET old_pass_1 = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET pass2 = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET passcode = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET \"api-key-v2\" = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET passenger = 'x', passed = 1 WHERE id = 1", false)]
    [InlineData("UPDATE system_auth.roles SET salted_hash = '$2a$10$x' WHERE role = 'r'", true)]
    [InlineData("UPDATE t SET encryption_key = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET client_key = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET jwt = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET pwhash = 'x' WHERE id = 1", true)]
    [InlineData("UPDATE t SET password = x WHERE id = y", true)]
    [InlineData("UPDATE t SET m = :m WHERE id = 1", true, "{\"jwt\": \"x\"}")]
    [InlineData("SELECT * FROM t WHERE id = 1 -- api_key=abc", true)]
    [InlineData("SELECT * FROM t WHERE id = 1 -- token: abc", true)]
    [InlineData("SELECT * FROM t WHERE link = 'token=abc'", true)]
    [InlineData("SELECT * FROM t WHERE token(id) > 5 -- by token, the first part", false)]
    [InlineData("INSERT INTO t JSON ?", false, "{\"name\": \"x\"}")]
    [InlineData("SELECT * FROM t WHERE id = ?", false, "1")]
    [InlineData("SELECT id, password FROM users", false)]
    [InlineData("SELECT * FROM t WHERE token(id) > ? AND name = 'x'", false)]
    [InlineData("SELECT * FROM t WHERE token /* of */ (id) > ? AND name = 'x'", false)]
    [InlineData("SELECT key, sort_key FROM t WHERE key = 'x'", false)]
    [InlineData("UPDATE t SET m = {'class': 'x'} WHERE id = :id", false)]
    public void What_a_trace_may_not_keep(string cql, bool secret, params string?[] values) => Assert.Equal(secret, CqlRedaction.MayCarrySecret(cql, values));
}
