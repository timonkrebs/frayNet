namespace Fray.Tests;

/// <summary>Runs rewritten code outside of Fray, where it has to behave the same.</summary>
internal static class WithoutFray
{
    public static void Run(Action target)
    {
        // Otherwise, whatever the target awaits continues on the threads of
        // xUnit, which may all be busy with other tests.
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            target();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }
}
