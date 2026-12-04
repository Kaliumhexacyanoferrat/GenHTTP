using GenHTTP.Api.Infrastructure;
using GenHTTP.Engine.Ioxide.Protocol.Drivers;
using ioxide;
using ioxide.http2;

namespace GenHTTP.Engine.Ioxide.Infrastructure;

/// <summary>The TCP listener, which carries HTTP/1.1 and HTTP/2.</summary>
public sealed partial class Server
{
    private readonly ushort[] _tcpPorts;

    // Shared by every HTTP/2 connection, so the fault hook is built once.
    private readonly Http2Options _h2Options;

    private Http2Options CreateHttp2Options()
        => new() { OnHandlerFault = StreamedDriver.ReportFaults<Http2Request>(Logging, "HTTP/2") };

    // The ports serving HTTP/1.1 or HTTP/2, primary first. Empty on an HTTP/3-only server.
    private ushort[] ResolveTcpPorts()
        => _endPoints.Where(e => (e.Protocols & HttpProtocols.Http1AndHttp2) != 0)
                     .Select(e => e.Port)
                     .OrderBy(p => p == _endPoints[0].Port ? 0 : 1)
                     .ToArray();

    // Adds the TCP listener: ports from the bindings, tuning from the options.
    private ServerConfig WithTcp(ServerConfig serverConfig) => serverConfig with
    {
        Tcp = new TcpOptions
        {
            Port = _tcpPorts[0],
            ExtraPorts = _tcpPorts[1..],
            Address = _address,

            ListenBacklog = _engineOptions.Tcp.ListenBacklog,
            WriteSlabSize = _engineOptions.Tcp.WriteSlabSize,
            WriteOverflow = _engineOptions.Tcp.WriteOverflow,
            PoolMax = _engineOptions.Tcp.PoolMax,
            ZeroCopySend = _engineOptions.Tcp.ZeroCopySend,
            RecvQueueEntries = _engineOptions.Tcp.RecvQueueEntries,

            // Set explicitly, because ioxide defaults both to 60s and this listener carries
            // upgraded connections too - inheriting that would start closing idle websockets.
            ReadTimeoutMs = _engineOptions.Tcp.ReadTimeoutMs,
            SendTimeoutMs = _engineOptions.Tcp.SendTimeoutMs,
        },
    };
}
