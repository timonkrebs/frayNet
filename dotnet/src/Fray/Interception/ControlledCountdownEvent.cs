using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="CountdownEvent"/>, used by the IL
/// rewriter. The real object counts; only the threads that wait for it do so in
/// the model. They wait for an event that .NET sets and resets in a step of its
/// own. No other thread should use the countdown during a reset; one that does
/// can make threads wait although the count is zero, or the other way round.
/// </summary>
[Replaces(typeof(CountdownEvent))]
public static class ControlledCountdownEvent
{
    /// <summary>What differs from the real object, which always changes as a whole.</summary>
    private sealed class Model
    {
        /// <summary>Whether the event is set. Null: if the count is zero.</summary>
        public bool? IsSet;

        /// <summary>Null: that of the real object.</summary>
        public int? InitialCount;
    }

    private static Model ModelOf(RunContext runContext, CountdownEvent countdown) =>
        runContext.StateOf(countdown, () => new Model());

    private static bool IsEventSet(RunContext runContext, CountdownEvent countdown) =>
        ModelOf(runContext, countdown).IsSet ?? countdown.IsSet;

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
        using var call = RunContext.BeginCall();
        using var limit = runContext.LimitWait(millisecondsTimeout);
        runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryRead);
        // Throws if the event is disposed or the token canceled, even if the count is zero.
        countdown.Wait(0, cancellationToken);
        return runContext.WaitUntil(countdown, ResourceType.CountdownLatch, () => IsEventSet(runContext, countdown),
            limit.Deadline, cancellationToken);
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

    public static void Reset(CountdownEvent countdown) => Reset(countdown, GetInitialCount(countdown));

    public static void Reset(CountdownEvent countdown, int count)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            Update(countdown, () => countdown.Reset(count));
            return;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryWrite);
        var model = ModelOf(runContext, countdown);
        var initialCount = model.InitialCount ?? countdown.InitialCount;
        var isSet = IsEventSet(runContext, countdown);
        countdown.Reset(count);
        (model.InitialCount, model.IsSet) = (initialCount, isSet);

        runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryWrite);
        model.InitialCount = count == countdown.InitialCount ? null : count;

        runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryWrite);
        if (count > 0)
        {
            // Throws if somebody has disposed the event by now.
            countdown.Wait(0);
        }
        SetEvent(runContext, countdown, count == 0);
    }

    private static void SetEvent(RunContext runContext, CountdownEvent countdown, bool isSet)
    {
        ModelOf(runContext, countdown).IsSet = isSet == countdown.IsSet ? null : isSet;
        ControlledWaitHandle.UpdateEventOf(runContext, countdown, isSet);
        if (isSet)
        {
            runContext.Wake(countdown);
        }
    }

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
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryWrite);
        var (hadEnded, isSet) = (countdown.IsSet, IsEventSet(runContext, countdown));
        var result = update();
        if (countdown.IsSet && !hadEnded)
        {
            // This was the last signal.
            ModelOf(runContext, countdown).IsSet = isSet;
            runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryWrite);
            SetEvent(runContext, countdown, isSet: true);
        }
        return result;
    }

    public static bool GetIsSet(CountdownEvent countdown) => GetCurrentCount(countdown) == 0;

    public static int GetCurrentCount(CountdownEvent countdown)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return countdown.CurrentCount;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryRead);
        // A loop may wait for any value.
        runContext.Polled(false);
        return countdown.CurrentCount;
    }

    public static int GetInitialCount(CountdownEvent countdown)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return countdown.InitialCount;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(countdown, MemoryOpType.MemoryRead);
        runContext.Polled(false);
        return ModelOf(runContext, countdown).InitialCount ?? countdown.InitialCount;
    }

    public static WaitHandle GetWaitHandle(CountdownEvent countdown)
    {
        var waitHandle = countdown.WaitHandle;
        ControlledWaitHandle.RegisterEventOf(countdown, waitHandle, runContext => IsEventSet(runContext, countdown));
        return waitHandle;
    }
}
