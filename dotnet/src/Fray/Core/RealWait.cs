using Fray.Interception;

namespace Fray.Core;

/// <summary>
/// For Fray itself, if it lets a thread of the test really wait. Whoever interrupts the thread meanwhile means the code of
/// the test, not this.
/// </summary>
internal static class RealWait
{
    /// <param name="wait">Is called once more after an interrupt.</param>
    public static TResult Uninterrupted<TResult>(Func<TResult> wait)
    {
        while (true)
        {
            try
            {
                return wait();
            }
            catch (ThreadInterruptedException)
            {
                OnInterrupt();
            }
        }
    }

    /// <inheritdoc cref="Uninterrupted{TResult}"/>
    public static void Uninterrupted(Action wait) => Uninterrupted(() =>
    {
        wait();
        return true;
    });

    /// <summary>Has to be called after an interrupt that did not come from the test, as far as the code of the test can tell.</summary>
    public static void OnInterrupt()
    {
        if (FrayRuntime.CurrentThreadContext?.Presence.TryKeepInterrupt() != true)
        {
            // After the time limit of a test, its own code does this as well.
            UncontrolledCode.Current?.OnForeignInterrupt();
        }
    }
}
