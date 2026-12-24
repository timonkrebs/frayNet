using System.Runtime.CompilerServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for <c>async ValueTask</c> machinery
/// (<see cref="AsyncValueTaskMethodBuilder"/>) and <see cref="ValueTask{TResult}"/>
/// observation, used by the IL rewriter.
///
/// Under control, the builder is forced onto its Task-backed slow path by
/// materializing <c>builder.Task</c> through the ref (the value-task builder
/// wraps an <see cref="AsyncTaskMethodBuilder"/> internally), after which the
/// method participates in exactly the same promise machinery as
/// <c>async Task</c> methods. Outside a Fray run the allocation-free fast
/// path is untouched.
/// </summary>
[Replaces(typeof(AsyncValueTaskMethodBuilder), typeof(AsyncValueTaskMethodBuilder<>), typeof(ValueTask), typeof(ValueTask<>))]
public static class ControlledValueTask
{
    // -----------------------------------------------------------------
    // AsyncValueTaskMethodBuilder (async ValueTask methods)
    // -----------------------------------------------------------------

    public static ValueTask GetTask(ref AsyncValueTaskMethodBuilder builder)
    {
        if (FrayRuntime.ControlledContext() == null)
        {
            return builder.Task;
        }
        var valueTask = builder.Task; // Forces the Task-backed path in place.
        if (ControlledAsync.GetValueTaskBacking(valueTask) is Task task)
        {
            ControlledTask.Track(task);
        }
        return valueTask;
    }

    public static void SetResult(ref AsyncValueTaskMethodBuilder builder)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.BeforeCompletion(BackingTask(builder.Task));
        }
        builder.SetResult();
    }

    public static void SetException(ref AsyncValueTaskMethodBuilder builder, Exception exception)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.BeforeCompletion(BackingTask(builder.Task));
        }
        builder.SetException(exception);
    }

    public static void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncValueTaskMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        // Materialize the backing task in place BEFORE the state machine is
        // copied, so every copy's builder shares it.
        ControlledTask.Track(BackingTask(builder.Task));
        ControlledAsync.Suspend(runContext, ref awaiter, stateMachine);
    }

    public static void AwaitOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncValueTaskMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.AwaitOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        ControlledTask.Track(BackingTask(builder.Task));
        ControlledAsync.Suspend(runContext, ref awaiter, stateMachine);
    }

    private static Task BackingTask(ValueTask valueTask) =>
        ControlledAsync.GetValueTaskBacking(valueTask) as Task
        ?? throw new FrayInternalException("Controlled async ValueTask builder is not Task-backed.");

    // -----------------------------------------------------------------
    // AsyncValueTaskMethodBuilder<TResult> (async ValueTask<TResult> methods)
    // -----------------------------------------------------------------

    public static ValueTask<TResult> GetTask<TResult>(ref AsyncValueTaskMethodBuilder<TResult> builder)
    {
        if (FrayRuntime.ControlledContext() == null)
        {
            return builder.Task;
        }
        var valueTask = builder.Task;
        if (ControlledAsync.GetValueTaskBacking(valueTask) is Task task)
        {
            ControlledTask.Track(task);
        }
        return valueTask;
    }

    public static void SetResult<TResult>(ref AsyncValueTaskMethodBuilder<TResult> builder, TResult result)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.BeforeCompletion(BackingTask(builder.Task));
        }
        builder.SetResult(result);
    }

    public static void SetException<TResult>(ref AsyncValueTaskMethodBuilder<TResult> builder, Exception exception)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.BeforeCompletion(BackingTask(builder.Task));
        }
        builder.SetException(exception);
    }

    public static void AwaitUnsafeOnCompleted<TResult, TAwaiter, TStateMachine>(
        ref AsyncValueTaskMethodBuilder<TResult> builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        ControlledTask.Track(BackingTask<TResult>(builder.Task));
        ControlledAsync.Suspend(runContext, ref awaiter, stateMachine);
    }

    public static void AwaitOnCompleted<TResult, TAwaiter, TStateMachine>(
        ref AsyncValueTaskMethodBuilder<TResult> builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.AwaitOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        ControlledTask.Track(BackingTask<TResult>(builder.Task));
        ControlledAsync.Suspend(runContext, ref awaiter, stateMachine);
    }

    private static Task BackingTask<TResult>(ValueTask<TResult> valueTask) =>
        ControlledAsync.GetValueTaskBacking(valueTask) as Task
        ?? throw new FrayInternalException("Controlled async ValueTask builder is not Task-backed.");

    // -----------------------------------------------------------------
    // ValueTask, ValueTask<TResult>
    // -----------------------------------------------------------------

    public static TResult GetResult<TResult>(ref ValueTask<TResult> valueTask)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null || valueTask.IsCompleted)
        {
            return valueTask.Result;
        }
        switch (ControlledAsync.GetValueTaskBacking(valueTask))
        {
            case Task task:
                // Silent join: the real Result then surfaces the original
                // exception (ValueTask semantics, no AggregateException).
                ControlledTask.JoinSilently(runContext, task);
                return valueTask.Result;
            case { } source when !ValueTaskSources.IsControlled(source):
                throw ValueTaskSources.NotControlled(source);
            default:
                return valueTask.Result; // Usually throws.
        }
    }

    // The tasks that .NET creates for others complete on a thread under Fray's control.

    public static Task AsTask(ref ValueTask valueTask)
    {
        var isControlled = IsPending(valueTask);
        var task = valueTask.AsTask();
        return isControlled ? ControlledTask.Track(task) : task;
    }

    public static Task<TResult> AsTask<TResult>(ref ValueTask<TResult> valueTask)
    {
        var isControlled = IsPending(valueTask);
        var task = valueTask.AsTask();
        return isControlled ? ControlledTask.Track(task) : task;
    }

    public static ValueTask Preserve(ref ValueTask valueTask) =>
        IsPending(valueTask) ? new ValueTask(AsTask(ref valueTask)) : valueTask.Preserve();

    public static ValueTask<TResult> Preserve<TResult>(ref ValueTask<TResult> valueTask) =>
        IsPending(valueTask) ? new ValueTask<TResult>(AsTask(ref valueTask)) : valueTask.Preserve();

    private static bool IsPending(object valueTask) =>
        FrayRuntime.ControlledContext() != null &&
        ControlledAsync.GetValueTaskBacking(valueTask) is { } source and not Task &&
        ValueTaskSources.IsControlled(source);

    // -----------------------------------------------------------------
    // Looking at a ValueTask, see ControlledTask
    // -----------------------------------------------------------------

    public static bool GetIsCompleted(ref ValueTask valueTask)
    {
        BeforeLooking(valueTask);
        return valueTask.IsCompleted;
    }

    public static bool GetIsCompleted<TResult>(ref ValueTask<TResult> valueTask)
    {
        BeforeLooking(valueTask);
        return valueTask.IsCompleted;
    }

    public static bool GetIsCompletedSuccessfully(ref ValueTask valueTask)
    {
        BeforeLooking(valueTask);
        return valueTask.IsCompletedSuccessfully;
    }

    public static bool GetIsCompletedSuccessfully<TResult>(ref ValueTask<TResult> valueTask)
    {
        BeforeLooking(valueTask);
        return valueTask.IsCompletedSuccessfully;
    }

    public static bool GetIsFaulted(ref ValueTask valueTask)
    {
        BeforeLooking(valueTask);
        return valueTask.IsFaulted;
    }

    public static bool GetIsFaulted<TResult>(ref ValueTask<TResult> valueTask)
    {
        BeforeLooking(valueTask);
        return valueTask.IsFaulted;
    }

    public static bool GetIsCanceled(ref ValueTask valueTask)
    {
        BeforeLooking(valueTask);
        return valueTask.IsCanceled;
    }

    public static bool GetIsCanceled<TResult>(ref ValueTask<TResult> valueTask)
    {
        BeforeLooking(valueTask);
        return valueTask.IsCanceled;
    }

    private static void BeforeLooking(ValueTask valueTask)
    {
        if (!valueTask.IsCompleted)
        {
            BeforeLooking(valueTask, static valueTask => ((ValueTask)valueTask).IsCompleted);
        }
    }

    private static void BeforeLooking<TResult>(ValueTask<TResult> valueTask)
    {
        if (!valueTask.IsCompleted)
        {
            BeforeLooking(valueTask, static valueTask => ((ValueTask<TResult>)valueTask).IsCompleted);
        }
    }

    private static void BeforeLooking(object valueTask, Func<object, bool> isCompleted)
    {
        if (ControlledAsync.GetValueTaskBacking(valueTask) is Task task)
        {
            ControlledTask.BeforeLooking(task);
        }
        else if (IsPending(valueTask) && FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.BeforeObjectOperation(ControlledAsync.GetValueTaskBacking(valueTask)!, MemoryOpType.MemoryRead);
            runContext.Polled(isCompleted(valueTask));
        }
    }
}
