using System.Buffers;
using System.IO.Pipelines;
using System.Net;

using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;

using ioxide.http2;

using IoRingHost = ioxide.IRingHost;

using GenHTTP.Engine.Ioxide.Protocol.Requests;
using GenHTTP.Engine.Ioxide.Protocol.Responses;

namespace GenHTTP.Engine.Ioxide.Protocol.Drivers.Tcp;

/// <summary>Serves HTTP/2 on one connection, a handler call per stream.</summary>
internal static class Http2Driver
{
    private static readonly ReadOnlyMemory<byte> Head = "HEAD"u8.ToArray();

    // Runs one HTTP/2 connection, dispatching each stream as soon as its headers are in. Taking the
    // body reader is what makes ioxide stream the request body instead of assembling it first.
    // The response is written on the connection's host, which follows the connection wherever it is.
    internal static Task RunAsync(IServer server, IEndPoint endPoint, IDuplexPipe pipe, Http2Options options,
        IPAddress? remoteAddress, bool secure, IoRingHost host, PeerCertificate? clientCertificate)
        => new Http2Connection(pipe, options)
            .RunAsync((request, body, writer) => DispatchAsync(server, endPoint, request, body, writer, remoteAddress, secure, host, clientCertificate));

    // Maps one stream's request, and runs it through the dispatch HTTP/2 and HTTP/3 share.
    private static async ValueTask DispatchAsync(IServer server, IEndPoint endPoint, Http2Request request,
        Http2BodyReader body, Http2ResponseWriter writer, IPAddress? remoteAddress, bool secure, IoRingHost host,
        PeerCertificate? clientCertificate)
    {
        // The handler may still run once the connection has ended.
        using var hold = clientCertificate?.Hold();

        StreamedRequest? mapped = null;

        try
        {
            var headRequest = request.Method.Span.SequenceEqual(Head.Span);

            mapped = StreamedRequest.Rent();

            for (var i = 0; i < request.Headers.Count; i++)
            {
                var header = request.Headers[i];
                mapped.AddHeader(header.Key, header.Value);
            }

            mapped.Apply(server, endPoint, request.Method, request.Path, request.Authority,
                request.HasBody, body.ReadAsync, remoteAddress, HttpProtocol.Http2, secure, clientCertificate?.Certificate);

            await StreamedDriver.DispatchAsync(server, mapped, new Writer(writer), headRequest, "HTTP/2", host);
        }
        finally
        {
            if (mapped is not null)
            {
                StreamedRequest.Return(mapped);
            }
        }
    }

    /// <summary>ioxide's HTTP/2 response writer, as the shared dispatch drives it.</summary>
    private readonly struct Writer(Http2ResponseWriter writer) : IStreamedWriter
    {
        public IBufferWriter<byte> Body => writer;

        public Func<ValueTask<FlushResult>> Flush => writer.FlushAsync;

        public bool IsCompleted => writer.IsCompleted;

        public void WriteHead(StreamedResponseData head)
        {
            var response = new Http2Response { Status = head.Status };

            foreach ((ReadOnlyMemory<byte> name, ReadOnlyMemory<byte> value) in head.Headers)
            {
                response.Headers.Add(name, value);
            }

            writer.WriteHeaders(response);
        }

        public void WriteHead(int status) => writer.WriteHeaders(new Http2Response { Status = status });

        public ValueTask CompleteAsync() => writer.CompleteAsync();

        public ValueTask ResetStreamAsync() => writer.ResetStreamAsync();
    }
}
