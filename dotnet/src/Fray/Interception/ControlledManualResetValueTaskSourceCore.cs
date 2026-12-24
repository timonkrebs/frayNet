using System.Threading.Tasks.Sources;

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

    /// <summary>Makes .NET call the continuation on this thread, so that <see cref="Continuation"/> can go elsewhere.</summary>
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

    private sealed class Continuation
    {
        private readonly Action<object?> _action;
        private readonly bool _flowsLocals;

        public Continuation(Action<object?> action, bool flowsLocals)
        {
            _action = action;
            _flowsLocals = flowsLocals;
        }

        public void Run(object? state)
        {
            if (!_needsOtherThread)
            {
                _action(state);
            }
            else if (_flowsLocals)
            {
                ControlledThreadPool.QueueUserWorkItem(_ => _action(state));
            }
            else
            {
                ControlledThreadPool.UnsafeQueueUserWorkItem(_ => _action(state), null);
            }
        }
    }

    // -----------------------------------------------------------------
    // Somebody waits for the operation
    // -----------------------------------------------------------------

    /// <summary>The only way to tell .NET not to use the thread pool if the operation has already completed.</summary>
    private sealed class Context : SynchronizationContext
    {
        private readonly Action<SendOrPostCallback, object?> _post;

        public Context(Action<SendOrPostCallback, object?> post) => _post = post;

        public override void Post(SendOrPostCallback d, object? state) => _post(d, state);
    }

    private static readonly Context SameThread = new((callback, state) => callback(state));

    private static readonly Context OtherThread = new((callback, state) =>
        ControlledThreadPool.UnsafeQueueUserWorkItem(_ => callback(state), null));

    private static readonly Context OtherThreadWithSameLocals = new((callback, state) =>
        ControlledThreadPool.QueueUserWorkItem(_ => callback(state)));

    public static void OnCompleted<TResult>(ref ManualResetValueTaskSourceCore<TResult> core,
        Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        if (FrayRuntime.ControlledContext() == null || continuation == null ||
            (flags.HasFlag(ValueTaskSourceOnCompletedFlags.UseSchedulingContext) && ControlledAsync.HasContext))
        {
            core.OnCompleted(continuation!, state, token, flags);
            return;
        }
        var flowsLocals = flags.HasFlag(ValueTaskSourceOnCompletedFlags.FlowExecutionContext);
        var onlyWakes = ValueTaskSources.OnlyWakes(state);
        if (core.GetStatus(token) == ValueTaskSourceStatus.Pending)
        {
            // Whoever completes the operation runs the continuation as well, or starts a thread for it.
            core.OnCompleted(onlyWakes ? continuation : new Continuation(continuation, flowsLocals).Run, state, token,
                flags);
            return;
        }
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(
            onlyWakes ? SameThread : flowsLocals ? OtherThreadWithSameLocals : OtherThread);
        try
        {
            core.OnCompleted(continuation, state, token, flags | ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }
}
