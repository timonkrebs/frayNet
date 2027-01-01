using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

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
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(resetEvent, MemoryOpType.MemoryRead);
        // Throws if the event is disposed or the token canceled, even if the event is set.
        resetEvent.Wait(0, cancellationToken);
        var model = GetModel(runContext, resetEvent);
        using var limit = runContext.LimitWait(millisecondsTimeout);
        return runContext.WaitUntil(resetEvent, ResourceType.Event, () => model.IsSet, limit.Deadline,
            cancellationToken);
    }

    public static void Set(ManualResetEventSlim resetEvent)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            resetEvent.Set();
            return;
        }
        using var call = RunContext.BeginCall();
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
        using var call = RunContext.BeginCall();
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
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(resetEvent, MemoryOpType.MemoryRead);
        // A loop may wait for either answer.
        runContext.Polled(false);
        return GetModel(runContext, resetEvent).IsSet;
    }
}
