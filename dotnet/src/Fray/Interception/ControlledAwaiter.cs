using System.Runtime.CompilerServices;
using Fray.Core;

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
        if (!awaiter.IsCompleted)
        {
            WaitFor(ref awaiter);
        }
        awaiter.GetResult();
    }

    public static TResult GetResult<TResult>(ref TaskAwaiter<TResult> awaiter)
    {
        if (!awaiter.IsCompleted)
        {
            WaitFor(ref awaiter);
        }
        return awaiter.GetResult();
    }

    public static void GetResult(ref ConfiguredTaskAwaitable.ConfiguredTaskAwaiter awaiter)
    {
        if (!awaiter.IsCompleted)
        {
            WaitFor(ref awaiter);
        }
        awaiter.GetResult();
    }

    public static TResult GetResult<TResult>(ref ConfiguredTaskAwaitable<TResult>.ConfiguredTaskAwaiter awaiter)
    {
        if (!awaiter.IsCompleted)
        {
            WaitFor(ref awaiter);
        }
        return awaiter.GetResult();
    }

    public static void GetResult(ref ValueTaskAwaiter awaiter)
    {
        if (!awaiter.IsCompleted)
        {
            WaitFor(ref awaiter);
        }
        awaiter.GetResult();
    }

    public static TResult GetResult<TResult>(ref ValueTaskAwaiter<TResult> awaiter)
    {
        if (!awaiter.IsCompleted)
        {
            WaitFor(ref awaiter);
        }
        return awaiter.GetResult();
    }

    public static void GetResult(ref ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter)
    {
        if (!awaiter.IsCompleted)
        {
            WaitFor(ref awaiter);
        }
        awaiter.GetResult();
    }

    public static TResult GetResult<TResult>(
        ref ConfiguredValueTaskAwaitable<TResult>.ConfiguredValueTaskAwaiter awaiter)
    {
        if (!awaiter.IsCompleted)
        {
            WaitFor(ref awaiter);
        }
        return awaiter.GetResult();
    }

    /// <summary>
    /// Waits in the model. Afterwards the real GetResult returns at once, with
    /// the outcome of the task.
    /// </summary>
    private static void WaitFor<TAwaiter>(ref TAwaiter awaiter)
    {
        // With ConfigureAwaitOptions.ForceYielding an awaiter always claims
        // that its task has not completed.
        if (FrayRuntime.ControlledContext() is { } runContext &&
            ControlledAsync.GetAwaitedTask(ref awaiter) is { IsCompleted: false } task)
        {
            ControlledTask.JoinSilently(runContext, task);
        }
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
