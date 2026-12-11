using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

using GenHTTP.Api.Infrastructure;

using GenHTTP.Engine.Ioxide.Infrastructure.Endpoints;
using GenHTTP.Engine.Shared.Types;

using Microsoft.Extensions.Logging;

namespace GenHTTP.Engine.Ioxide.Protocol.Drivers;

/// <summary>
/// What the TCP and QUIC drivers share once a handshake is over: the endpoint's say on the client, and the log entry for one
/// turned away.
/// </summary>
internal static class ClientAuthentication
{
    private const string LoggerCategory = "GenHTTP.Engine.Ioxide.Protocol.Drivers.ClientAuthentication";

    // Loads the certificate the handshake verified, and lets the endpoint's validator have its say on it. Null for a client
    // let in without one. A refusal throws an AuthenticationException, and a validator that fails throws what it threw.
    internal static PeerCertificate? Admit(SecureEndPoint? endPoint, byte[]? der)
    {
        var certificate = der != null && der.Length > 0 ? X509CertificateLoader.LoadCertificate(der) : null;

        try
        {
            var validator = endPoint?.SecurityConfiguration.CertificateValidator;

            if (validator != null && !Accepts(validator, certificate))
            {
                throw new AuthenticationException("The certificate validator rejected the peer.");
            }
        }
        catch
        {
            certificate?.Dispose();
            throw;
        }

        return certificate != null ? new PeerCertificate(certificate) : null;
    }

    // Logs a client whose handshake failed or whom the validator refused, as the Internal engine does. Not once the server
    // stops, which ends the handshakes still running.
    internal static void LogFailure(IServer server, Exception e, LogLevel level = LogLevel.Warning)
    {
        if (!server.Running || ConnectionExceptions.IsGracefulDisconnect(e))
        {
            return;
        }

        server.Logging.CreateLogger(LoggerCategory).Log(level, e, "Failed to authenticate client connection");
    }

    // Asks the endpoint's validator about the peer certificate the handshake ended up with.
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
}
