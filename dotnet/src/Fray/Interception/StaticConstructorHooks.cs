namespace Fray.Interception;

/// <summary>
/// Surrounds the static constructors of rewritten assemblies. The runtime holds
/// a lock Fray does not know while one is running: if Fray switched threads in
/// the middle, any other thread that needs the type would block for real, which
/// takes time to notice. A thread is therefore not interrupted inside a static
/// constructor unless it has to wait itself.
///
/// Mirrors the JVM implementation's <c>ClassConstructorInstrumenter</c>.
/// </summary>
public static class StaticConstructorHooks
{
    public static void Enter() => Count(1);

    public static void Leave() => Count(-1);

    private static void Count(int change)
    {
        if (FrayRuntime.CurrentThreadContext is { } thread)
        {
            thread.StaticConstructorDepth += change;
        }
    }
}
