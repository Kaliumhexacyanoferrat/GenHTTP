using System.Security.Cryptography.X509Certificates;

namespace GenHTTP.Engine.Ioxide.Protocol.Drivers;

/// <summary>
/// The certificate a client authenticated with, given to every request of its connection. The connection holds it, and so
/// does each request until its handler is done, which over HTTP/2 and HTTP/3 can be after the connection ended: the last
/// to let go disposes it.
/// </summary>
internal sealed class PeerCertificate(X509Certificate2 certificate) : IDisposable
{
    // The connection's, let go when it ends.
    private int _holds = 1;

    public X509Certificate2 Certificate => certificate;

    // A request's hold, let go by disposing what this returns.
    public PeerCertificate Hold()
    {
        Interlocked.Increment(ref _holds);

        return this;
    }

    // Lets go of one hold; a handler may finish on any thread.
    public void Dispose()
    {
        if (Interlocked.Decrement(ref _holds) == 0)
        {
            certificate.Dispose();
        }
    }
}
