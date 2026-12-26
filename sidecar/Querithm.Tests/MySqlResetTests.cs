using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Querithm.Contract;
using Querithm.Providers.MySql;

namespace Querithm.Tests;

/// <summary>
/// What <see cref="MySqlProvider.ResetAsync"/> says of a connection the real driver holds, and the sign-in on a server without roles, against
/// a server that speaks just enough of MySQL's protocol. The real servers: <c>SessionResetIntegrationTests</c>.
/// </summary>
public sealed class MySqlResetTests
{
    /// <summary>Signs everybody in and answers each statement with OK, the last one of a text, a SELECT, with one row of two NULLs.</summary>
    sealed class Server : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly bool _roles;
        int _resets;
        public int Resets => Volatile.Read(ref _resets);
        public ConcurrentQueue<string> Asked { get; } = new();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Server(bool roles)
        {
            _roles = roles;
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); }
                catch (Exception) { /* the test ended */ }
            });
        }

        public void Dispose() => _listener.Stop();

        const ushort More = 0x000A, Last = 0x0002; // autocommit, with and without "more results follow"

        async Task ServeAsync(TcpClient client)
        {
            try
            {
                using var _ = client;
                var s = client.GetStream();
                byte seq = 0;
                async Task Send(params byte[] payload)
                {
                    var packet = new byte[payload.Length + 4];
                    BinaryPrimitives.WriteInt32LittleEndian(packet, payload.Length);
                    packet[3] = seq++;
                    payload.CopyTo(packet, 4);
                    await s.WriteAsync(packet);
                }
                async Task<byte[]> Read()
                {
                    var head = new byte[4];
                    await s.ReadExactlyAsync(head);
                    var payload = new byte[head[0] | head[1] << 8 | head[2] << 16];
                    await s.ReadExactlyAsync(payload);
                    seq = (byte)(head[3] + 1);
                    return payload;
                }
                Task Ok(ushort status) => Send(0, 0, 0, (byte)status, 0, 0, 0);
                Task Eof() => Send(0xFE, 0, 0, (byte)Last, 0);

                const uint can = 0x1 | 0x8 | 0x200 | 0x2000 | 0x8000 | 0x10000 | 0x20000 | 0x40000 | 0x80000;
                await Send([10, .. "8.0.99-compatible\0"u8, 1, 0, 0, 0, .. "12345678\0"u8, (byte)(can & 0xFF), (byte)(can >> 8 & 0xFF), 45, (byte)Last, 0,
                    (byte)(can >> 16 & 0xFF), (byte)(can >> 24), 21, .. new byte[10], .. "123456789012\0"u8, .. "mysql_native_password\0"u8]);
                await Read();
                await Ok(Last);
                while (true)
                {
                    var command = await Read();
                    if (command[0] == 1) return; // COM_QUIT
                    if (command[0] == 0x1F) Interlocked.Increment(ref _resets);
                    if (command[0] != 3) { await Ok(Last); continue; }
                    var sql = Encoding.UTF8.GetString(command.AsSpan(1));
                    Asked.Enqueue(sql);
                    var statements = sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var one in statements[..^1]) await Ok(More);
                    if (!statements[^1].StartsWith("SELECT", StringComparison.Ordinal)) { await Ok(Last); continue; }
                    if (!_roles && sql.Contains("CURRENT_ROLE")) { await Send([0xFF, 0x19, 0x05, .. "#42000FUNCTION CURRENT_ROLE does not exist"u8]); continue; }
                    await Send(2);
                    for (var i = 0; i < 2; i++) await Send([3, .. "def"u8, 0, 0, 0, 1, (byte)'c', 0, 12, 45, 0, 0, 0, 0, 0, 253, 0, 0, 0, 0, 0]);
                    await Eof();
                    await Send(0xFB, 0xFB);
                    await Eof();
                }
            }
            catch (Exception) { /* the client went */ }
        }
    }

    static Profile ProfileOf(Server server) => new()
    {
        Id = "p", Name = "p", Engine = Engine.MySql, Host = "127.0.0.1", Port = server.Port, Username = "u", Auth = AuthKind.Password, TlsMode = TlsMode.Disable, TimeoutS = 30,
    };

    static CancellationToken Bound() => new CancellationTokenSource(TestTime.Of(TimeSpan.FromSeconds(30))).Token;

    [Fact]
    public async Task A_connection_is_reset_and_set_up_again()
    {
        using var server = new Server(roles: true);
        var provider = new MySqlProvider();
        await using var c = await provider.OpenAsync(ProfileOf(server), "x", null, null, Bound());
        Assert.True(await provider.ResetAsync(c, Bound()));
        Assert.Equal(1, server.Resets);
        Assert.StartsWith("SET NAMES utf8mb4; SET SESSION group_concat_max_len", server.Asked.Last());
    }

    /// <summary>
    /// The driver looks a prepared statement up by its text and is not told that a reset dropped it on the server: the next import of
    /// the same shape would execute it ("Unknown prepared statement handler").
    /// </summary>
    [Fact]
    public async Task A_connection_an_import_prepared_a_statement_on_is_never_reset()
    {
        using var server = new Server(roles: true);
        var provider = new MySqlProvider();
        await using var c = await provider.OpenAsync(ProfileOf(server), "x", null, null, Bound());
        MySqlProvider.WillPrepare(c);
        Assert.False(await provider.ResetAsync(c, Bound()));
        Assert.Equal(0, server.Resets);
        await using var other = await provider.OpenAsync(ProfileOf(server), "x", null, null, Bound());
        Assert.True(await provider.ResetAsync(other, Bound()));
    }

    /// <summary>A server that calls itself MySQL 8 without its CURRENT_ROLE() is still signed in to; its connections are closed instead of reset.</summary>
    [Fact]
    public async Task A_server_without_roles_is_signed_in_to_and_its_connections_are_never_reset()
    {
        using var server = new Server(roles: false);
        var provider = new MySqlProvider();
        await using var c = await provider.OpenAsync(ProfileOf(server), "x", null, null, Bound());
        Assert.Contains("SET SESSION group_concat_max_len = 16777216; SELECT NULL, NULL", server.Asked);
        Assert.False(await provider.ResetAsync(c, Bound()));
        Assert.Equal(0, server.Resets);
    }
}
