using System.Threading.Tasks.Sources;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the methods of <see cref="ManualResetValueTaskSourceCore{TResult}"/> that
/// decide where a continuation runs, used by the IL rewriter. If that would be the thread
/// pool, it is a thread under Fray's control here.
/// </summary>
[Replaces(typeof(ManualResetValueTaskSourceCore<>))]
public static class ControlledManualResetValueTaskSourceCore
{
    // -----------------------------------------------------------------
    // The operation completes
    // -----------------------------------------------------------------

    /// <summary>Whether the operation that this thread is completing wants another thread for its continuation.</summary>
    [ThreadStatic]
    private static bool _needsOtherThread;

    public static void SetResult<TResult>(ref ManualResetValueTaskSourceCore<TResult> core, TResult result)
    {
        var outer = LeavePool(ref core);
        try
        {
            core.SetResult(result);
        }
        finally
        {
            BackToPool(ref core, outer);
        }
    }

    public static void SetException<TResult>(ref ManualResetValueTaskSourceCore<TResult> core, Exception error)
    {
        var outer = LeavePool(ref core);
        try
        {
            core.SetException(error);
        }
        finally
        {
            BackToPool(ref core, outer);
        }
    }

    /// <summary>Makes .NET call the continuation on this thread, so that a <see cref="Resumption"/> can go elsewhere.</summary>
    /// <returns>
    /// What another operation wants whose completion this one is part of: the context of the
    /// code that waits for it may run that code right away.
    /// </returns>
    private static bool LeavePool<TResult>(ref ManualResetValueTaskSourceCore<TResult> core)
    {
        var outer = _needsOtherThread;
        _needsOtherThread = core.RunContinuationsAsynchronously && FrayRuntime.ControlledContext() != null;
        core.RunContinuationsAsynchronously &= !_needsOtherThread;
        return outer;
    }

    private static void BackToPool<TResult>(ref ManualResetValueTaskSourceCore<TResult> core, bool outer)
    {
        core.RunContinuationsAsynchronously |= _needsOtherThread;
        _needsOtherThread = outer;
    }

    // -----------------------------------------------------------------
    // Somebody waits for the operation
    // -----------------------------------------------------------------

    /// <summary>
    /// The only way to tell .NET not to use the thread pool if the operation has already completed: it calls
    /// the continuation at once instead.
    /// </summary>
    private sealed class SameThread : SynchronizationContext
    {
        public static readonly SameThread Instance = new();

        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    public static void OnCompleted<TResult>(ref ManualResetValueTaskSourceCore<TResult> core,
        Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || continuation == null)
        {
            core.OnCompleted(continuation!, state, token, flags);
            return;
        }
        using var call = RunContext.BeginCall();
        var resumption = Resumption.Of(runContext, continuation, state, flags, source: null);
        if (core.GetStatus(token) == ValueTaskSourceStatus.Pending)
        {
            runContext.ForeignTasks.AddOwn(resumption);
            // Whoever completes the operation calls this.
            core.OnCompleted(_ => resumption.GoOn(!_needsOtherThread), state, token, ValueTaskSourceOnCompletedFlags.None);
            return;
        }
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(SameThread.Instance);
        try
        {
            core.OnCompleted(_ =>
            {
                SynchronizationContext.SetSynchronizationContext(context);
                resumption.GoOn(mayRunAtOnce: false);
            }, state, token, ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }
}
