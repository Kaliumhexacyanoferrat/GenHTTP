using System.Net;
using System.Security.Authentication;

using GenHTTP.Api.Infrastructure;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;

namespace GenHTTP.Playground.Samples.Ioxide;

/// <summary>Kernel TLS: the record layer moves into the kernel, in both directions.</summary>
public static class KernelTlsSample
{

    public static IServerHost Create()
    {
        /*
         *
         * kTLS hands record encryption to the kernel after the handshake. It needs the Linux
         * tls module loaded, or the server's start fails:
         *
         *     cat /proc/sys/net/ipv4/tcp_available_ulp   # wanted: tls
         *     sudo modprobe tls
         *
         * Turning it on constrains the port: TLS 1.3 only (a port that allows 1.2 as well refuses
         * TLS 1.2 clients, with a warning at startup), one ciphersuite, and no session resumption.
         *
         * RxKernelTls hands decryption to the kernel too, and needs TxKernelTls. Under it a client
         * that sends a TLS 1.3 KeyUpdate loses the connection.
         *
         * It is not a free win, and it is off by default for that reason: on loopback it trails
         * userspace TLS on large writes and costs more CPU per request. Turn it on for what it is for
         * - sendfile, and NICs that offload TLS - and measure your own traffic.
         *
         *     curl -k --http1.1 https://localhost:8443/ok
         *
         */

        var app = Layout.Create()
                        .Add("ok", Content.From(Resource.FromString("ok")));

        var (certificate, key) = Certs.Server("localhost");

        return Host.Create(options: new EngineOptions
                   {
                       Tcp = new TcpTransportOptions
                       {
                           TxKernelTls = true,
                           RxKernelTls = true,
                           // A client that sends nothing for a minute, between requests or within one, is let go,
                           // and so is one that stops reading, once a flush has waited a minute.
                           ReadTimeoutMs = 60_000,
                           SendTimeoutMs = 60_000,
                       },
                   })
                   .Handler(app)
                   // Tls13 alone: kTLS pins it, and would refuse the 1.2 that Bind's default allows.
                   .Bind(IPAddress.Loopback, 8443, new FileCertificateProvider(certificate, key),
                         sslProtocols: SslProtocols.Tls13,
                         httpProtocols: HttpProtocols.Http1AndHttp2);
    }

}
