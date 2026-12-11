using System.Net;
using System.Net.Sockets;

using ioxide;

namespace GenHTTP.Engine.Ioxide.Infrastructure;

/// <summary>The check that no other server serves the ports already, made before the reactors bind them.</summary>
public sealed partial class Server
{
    private const int SolSocket = 1;

    private const int SoReuseAddr = 2;

    // How long a bound port is tried again before the start fails: the kernel releases a closed ring's sockets about 50 ms
    // later, so those of a server that just ended, and the QUIC sockets of one stopped in this process, outlive the stop.
    private const int ProbeWaitMs = 1_000;

    // ioxide's listeners set SO_REUSEPORT so the reactors can share a port, which would let them share it with another
    // server's listeners as well. A bind of the same address without it fails where one serves the port already.
    private static async ValueTask ProbePortsAsync(ServerConfig serverConfig)
    {
        var deadline = Environment.TickCount64 + ProbeWaitMs;

        if (serverConfig.Tcp is { } tcp)
        {
            await ProbePortAsync(ProtocolType.Tcp, tcp.Port, tcp.Address, serverConfig.DualStack, deadline);

            foreach (var port in tcp.ExtraPorts)
            {
                await ProbePortAsync(ProtocolType.Tcp, port, tcp.Address, serverConfig.DualStack, deadline);
            }
        }

        if (serverConfig.Quic is { } quic)
        {
            await ProbePortAsync(ProtocolType.Udp, quic.Port, quic.Address, serverConfig.DualStack, deadline);
        }
    }

    private static async ValueTask ProbePortAsync(ProtocolType protocol, ushort port, IPAddress? address, bool dualStack, long deadline)
    {
        // No address is every interface, of both families under DualStack, as ioxide binds it.
        var endPoint = new IPEndPoint(address ?? (dualStack ? IPAddress.IPv6Any : IPAddress.Any), port);

        while (true)
        {
            try
            {
                Bind(protocol, endPoint, dualStack);
                return;
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse && Environment.TickCount64 < deadline)
            {
                await Task.Delay(10);
            }
            catch (SocketException e)
            {
                throw new InvalidOperationException($"Failed to bind to {endPoint.Address} on {protocol.ToString().ToUpperInvariant()} port {port}: {e.Message}", e);
            }
        }
    }

    // Binds and closes again a socket shaped as ioxide shapes its listener, but for SO_REUSEPORT.
    private static void Bind(ProtocolType protocol, IPEndPoint endPoint, bool dualStack)
    {
        using var socket = new Socket(endPoint.AddressFamily, protocol == ProtocolType.Tcp ? SocketType.Stream : SocketType.Dgram, protocol);

        if (endPoint.AddressFamily == AddressFamily.InterNetworkV6)
        {
            socket.DualMode = dualStack || endPoint.Address.IsIPv4MappedToIPv6;
        }

        if (protocol == ProtocolType.Tcp)
        {
            // Gets past the TIME_WAIT of earlier connections, as the listeners do. Set raw, as .NET's ReuseAddress sets
            // SO_REUSEPORT too; not for UDP, which SO_REUSEADDR alone lets share a port.
            socket.SetRawSocketOption(SolSocket, SoReuseAddr, BitConverter.GetBytes(1));
        }

        socket.Bind(endPoint);
    }
}
