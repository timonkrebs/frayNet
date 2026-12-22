using System.Runtime.CompilerServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for <c>GetResult()</c> of the awaiters of tasks, used by the IL
/// rewriter. After an <c>await</c> the task has always completed, but
/// <c>GetAwaiter().GetResult()</c> also waits for it, like
/// <see cref="Task.Wait()"/> with another exception.
/// </summary>
[Replaces(
    typeof(TaskAwaiter), typeof(TaskAwaiter<>),
    typeof(ConfiguredTaskAwaitable.ConfiguredTaskAwaiter), typeof(ConfiguredTaskAwaitable<>.ConfiguredTaskAwaiter),
    typeof(ValueTaskAwaiter), typeof(ValueTaskAwaiter<>),
    typeof(ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter),
    typeof(ConfiguredValueTaskAwaitable<>.ConfiguredValueTaskAwaiter))]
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
}
