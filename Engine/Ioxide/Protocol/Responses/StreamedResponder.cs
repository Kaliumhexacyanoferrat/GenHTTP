using System.Buffers;
using System.IO.Pipelines;
using GenHTTP.Api.Protocol;
using GenHTTP.Engine.Ioxide.Protocol.Requests;
using GenHTTP.Engine.Ioxide.Protocol.Sinks;

namespace GenHTTP.Engine.Ioxide.Protocol.Responses;

/// <summary>A built response head, on its way to whichever driver sends it.</summary>
internal readonly struct StreamedResponseData
{
    
    // Carries a built response head between the responder and whichever driver sends it.
    internal StreamedResponseData(int status, List<(ReadOnlyMemory<byte> Name, ReadOnlyMemory<byte> Value)> headers)
    {
        Status = status;
        Headers = headers;
    }

    internal int Status { get; }

    internal List<(ReadOnlyMemory<byte> Name, ReadOnlyMemory<byte> Value)> Headers { get; }
    
}

/// <summary>The response shaping HTTP/2 and HTTP/3 have in common.</summary>
internal static class StreamedResponder
{
    private static readonly ReadOnlyMemory<byte> ContentTypeName = "content-type"u8.ToArray();

    private static readonly ReadOnlyMemory<byte> ContentEncodingName = "content-encoding"u8.ToArray();

    private static readonly ReadOnlyMemory<byte> ContentLengthName = "content-length"u8.ToArray();

    private static readonly ReadOnlyMemory<byte> ServerName = "server"u8.ToArray();

    private static readonly ReadOnlyMemory<byte> ServerValue = "ioxide-genhttp"u8.ToArray();

    private static readonly ReadOnlyMemory<byte> DateName = "date"u8.ToArray();

    // The headers HTTP/2 and HTTP/3 treat as malformed, so they must not be forwarded (RFC 9113
    // 8.2.2, RFC 9114 4.2). Held as ByteStrings, which compare against a header name case-insensitively.
    private static readonly ByteString[] ConnectionSpecific =
    [
        new("connection"),
        new("keep-alive"),
        new("transfer-encoding"),
        new("upgrade"),
        new("proxy-connection"),
        new("server"),
        new("content-length"),
    ];

    // The response head as both protocols want it: connection-specific fields dropped, the date and
    // content fields filled in. Built into the exchange's own list and content-length buffer, so a
    // response with a known length allocates nothing here.
    internal static StreamedResponseData BuildHeaders(IResponse response, StreamedRequest exchange)
    {
        var headers = exchange.ResponseHeaders;

        var hasDate = false;

        for (var i = 0; i < response.Headers.Count; i++)
        {
            var header = response.Headers.GetMemoryEntry(i);

            if (!IsConnectionSpecific(header.Key))
            {
                headers.Add((LowercaseName(header.Key, exchange), header.Value));

                hasDate |= header.Key == KnownHeaders.Date;
            }
        }

        headers.Add((ServerName, ServerValue));

        // A handler's own date goes out instead, as it does over HTTP/1.1.
        if (!hasDate)
        {
            headers.Add((DateName, Http1DateHeader.GetFieldValue()));
        }

        if (response.Content is { } content)
        {
            if (content.Type is { } type)
            {
                headers.Add((ContentTypeName, type.Bytes));
            }

            if (content.Encoding is { } encoding)
            {
                headers.Add((ContentEncodingName, encoding));
            }

            if (content.Length is { } length)
            {
                headers.Add((ContentLengthName, exchange.Digits(length)));
            }
        }

        return new StreamedResponseData((int)response.Status, headers);
    }

    // Writes the content, or skips it for a HEAD while still disposing it.
    internal static async ValueTask WriteBodyAsync(IResponse response, IBufferWriter<byte> writer, Func<ValueTask<FlushResult>> flush, bool headRequest)
    {
        var content = response.Content;

        if (content is null)
        {
            return;
        }

        try
        {
            if (!headRequest)
            {
                await content.WriteAsync(new StreamedSink(writer, flush));
            }
        }
        finally
        {
            if (content is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    // A field name as the wire requires it. Names this engine adds itself are already lowercase
    // literals; a handler's are not, because HTTP field names are case-insensitive everywhere the
    // handler can see and canonical casing is the HTTP/1.1 convention. An uppercase letter is
    // malformed on both wires though (RFC 9113 8.2.1, RFC 9114 4.2), and a peer may drop the whole
    // response over it - which arrives as a clean 200 carrying nothing, since the status is parsed
    // before the offending field. Already-lowercase names are passed straight through.
    private static ReadOnlyMemory<byte> LowercaseName(ReadOnlyMemory<byte> name, StreamedRequest exchange)
    {
        var span = name.Span;

        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] is >= (byte)'A' and <= (byte)'Z')
            {
                return exchange.Lowercase(name);
            }
        }

        return name;
    }

    // Whether a header is one HTTP/2 and HTTP/3 treat as malformed (RFC 9113 8.2.2, RFC 9114 4.2).
    private static bool IsConnectionSpecific(ReadOnlyMemory<byte> name)
    {
        for (var i = 0; i < ConnectionSpecific.Length; i++)
        {
            if (ConnectionSpecific[i] == name)
            {
                return true;
            }
        }

        return false;
    }

}
