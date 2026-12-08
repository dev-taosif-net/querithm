using System.Net;
using System.Net.Sockets;
using System.Text;
using Querithm.Contract;
using Querithm.Providers.Oracle;

namespace Querithm.Tests.Integration;

/// <summary>
/// A listener redirect the driver can follow outside the SSH tunnel (QUERITHM_IT=1, the Oracle fixture up). A loopback
/// stand-in for the SSH forward answers the driver's CONNECT with a TNS REDIRECT to the fixture's own listener, which this
/// computer reaches directly: the open succeeds, but its session no longer runs through the forward. Before, Querithm used
/// that connection as if it were tunnelled; it is now closed and refused with the reason. A forward that relays to the
/// listener (what the SSH forward does) still opens.
/// </summary>
public sealed class OracleTunnelRedirectTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("qora-redir-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    static Profile Tunnelled(int forwardPort) => new()
    {
        Id = "p", Name = "ora", Engine = Engine.Oracle, Host = "127.0.0.1", Port = forwardPort, Auth = AuthKind.Password,
        Username = OracleIntegrationTests.AppUser, DatabaseDefault = OracleIntegrationTests.Service, TlsMode = TlsMode.Disable, TimeoutS = 15,
        Options = new()
        {
            // What RouteThrough sets: the real listener behind the forward.
            [OracleConnectionStrings.TunnelHostOption] = "db.example.test",
            [OracleConnectionStrings.TunnelPortOption] = "1521",
        },
    };

    /// <summary>A loopback "listener" answering every TNS CONNECT with a REDIRECT to <paramref name="address"/>, then holding the socket.</summary>
    sealed class RedirectingListener : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        readonly Task _loop;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Redirects;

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
                    _ = Task.Run(async () =>
                    {
                        using (c)
                            try
                            {
                                var s = c.GetStream();
                                var buf = new byte[8192];
                                if (await s.ReadAsync(buf, _stop.Token) < 8 || buf[4] != 1) return; // not a TNS CONNECT
                                var data = Encoding.ASCII.GetBytes(address);
                                var total = 8 + 2 + data.Length;
                                byte[] header = [(byte)(total >> 8), (byte)total, 0, 0, 5, 0, 0, 0, (byte)(data.Length >> 8), (byte)data.Length];
                                await s.WriteAsync(header.Concat(data).ToArray(), _stop.Token);
                                Interlocked.Increment(ref Redirects);
                                // Hold this end open: whether the driver's session still runs here is the driver's doing.
                                while (await s.ReadAsync(buf, _stop.Token) > 0) { }
                            }
                            catch { /* client went away, or the test ended */ }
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

    /// <summary>What the SSH forward does: every connection relayed to <paramref name="targetPort"/> on loopback.</summary>
    sealed class Relay : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        readonly Task _loop;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Relay(int targetPort)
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
                        using (var up = new TcpClient())
                            try
                            {
                                await up.ConnectAsync(IPAddress.Loopback, targetPort, _stop.Token);
                                var a = c.GetStream().CopyToAsync(up.GetStream(), _stop.Token);
                                var b = up.GetStream().CopyToAsync(c.GetStream(), _stop.Token);
                                await Task.WhenAny(a, b);
                            }
                            catch { /* either end went away */ }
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

    [IntegrationFact]
    public async Task A_redirect_the_driver_follows_outside_the_tunnel_is_refused_and_its_connection_closed()
    {
        await using var listener = new RedirectingListener($"(ADDRESS=(PROTOCOL=TCP)(HOST=127.0.0.1)(PORT={OracleIntegrationTests.Port}))");
        var oracle = TestOracle.Supported(_dir);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            oracle.OpenAsync(Tunnelled(listener.Port), FixtureSecrets.Password("oracle"), null, null, CancellationToken.None));
        Assert.Equal(1, listener.Redirects);
        Assert.Contains("listener at db.example.test:1521 sent the connection on to another address", ex.Message);
        Assert.Contains("outside the SSH tunnel", ex.Message);
        Assert.Equal(ex.Message, Assert.Single(oracle.TranslateException(ex)).Message);
    }

    [IntegrationFact]
    public async Task A_connection_that_stays_on_the_forward_opens()
    {
        await using var relay = new Relay(OracleIntegrationTests.Port);
        var oracle = TestOracle.Supported(_dir);
        await using var c = await oracle.OpenAsync(Tunnelled(relay.Port), FixtureSecrets.Password("oracle"), null, null, CancellationToken.None);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM dual";
        Assert.Equal(1m, Convert.ToDecimal(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
    }
}
