namespace GenHTTP.Modules.IO.Ranges;

/// <summary>
/// A stream that can be configured to just write a specified
/// portion of the incoming data into the underlying stream.
/// </summary>
public sealed class RangedStream : Stream
{

    #region Initialization

    /// <summary>
    /// Creates a ranged stream that writes the specified portion of
    /// data to the given target stream.
    /// </summary>
    /// <param name="target">The stream to write to</param>
    /// <param name="start">The zero based index of the starting position</param>
    /// <param name="end">The zero based index of the inclusive end position</param>
    public RangedStream(Stream target, ulong start, ulong end)
    {
        Target = target;

        Start = (long)start;
        End = (long)end;
    }

    #endregion

    #region Get-/Setters

    private Stream Target { get; }

    private long Start { get; }

    private long End { get; }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => End - Start;

    public override long Position { get; set; }

    #endregion

    #region Functionality

    public override void Flush() => Target.Flush();

    // The default would run Flush on the thread pool, and an engine whose Flush does nothing would stage the whole range.
    public override Task FlushAsync(CancellationToken cancellationToken) => Target.FlushAsync(cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (Position > End || (Position + count) <= Start)
        {
            Position += count;
            return;
        }

        var writeStart = Math.Max(Position, Start);
        var writeEnd = Math.Min(Position + count - 1, End);

        var actualOffset = offset + (writeStart - Position);
        var actualCount = writeEnd - writeStart + 1;

        Target.Write(buffer, (int)actualOffset, (int)actualCount);

        Position += count;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    #endregion

}
