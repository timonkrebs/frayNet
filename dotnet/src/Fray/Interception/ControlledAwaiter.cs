using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Replacements for the methods of the awaiters of tasks, used by the IL rewriter.
/// After an <c>await</c> the task has always completed, but
/// <c>GetAwaiter().GetResult()</c> also waits for it, like
/// <see cref="Task.Wait()"/> with another exception.
/// </summary>
[Replaces(
    typeof(TaskAwaiter), typeof(TaskAwaiter<>),
    typeof(ConfiguredTaskAwaitable.ConfiguredTaskAwaiter), typeof(ConfiguredTaskAwaitable<>.ConfiguredTaskAwaiter),
    typeof(ValueTaskAwaiter), typeof(ValueTaskAwaiter<>),
    typeof(ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter),
    typeof(ConfiguredValueTaskAwaitable<>.ConfiguredValueTaskAwaiter), typeof(YieldAwaitable.YieldAwaiter))]
public static class ControlledAwaiter
{
    public static void GetResult(ref TaskAwaiter awaiter)
    {
        WaitFor(ref awaiter);
        awaiter.GetResult();
    }

    public static TResult GetResult<TResult>(ref TaskAwaiter<TResult> awaiter)
    {
        WaitFor(ref awaiter);
        return awaiter.GetResult();
    }

    public static void GetResult(ref ConfiguredTaskAwaitable.ConfiguredTaskAwaiter awaiter)
    {
        WaitFor(ref awaiter);
        awaiter.GetResult();
    }

    public static TResult GetResult<TResult>(ref ConfiguredTaskAwaitable<TResult>.ConfiguredTaskAwaiter awaiter)
    {
        WaitFor(ref awaiter);
        return awaiter.GetResult();
    }

    public static void GetResult(ref ValueTaskAwaiter awaiter)
    {
        WaitFor(ref awaiter);
        awaiter.GetResult();
    }

    public static TResult GetResult<TResult>(ref ValueTaskAwaiter<TResult> awaiter)
    {
        WaitFor(ref awaiter);
        return awaiter.GetResult();
    }

    public static void GetResult(ref ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter)
    {
        WaitFor(ref awaiter);
        awaiter.GetResult();
    }

    public static TResult GetResult<TResult>(
        ref ConfiguredValueTaskAwaitable<TResult>.ConfiguredValueTaskAwaiter awaiter)
    {
        WaitFor(ref awaiter);
        return awaiter.GetResult();
    }

    /// <summary>
    /// Waits in the model. Afterwards the real GetResult returns at once, with
    /// the outcome of the task.
    /// </summary>
    private static void WaitFor<TAwaiter>(ref TAwaiter awaiter)
    {
        // An awaiter can claim that its task has not completed (see ConfigureAwaitOptions.ForceYielding).
        if (FrayRuntime.ControlledContext() is { } runContext && ControlledAsync.GetAwaited(ref awaiter) is Task task)
        {
            ControlledTask.JoinSilently(runContext, task);
        }
    }

    // -----------------------------------------------------------------
    // IsCompleted, which comes first in every await. This is no scheduling point: if others
    // complete the task only now, the await notices that later (see Resumption.After).
    // -----------------------------------------------------------------

    public static bool GetIsCompleted(ref TaskAwaiter awaiter)
    {
        using var call = RunContext.BeginCall();
        return awaiter.IsCompleted || (LooksAgain(ref awaiter) && awaiter.IsCompleted);
    }

    public static bool GetIsCompleted<TResult>(ref TaskAwaiter<TResult> awaiter)
    {
        using var call = RunContext.BeginCall();
        return awaiter.IsCompleted || (LooksAgain(ref awaiter) && awaiter.IsCompleted);
    }

    public static bool GetIsCompleted(ref ConfiguredTaskAwaitable.ConfiguredTaskAwaiter awaiter)
    {
        using var call = RunContext.BeginCall();
        return awaiter.IsCompleted || (LooksAgain(ref awaiter) && awaiter.IsCompleted);
    }

    public static bool GetIsCompleted<TResult>(ref ConfiguredTaskAwaitable<TResult>.ConfiguredTaskAwaiter awaiter)
    {
        using var call = RunContext.BeginCall();
        return awaiter.IsCompleted || (LooksAgain(ref awaiter) && awaiter.IsCompleted);
    }

    public static bool GetIsCompleted(ref ValueTaskAwaiter awaiter)
    {
        using var call = BeginLook(ref awaiter);
        return awaiter.IsCompleted || (LooksAgain(ref awaiter) && awaiter.IsCompleted);
    }

    public static bool GetIsCompleted<TResult>(ref ValueTaskAwaiter<TResult> awaiter)
    {
        using var call = BeginLook(ref awaiter);
        return awaiter.IsCompleted || (LooksAgain(ref awaiter) && awaiter.IsCompleted);
    }

    public static bool GetIsCompleted(ref ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter)
    {
        using var call = BeginLook(ref awaiter);
        return awaiter.IsCompleted || (LooksAgain(ref awaiter) && awaiter.IsCompleted);
    }

    public static bool GetIsCompleted<TResult>(
        ref ConfiguredValueTaskAwaitable<TResult>.ConfiguredValueTaskAwaiter awaiter)
    {
        using var call = BeginLook(ref awaiter);
        return awaiter.IsCompleted || (LooksAgain(ref awaiter) && awaiter.IsCompleted);
    }

    /// <summary>If there is no task behind a value task, its source runs code of the test or of a library.</summary>
    private static RunContext.Call BeginLook<TAwaiter>(ref TAwaiter awaiter) =>
        FrayRuntime.ControlledContext() != null && ControlledAsync.GetAwaited(ref awaiter) is Task ? RunContext.BeginCall() : default;

    /// <summary>
    /// Whether the thread has already looked at the same task in vain since its last step. Then it probably does so in a loop,
    /// and this is a scheduling point.
    /// </summary>
    private static bool LooksAgain<TAwaiter>(ref TAwaiter awaiter)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || ControlledAsync.GetAwaited(ref awaiter) is not { } awaited ||
            !FrayRuntime.CurrentThreadContext!.LooksInVainAgain(awaited))
        {
            return false;
        }
        runContext.BeforeObjectOperation(awaited, MemoryOpType.MemoryRead);
        runContext.Polled(awaited is Task { IsCompleted: true });
        return true;
    }

    // -----------------------------------------------------------------
    // OnCompleted and UnsafeOnCompleted, which only code without await calls,
    // such as an awaiter of the test that is based on another one
    // -----------------------------------------------------------------

    public static void OnCompleted(ref TaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: true))
        {
            awaiter.OnCompleted(continuation);
        }
    }

    public static void UnsafeOnCompleted(ref TaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: false))
        {
            awaiter.UnsafeOnCompleted(continuation);
        }
    }

    public static void OnCompleted<TResult>(ref TaskAwaiter<TResult> awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: true))
        {
            awaiter.OnCompleted(continuation);
        }
    }

    public static void UnsafeOnCompleted<TResult>(ref TaskAwaiter<TResult> awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: false))
        {
            awaiter.UnsafeOnCompleted(continuation);
        }
    }

    public static void OnCompleted(ref ConfiguredTaskAwaitable.ConfiguredTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: true))
        {
            awaiter.OnCompleted(continuation);
        }
    }

    public static void UnsafeOnCompleted(ref ConfiguredTaskAwaitable.ConfiguredTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: false))
        {
            awaiter.UnsafeOnCompleted(continuation);
        }
    }

    public static void OnCompleted<TResult>(ref ConfiguredTaskAwaitable<TResult>.ConfiguredTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: true))
        {
            awaiter.OnCompleted(continuation);
        }
    }

    public static void UnsafeOnCompleted<TResult>(ref ConfiguredTaskAwaitable<TResult>.ConfiguredTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: false))
        {
            awaiter.UnsafeOnCompleted(continuation);
        }
    }

    public static void OnCompleted(ref ValueTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: true))
        {
            awaiter.OnCompleted(continuation);
        }
    }

    public static void UnsafeOnCompleted(ref ValueTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: false))
        {
            awaiter.UnsafeOnCompleted(continuation);
        }
    }

    public static void OnCompleted<TResult>(ref ValueTaskAwaiter<TResult> awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: true))
        {
            awaiter.OnCompleted(continuation);
        }
    }

    public static void UnsafeOnCompleted<TResult>(ref ValueTaskAwaiter<TResult> awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: false))
        {
            awaiter.UnsafeOnCompleted(continuation);
        }
    }

    public static void OnCompleted(ref ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: true))
        {
            awaiter.OnCompleted(continuation);
        }
    }

    public static void UnsafeOnCompleted(ref ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: false))
        {
            awaiter.UnsafeOnCompleted(continuation);
        }
    }

    public static void OnCompleted<TResult>(ref ConfiguredValueTaskAwaitable<TResult>.ConfiguredValueTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: true))
        {
            awaiter.OnCompleted(continuation);
        }
    }

    public static void UnsafeOnCompleted<TResult>(ref ConfiguredValueTaskAwaitable<TResult>.ConfiguredValueTaskAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: false))
        {
            awaiter.UnsafeOnCompleted(continuation);
        }
    }

    public static void OnCompleted(ref YieldAwaitable.YieldAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: true))
        {
            awaiter.OnCompleted(continuation);
        }
    }

    public static void UnsafeOnCompleted(ref YieldAwaitable.YieldAwaiter awaiter, Action continuation)
    {
        if (!TryContinueAfter(ref awaiter, continuation, flowsLocals: false))
        {
            awaiter.UnsafeOnCompleted(continuation);
        }
    }

    private static bool TryContinueAfter<TAwaiter>(ref TAwaiter awaiter, Action continuation, bool flowsLocals)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || continuation == null)
        {
            return false;
        }
        ControlledAsync.ContinueAfter(runContext, ref awaiter, continuation, flowsLocals);
        return true;
    }
}
