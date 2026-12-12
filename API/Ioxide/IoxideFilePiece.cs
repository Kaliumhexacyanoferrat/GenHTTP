namespace GenHTTP.Api.Ioxide;

/// <summary>
/// How much of a file to write to a response before each flush: a piece that fits the connection's write buffer,
/// with the status line and headers ahead of the first one.
/// </summary>
/// <remarks>
/// The engine registers one on every reactor, sized from its write buffer. Content that writes a file in pieces reads
/// it with <c>IoxideReactor.Current.GetService&lt;IoxideFilePiece&gt;()</c>, which throws where none is registered.
/// </remarks>
public sealed class IoxideFilePiece
{

    internal IoxideFilePiece(int size) => Size = size;

    /// <summary>The bytes of a file to write before each flush.</summary>
    public int Size { get; }

}
