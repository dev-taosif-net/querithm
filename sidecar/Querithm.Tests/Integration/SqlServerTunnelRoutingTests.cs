using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Data.SqlClient;
using Querithm.Contract;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests.Integration;

/// <summary>
/// A SQL Server routing redirect through an SSH tunnel (QUERITHM_IT=1, the SQL Server fixture up). A loopback stand-in for
/// the SSH forward speaks just enough TDS: it answers PRELOGIN without encryption and LOGIN7 with a routing ENVCHANGE to
/// the fixture, which this computer reaches directly (what Azure SQL's Redirect connection policy does). SqlClient follows
/// it by itself and the open succeeds outside the tunnel: before, Querithm used that connection as if tunnelled; it is now
/// closed and refused with the reason. Through the tunnel the connection also asks for Application Intent ReadWrite.
/// </summary>
public sealed class SqlServerTunnelRoutingTests
{
    /// <summary>A TDS "server" that routes every login to <paramref name="host"/>:<paramref name="port"/>.</summary>
    sealed class RoutingTdsServer : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        readonly Task _loop;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Logins;

        public RoutingTdsServer(string host, int port)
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
                                if (await ReadMessageAsync(s, _stop.Token) != 0x12) return; // PRELOGIN
                                await WriteAsync(s, PreloginResponse(), _stop.Token);
                                if (await ReadMessageAsync(s, _stop.Token) != 0x10) return; // LOGIN7
                                Interlocked.Increment(ref Logins);
                                await WriteAsync(s, Routed(host, port), _stop.Token);
                                var hold = new byte[1024];
                                while (await s.ReadAsync(hold, _stop.Token) > 0) { } // whether the driver stays is its own doing
                            }
                            catch { /* the client went away, or the test ended */ }
                    });
                }
            });
        }

        /// <summary>The packet type of one whole TDS message (its packets read up to the end-of-message status).</summary>
        static async Task<int> ReadMessageAsync(NetworkStream s, CancellationToken ct)
        {
            var type = -1;
            while (true)
            {
                var header = new byte[8];
                await s.ReadExactlyAsync(header, ct);
                type = header[0];
                var length = (header[2] << 8) | header[3];
                var body = new byte[length - 8];
                await s.ReadExactlyAsync(body, ct);
                if ((header[1] & 0x01) != 0) return type;
            }
        }

        static async Task WriteAsync(NetworkStream s, byte[] payload, CancellationToken ct)
        {
            var length = payload.Length + 8;
            byte[] header = [0x04, 0x01, (byte)(length >> 8), (byte)length, 0, 0, 1, 0]; // tabular result, end of message
            await s.WriteAsync(header.Concat(payload).ToArray(), ct);
        }

        /// <summary>VERSION, ENCRYPTION (not supported: no TLS), INSTOPT, MARS (off).</summary>
        static byte[] PreloginResponse()
        {
            const int headers = 4 * 5 + 1;
            var b = new List<byte>();
            void Option(byte token, int offset, int length) => b.AddRange([token, (byte)(offset >> 8), (byte)offset, (byte)(length >> 8), (byte)length]);
            Option(0x00, headers, 6);
            Option(0x01, headers + 6, 1);
            Option(0x02, headers + 7, 1);
            Option(0x04, headers + 8, 1);
            b.Add(0xFF);
            b.AddRange([16, 0, 0x07, 0xD0, 0, 0]); // 16.0.2000
            b.Add(0x02); // ENCRYPT_NOT_SUP
            b.Add(0x00);
            b.Add(0x00);
            return b.ToArray();
        }

        /// <summary>LOGINACK, then ENVCHANGE type 20 (routing) to the other server, then DONE.</summary>
        static byte[] Routed(string host, int port)
        {
            var b = new List<byte>();
            void U16(int v) => b.AddRange([(byte)v, (byte)(v >> 8)]);
            var prog = Encoding.Unicode.GetBytes("Querithm test");
            b.Add(0xAD);
            U16(1 + 4 + 1 + prog.Length + 4);
            b.Add(1); // SQL interface
            b.AddRange([0x74, 0x00, 0x00, 0x04]); // TDS 7.4
            b.Add((byte)(prog.Length / 2));
            b.AddRange(prog);
            b.AddRange([16, 0, 0x07, 0xD0]);
            var server = Encoding.Unicode.GetBytes(host);
            var value = 1 + 2 + 2 + server.Length;
            b.Add(0xE3);
            U16(1 + 2 + value + 2);
            b.Add(20); // routing
            U16(value);
            b.Add(0); // TCP
            U16(port);
            U16(host.Length);
            b.AddRange(server);
            U16(0); // old value
            b.Add(0xFD);
            U16(0);
            U16(0);
            b.AddRange(new byte[8]);
            return b.ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop; } catch { /* stopped */ }
        }
    }

    static Profile Through(int forwardPort) => new()
    {
        Id = "", Name = "mssql via tunnel", Engine = Engine.Mssql, Host = "127.0.0.1", Port = forwardPort, Auth = AuthKind.Sql, Username = "sa",
        TlsMode = TlsMode.Disable, TimeoutS = 15,
        Options = new() { [SqlServerProvider.TunnelHostOption] = "sql.example.test", [SqlServerProvider.TunnelPortOption] = "1433" },
    };

    [IntegrationFact]
    public async Task A_routing_redirect_the_driver_follows_outside_the_tunnel_is_refused_and_its_connection_closed()
    {
        await using var server = new RoutingTdsServer(TestHost.MssqlHost, TestHost.MssqlPort);
        var provider = new SqlServerProvider();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.OpenAsync(Through(server.Port), TestHost.MssqlPassword, null, null, CancellationToken.None));
        Assert.Equal(1, server.Logins);
        Assert.Contains("SQL Server at sql.example.test:1433 routed the connection to another server", ex.Message);
        Assert.Contains("outside the SSH tunnel", ex.Message);
        Assert.Equal(ex.Message, Assert.Single(provider.TranslateException(ex)).Message);
    }

    /// <summary>The control: the same redirect without a tunnel is SqlClient's own business, and it really reaches the fixture.</summary>
    [IntegrationFact]
    public async Task Without_a_tunnel_the_driver_follows_the_redirect_to_the_other_server()
    {
        await using var server = new RoutingTdsServer(TestHost.MssqlHost, TestHost.MssqlPort);
        var direct = Through(server.Port) with { Options = null };
        await using var c = await new SqlServerProvider().OpenAsync(direct, TestHost.MssqlPassword, null, null, CancellationToken.None);
        Assert.Equal(1, server.Logins);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1";
        Assert.Equal(1, await cmd.ExecuteScalarAsync());
    }
}
