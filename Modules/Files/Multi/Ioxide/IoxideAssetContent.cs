using System.Buffers;

using GenHTTP.Api.Protocol;

using GenHTTP.Api.Ioxide;

using ioxide;
using ioxide.file;

namespace GenHTTP.Modules.Files.Multi;

/// <summary>
/// Writes one asset's body to the response sink, flush-disciplined so it never stages more than one
/// <see cref="IoxideFilePiece"/> into the ioxide write slab at once. Re-resolves the asset under its own
/// lease, so nothing is held across an await.
///
/// Where the sink is an <see cref="IIoxideFileSink"/> (HTTP/1.1 in cleartext, or with kernel TLS), the
/// body is read off the ring straight into the connection's write buffer. Elsewhere (TLS in BoringSSL,
/// HTTP/2, HTTP/3) it is read positionally through a per-reactor <see cref="AssetReader"/> pool and
/// copied into the sink.
/// </summary>
internal sealed class IoxideAssetContent(StaticAssets assets, string path, long length, ContentType contentType, ReadOnlyMemory<byte>? contentEncoding) : IResponseContent
{

    // The piece for an engine that registers no IoxideFilePiece: well under the default 16 KB slab, leaving room for
    // the status + headers GenHTTP already staged before the body (the engine does not flush between them).
    private const int FallbackPiece = 12 * 1024;

    public ulong? Length => (ulong)length;

    public ContentType? Type => contentType;

    public ReadOnlyMemory<byte>? Encoding => contentEncoding;

    public ValueTask<ulong?> CalculateChecksumAsync() => new((ulong?)null);

    public async ValueTask WriteAsync(IResponseSink sink)
    {
        using var lease = assets.Acquire();

        if (!lease.TryGet(path, out var asset))
        {
            // Vanished between header and body (rare): the head declared a length no body can have now.
            throw new IOException($"The file {path} is gone, after a head that declared {length} bytes of it.");
        }

        // The body is always read off the ring, from the descriptor the snapshot holds. Keeping
        // that descriptor honest is AssetRefresh's job, and it rebuilds the whole snapshot rather
        // than having every request ask whether its own file still matches.
        if (sink is IIoxideFileSink files)
        {
            await files.WriteFileAsync(asset.Fd, 0, length);
            return;
        }

        await WriteFromDisk(sink, asset.Fd, length);
    }

    // Copy native memory to the sink in flushed <= piece slices; FlushAsync drains the slab to the socket.
    private static async ValueTask WriteNative(IResponseSink sink, nint data, long len, int piece)
    {
        long sent = 0;

        while (sent < len)
        {
            var n = (int)Math.Min(len - sent, piece);
            WriteChunk(sink.Writer, data + (nint)sent, n);
            await sink.Stream.FlushAsync();
            sent += n;
        }
    }

    // The one unsafe step - stage a native slice into the writer's buffer. Kept non-async so it never
    // sits across an await (you cannot await in an unsafe context).
    private static unsafe void WriteChunk(IBufferWriter<byte> writer, nint data, int len)
        => writer.Write(new ReadOnlySpan<byte>((byte*)data, len));

    private static async ValueTask WriteFromDisk(IResponseSink sink, int fd, long len)
    {
        EnsurePool();
        var piece = Piece();
        var reader = await RingPool<AssetReader>.RentAsync();

        try
        {
            long offset = 0;

            while (offset < len)
            {
                var read = await reader.ReadAsync(fd, offset);
                if (read <= 0)
                {
                    // The head declared the whole length, so a file that ended early or failed to read can't finish the
                    // body: the response has to fail rather than pass a short body off as whole.
                    throw new IOException($"The file ended or failed at {offset} of the {len} bytes the response declared (result {read}).");
                }

                var take = (int)Math.Min(read, len - offset);
                await WriteNative(sink, reader.Buffer, take, piece);
                offset += take;
            }
        }
        finally
        {
            RingPool<AssetReader>.Return(reader);
        }
    }

    // The AssetReader pool is per-reactor, and a rent on a reactor without one throws: ioxide's
    // GetService throws if it is absent, so create-and-self-register on first use on this reactor.
    private static void EnsurePool()
    {
        var reactor = IoxideReactor.Current;

        try
        {
            reactor.GetService<RingPool<AssetReader>>();
        }
        catch (InvalidOperationException)
        {
            // A download holds its reader until its last flush, so a few clients that stop reading take a small pool
            // and no file is served on this reactor any more (MDA2AV/ioxide#720). Many small readers, in the same 4 MiB.
            AssetReader.CreatePool(reactor, readers: 32, bufferBytes: 128 * 1024);
        }
    }

    // The piece the engine sized from its write slab, or the fallback where it registered none (an older engine):
    // GetService throws if it is absent.
    private static int Piece()
    {
        try
        {
            return IoxideReactor.Current.GetService<IoxideFilePiece>().Size;
        }
        catch (InvalidOperationException)
        {
            return FallbackPiece;
        }
    }

}
