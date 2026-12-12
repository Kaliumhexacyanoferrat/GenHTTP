namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// What the process writes to stderr while an action runs, where ioxide reports a connection handler's fault.
/// </summary>
public static class IoxideStandardError
{

    public static async Task<string> CaptureAsync(Func<Task> action)
    {
        var stderr = new StringWriter();
        var original = Console.Error;

        Console.SetError(stderr);

        try
        {
            await action();
        }
        finally
        {
            Console.SetError(original);
        }

        return stderr.ToString();
    }

}
