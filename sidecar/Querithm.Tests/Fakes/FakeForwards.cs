using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Querithm.Contract;
using Querithm.Core.Ssh;
using Renci.SshNet;

namespace Querithm.Tests.Fakes;

/// <summary>
/// SSH forwards without a bastion (no Docker, so also on macOS in CI): a listener on 127.0.0.1 asks the real
/// <see cref="SshTunnelManager.Admit"/> about every connection, as SSH.NET does, and passes the bytes to a local port. The
/// owner of a connection counts as unknown unless a test says otherwise: only the connect window admits, which is macOS's rule.
/// </summary>
public sealed class FakeForwards : IDisposable
{
    readonly SshTunnelManager _tunnels;
    readonly int _server;

    public ConcurrentQueue<Forward> Opened { get; } = new();
    public Forward Last => Opened.Last();

    /// <param name="server">The local port the forwards lead to; 0 where nothing dials (fake connections).</param>
    public FakeForwards(SshTunnelManager tunnels, int server = 0)
    {
        (_tunnels, _server) = (tunnels, server);
        tunnels.IsOwn = (_, _) => null;
        tunnels.OpenSeam = (profile, host, port) =>
        {
            var forward = new Forward(this, profile.Id, host, port);
            Opened.Enqueue(forward);
            return forward.Tunnel;
        };
    }

    /// <summary>A profile that goes through a bastion nobody dials.</summary>
    public static SshSettings Bastion => new() { Host = "bastion.example.test", Port = 22, Username = "u", Auth = SshAuthKind.Password };

    public void Dispose()
    {
        foreach (var f in Opened) f.Dispose();
    }

    public sealed class Forward : IDisposable
    {
        readonly FakeForwards _owner;
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        readonly ConcurrentBag<Socket> _sockets = [];
        volatile bool _up = true;
        int _admitted;

        internal Forward(FakeForwards owner, string profileId, string host, int port)
        {
            _owner = owner;
            Target = (host, port);
            _listener.Start();
            Tunnel = new SshTunnelManager.Tunnel
            {
                Key = Guid.NewGuid().ToString("N"), ProfileId = profileId, Up = () => _up, Owned = [this],
                Forward = new ForwardedPortLocal("127.0.0.1", (uint)((IPEndPoint)_listener.LocalEndpoint).Port, host, (uint)Math.Max(1, port)),
            };
            _ = AcceptAsync();
        }

        public SshTunnelManager.Tunnel Tunnel { get; }
        /// <summary>Where the bastion was asked to go.</summary>
        public (string Host, int Port) Target { get; }
        /// <summary>Connections let through; <see cref="SshTunnelManager.Tunnel.Refused"/> counts the others.</summary>
        public int Admitted => Volatile.Read(ref _admitted);

        /// <summary>The SSH connection drops. As with SSH.NET, whose error event comes first, the tunnel knows it before the forwarded sockets close.</summary>
        public void Cut()
        {
            _up = false;
            Dispose();
        }

        async Task AcceptAsync()
        {
            while (true)
            {
                Socket client;
                try { client = await _listener.AcceptSocketAsync(_stop.Token); }
                catch { return; }
                _sockets.Add(client);
                try
                {
                    var from = (IPEndPoint)client.RemoteEndPoint!;
                    _owner._tunnels.Admit(Tunnel, from.Address.ToString(), (uint)from.Port);
                }
                catch (SocketException) { client.Dispose(); continue; }
                Interlocked.Increment(ref _admitted);
                _ = PassAsync(client);
            }
        }

        async Task PassAsync(Socket client)
        {
            var server = new Socket(SocketType.Stream, ProtocolType.Tcp);
            _sockets.Add(server);
            try
            {
                await server.ConnectAsync(IPAddress.Loopback, _owner._server, _stop.Token);
                await using var near = new NetworkStream(client);
                await using var far = new NetworkStream(server);
                await Task.WhenAll(OneWayAsync(near, far, server), OneWayAsync(far, near, client));
            }
            catch { /* either end went */ }
            finally { client.Dispose(); server.Dispose(); }
        }

        /// <summary>One end's goodbye reaches the other after all its bytes, as SSH passes it on.</summary>
        async Task OneWayAsync(NetworkStream from, NetworkStream to, Socket receiver)
        {
            try { await from.CopyToAsync(to, _stop.Token); }
            finally { receiver.Shutdown(SocketShutdown.Send); }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            foreach (var s in _sockets) s.Dispose();
        }
    }
}
