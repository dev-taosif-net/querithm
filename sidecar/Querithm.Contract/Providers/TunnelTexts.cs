namespace Querithm.Contract.Providers;

/// <summary>What is said of a server behind an SSH tunnel, in the same words on every engine.</summary>
public static class TunnelTexts
{
    /// <summary>
    /// An SSH forward accepts every connection and closes it when the SSH server cannot reach the address, so a server that is down
    /// looks like one that hangs up.
    /// </summary>
    /// <param name="address">The server's address as the profile has it: host and port.</param>
    public static string NoAnswer(string address) =>
        $"The connection closed before {address} answered. The SSH server may not reach that address: check the host and the port as the SSH server knows them, and that the server is running.";
}
