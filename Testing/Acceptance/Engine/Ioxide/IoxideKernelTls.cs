using System.Net.Sockets;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// Whether this machine can hand a connection's TLS records to the kernel (kTLS), which takes the kernel's tls module.
/// </summary>
public static class IoxideKernelTls
{

    /// <summary>
    /// TCP_ULP "tls" on a socket that is not connected yet answers ENOTCONN with the module loaded, and ENOENT without
    /// it. Unlike /proc/sys/net/ipv4/tcp_available_ulp, which only the host's network namespace has, this works in a
    /// container too.
    /// </summary>
    public static bool Available()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        try
        {
            socket.SetRawSocketOption(6 /* IPPROTO_TCP */, 31 /* TCP_ULP */, "tls"u8);
            return true;
        }
        catch (SocketException e)
        {
            return e.SocketErrorCode == SocketError.NotConnected;
        }
    }

}
