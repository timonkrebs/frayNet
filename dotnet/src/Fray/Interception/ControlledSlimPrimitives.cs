using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the synchronous surface of <see cref="SemaphoreSlim"/>,
/// used by the IL rewriter. The model state is created from the instance's
/// real count on first controlled contact. <c>WaitAsync</c> is not redirected:
/// awaiting its task fails fast like any uncontrolled task.
/// </summary>
[Replaces(typeof(SemaphoreSlim))]
public static class ControlledSemaphoreSlim
{
    private sealed class Model
    {
        public int Count;

        public bool TryTake()
        {
            if (Count == 0)
            {
                return false;
            }
            Count--;
            return true;
        }
    }

    private static Model GetModel(RunContext runContext, SemaphoreSlim semaphore) =>
        runContext.StateOf(semaphore, () => new Model { Count = semaphore.CurrentCount });

    public static void Wait(SemaphoreSlim semaphore) => Wait(semaphore, Timeout.Infinite);

    public static bool Wait(SemaphoreSlim semaphore, int millisecondsTimeout)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return semaphore.Wait(millisecondsTimeout);
        }
        var blockedUntil = runContext.DeadlineFor(millisecondsTimeout);
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryWrite);
        return runContext.WaitUntil(semaphore, ResourceType.Semaphore, GetModel(runContext, semaphore).TryTake,
            blockedUntil);
    }

    public static int Release(SemaphoreSlim semaphore) => Release(semaphore, 1);

    public static int Release(SemaphoreSlim semaphore, int releaseCount)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return UncontrolledCode.Signal(() => semaphore.Release(releaseCount));
        }
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryWrite);
        var model = GetModel(runContext, semaphore);
        var previousCount = model.Count;
        model.Count += releaseCount;
        runContext.Wake(semaphore);
        return previousCount;
    }

    public static int GetCurrentCount(SemaphoreSlim semaphore)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return semaphore.CurrentCount;
        }
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryRead);
        var count = GetModel(runContext, semaphore).Count;
        runContext.Polled(count > 0);
        return count;
    }
}

/// <summary>
/// Replacements for <see cref="ManualResetEventSlim"/>, used by the IL
/// rewriter. The model state is created from the instance's real
/// <c>IsSet</c> on first controlled contact.
/// </summary>
[Replaces(typeof(ManualResetEventSlim))]
public static class ControlledManualResetEventSlim
{
    private sealed class Model
    {
        public bool IsSet;
    }

    private static Model GetModel(RunContext runContext, ManualResetEventSlim resetEvent) =>
        runContext.StateOf(resetEvent, () => new Model { IsSet = resetEvent.IsSet });

    public static void Wait(ManualResetEventSlim resetEvent) =>
        Wait(resetEvent, Timeout.Infinite, CancellationToken.None);

    public static void Wait(ManualResetEventSlim resetEvent, CancellationToken cancellationToken) =>
        Wait(resetEvent, Timeout.Infinite, cancellationToken);

    public static bool Wait(ManualResetEventSlim resetEvent, int millisecondsTimeout) =>
        Wait(resetEvent, millisecondsTimeout, CancellationToken.None);

    public static bool Wait(ManualResetEventSlim resetEvent, TimeSpan timeout) =>
        Wait(resetEvent, timeout.ToMilliseconds(), CancellationToken.None);

    public static bool Wait(ManualResetEventSlim resetEvent, TimeSpan timeout, CancellationToken cancellationToken) =>
        Wait(resetEvent, timeout.ToMilliseconds(), cancellationToken);

    public static bool Wait(ManualResetEventSlim resetEvent, int millisecondsTimeout,
        CancellationToken cancellationToken)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return resetEvent.Wait(millisecondsTimeout, cancellationToken);
        }
        runContext.BeforeObjectOperation(resetEvent, MemoryOpType.MemoryRead);
        // Throws if the event is disposed or the token canceled, even if the event is set.
        resetEvent.Wait(0, cancellationToken);
        var model = GetModel(runContext, resetEvent);
        return runContext.WaitUntil(resetEvent, ResourceType.Event, () => model.IsSet,
            runContext.DeadlineFor(millisecondsTimeout), cancellationToken);
    }

    public static void Set(ManualResetEventSlim resetEvent)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            resetEvent.Set();
            return;
        }
        runContext.BeforeObjectOperation(resetEvent, MemoryOpType.MemoryWrite);
        GetModel(runContext, resetEvent).IsSet = true;
        runContext.Wake(resetEvent);
    }

    public static void Reset(ManualResetEventSlim resetEvent)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            resetEvent.Reset();
            return;
        }
        runContext.BeforeObjectOperation(resetEvent, MemoryOpType.MemoryWrite);
        // Throws if the event is disposed.
        resetEvent.Wait(0);
        GetModel(runContext, resetEvent).IsSet = false;
    }

    public static bool GetIsSet(ManualResetEventSlim resetEvent)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return resetEvent.IsSet;
        }
        runContext.BeforeObjectOperation(resetEvent, MemoryOpType.MemoryRead);
        return runContext.Polled(GetModel(runContext, resetEvent).IsSet);
    }
}
