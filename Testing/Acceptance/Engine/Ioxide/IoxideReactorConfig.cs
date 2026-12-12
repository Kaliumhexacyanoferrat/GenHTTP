using System.Reflection;

using ioxide;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// The configuration a reactor was built with, for tuning whose effect no client can see. ioxide keeps it private, so it
/// is read from the field the reactor holds it in.
/// </summary>
public static class IoxideReactorConfig
{

    public static ServerConfig Of(Reactor reactor)
    {
        var field = typeof(Reactor).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.IsNotNull(field, "ioxide's Reactor no longer keeps its configuration in _config");

        return (ServerConfig)field.GetValue(reactor)!;
    }

}
