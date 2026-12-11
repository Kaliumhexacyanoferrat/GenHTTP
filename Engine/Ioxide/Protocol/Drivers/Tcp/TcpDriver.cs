using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Ioxide;

using GenHTTP.Engine.Ioxide.Infrastructure;
using GenHTTP.Engine.Ioxide.Infrastructure.Endpoints;

using ioxide.http2;
using ioxide.tls;

using IoConnection = ioxide.TcpConnection;

namespace GenHTTP.Engine.Ioxide.Protocol.Drivers.Tcp;

/// <summary>Takes an accepted TCP connection through TLS and up to whichever protocol it turns out to speak.</summary>
internal static partial class TcpDriver
{
    // The peer's sockaddr, which ioxide does not surface itself.
    [LibraryImport("libc", EntryPoint = "getpeername")]
    private static partial int GetPeerName(int sockfd, [Out] byte[] addr, ref int addrlen);

    private static readonly ReadOnlyMemory<byte> Preface = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray();

    // Takes an accepted connection through TLS if the port has it, then hands it to whichever protocol it turns out to speak.
    internal static async Task HandleAsync(IServer server, IEndPoint endPoint, IoConnection conn, Http2Options http2Options, int filePiece,
        HttpProtocols httpProtocols = HttpProtocols.Http1)
    {
        IDuplexPipe pipe;

        string? negotiated = null;

        X509Certificate2? peer = null;

        try
        {
            if (endPoint.Secure)
            {
                if (!IoxideReactor.Current.GetService<TcpTlsRegistry>().TryFor(conn.ListenerPort, out var service))
                {
                    return;
                }

                (pipe, negotiated, peer) = await AcceptTlsAsync(conn, service, endPoint as SecureEndPoint);
            }
            else
            {
                pipe = new ioxide.TcpConnectionDualPipe(conn);
            }
        }
        catch (Exception e) when (e is IOException or AuthenticationException or ObjectDisposedException)
        {
            // A handshake that failed, a refusal or a stop; a validator that throws goes on to ioxide, which reports it.
            return;
        }

        var remoteAddress = GetPeerAddress(conn.ClientFd);

        var http2 = httpProtocols.HasFlag(HttpProtocols.Http2);
        var http1 = httpProtocols.HasFlag(HttpProtocols.Http1);

        bool isHttp2;

        try
        {
            isHttp2 = http2 && (negotiated == "h2" || (negotiated is null && http1 && await StartsWithPrefaceAsync(pipe.Input)));
        }
        catch (Exception e)
        {
            // A record that failed to decrypt, say: the pipe ends as failed all the same, which frees its TLS session.
            await CloseAsync(pipe, e);
            return;
        }

        if (http2 && !http1)
        {
            isHttp2 = true;
        }

        if (isHttp2)
        {
            try
            {
                await Http2Driver.RunAsync(server, endPoint, pipe, http2Options, remoteAddress, endPoint.Secure, conn.RingHost, peer);
            }
            finally
            {
                await CloseAsync(pipe);
            }

            return;
        }

        if (!http1)
        {
            await CloseAsync(pipe);
            return;
        }

        await Http1Driver.RunAsync(server, endPoint, pipe, conn, remoteAddress, filePiece, peer);
    }

    // Runs the handshake, lets the application have its say on the peer, and reports what ALPN settled on and the peer's
    // certificate, which every request of the connection is given.
    private static async ValueTask<(IDuplexPipe Pipe, string? Protocol, X509Certificate2? Peer)> AcceptTlsAsync(IoConnection conn,
        TlsService service, SecureEndPoint? endPoint)
    {
        var session = await service.AcceptAsync(conn);

        X509Certificate2? peer = null;

        try
        {
            var der = session.PeerCertificateDer;

            if (der != null && der.Length > 0)
            {
                peer = X509CertificateLoader.LoadCertificate(der);
            }

            if (endPoint?.SecurityConfiguration.CertificateValidator is { } validator && !Accepts(validator, peer))
            {
                throw new AuthenticationException("The certificate validator rejected the peer.");
            }

            return (new TlsConnectionDualPipe(conn, session), session.NegotiatedAlpn, peer);
        }
        catch
        {
            // Refused, or the validator threw: nothing else frees the session, which a GCHandle roots until then.
            peer?.Dispose();
            session.Dispose();
            throw;
        }
    }

    // Asks the endpoint's validator about the peer certificate BoringSSL ended up with.
    private static bool Accepts(ICertificateValidator validator, X509Certificate2? certificate)
    {
        if (certificate is null)
        {
            return validator.Validate(null, null, SslPolicyErrors.RemoteCertificateNotAvailable);
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.Build(certificate);

        return validator.Validate(certificate, chain, SslPolicyErrors.None);
    }

    // Peeks for the HTTP/2 preface without consuming it, so a prior-knowledge client is recognised. Decides as the bytes
    // arrive, so a request shorter than the preface is answered: the first byte that differs from it settles HTTP/1.x.
    private static async ValueTask<bool> StartsWithPrefaceAsync(PipeReader reader)
    {
        while (true)
        {
            var result = await reader.ReadAsync();
            var buffer = result.Buffer;

            var length = (int)Math.Min(buffer.Length, Preface.Length);

            var prefix = new SequenceReader<byte>(buffer).IsNext(Preface.Span[..length]);

            if (!prefix || length == Preface.Length || result.IsCompleted)
            {
                // Nothing consumed AND nothing examined: marking these examined would tell the
                // pipe we want more, and the protocol reading next would block on data already here.
                reader.AdvanceTo(buffer.Start, buffer.Start);

                return prefix && length == Preface.Length;
            }

            reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    // Completes both halves of the pipe. Completing the output ends the writing: cleanly with a close_notify over TLS, or
    // after a fault with the FIN alone, so a cut answer never looks whole. The reactor lets go of the connection once the
    // handler returns.
    internal static async ValueTask CloseAsync(IDuplexPipe pipe, Exception? fault = null)
    {
        await pipe.Input.CompleteAsync();
        await pipe.Output.CompleteAsync(fault);

        if (pipe is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync(); // tears down a TLS transport (stops the decrypt pump, close_notify)
        }
    }

    // The peer's address straight from the socket, since ioxide exposes the fd but not the address.
    private static IPAddress? GetPeerAddress(int fd)
    {
        var addr = new byte[128]; // sockaddr_storage
        var len = addr.Length;

        if (GetPeerName(fd, addr, ref len) != 0)
        {
            return null;
        }

        var family = addr[0] | (addr[1] << 8);

        return family switch
        {
            2  => new IPAddress(addr[4..8]),   // AF_INET  -> sin_addr
            10 => new IPAddress(addr[8..24]),  // AF_INET6 -> sin6_addr
            _  => null,
        };
    }
}
