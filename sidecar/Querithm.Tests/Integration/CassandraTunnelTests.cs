using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Querithm.Contract;
using Querithm.Core.Execution;
using Querithm.Core.Ssh;
using Querithm.Providers.Cassandra;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D8 (QUERITHM_IT=1): Cassandra through the fixture's SSH bastion, which knows both nodes by their compose names. Every
/// path runs twice: with this system's own check of who dials the forward, and with the connect window alone, which is all macOS
/// has. The same without Docker, on every system: <see cref="CassandraSshTests"/>.
/// </summary>
[Collection("ssh")]
public sealed class CassandraTunnelTests
{
    const int BastionPort = 22220;

    public static TheoryData<string, bool> Paths => new() { { "5.0", false }, { "5.0", true }, { "4.1", false }, { "4.1", true } };

    static async Task<Profile> ViaSshAsync(string version, int bastion = BastionPort) => (await TestCassandra.ProfileAsync(version)) with
    {
        Name = $"cas-{version} via SSH", Host = version == "5.0" ? "cassandra50" : "cassandra41", Port = 9042,
        Ssh = new SshSettings { Host = "127.0.0.1", Port = bastion, Username = "querithm", Auth = SshAuthKind.PrivateKey, KeyPath = FixtureSecrets.FixtureFile(Path.Combine("ssh", "test_ed25519")) },
    };

    /// <param name="windowOnly">As on macOS: the system cannot tell whose socket it is.</param>
    static TestCassandra.Host NewHost(bool windowOnly = false)
    {
        var h = new TestCassandra.Host();
        if (windowOnly) h.Services.Sessions.Tunnels!.IsOwn = (_, _) => null;
        return h;
    }

    /// <summary>A connection test; the bastion's key is trusted the first time it is shown.</summary>
    static async Task<ProfileTestResult> TestAsync(TestCassandra.Host h, Profile p)
    {
        Task<ProfileTestResult> Test() => h.Rpc.ProfileTest(new ProfileTestParams { Profile = p with { Id = "p" }, Secret = TestCassandra.Password() });
        var first = await Test();
        if (first.UntrustedHostKey is not { } key) return first;
        await h.Rpc.SshTrustHostKey(key);
        return await Test();
    }

    static async Task<string> OpenAsync(TestCassandra.Host h, Profile p)
    {
        var test = await TestAsync(h, p);
        Assert.True(test.Ok, test.Error);
        return await h.OpenAsync(p);
    }

    static Task<SshTunnelManager.Tunnel> TunnelAsync(TestCassandra.Host h, string sid)
    {
        var session = h.Services.Sessions.Get(sid);
        var (host, port, refusal) = session.Provider.TunnelTarget(session.Profile);
        Assert.Null(refusal);
        return h.Services.Sessions.Tunnels!.EnsureAsync(session.Profile, null, host, port, CancellationToken.None);
    }

    static async Task<string?> AnnAsync(TestCassandra.Host h, string sid) => Assert.Single((await h.OkAsync(sid, "SELECT name FROM customers WHERE id = 1")).First());

    /// <summary>Seconds of work for the server in one request.</summary>
    const string Heavy = "SELECT COUNT(*) FROM querithm_bench.rows_1m";

    /// <summary>
    /// Verify full on 5.0 (the certificate names cassandra50, not the forward's 127.0.0.1), plain text on 4.1; a Cancel; and
    /// the SSH connection cut under a running statement.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Paths))]
    public async Task A_tab_runs_is_cancelled_and_survives_a_lost_tunnel(string version, bool windowOnly)
    {
        await using var h = NewHost(windowOnly);
        using var line = new Line(BastionPort);
        var p = await ViaSshAsync(version, line.Port);
        Assert.Equal(version == "5.0" ? TlsMode.VerifyFull : TlsMode.Disable, p.TlsMode);
        var sid = await OpenAsync(h, p);
        Assert.Equal("Ann", await AnnAsync(h, sid));
        var tunnel = await TunnelAsync(h, sid);

        var id = await h.StartAsync(sid, Heavy);
        await Task.Delay(300);
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        var cancelled = await h.WaitAsync(id);
        Assert.True(cancelled.Done.State == ExecState.Cancelled, cancelled.Why);
        Assert.Equal([CassandraErrors.Stopped], cancelled.Warnings); // the tunnel is up, and is not blamed
        Assert.Equal("Ann", await AnnAsync(h, sid)); // a connection of its own, through the same tunnel, in the same keyspace
        Assert.Same(tunnel, await TunnelAsync(h, sid));

        id = await h.StartAsync(sid, Heavy);
        await Task.Delay(300);
        var clock = Stopwatch.StartNew();
        line.Cut();
        var lost = await h.WaitAsync(id);
        Assert.True(lost.Done.State == ExecState.Failed, lost.Why);
        Assert.Equal("The connection to the server was lost before it answered." + CassandraFailureTests.OneNode, lost.Done.Error?.Message);
        Assert.Equal([ExecutionService.TunnelClosed], lost.Warnings);
        Assert.True(clock.Elapsed < TestTime.Of(TimeSpan.FromSeconds(10)), $"{clock.Elapsed}");

        Assert.Equal("Ann", await AnnAsync(h, sid));
        var again = await TunnelAsync(h, sid);
        Assert.NotSame(tunnel, again);
        Assert.Equal((0L, 0L), (tunnel.Refused, again.Refused));
    }

    [IntegrationFact]
    public async Task Tls_through_the_bastion_is_as_strict_as_without_it()
    {
        await using var h = NewHost();
        var p = await ViaSshAsync("5.0");
        Assert.True((await TestAsync(h, p)).Ok);
        // The bastion reaches the same node by its container's name, which the certificate does not have.
        var other = await TestAsync(h, p with { Host = "querithm-fixture-cassandra50-1" });
        Assert.Equal((false, (TlsCertReason?)TlsCertReason.NameMismatch), (other.Ok, other.UntrustedCertificate?.Reason));
        Assert.True((await TestAsync(h, p with { Host = "querithm-fixture-cassandra50-1", TlsMode = TlsMode.VerifyCa })).Ok);
        // Without the CA file nothing vouches for the node.
        Assert.Equal(TlsCertReason.UntrustedRoot, (await TestAsync(h, p with { CaPath = null })).UntrustedCertificate?.Reason);
        // Nobody listens there: SSH accepts the connection all the same, and the text must not send the user to the encryption settings.
        foreach (var mode in new[] { TlsMode.VerifyFull, TlsMode.Disable })
        {
            var nobody = await Outcome(p with { Port = 9999, TlsMode = mode });
            Assert.Equal((false, CassandraSshTests.NoAnswer("cassandra50:9999")), nobody);
        }
        // 4.1 has no TLS here: refused before a user name or a password leaves.
        Assert.Equal((false, CassandraErrors.NoTls), await Outcome((await ViaSshAsync("4.1")) with { TlsMode = TlsMode.VerifyFull }));
        // And 5.0 takes nothing else. A server that hangs up without a word cannot be told from an address SSH does not reach.
        var plain = await Outcome(p with { TlsMode = TlsMode.Disable });
        Assert.False(plain.Ok);
        Assert.Contains(plain.Error, new[] { CassandraErrors.NeedsTls, CassandraSshTests.NoAnswer("cassandra50:9042") });

        async Task<(bool Ok, string? Error)> Outcome(Profile q) { var r = await TestAsync(h, q); return (r.Ok, r.Error); }
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_program_cannot_use_the_forward(bool windowOnly)
    {
        await using var h = NewHost(windowOnly);
        var sid = await OpenAsync(h, await ViaSshAsync("4.1"));
        Assert.Equal("Ann", await AnnAsync(h, sid));
        var tunnel = await TunnelAsync(h, sid);
        Assert.Equal(IPAddress.Loopback, tunnel.Local.Address);
        // curl comes with Windows, macOS and the CI runners. It gets no byte: the connection is closed before a channel opens.
        using var curl = Process.Start(new ProcessStartInfo("curl", ["-s", "--max-time", "20", $"http://{tunnel.Local}/"]) { UseShellExecute = false, RedirectStandardOutput = true })!;
        using var limit = new CancellationTokenSource(TestTime.Of(TimeSpan.FromSeconds(30)));
        var said = await curl.StandardOutput.ReadToEndAsync(limit.Token);
        await curl.WaitForExitAsync(limit.Token);
        Assert.NotEqual(0, curl.ExitCode);
        Assert.Equal(("", 1L), (said, tunnel.Refused));
        Assert.Equal("Ann", await AnnAsync(h, sid));
    }

    /// <summary>The way to the bastion, which a test can cut: SSH then ends as it does when the network goes, not as a closed tunnel.</summary>
    sealed class Line : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly System.Collections.Concurrent.ConcurrentBag<TcpClient> _ends = [];
        readonly int _to;

        public Line(int to)
        {
            _to = to;
            _listener.Start();
            _ = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var near = await _listener.AcceptTcpClientAsync();
                    _ends.Add(near);
                    _ = PassAsync(near);
                }
            }
            catch { /* disposed */ }
        }

        async Task PassAsync(TcpClient near)
        {
            using var far = new TcpClient();
            _ends.Add(far);
            try
            {
                await far.ConnectAsync(IPAddress.Loopback, _to);
                await await Task.WhenAny(near.GetStream().CopyToAsync(far.GetStream()), far.GetStream().CopyToAsync(near.GetStream()));
            }
            catch { /* either end went */ }
            finally { near.Dispose(); }
        }

        /// <summary>Drops every connection there is; new ones still get through.</summary>
        public void Cut()
        {
            while (_ends.TryTake(out var end)) end.Dispose();
        }

        public void Dispose()
        {
            _listener.Stop();
            Cut();
        }
    }
}
