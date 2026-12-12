using System.IO.Pipelines;

using GenHTTP.Api.Protocol;

using GenHTTP.Engine.Shared.Types;
using GenHTTP.Engine.Ioxide.Protocol.Sinks;

using IoConnection = ioxide.TcpConnection;

namespace GenHTTP.Engine.Ioxide.Protocol.Responses;

/// <summary>Writes an HTTP/1.1 response onto the connection.</summary>
internal static class Http1Responder
{
    private static readonly byte[] ServerHeader = "Server: ioxide-genhttp\r\n"u8.ToArray();

    // Writes the status line and headers, and the body where the request is owed one. The connection is given when
    // the writer is its own write buffer, so a file can be read straight into it, filePiece bytes before each flush.
    internal static async ValueTask WriteAsync(PipeWriter writer, Request? request, IResponse response, bool keepAlive, bool headRequest,
        bool http10, IoConnection? connection = null, int filePiece = 0)
    {
        ResponseSerializer.WriteHead(writer, request, response, keepAlive, ServerHeader, Http1DateHeader.Get(), http10);

        if (response.Content is not { } content)
        {
            return;
        }

        try
        {
            // A HEAD, or a body of known zero length: the headers still describe it, but nothing
            // goes on the wire. The content is still disposed below - it may hold a file handle.
            if (!ResponseSerializer.ShouldSendBody(request, response, headRequest))
            {
                return;
            }

            // Chunk-framed when the length is not known up front, since the header could not
            // declare one. HTTP/1.0 has no chunks: there the end of the connection ends the body.
            if (content.Length is null && response.Mode != Connection.Upgrade && !http10)
            {
                var sink = new Http1ChunkedSink(writer);

                await content.WriteAsync(sink);

                sink.Finish();
            }
            else
            {
                await content.WriteAsync(connection is null ? new Http1Sink(writer) : new Http1FileSink(writer, connection, filePiece));
            }
        }
        finally
        {
            if (content is IDisposable disposableContent)
            {
                disposableContent.Dispose();
            }
        }
    }
}
