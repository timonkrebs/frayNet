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
        if (FrayRuntime.ControlledContext() is not { } runContext)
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
        else if (source is ForeignValueTask foreign)
        {
            foreign.OnUse();
        }
        else if (source != null && !ValueTaskSources.IsControlled(source) && !valueTask.IsCompleted)
        {
            UncontrolledCode.RequireLibrary(source.GetType());
            valueTask = ForeignValueTask.StandInFor(valueTask, runContext.ForeignTasks);
        }
    }

    /// <inheritdoc cref="ForeignTasks.OnReturn"/>
    internal static ValueTask OnReturn(ForeignTasks foreignTasks, ValueTask valueTask)
    {
        var source = ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is Task task)
        {
            return new ValueTask(foreignTasks.OnReturn(task));
        }
        if (source != null && (ValueTaskSources.IsControlled(source) || !UncontrolledCode.IsLibrary(source.GetType())))
        {
            return valueTask;
        }
        // A failure needs a source, even if there was nothing to wait for.
        var hadToWait = source != null && !valueTask.IsFaulted && !valueTask.IsCanceled;
        if (foreignTasks.HasEndedAtOnce(hadToWait, () => valueTask.IsCompleted))
        {
            return valueTask;
        }
        return ForeignValueTask.StandInFor(valueTask, foreignTasks);
    }

    /// <inheritdoc cref="ForeignTasks.OnReturn"/>
    internal static ValueTask<TResult> OnReturn<TResult>(ForeignTasks foreignTasks, ValueTask<TResult> valueTask)
    {
        var source = ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is Task<TResult> task)
        {
            return new ValueTask<TResult>(foreignTasks.OnReturn(task));
        }
        if (source != null && (ValueTaskSources.IsControlled(source) || !UncontrolledCode.IsLibrary(source.GetType())))
        {
            return valueTask;
        }
        var hadToWait = source != null && !valueTask.IsFaulted && !valueTask.IsCanceled;
        if (foreignTasks.HasEndedAtOnce(hadToWait, () => valueTask.IsCompleted))
        {
            return valueTask;
        }
        return ForeignValueTask.StandInFor(valueTask, foreignTasks);
    }

    /// <inheritdoc cref="TakeControl(ref ValueTask)"/>
    internal static void TakeControl<TResult>(ref ValueTask<TResult> valueTask)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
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
        else if (source is ForeignValueTask foreign)
        {
            foreign.OnUse();
        }
        else if (source != null && !ValueTaskSources.IsControlled(source) && !valueTask.IsCompleted)
        {
            UncontrolledCode.RequireLibrary(source.GetType());
            valueTask = ForeignValueTask.StandInFor(valueTask, runContext.ForeignTasks);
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
        if (FrayRuntime.ControlledContext() is { } runContext && ControlledAsync.GetValueTaskBacking(valueTask) is Task task)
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
        var task = valueTask.AsTask();
        return source is null or Task || !ValueTaskSources.IsControlled(source) ? task : ControlledTask.Track(task);
    }

    public static Task<TResult> AsTask<TResult>(ref ValueTask<TResult> valueTask)
    {
        var source = FrayRuntime.ControlledContext() == null ? null : ControlledAsync.GetValueTaskBacking(valueTask);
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

    public static bool GetIsCompleted(ref ValueTask valueTask) => LookAt(ref valueTask) is { } task
        ? ControlledTask.GetIsCompleted(task)
        : valueTask.IsCompleted;

    public static bool GetIsCompleted<TResult>(ref ValueTask<TResult> valueTask) => LookAt(ref valueTask) is { } task
        ? ControlledTask.GetIsCompleted(task)
        : valueTask.IsCompleted;

    public static bool GetIsCompletedSuccessfully(ref ValueTask valueTask) => LookAt(ref valueTask) is { } task
        ? ControlledTask.GetIsCompletedSuccessfully(task)
        : valueTask.IsCompletedSuccessfully;

    public static bool GetIsCompletedSuccessfully<TResult>(ref ValueTask<TResult> valueTask) => LookAt(ref valueTask) is { } task
        ? ControlledTask.GetIsCompletedSuccessfully(task)
        : valueTask.IsCompletedSuccessfully;

    public static bool GetIsFaulted(ref ValueTask valueTask) => LookAt(ref valueTask) is { } task
        ? ControlledTask.GetIsFaulted(task)
        : valueTask.IsFaulted;

    public static bool GetIsFaulted<TResult>(ref ValueTask<TResult> valueTask) => LookAt(ref valueTask) is { } task
        ? ControlledTask.GetIsFaulted(task)
        : valueTask.IsFaulted;

    public static bool GetIsCanceled(ref ValueTask valueTask) => LookAt(ref valueTask) is { } task
        ? ControlledTask.GetIsCanceled(task)
        : valueTask.IsCanceled;

    public static bool GetIsCanceled<TResult>(ref ValueTask<TResult> valueTask) => LookAt(ref valueTask) is { } task
        ? ControlledTask.GetIsCanceled(task)
        : valueTask.IsCanceled;

    /// <summary>
    /// Returns the task behind the value task, if there is one. Otherwise only the source knows more. It can belong to the
    /// test or to a library.
    /// </summary>
    private static Task? LookAt(ref ValueTask valueTask)
    {
        TakeControl(ref valueTask);
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return null;
        }
        var source = ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is not (null or Task) && !valueTask.IsCompleted)
        {
            runContext.BeforeObjectOperation(source, MemoryOpType.MemoryRead);
            runContext.Polled(valueTask.IsCompleted);
        }
        return source as Task;
    }

    /// <inheritdoc cref="LookAt(ref ValueTask)"/>
    private static Task? LookAt<TResult>(ref ValueTask<TResult> valueTask)
    {
        TakeControl(ref valueTask);
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return null;
        }
        var source = ControlledAsync.GetValueTaskBacking(valueTask);
        if (source is not (null or Task) && !valueTask.IsCompleted)
        {
            runContext.BeforeObjectOperation(source, MemoryOpType.MemoryRead);
            runContext.Polled(valueTask.IsCompleted);
        }
        return source as Task;
    }
}
