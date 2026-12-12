using System.Text;

using GenHTTP.Engine.Ioxide.Protocol.Responses;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// The date a reactor keeps for a second at a time, for all three protocols. Driven with a clock of
/// its own, since the case that matters, a reactor that answers nothing for a whole minute, would
/// take a minute over a socket.
/// </summary>
[TestClass]
public sealed class Http1DateHeaderTests
{

    [TestMethod]
    public void TestDateMovesOnAfterAnIdleMinute()
    {
        // The next request lands on the same second past the minute as the one before.
        var last = new DateTime(2026, 12, 1, 12, 0, 30, DateTimeKind.Utc);
        var next = last.AddMinutes(1);

        Assert.AreEqual($"Date: {last:r}\r\n", Encoding.ASCII.GetString(Http1DateHeader.Get(last).Span));
        Assert.AreEqual($"Date: {next:r}\r\n", Encoding.ASCII.GetString(Http1DateHeader.Get(next).Span));
    }

}
