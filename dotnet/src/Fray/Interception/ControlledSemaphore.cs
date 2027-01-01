using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="Semaphore"/>, used by the IL
/// rewriter. Semaphores with a name are not supported.
/// </summary>
[Replaces(typeof(Semaphore))]
public static class ControlledSemaphore
{
    public static Semaphore Create(int initialCount, int maximumCount)
    {
        var semaphore = new Semaphore(initialCount, maximumCount);
        return ControlledWaitHandle.Register(semaphore,
            _ => new SemaphoreHandleContext(semaphore, GetCount(semaphore), maximumCount));
    }

    public static int Release(Semaphore semaphore) => Release(semaphore, 1);

    public static int Release(Semaphore semaphore, int releaseCount)
    {
        using var call = RunContext.BeginCall();
        if (releaseCount < 1 || ControlledWaitHandle.Use(semaphore) is not [SemaphoreHandleContext model])
        {
            return UncontrolledCode.Signal(() => semaphore.Release(releaseCount));
        }
        return model.Release(releaseCount) ?? throw new SemaphoreFullException();
    }

    private static int GetCount(Semaphore semaphore) => semaphore.WaitOne(0) ? semaphore.Release() + 1 : 0;
}
