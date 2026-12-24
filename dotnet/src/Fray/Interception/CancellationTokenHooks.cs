namespace Fray.Interception;

/// <summary>
/// Called from rewritten code whenever it gets a token from somewhere else: as a parameter, or because
/// a method has returned it. Fray has to know at once whether it will be canceled after some time (see
/// <see cref="ForeignTimeouts"/>).
/// </summary>
public static class CancellationTokenHooks
{
    public static CancellationToken OnToken(CancellationToken token)
    {
        FrayRuntime.ControlledContext()?.ForeignTimeouts.LookAt(token);
        return token;
    }

    public static CancellationTokenSource? OnSource(CancellationTokenSource? source)
    {
        if (source != null)
        {
            FrayRuntime.ControlledContext()?.ForeignTimeouts.LookAt(source);
        }
        return source;
    }
}
