using System.Net;
using System.Net.NetworkInformation;

namespace Querithm.Contract.Providers;

/// <summary>
/// Whether a driver open through an SSH forward kept its session on the forward. Some drivers follow a server's redirect
/// by themselves and expose no hook to stop or reroute it — ODP.NET a listener's REDIRECT (a RAC SCAN listener handing the
/// client to a node), SqlClient a routing ENVCHANGE (Azure SQL's Redirect connection policy, an availability group's
/// read-only routing); when this computer can reach the address it was sent to, the open succeeds outside the tunnel. Its
/// first connection — to the forward, carrying the login the server answered — is closed by then. So the client ends on
/// loopback connected to the forward's port are listed just before the driver opens and again after: a session that stayed
/// in the tunnel left a new established one. The check runs after the driver's open, so the sign-in has already reached the
/// other address; the provider closes the connection before it is used. Another open through the same forward at that
/// moment can hide a bypass (never fake one); a listing that fails fails the open. Shared by the providers that need it
/// (they reference Contract, never Core).
/// </summary>
public static class TunnelForward
{
    /// <summary>Test seam: replaces the connection listing for the calling flow.</summary>
    internal static readonly AsyncLocal<Func<int, HashSet<int>>?> ListSeam = new();

    /// <summary>The local ports of this computer's established TCP connections to loopback:<paramref name="forwardPort"/>.</summary>
    internal static HashSet<int> OnForward(int forwardPort)
    {
        var ports = new HashSet<int>();
        foreach (var t in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
            if (t.State == TcpState.Established && IsOnForward(t.RemoteEndPoint, t.LocalEndPoint, forwardPort))
                ports.Add(t.LocalEndPoint.Port);
        return ports;
    }

    /// <summary>A connection from loopback to loopback:<paramref name="forwardPort"/>. A dual-mode socket lists its ends as
    /// IPv4-mapped (<c>::ffff:127.0.0.1</c>, as Linux's /proc/net/tcp6 shows them): compared as IPv4.</summary>
    internal static bool IsOnForward(IPEndPoint remote, IPEndPoint local, int forwardPort) =>
        remote.Port == forwardPort && Loopback(remote.Address) && Loopback(local.Address);

    static bool Loopback(IPAddress a) => IPAddress.IsLoopback(a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a);

    /// <summary>Before the driver opens: what is already connected to the forward.</summary>
    public static HashSet<int> Before(int forwardPort) => Listed(forwardPort);

    /// <summary>After it opened: a new established connection to the forward, which only this open's session can be.</summary>
    public static bool StayedOnForward(HashSet<int> before, int forwardPort) => Listed(forwardPort).Any(p => !before.Contains(p));

    static HashSet<int> Listed(int forwardPort)
    {
        try { return (ListSeam.Value ?? OnForward)(forwardPort); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Querithm could not check that the connection runs through the SSH tunnel: this computer did not list its TCP connections ({ex.Message}).", ex);
        }
    }
}
