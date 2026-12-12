using System.Buffers;
using System.IO.Pipelines;
using System.Security.Authentication;

using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;

using ioxide;
using ioxide.nghttp3;
using ioxide.ngtcp2;

using GenHTTP.Engine.Ioxide.Infrastructure.Endpoints;
using GenHTTP.Engine.Ioxide.Protocol.Requests;
using GenHTTP.Engine.Ioxide.Protocol.Responses;

using Microsoft.Extensions.Logging;

namespace GenHTTP.Engine.Ioxide.Protocol.Drivers.Quic;

/// <summary>Serves HTTP/3 on one QUIC connection, a handler call per stream.</summary>
internal static class Http3Driver
{
    private static readonly ReadOnlyMemory<byte> Head = "HEAD"u8.ToArray();

    // RFC 9114 H3_REQUEST_REJECTED: a client the validator refused, nothing it asked for having been processed.
    private const ulong H3RequestRejected = 0x10b;

    // RFC 9114 H3_INTERNAL_ERROR: a validator that threw, the failure being ours.
    private const ulong H3InternalError = 0x102;

    // Runs one QUIC connection as HTTP/3, dispatching each stream as soon as its headers are in. Taking
    // the body reader is what makes ioxide stream the request body instead of assembling it first.
    internal static async Task RunAsync(IServer server, IEndPoint endPoint, QuicConnection connection, Nghttp3Options options)
    {
        // The first wake brings the client's first streams, which only a completed handshake lets through (nothing here
        // takes 0-RTT), or the connection's end. Nothing is taken off it, so the HTTP/3 stack reads the same again.
        var first = await connection.ReadAsync();
        connection.ResetRead();

        if (first.IsClosed)
        {
            // No protocol settled means no handshake completed: refused, timed out or given up on. Only a debug entry, as
            // ioxide does not say which, and a single datagram from any address, forged or not, opens such a connection.
            if (connection.NegotiatedProtocol is null)
            {
                ClientAuthentication.LogFailure(server, new AuthenticationException("The QUIC handshake did not complete."), LogLevel.Debug);
            }

            return;
        }

        if (!TryAdmit(server, endPoint, connection, out var admitted))
        {
            return;
        }

        // The connection's hold on the certificate, which each request of it takes as well: the last to let go disposes it.
        using var certificate = admitted;

        await new Nghttp3Connection(connection, options)
            .RunAsync((request, body, writer) => DispatchAsync(server, endPoint, request, body, writer, certificate));
    }

    // Lets the endpoint's validator have its say on the certificate the handshake verified, as on TCP, and ends the
    // connection if it refuses. A validator that throws goes on to ioxide, which reports it, as on TCP.
    private static bool TryAdmit(IServer server, IEndPoint endPoint, QuicConnection connection, out PeerCertificate? certificate)
    {
        try
        {
            certificate = ClientAuthentication.Admit(endPoint as SecureEndPoint, (connection as QuicEngineConnection)?.PeerCertificateDer);
            return true;
        }
        catch (AuthenticationException e)
        {
            // Closed first, so a log sink that throws cannot leave the client waiting.
            connection.Close(H3RequestRejected);
            ClientAuthentication.LogFailure(server, e);

            certificate = null;
            return false;
        }
        catch
        {
            connection.Close(H3InternalError);
            throw;
        }
    }

    // Maps one stream's request, and runs it through the dispatch HTTP/2 and HTTP/3 share.
    private static async ValueTask DispatchAsync(IServer server, IEndPoint endPoint, Nghttp3Request request,
        Nghttp3BodyReader body, Nghttp3ResponseWriter writer, PeerCertificate? clientCertificate)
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

            // No remote address: ioxide's QuicConnection exposes none, and a QUIC peer may migrate
            // mid-connection anyway.
            mapped.Apply(server, endPoint, request.Method, request.Path, request.Authority,
                request.HasBody, body.ReadAsync, remoteAddress: null, HttpProtocol.Http3, secure: true, clientCertificate?.Certificate);

            await StreamedDriver.DispatchAsync(server, mapped, new Writer(writer), headRequest, "HTTP/3", Reactor.Current);
        }
        finally
        {
            if (mapped is not null)
            {
                StreamedRequest.Return(mapped);
            }
        }
    }

    /// <summary>ioxide's HTTP/3 response writer, as the shared dispatch drives it.</summary>
    private readonly struct Writer(Nghttp3ResponseWriter writer) : IStreamedWriter
    {
        public IBufferWriter<byte> Body => writer;

        public Func<ValueTask<FlushResult>> Flush => writer.FlushAsync;

        public bool IsCompleted => writer.IsCompleted;

        public void WriteHead(StreamedResponseData head)
        {
            var response = new Nghttp3Response { Status = head.Status };

            foreach ((ReadOnlyMemory<byte> name, ReadOnlyMemory<byte> value) in head.Headers)
            {
                response.Headers.Add(name, value);
            }

            writer.WriteHeaders(response);
        }

        public void WriteHead(int status) => writer.WriteHeaders(new Nghttp3Response { Status = status });

        public ValueTask CompleteAsync() => writer.CompleteAsync();

        public ValueTask ResetStreamAsync() => writer.ResetStreamAsync();
    }

}
