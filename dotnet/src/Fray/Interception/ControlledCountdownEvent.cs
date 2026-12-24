using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="CountdownEvent"/>, used by the IL
/// rewriter. The real object counts; only the threads that wait for it do so in
/// the model.
/// </summary>
[Replaces(typeof(CountdownEvent))]
public static class ControlledCountdownEvent
{
    public static void Wait(CountdownEvent countdown) => Wait(countdown, Timeout.Infinite, CancellationToken.None);

    public static void Wait(CountdownEvent countdown, CancellationToken cancellationToken) =>
        Wait(countdown, Timeout.Infinite, cancellationToken);

    public static bool Wait(CountdownEvent countdown, int millisecondsTimeout) =>
        Wait(countdown, millisecondsTimeout, CancellationToken.None);

    public static bool Wait(CountdownEvent countdown, TimeSpan timeout) =>
        Wait(countdown, timeout.ToMilliseconds(), CancellationToken.None);

    public static bool Wait(CountdownEvent countdown, TimeSpan timeout, CancellationToken cancellationToken) =>
        Wait(countdown, timeout.ToMilliseconds(), cancellationToken);

    public static bool Wait(CountdownEvent countdown, int millisecondsTimeout, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return countdown.Wait(millisecondsTimeout, cancellationToken);
        }
        var blockedUntil = runContext.DeadlineFor(millisecondsTimeout);
        runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryRead);
        // Throws if the event is disposed or the token canceled, even if the count is zero.
        countdown.Wait(0, cancellationToken);
        return runContext.WaitUntil(countdown, ResourceType.CountdownLatch, () => countdown.IsSet, blockedUntil,
            cancellationToken);
    }

    public static bool Signal(CountdownEvent countdown) => Update(countdown, countdown.Signal);

    public static bool Signal(CountdownEvent countdown, int signalCount) =>
        Update(countdown, () => countdown.Signal(signalCount));

    public static void AddCount(CountdownEvent countdown) => Update(countdown, countdown.AddCount);

    public static void AddCount(CountdownEvent countdown, int signalCount) =>
        Update(countdown, () => countdown.AddCount(signalCount));

    public static bool TryAddCount(CountdownEvent countdown) => Update(countdown, countdown.TryAddCount);

    public static bool TryAddCount(CountdownEvent countdown, int signalCount) =>
        Update(countdown, () => countdown.TryAddCount(signalCount));

    public static void Reset(CountdownEvent countdown) => Update(countdown, countdown.Reset);

    public static void Reset(CountdownEvent countdown, int count) => Update(countdown, () => countdown.Reset(count));

    private static void Update(CountdownEvent countdown, Action update) => Update(countdown, () =>
    {
        update();
        return true;
    });

    private static bool Update(CountdownEvent countdown, Func<bool> update)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return UncontrolledCode.Signal(update);
        }
        runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryWrite);
        var result = update();
        ControlledWaitHandle.UpdateEventOf(runContext, countdown, countdown.IsSet);
        if (countdown.IsSet)
        {
            runContext.Wake(countdown);
        }
        return result;
    }

    public static bool GetIsSet(CountdownEvent countdown) => GetCurrentCount(countdown) == 0;

    public static int GetCurrentCount(CountdownEvent countdown)
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryRead);
            // A loop may wait for any value.
            runContext.Polled(false);
        }
        return countdown.CurrentCount;
    }

    public static WaitHandle GetWaitHandle(CountdownEvent countdown)
    {
        var waitHandle = countdown.WaitHandle;
        ControlledWaitHandle.RegisterEventOf(countdown, waitHandle, () => countdown.IsSet);
        return waitHandle;
    }
}
