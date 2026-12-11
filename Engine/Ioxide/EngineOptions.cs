using ioxide;

namespace GenHTTP.Engine.Ioxide;

/// <summary>How the engine itself is tuned, beneath what the bindings decide.</summary>
public sealed record EngineOptions
{
    internal static readonly EngineOptions Default = new();

    public ReactorOptions Reactor { get; init; } = new();

    public TcpTransportOptions Tcp { get; init; } = new();

    public QuicTransportOptions Quic { get; init; } = new();

    public Http3Options Http3 { get; init; } = new();
}

/// <summary>The io_uring reactors: how many, and how much ring each one gets.</summary>
public sealed record ReactorOptions
{
    public int ReactorCount { get; init; } = Environment.ProcessorCount;

    public uint RingEntries { get; init; } = 8192;

    public int RecvBufferSize { get; init; } = 32 * 1024;

    public int RecvSlots { get; init; } = 4096;

    public IncrementalOptions? Incremental { get; init; }
}

/// <summary>The TCP listener and its TLS, from the listen backlog to the kTLS switches.</summary>
public sealed record TcpTransportOptions
{
    public int HandshakeTimeoutMs { get; init; } = 10_000;

    public string? CipherSuites { get; init; }

    public string? CipherList { get; init; }

    /// <summary>
    /// Hands a TLS connection's sending to the kernel after its handshake (kTLS), so a response is
    /// encrypted on send, and a static file served over HTTP/1.1 is read straight into the connection's
    /// write buffer.
    /// </summary>
    /// <remarks>
    /// Needs the kernel's <c>tls</c> module: without it the server's start fails, rather than every
    /// connection after its handshake. kTLS is TLS 1.3 only: a secure port that would otherwise serve TLS 1.2,
    /// as one bound with <c>Bind</c>'s defaults does, serves TLS 1.3 alone and refuses TLS 1.2 clients, with a
    /// warning at startup; bind it with <c>SslProtocols.Tls13</c> to say so. It is granted per connection: a client
    /// that half-closes with its handshake is served by userspace TLS.
    /// </remarks>
    public bool TxKernelTls { get; init; }

    /// <summary>
    /// Hands a TLS connection's receiving to the kernel as well, so requests are decrypted on receive. Experimental.
    /// </summary>
    /// <remarks>
    /// Needs <see cref="TxKernelTls"/>: without it the server's start fails. A client that sends a TLS 1.3 KeyUpdate
    /// loses the connection, and a record that fails to decrypt ends the connection without an alert.
    /// </remarks>
    public bool RxKernelTls { get; init; }

    public int ListenBacklog { get; init; } = 1024;

    /// <summary>
    /// The size of each connection's write buffer.
    /// </summary>
    /// <remarks>
    /// Static files go out in pieces of this size less 4 KiB, which leaves room for the status line and headers, and
    /// of 4 KiB at least, with a flush after each.
    /// </remarks>
    public int WriteSlabSize { get; init; } = 16 * 1024;

    public WriteOverflowStrategy WriteOverflow { get; init; } = WriteOverflowStrategy.Grow;

    public int PoolMax { get; init; } = 1024;

    public bool ZeroCopySend { get; init; }

    /// <summary>
    /// How many deliveries each connection's receive queue holds, a power of two. Each holds one of the
    /// reactor's receive buffers until the handler reads it.
    /// </summary>
    /// <remarks>
    /// A handler that falls behind its client slows the client down: once <see cref="RecvQueuePauseAt"/>
    /// deliveries are queued the connection stops receiving, and what the client sends waits in the kernel,
    /// under TCP's flow control, until the handler has read the queue down to <see cref="RecvQueueResumeAt"/>.
    /// What arrives as the receive stops is still queued, and a delivery the queue has no room for closes the
    /// connection. A receive can bring about 100 deliveries at once, when it stops and when it starts again,
    /// so leave that many entries past each threshold: the defaults leave 96 and 112.
    ///
    /// The queue is sized up front for every connection, pooled ones included, at about 24 bytes an entry.
    /// The three options apply to the reactor's shared buffer ring only: with <see cref="ReactorOptions.Incremental"/>
    /// a connection's queue is sized from its own ring, which cannot overflow it, and all three are ignored.
    /// </remarks>
    public int RecvQueueEntries { get; init; } = 128;

    /// <summary>
    /// The deliveries queued at which a connection stops receiving until its handler catches up
    /// (see <see cref="RecvQueueEntries"/>).
    /// </summary>
    /// <remarks>
    /// Above <see cref="RecvQueueResumeAt"/> and below <see cref="RecvQueueEntries"/>, or the server does not start.
    /// </remarks>
    public int RecvQueuePauseAt { get; init; } = 32;

    /// <summary>
    /// The deliveries queued at or under which a connection that stopped receiving receives again, as its
    /// handler reads (see <see cref="RecvQueueEntries"/>).
    /// </summary>
    /// <remarks>
    /// Above 0 and below <see cref="RecvQueuePauseAt"/>, or the server does not start.
    /// </remarks>
    public int RecvQueueResumeAt { get; init; } = 16;

    /// <summary>
    /// Close a connection that has waited this long on its client: a read parked, nothing
    /// buffered and nothing being sent. 0 (the default) disables it.
    /// </summary>
    /// <remarks>
    /// The clock only runs while the server waits on the client. Bytes in either direction
    /// restart it, a send in flight holds it, and the time a handler spends producing a response
    /// does not count - so a slow handler keeps its connection, while an idle keep-alive
    /// connection or a silent websocket does not. HTTP/2 is the exception: its frame loop keeps a
    /// read parked while handlers work, so a response slower than this, to a client that sends
    /// nothing in the meantime, is cut.
    ///
    /// Off by default because this listener also carries upgraded connections, and an idle
    /// websocket is a healthy one. ioxide's own default is 60s, which is right for HTTP keep-alive
    /// and wrong for a websocket whose ping interval is longer than that - the transport cannot
    /// tell the two apart, so the framework does not guess on your behalf.
    ///
    /// Turn it on if you serve no upgrades, or set it comfortably above your websocket ping
    /// interval - a ping from either side restarts the clock.
    /// </remarks>
    public int ReadTimeoutMs { get; init; }

    /// <summary>
    /// Close a connection whose send has been in flight for this long. 0 (the default) disables it.
    /// </summary>
    /// <remarks>
    /// This is what bounds a client that stops reading: its window shuts, the send never completes,
    /// and without a clock the connection is pinned for as long as the peer cares to hold it. TCP
    /// will not end it on its own, and neither will <see cref="ReadTimeoutMs"/>: a client that
    /// keeps sending restarts that clock while its own window stays shut. A websocket written from
    /// a background task is the case that needs this one.
    ///
    /// Off by default because it is a deadline for a whole flush, not for progress within it, and
    /// content that does not flush as it writes goes out as one flush - so a large download to a
    /// slow client counts against it. Size it against your slowest legitimate response rather than
    /// against a stall - for an API that serves small payloads, something like 30s is a
    /// straightforward win.
    ///
    /// The listener also carries it as TCP_USER_TIMEOUT, so the kernel aborts a connection whose
    /// client left sent data unacknowledged, or kept its window shut with data waiting, for that long.
    /// That covers a client that stopped reading or vanished behind a stream of small flushes, which
    /// each complete into the send buffer. A client whose network drops for longer than this, with data
    /// in flight, is cut too.
    /// </remarks>
    public int SendTimeoutMs { get; init; }

    /// <summary>
    /// Lets a busy reactor give connections to an idle one. Off by default.
    /// </summary>
    /// <remarks>
    /// The kernel spreads connections over the reactors as they connect, so the busy ones can all end up on a few of
    /// them while the other cores idle. With this on, the reactors compare their loads every
    /// <see cref="RebalanceIntervalMs"/>, and a busy one hands connections, between their requests, to an idle one. A
    /// connection that alone keeps its reactor busy stays where it is.
    /// </remarks>
    public bool Rebalance { get; init; }

    /// <summary>
    /// How often, with <see cref="Rebalance"/>, the reactors compare their loads, in milliseconds. A minute by default;
    /// a load that shifts every few seconds, as in a benchmark, wants something like 750.
    /// </summary>
    public int RebalanceIntervalMs { get; init; } = 60_000;
}

/// <summary>The QUIC transport: its timeouts, how datagrams are routed, and the UDP socket.</summary>
public sealed record QuicTransportOptions
{
    public int HandshakeTimeoutMs { get; init; } = 10_000;

    /// <summary>
    /// Close a connection whose client has sent nothing for this long. 0 disables it.
    /// </summary>
    /// <remarks>
    /// While a response is still owed, the engine keeps the client answering with keep-alive
    /// PINGs, so a slow handler is not timed out - only a client that went quiet with nothing
    /// pending is.
    /// </remarks>
    public int ReadTimeoutMs { get; init; } = 60_000;

    public QuicRouting Routing { get; init; } = QuicRouting.Forward;

    public bool PinMigratedPeers { get; init; } = true;

    public int SocketBufferBytes { get; init; } = 8 * 1024 * 1024;
}

/// <summary>HTTP/3 above QUIC, which today means QPACK alone.</summary>
public sealed record Http3Options
{
    public long QpackDynamicTableCapacity { get; init; }

    public long QpackBlockedStreams { get; init; }
}
