using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Ioxide;
using GenHTTP.Engine.Ioxide.Protocol.Drivers;
using ioxide;
using ioxide.http2;

namespace GenHTTP.Engine.Ioxide.Infrastructure;

/// <summary>The TCP listener, which carries HTTP/1.1 and HTTP/2.</summary>
public sealed partial class Server
{
    // Room in the write slab for the status line and headers, which go out with the first piece of a file.
    private const int HeadRoom = 4 * 1024;

    // The smallest piece a file is written in, however small the write slab is set.
    private const int MinimumFilePiece = 4 * 1024;

    private readonly ushort[] _tcpPorts;

    // Shared by every HTTP/2 connection, so the fault hook is built once.
    private readonly Http2Options _h2Options;

    // How much of a file goes out before each flush: given to the HTTP/1.1 file sink, and registered on every reactor
    // for content that writes a file itself.
    private readonly IoxideFilePiece _filePiece;

    private Http2Options CreateHttp2Options()
        => new() { OnHandlerFault = StreamedDriver.ReportFaults<Http2Request>(Logging, "HTTP/2") };

    private IoxideFilePiece CreateFilePiece()
        => new(Math.Max(_engineOptions.Tcp.WriteSlabSize - HeadRoom, MinimumFilePiece));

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
            RecvQueuePauseAt = _engineOptions.Tcp.RecvQueuePauseAt,
            RecvQueueResumeAt = _engineOptions.Tcp.RecvQueueResumeAt,

            // Set explicitly, because ioxide defaults both to 60s and this listener carries
            // upgraded connections too - inheriting that would start closing idle websockets.
            ReadTimeoutMs = _engineOptions.Tcp.ReadTimeoutMs,
            SendTimeoutMs = _engineOptions.Tcp.SendTimeoutMs,

            Rebalance = _engineOptions.Tcp.Rebalance,
            RebalanceIntervalMs = _engineOptions.Tcp.RebalanceIntervalMs,
        },
    };
}
