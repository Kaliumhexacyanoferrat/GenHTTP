using System.Buffers;
using System.IO.Pipelines;

using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Ioxide;
using GenHTTP.Api.Protocol;

using IoConnection = ioxide.TcpConnection;

namespace GenHTTP.Engine.Ioxide.Protocol.Sinks;

/// <summary>
/// <see cref="Http1Sink"/> on a connection whose writer is its own write buffer, in cleartext or with kernel TLS: a
/// file is read off the ring straight into that buffer, after the headers, so its bytes are never copied.
/// </summary>
/// <remarks>
/// ReadFileAsync grows the write buffer to whatever it is asked for, so a file is read one piece at a time, sized by
/// the engine to leave room in the buffer for the status line and headers ahead of the first.
/// </remarks>
internal sealed class Http1FileSink(PipeWriter writer, IoConnection connection, int piece) : IResponseSink, IIoxideFileSink
{
    // What ReadFileAsync returns once the connection has closed.
    private const int ConnectionGone = -32; // -EPIPE

    private Stream? _stream;

    public IBufferWriter<byte> Writer => writer;

    public Stream Stream => _stream ??= new Http1WriterStream(writer, writer);

    public async ValueTask WriteFileAsync(int fd, long offset, long length)
    {
        var end = offset + length;

        while (offset < end)
        {
            var read = await connection.ReadFileAsync(fd, (int)Math.Min(end - offset, piece), offset);

            if (read <= 0)
            {
                connection.AdvanceWrite(read);

                // The head declared the whole length, so a file that ended early or failed to read can't finish the body:
                // the connection has to end rather than carry on to its next response.
                throw read == ConnectionGone
                    ? new ConnectionClosedException()
                    : new IOException($"The file ended or failed at {offset} of the {end} bytes the response declared (result {read}).");
            }

            connection.AdvanceWrite(read);
            offset += read;

            if ((await writer.FlushAsync()).IsCompleted)
            {
                throw new ConnectionClosedException();
            }
        }
    }
}
