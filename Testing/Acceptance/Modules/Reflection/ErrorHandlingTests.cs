using System.Net;
using System.Net.Sockets;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;
using GenHTTP.Modules.Conversion;
using GenHTTP.Modules.Functional;
using GenHTTP.Modules.Reflection;

namespace GenHTTP.Testing.Acceptance.Modules.Reflection;

[TestClass]
public class ErrorHandlingTests
{

    [TestMethod]
    [MultiEngineFrameworkTest]
    public async Task TestSerializationNotPossible(ServerEngine engine, ExecutionMode mode)
    {
        var serialization = Serialization.Empty()
                                         .Default(ContentType.AudioMp4);

        var api = Inline.Create()
                        .Get(() => new HashSet<int>())
                        .Serializers(serialization)
                        .ExecutionMode(mode);

        await using var host = await TestHost.RunAsync(api, engine: engine);

        using var response = await host.GetResponseAsync();

        await response.AssertStatusAsync(HttpStatusCode.UnsupportedMediaType);
    }

    [TestMethod]
    [MultiEngineFrameworkTest]
    public async Task TestMissingBodyReturnsBadRequest(ServerEngine engine, ExecutionMode mode)
    {
        var api = Inline.Create()
                        .Post("/merge", (MergeRequest body) => "ok")
                        .ExecutionMode(mode);

        await using var host = await TestHost.RunAsync(api, engine: engine);

        using var client = new TcpClient("127.0.0.1", host.Port)
        {
            ReceiveTimeout = Constants.ClientTimeout
        };

        var stream = client.GetStream();

        await stream.WriteAsync("POST /merge HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"u8.ToArray());

        using var reader = new StreamReader(stream, leaveOpen: true);

        var response = await reader.ReadToEndAsync();

        Assert.StartsWith("HTTP/1.1 400", response, response);
    }

    public sealed record MergeRequest(bool? Deploy = null);

}
