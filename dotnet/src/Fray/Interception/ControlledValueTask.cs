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

    /// <summary>
    /// Like <see cref="ControlledTask.Controlled{TTask}"/>, but changes the variable: nobody may
    /// use the original value task a second time.
    /// </summary>
    internal static void TakeControl(ref ValueTask valueTask)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext ||
            (valueTask.IsCompleted && !runContext.ForeignTasks.HasAny))
        {
            return;
        }
        var source = ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is Task task)
        {
            if (ControlledTask.Controlled(task) is var controlled && controlled != task)
            {
                valueTask = new ValueTask(controlled);
            }
        }
        else if (source is PendingValueTask<bool> pending)
        {
            pending.OnUse();
        }
        else if (source != null && !valueTask.IsCompleted && !ValueTaskSources.IsControlled(source))
        {
            UncontrolledCode.RequireLibrary(source.GetType());
            valueTask = StandInFor(runContext.ForeignTasks, valueTask.AsTask());
        }
    }

    // If the operation has completed, others may have got the same task for the same result.

    private static ValueTask StandInFor(ForeignTasks foreignTasks, Task task) =>
        new(new PendingValueTask<bool>(foreignTasks.Add(
            task.IsCompleted ? ForeignTasks.ForeignTask.Copy(task) : task)), 0);

    private static ValueTask<TResult> StandInFor<TResult>(ForeignTasks foreignTasks, Task<TResult> task) =>
        new(new PendingValueTask<TResult>(foreignTasks.Add(
            task.IsCompleted ? ForeignTasks.ForeignTask.Copy(task) : task)), 0);

    /// <inheritdoc cref="ForeignTasks.OnReturn"/>
    internal static ValueTask OnReturn(ForeignTasks foreignTasks, ValueTask valueTask)
    {
        var source = ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is Task task)
        {
            return ControlledTask.IsTracked(task) ? valueTask : new ValueTask(foreignTasks.OnReturn(task));
        }
        if (source != null && (ValueTaskSources.IsControlled(source) || !UncontrolledCode.IsLibrary(source.GetType())))
        {
            return valueTask;
        }
        // Without a source, there is no failure.
        if (foreignTasks.HasEndedAtOnce(source == null || valueTask.IsFaulted || valueTask.IsCanceled, () => valueTask.IsCompleted))
        {
            return valueTask;
        }
        return StandInFor(foreignTasks, valueTask.AsTask());
    }

    /// <inheritdoc cref="ForeignTasks.OnReturn"/>
    internal static ValueTask<TResult> OnReturn<TResult>(ForeignTasks foreignTasks, ValueTask<TResult> valueTask)
    {
        var source = ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is Task<TResult> task)
        {
            return ControlledTask.IsTracked(task) ? valueTask : new ValueTask<TResult>(foreignTasks.OnReturn(task));
        }
        if (source != null && (ValueTaskSources.IsControlled(source) || !UncontrolledCode.IsLibrary(source.GetType())))
        {
            return valueTask;
        }
        if (foreignTasks.HasEndedAtOnce(source == null || valueTask.IsFaulted || valueTask.IsCanceled, () => valueTask.IsCompleted))
        {
            return valueTask;
        }
        return StandInFor(foreignTasks, valueTask.AsTask());
    }

    /// <inheritdoc cref="TakeControl(ref ValueTask)"/>
    internal static void TakeControl<TResult>(ref ValueTask<TResult> valueTask)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext ||
            (valueTask.IsCompleted && !runContext.ForeignTasks.HasAny))
        {
            return;
        }
        var source = ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is Task<TResult> task)
        {
            if (ControlledTask.Controlled(task) is var controlled && controlled != task)
            {
                valueTask = new ValueTask<TResult>(controlled);
            }
        }
        else if (source is PendingValueTask<TResult> pending)
        {
            pending.OnUse();
        }
        else if (source != null && !valueTask.IsCompleted && !ValueTaskSources.IsControlled(source))
        {
            UncontrolledCode.RequireLibrary(source.GetType());
            valueTask = StandInFor(runContext.ForeignTasks, valueTask.AsTask());
        }
    }

    public static ValueTaskAwaiter GetAwaiter(ref ValueTask valueTask)
    {
        TakeControl(ref valueTask);
        return valueTask.GetAwaiter();
    }

    public static ValueTaskAwaiter<TResult> GetAwaiter<TResult>(ref ValueTask<TResult> valueTask)
    {
        TakeControl(ref valueTask);
        return valueTask.GetAwaiter();
    }

    public static ConfiguredValueTaskAwaitable ConfigureAwait(ref ValueTask valueTask, bool continueOnCapturedContext)
    {
        TakeControl(ref valueTask);
        return valueTask.ConfigureAwait(continueOnCapturedContext);
    }

    public static ConfiguredValueTaskAwaitable<TResult> ConfigureAwait<TResult>(ref ValueTask<TResult> valueTask,
        bool continueOnCapturedContext)
    {
        TakeControl(ref valueTask);
        return valueTask.ConfigureAwait(continueOnCapturedContext);
    }

    public static TResult GetResult<TResult>(ref ValueTask<TResult> valueTask)
    {
        TakeControl(ref valueTask);
        if (!valueTask.IsCompleted && FrayRuntime.ControlledContext() is { } runContext &&
            ControlledAsync.GetValueTaskBacking(valueTask) is Task task)
        {
            // Silent join: the real Result then surfaces the original
            // exception (ValueTask semantics, no AggregateException).
            ControlledTask.JoinSilently(runContext, task);
        }
        // Usually throws if somebody would still have to complete a source.
        return valueTask.Result;
    }

    // The tasks that .NET creates for others complete on a thread under Fray's control.

    public static Task AsTask(ref ValueTask valueTask)
    {
        var source = FrayRuntime.ControlledContext() == null ? null : ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is PendingValueTask<bool> pending && pending.AsTask() is { } foreignTask)
        {
            return foreignTask;
        }
        var task = valueTask.AsTask();
        return source is null or Task || !ValueTaskSources.IsControlled(source) ? task : ControlledTask.Track(task);
    }

    public static Task<TResult> AsTask<TResult>(ref ValueTask<TResult> valueTask)
    {
        var source = FrayRuntime.ControlledContext() == null ? null : ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is PendingValueTask<TResult> pending && pending.AsTask() is { } foreignTask)
        {
            return (Task<TResult>)foreignTask;
        }
        var task = valueTask.AsTask();
        return source is null or Task || !ValueTaskSources.IsControlled(source) ? task : ControlledTask.Track(task);
    }

    public static ValueTask Preserve(ref ValueTask valueTask) =>
        FrayRuntime.ControlledContext() == null || ControlledAsync.GetValueTaskBacking(valueTask) is null or Task
            ? valueTask.Preserve()
            : new ValueTask(AsTask(ref valueTask));

    public static ValueTask<TResult> Preserve<TResult>(ref ValueTask<TResult> valueTask) =>
        FrayRuntime.ControlledContext() == null || ControlledAsync.GetValueTaskBacking(valueTask) is null or Task
            ? valueTask.Preserve()
            : new ValueTask<TResult>(AsTask(ref valueTask));

    // -----------------------------------------------------------------
    // Looking at a ValueTask, see ControlledTask
    // -----------------------------------------------------------------

    public static bool GetIsCompleted(ref ValueTask valueTask)
    {
        BeforeLooking(ref valueTask);
        return valueTask.IsCompleted;
    }

    public static bool GetIsCompleted<TResult>(ref ValueTask<TResult> valueTask)
    {
        BeforeLooking(ref valueTask);
        return valueTask.IsCompleted;
    }

    public static bool GetIsCompletedSuccessfully(ref ValueTask valueTask)
    {
        BeforeLooking(ref valueTask);
        return valueTask.IsCompletedSuccessfully;
    }

    public static bool GetIsCompletedSuccessfully<TResult>(ref ValueTask<TResult> valueTask)
    {
        BeforeLooking(ref valueTask);
        return valueTask.IsCompletedSuccessfully;
    }

    public static bool GetIsFaulted(ref ValueTask valueTask)
    {
        BeforeLooking(ref valueTask);
        return valueTask.IsFaulted;
    }

    public static bool GetIsFaulted<TResult>(ref ValueTask<TResult> valueTask)
    {
        BeforeLooking(ref valueTask);
        return valueTask.IsFaulted;
    }

    public static bool GetIsCanceled(ref ValueTask valueTask)
    {
        BeforeLooking(ref valueTask);
        return valueTask.IsCanceled;
    }

    public static bool GetIsCanceled<TResult>(ref ValueTask<TResult> valueTask)
    {
        BeforeLooking(ref valueTask);
        return valueTask.IsCanceled;
    }

    private static void BeforeLooking(ref ValueTask valueTask)
    {
        TakeControl(ref valueTask);
        if (!valueTask.IsCompleted && FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.BeforeObjectOperation(ControlledAsync.GetValueTaskBacking(valueTask)!, MemoryOpType.MemoryRead);
            runContext.Polled(valueTask.IsCompleted);
        }
    }

    private static void BeforeLooking<TResult>(ref ValueTask<TResult> valueTask)
    {
        TakeControl(ref valueTask);
        if (!valueTask.IsCompleted && FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.BeforeObjectOperation(ControlledAsync.GetValueTaskBacking(valueTask)!, MemoryOpType.MemoryRead);
            runContext.Polled(valueTask.IsCompleted);
        }
    }
}
