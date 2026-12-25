namespace Fray.Interception;

/// <summary>
/// Surrounds the methods of rewritten assemblies that override <see cref="SynchronizationContext.Wait"/>. .NET calls
/// them wherever a thread has to wait for real, mostly in the middle of what Fray does: another thread has got its turn
/// by then. So nothing in there is a step of the test.
/// </summary>
public static class WaitHooks
{
    public static void Enter() => FrayRuntime.EnterEngine();

    public static void Leave() => default(FrayRuntime.EngineScope).Dispose();
}
