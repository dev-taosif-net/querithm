using System.Net;
using System.Net.NetworkInformation;

namespace Querithm.Providers.Oracle;

/// <summary>
/// Whether a driver open through an SSH forward kept its session on the forward. ODP.NET follows a listener's redirect (a
/// RAC SCAN listener handing the client to a node, a REDIRECT) by itself and exposes no hook to stop or reroute it; when
/// this computer can reach the address it was sent to, the open succeeds outside the tunnel. Its first connection — to the
/// forward, carrying the CONNECT the listener answered — is closed by then. So the client ends on loopback connected to the
/// forward's port are listed just before the driver opens and again after: a session that stayed in the tunnel left a new
/// established one. The check runs after the driver's open, so the sign-in has already reached the other address; the
/// connection is closed before it is used. Another open through the same forward at that moment can hide a bypass (never
/// fake one); a listing that fails fails the open.
/// </summary>
internal static class OracleTunnelPeer
{
    /// <summary>Test seam: replaces the connection listing for the calling flow.</summary>
    internal static readonly AsyncLocal<Func<int, HashSet<int>>?> ListSeam = new();

    /// <summary>The local ports of this computer's established TCP connections to loopback:<paramref name="forwardPort"/>.</summary>
    internal static HashSet<int> OnForward(int forwardPort)
    {
        var ports = new HashSet<int>();
        foreach (var t in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
            if (t.State == TcpState.Established && t.RemoteEndPoint.Port == forwardPort && IPAddress.IsLoopback(t.RemoteEndPoint.Address) && IPAddress.IsLoopback(t.LocalEndPoint.Address))
                ports.Add(t.LocalEndPoint.Port);
        return ports;
    }

    /// <summary>Before the driver opens: what is already connected to the forward.</summary>
    internal static HashSet<int> Before(int forwardPort) => Listed(forwardPort);

    /// <summary>After it opened: a new established connection to the forward, which only this open's session can be.</summary>
    internal static bool StayedOnForward(HashSet<int> before, int forwardPort) => Listed(forwardPort).Any(p => !before.Contains(p));

    static HashSet<int> Listed(int forwardPort)
    {
        try { return (ListSeam.Value ?? OnForward)(forwardPort); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Querithm could not check that the Oracle connection runs through the SSH tunnel: this computer did not list its TCP connections ({ex.Message}).", ex);
        }
    }
}
