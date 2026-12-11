using System.Runtime.CompilerServices;

namespace GenHTTP.Engine.Ioxide.Protocol.Responses;

/// <summary>The Date header, held per reactor and rebuilt once a second: the HTTP/1.1 line, and its value for HTTP/2 and HTTP/3.</summary>
// Not Shared's Http1DateHeader, which formats into one static buffer - fine for a single
// connection loop, a race across reactor threads.
internal static class Http1DateHeader
{
    [ThreadStatic]
    private static byte[]? _buffer; // "Date: " (6) + RFC1123 (29) + CRLF (2)

    [ThreadStatic]
    private static long _second;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    // The Date header, formatted at most once a second per reactor.
    public static ReadOnlyMemory<byte> Get() => Get(DateTime.UtcNow);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    // The same at a given time, so a test can move the clock on.
    internal static ReadOnlyMemory<byte> Get(DateTime now)
    {
        var buffer = _buffer;

        if (buffer is null)
        {
            buffer = _buffer = new byte[6 + 29 + 2];
            _second = -1;
        }

        // Whole seconds: DateTime.Second repeats every minute, and a reactor idle for whole minutes would keep a stale date.
        var second = now.Ticks / TimeSpan.TicksPerSecond;

        if (second != _second)
        {
            _second = second;

            "Date: "u8.CopyTo(buffer);
            now.TryFormat(buffer.AsSpan(6), out _, "r");
            "\r\n"u8.CopyTo(buffer.AsSpan(35));
        }

        return buffer;
    }

    // The date alone, as an HTTP/2 or HTTP/3 field value, out of the same buffer.
    public static ReadOnlyMemory<byte> GetFieldValue() => Get().Slice(6, 29);
}
