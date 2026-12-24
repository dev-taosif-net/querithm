using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Querithm.Contract;
using Querithm.Core.Execution;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests;

/// <summary>
/// Phase D8: Cassandra through an SSH tunnel, from the RPC to the node, without Docker: the bastion is <see cref="FakeForwards"/>,
/// which admits by the connect window alone. That is all macOS has, so what passes here holds there too: Cassandra opens one
/// socket for each connection and none besides it, not even to cancel. Through the fixture's bastion: <c>CassandraTunnelTests</c>.
/// </summary>
public sealed class CassandraSshTests : IDisposable
{
    const string Insert = "INSERT INTO t (k) VALUES (1)", Alive = "SELECT release_version FROM system.local";

    readonly string _dir = Directory.CreateTempSubdirectory("qcas-ssh-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    string Pem(X509Certificate2 ca)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pem");
        File.WriteAllText(path, ca.ExportCertificatePem());
        return path;
    }

    /// <summary>The node as the bastion knows it, not as this computer does.</summary>
    static Profile Behind(string host = "db.internal") => new()
    {
        Id = "", Name = "cas-ssh", Engine = Engine.Cassandra, Host = host, Port = 9142, Auth = AuthKind.Password, Username = "tester",
        DatabaseDefault = "ks", TlsMode = TlsMode.Disable, TimeoutS = 15, Ssh = FakeForwards.Bastion,
    };

    static (TestCassandra.Host Host, FakeForwards Forwards) Through(FakeCassandraServer server)
    {
        var h = new TestCassandra.Host();
        return (h, new FakeForwards(h.Services.Sessions.Tunnels!, server.Port));
    }

    static Func<Request, Peer, Task<bool>> When(string start, Func<Peer, Task> answer) => async (q, peer) =>
    {
        if (!q.Text.StartsWith(start, StringComparison.Ordinal)) return false;
        await answer(peer);
        return true;
    };

    // ---------------------------------------------------------------- who may use the forward

    [Fact]
    public async Task Every_socket_comes_in_its_own_connect_window_and_a_cancel_needs_none()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeCassandraServer { Respond = When("SELECT k", async peer => { asked.TrySetResult(); await peer.StallAsync(); }) };
        var (h, forwards) = Through(server);
        await using var _ = h;
        using var __ = forwards;
        var sid = await h.OpenAsync(Behind(), FakeCassandraServer.Password);
        await h.OkAsync(sid, Alive);
        await h.OkAsync(sid, Insert);
        Assert.Equal(("db.internal", 9142), forwards.Last.Target);
        Assert.Equal(1, server.Connections);

        var id = await h.StartAsync(sid, "SELECT k FROM t");
        await asked.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        var ran = await h.WaitAsync(id);
        Assert.Equal(ExecState.Cancelled, ran.Done.State);
        Assert.Equal([CassandraErrors.Stopped], ran.Warnings);
        Assert.Equal(1, server.Connections);

        // The cancelled connection is gone; the next run has one of its own, through the same tunnel and in the same keyspace.
        await h.OkAsync(sid, Alive);
        Assert.Equal(2, server.Connections);
        Assert.Equal(2, server.Requests.Count(q => q.Text.StartsWith("USE \"ks\"", StringComparison.Ordinal)));
        var forward = Assert.Single(forwards.Opened);
        Assert.Equal((2, 0L), (forward.Admitted, forward.Tunnel.Refused));

        // No window is open now: another program is dropped before the node hears of it.
        using var other = new TcpClient();
        await other.ConnectAsync(forward.Tunnel.Local);
        using var limit = new CancellationTokenSource(TestTime.Of(TimeSpan.FromSeconds(30)));
        try { Assert.Equal(0, await other.GetStream().ReadAsync(new byte[1], limit.Token)); }
        catch (IOException) { /* reset instead of closed */ }
        Assert.Equal((2, 1L, 2), (forward.Admitted, forward.Tunnel.Refused, server.Connections));
    }

    // ---------------------------------------------------------------- TLS

    [Fact]
    public async Task The_certificate_is_checked_against_the_servers_own_name_and_the_password_waits_for_it()
    {
        var (ca, certificate) = Certificates("db.internal");
        await using var server = new FakeCassandraServer { Certificate = certificate, Authenticator = PasswordAuthenticator };
        var (h, forwards) = Through(server);
        await using var _ = h;
        using var __ = forwards;
        Task<ProfileTestResult> Test(Profile p) => h.Rpc.ProfileTest(new ProfileTestParams { Profile = p with { Id = "p" }, Secret = FakeCassandraServer.Password });
        var secure = Behind() with { TlsMode = TlsMode.VerifyFull, CaPath = Pem(ca) };

        foreach (var (profile, reason) in new[]
        {
            (secure with { Host = "db.other" }, TlsCertReason.NameMismatch),
            (secure with { Host = "127.0.0.1" }, TlsCertReason.NameMismatch), // the forward's own address is no server name
            (secure with { CaPath = Pem(Certificates(caName: "Another CA").Ca) }, TlsCertReason.UntrustedRoot),
        })
        {
            var refused = await Test(profile);
            Assert.False(refused.Ok);
            Assert.Equal(reason, refused.UntrustedCertificate?.Reason);
        }
        Assert.Empty(server.Requests); // no greeting, no user name, no password

        var fine = await Test(secure);
        Assert.True(fine.Ok, fine.Error);
        Assert.Single(server.Requests, q => q.Opcode == AuthResponse);
        await h.OkAsync(await h.OpenAsync(secure, FakeCassandraServer.Password), Alive);
        Assert.All(forwards.Opened, f => Assert.Equal(0, f.Tunnel.Refused));
    }

    [Fact]
    public async Task A_node_without_tls_gets_neither_name_nor_password()
    {
        await using var server = new FakeCassandraServer { Authenticator = PasswordAuthenticator };
        var (h, forwards) = Through(server);
        await using var _ = h;
        using var __ = forwards;
        var refused = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = Behind() with { Id = "p", TlsMode = TlsMode.VerifyFull }, Secret = FakeCassandraServer.Password });
        // The fake hangs up on a TLS greeting. A real node answers it, and the text is then NoTls (CassandraTunnelTests, 4.1).
        Assert.Equal((false, NoAnswer("db.internal:9142")), (refused.Ok, refused.Error));
        Assert.Equal((1, 0), (server.Connections, server.Requests.Count)); // one attempt, and none in plain text after it
    }

    /// <summary>What an address that the SSH server cannot reach is told as, whatever the encryption mode.</summary>
    public static string NoAnswer(string address) =>
        $"The connection closed before {address} answered. The SSH server may not reach that address: check the host and the port as the SSH server knows them, and that the server is running.";

    /// <summary>
    /// A forward accepts and hangs up when the bastion cannot reach the node. Before, that read as a server without TLS, and the
    /// advice was Disable, which sends the password unencrypted, because of an outage. Without a tunnel the old texts stay.
    /// </summary>
    [Theory]
    [InlineData(TlsMode.VerifyFull, CassandraErrors.NoTls)]
    [InlineData(TlsMode.Require, CassandraErrors.NoTls)]
    [InlineData(TlsMode.Disable, CassandraErrors.MayNeedTls)]
    public async Task An_address_the_SSH_server_cannot_reach_is_named_and_no_encryption_mode_is_advised(TlsMode mode, string direct)
    {
        using var hangsUp = new TcpListener(IPAddress.Loopback, 0);
        hangsUp.Start();
        _ = Task.Run(async () =>
        {
            try { while (true) (await hangsUp.AcceptSocketAsync()).Dispose(); }
            catch { /* stopped */ }
        });
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var nobody = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();

        await using var h = new TestCassandra.Host();
        using var forwards = new FakeForwards(h.Services.Sessions.Tunnels!, nobody);
        async Task<(bool, string?)> Test(Profile p)
        {
            var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = p with { Id = "p", TlsMode = mode }, Secret = FakeCassandraServer.Password });
            return (r.Ok, r.Error);
        }
        Assert.Equal((false, NoAnswer("db.internal:9142")), await Test(Behind()));
        Assert.Equal((false, direct), await Test(Behind("127.0.0.1") with { Port = ((IPEndPoint)hangsUp.LocalEndpoint).Port, Ssh = null }));
    }

    // ---------------------------------------------------------------- a lost tunnel

    /// <summary>
    /// An edit of the connection closes its tunnels, also under a running statement, and the tab's next run is refused: so that
    /// run is not promised. After a new password the next run does open the tunnel again. A profile with a running statement
    /// cannot be deleted at all.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tunnel_that_Querithm_closed_itself_promises_only_what_the_next_run_does(bool edited)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeCassandraServer { Respond = When("SELECT k", async peer => { asked.TrySetResult(); await peer.StallAsync(); }) };
        var (h, forwards) = Through(server);
        await using var _ = h;
        using var __ = forwards;
        var profile = await h.Rpc.ProfileSave(Behind());
        var sid = await h.OpenAsync(profile, FakeCassandraServer.Password);
        var id = await h.StartAsync(sid, "SELECT k FROM t");
        await asked.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        Assert.Equal("profileBusy", (await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => h.Rpc.ProfileDelete(new ProfileRef { ProfileId = profile.Id }))).Code);
        Assert.True(forwards.Last.Tunnel.Alive);

        if (edited) await h.Rpc.ProfileSave(profile with { Host = "db.other" });
        else await h.OpenAsync(profile, "Other-cas-9141");
        var ran = await h.WaitAsync(id);
        Assert.Equal((ExecState.Failed, "The connection to the server was lost before it answered." + CassandraFailureTests.OneNode), (ran.Done.State, ran.Done.Error?.Message));
        Assert.Equal([edited ? "The SSH tunnel closed. Reconnect the tab to open it again." : ExecutionService.TunnelClosed], ran.Warnings);
        var next = await h.RunAsync(sid, Alive);
        Assert.Equal(edited ? (ExecState.Failed, Querithm.Core.Sessions.SessionManager.ProfileChangedMessage) : (ExecState.Done, null), (next.Done.State, next.Done.Error?.Message));
    }

    [Theory]
    [InlineData(Insert, new[] { ExecutionService.TunnelClosed, ExecutionService.WriteOutcomeUnknown })]
    [InlineData("SELECT k FROM t", new[] { ExecutionService.TunnelClosed })]
    public async Task A_lost_tunnel_is_named_and_the_next_run_opens_another(string cql, string[] told)
    {
        await using var server = new FakeCassandraServer();
        var (h, forwards) = Through(server);
        await using var _ = h;
        using var __ = forwards;
        server.Respond = When(cql, async peer => { forwards.Last.Cut(); await peer.StallAsync(); });
        var sid = await h.OpenAsync(Behind(), FakeCassandraServer.Password);
        var ran = await h.RunAsync(sid, cql);
        Assert.Equal((ExecState.Failed, "The connection to the server was lost before it answered." + CassandraFailureTests.OneNode), (ran.Done.State, ran.Done.Error?.Message));
        Assert.Equal(told, ran.Warnings);

        await h.OkAsync(sid, Alive);
        Assert.Equal(2, forwards.Opened.Count);
        Assert.Single(server.Statements, s => s.StartsWith(cql, StringComparison.Ordinal)); // nobody sent it again
    }

    [Fact]
    public async Task A_tunnel_lost_between_two_pages_keeps_the_rows_and_says_the_rest_was_not_read()
    {
        await using var server = new FakeCassandraServer();
        var (h, forwards) = Through(server);
        await using var _ = h;
        using var __ = forwards;
        var numbers = CassandraConnectionTests.Numbers(50_000);
        server.Respond = async (q, peer) =>
        {
            // The pages have 10, 100, 1,000 and then 5,000 rows; the window gets its rows 10,000 at a time.
            if (q.PagingState is not { } next || Encoding.ASCII.GetString(next) != "11110") return await numbers(q, peer);
            forwards.Last.Cut();
            await peer.StallAsync();
            return true;
        };
        var ran = await h.RunAsync(await h.OpenAsync(Behind(), FakeCassandraServer.Password), "SELECT n FROM t");
        Assert.Equal((ExecState.Failed, "The connection to the server was lost while the rows were being read. The rows shown are the ones that came before; the rest was not read." + CassandraFailureTests.OneNode),
            (ran.Done.State, ran.Done.Error?.Message));
        var rows = ran.First();
        Assert.Equal(11_110, rows.Length); // also the last 1,110, which waited for a full batch when the connection went
        Assert.Equal(Enumerable.Range(0, rows.Length).Select(n => $"{n}"), rows);
        Assert.Equal([ExecutionService.TunnelClosed], ran.Warnings);
    }
}
