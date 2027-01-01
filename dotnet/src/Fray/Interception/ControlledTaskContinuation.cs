using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for <c>ContinueWith</c> of <see cref="Task"/> and <see cref="Task{TResult}"/>,
/// used by the IL rewriter. .NET decides whether, when and on whose thread the
/// continuation runs. If it is not the one that completes the task, it is a new carrier.
/// </summary>
[Replaces(typeof(Task), typeof(Task<>))]
public static class ControlledTaskContinuation
{
    private const TaskContinuationOptions None = TaskContinuationOptions.None;

    public static Task ContinueWith(Task task, Action<Task> continuationAction) =>
        ContinueWith(task, continuationAction, CancellationToken.None, None, TaskScheduler.Current);

    public static Task ContinueWith(Task task, Action<Task> continuationAction, CancellationToken cancellationToken) =>
        ContinueWith(task, continuationAction, cancellationToken, None, TaskScheduler.Current);

    public static Task ContinueWith(Task task, Action<Task> continuationAction, TaskScheduler scheduler) =>
        ContinueWith(task, continuationAction, CancellationToken.None, None, scheduler);

    public static Task ContinueWith(Task task, Action<Task> continuationAction,
        TaskContinuationOptions continuationOptions) =>
        ContinueWith(task, continuationAction, CancellationToken.None, continuationOptions, TaskScheduler.Current);

    public static Task ContinueWith(Task task, Action<Task> continuationAction, CancellationToken cancellationToken,
        TaskContinuationOptions continuationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || continuationAction == null)
        {
            return task.ContinueWith(continuationAction!, cancellationToken, continuationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForContinuations, task, code =>
            ControlledTask.Controlled(task).ContinueWith(
                _ => code.Run(() => LibraryCode.Call(continuationAction, task)), cancellationToken,
                code.Adapt(continuationOptions), code.Scheduler));
    }

    public static Task ContinueWith(Task task, Action<Task, object?> continuationAction, object? state) =>
        ContinueWith(task, continuationAction, state, CancellationToken.None, None, TaskScheduler.Current);

    public static Task ContinueWith(Task task, Action<Task, object?> continuationAction, object? state,
        CancellationToken cancellationToken) =>
        ContinueWith(task, continuationAction, state, cancellationToken, None, TaskScheduler.Current);

    public static Task ContinueWith(Task task, Action<Task, object?> continuationAction, object? state,
        TaskScheduler scheduler) =>
        ContinueWith(task, continuationAction, state, CancellationToken.None, None, scheduler);

    public static Task ContinueWith(Task task, Action<Task, object?> continuationAction, object? state,
        TaskContinuationOptions continuationOptions) =>
        ContinueWith(task, continuationAction, state, CancellationToken.None, continuationOptions,
            TaskScheduler.Current);

    public static Task ContinueWith(Task task, Action<Task, object?> continuationAction, object? state,
        CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || continuationAction == null)
        {
            return task.ContinueWith(continuationAction!, state, cancellationToken, continuationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForContinuations, task, code =>
            ControlledTask.Controlled(task).ContinueWith(
                (_, s) => code.Run(() => LibraryCode.Call(continuationAction, task, s)), state, cancellationToken,
                code.Adapt(continuationOptions), code.Scheduler));
    }

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction) =>
        ContinueWith(task, continuationFunction, CancellationToken.None, None, TaskScheduler.Current);

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction,
        CancellationToken cancellationToken) =>
        ContinueWith(task, continuationFunction, cancellationToken, None, TaskScheduler.Current);

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction,
        TaskScheduler scheduler) =>
        ContinueWith(task, continuationFunction, CancellationToken.None, None, scheduler);

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction,
        TaskContinuationOptions continuationOptions) =>
        ContinueWith(task, continuationFunction, CancellationToken.None, continuationOptions, TaskScheduler.Current);

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction,
        CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || continuationFunction == null)
        {
            return task.ContinueWith(continuationFunction!, cancellationToken, continuationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForContinuations, task, code =>
            ControlledTask.Controlled(task).ContinueWith(
                _ => code.Run(() => LibraryCode.Call(continuationFunction, task)), cancellationToken,
                code.Adapt(continuationOptions), code.Scheduler));
    }

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object?, TResult> continuationFunction,
        object? state) =>
        ContinueWith(task, continuationFunction, state, CancellationToken.None, None, TaskScheduler.Current);

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object?, TResult> continuationFunction,
        object? state, CancellationToken cancellationToken) =>
        ContinueWith(task, continuationFunction, state, cancellationToken, None, TaskScheduler.Current);

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object?, TResult> continuationFunction,
        object? state, TaskScheduler scheduler) =>
        ContinueWith(task, continuationFunction, state, CancellationToken.None, None, scheduler);

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object?, TResult> continuationFunction,
        object? state, TaskContinuationOptions continuationOptions) =>
        ContinueWith(task, continuationFunction, state, CancellationToken.None, continuationOptions,
            TaskScheduler.Current);

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object?, TResult> continuationFunction,
        object? state, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions,
        TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || continuationFunction == null)
        {
            return task.ContinueWith(continuationFunction!, state, cancellationToken, continuationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForContinuations, task, code =>
            ControlledTask.Controlled(task).ContinueWith(
                (_, s) => code.Run(() => LibraryCode.Call(continuationFunction, task, s)), state, cancellationToken,
                code.Adapt(continuationOptions), code.Scheduler));
    }

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>> continuationAction) =>
        ContinueWith(task, continuationAction, CancellationToken.None, None, TaskScheduler.Current);

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>> continuationAction,
        CancellationToken cancellationToken) =>
        ContinueWith(task, continuationAction, cancellationToken, None, TaskScheduler.Current);

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>> continuationAction,
        TaskScheduler scheduler) =>
        ContinueWith(task, continuationAction, CancellationToken.None, None, scheduler);

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>> continuationAction,
        TaskContinuationOptions continuationOptions) =>
        ContinueWith(task, continuationAction, CancellationToken.None, continuationOptions, TaskScheduler.Current);

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>> continuationAction,
        CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || continuationAction == null)
        {
            return task.ContinueWith(continuationAction!, cancellationToken, continuationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForContinuations, task, code =>
            ControlledTask.Controlled(task).ContinueWith(
                _ => code.Run(() => LibraryCode.Call(continuationAction, task)), cancellationToken,
                code.Adapt(continuationOptions), code.Scheduler));
    }

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>, object?> continuationAction,
        object? state) =>
        ContinueWith(task, continuationAction, state, CancellationToken.None, None, TaskScheduler.Current);

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>, object?> continuationAction,
        object? state, CancellationToken cancellationToken) =>
        ContinueWith(task, continuationAction, state, cancellationToken, None, TaskScheduler.Current);

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>, object?> continuationAction,
        object? state, TaskScheduler scheduler) =>
        ContinueWith(task, continuationAction, state, CancellationToken.None, None, scheduler);

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>, object?> continuationAction,
        object? state, TaskContinuationOptions continuationOptions) =>
        ContinueWith(task, continuationAction, state, CancellationToken.None, continuationOptions,
            TaskScheduler.Current);

    public static Task ContinueWith<TResult>(Task<TResult> task, Action<Task<TResult>, object?> continuationAction,
        object? state, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions,
        TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || continuationAction == null)
        {
            return task.ContinueWith(continuationAction!, state, cancellationToken, continuationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForContinuations, task, code =>
            ControlledTask.Controlled(task).ContinueWith(
                (_, s) => code.Run(() => LibraryCode.Call(continuationAction, task, s)), state, cancellationToken,
                code.Adapt(continuationOptions), code.Scheduler));
    }

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, TNewResult> continuationFunction) =>
        ContinueWith(task, continuationFunction, CancellationToken.None, None, TaskScheduler.Current);

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, TNewResult> continuationFunction, CancellationToken cancellationToken) =>
        ContinueWith(task, continuationFunction, cancellationToken, None, TaskScheduler.Current);

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, TNewResult> continuationFunction, TaskScheduler scheduler) =>
        ContinueWith(task, continuationFunction, CancellationToken.None, None, scheduler);

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, TNewResult> continuationFunction, TaskContinuationOptions continuationOptions) =>
        ContinueWith(task, continuationFunction, CancellationToken.None, continuationOptions, TaskScheduler.Current);

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, TNewResult> continuationFunction, CancellationToken cancellationToken,
        TaskContinuationOptions continuationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || continuationFunction == null)
        {
            return task.ContinueWith(continuationFunction!, cancellationToken, continuationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForContinuations, task, code =>
            ControlledTask.Controlled(task).ContinueWith(
                _ => code.Run(() => LibraryCode.Call(continuationFunction, task)), cancellationToken,
                code.Adapt(continuationOptions), code.Scheduler));
    }

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, object?, TNewResult> continuationFunction, object? state) =>
        ContinueWith(task, continuationFunction, state, CancellationToken.None, None, TaskScheduler.Current);

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, object?, TNewResult> continuationFunction, object? state,
        CancellationToken cancellationToken) =>
        ContinueWith(task, continuationFunction, state, cancellationToken, None, TaskScheduler.Current);

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, object?, TNewResult> continuationFunction, object? state, TaskScheduler scheduler) =>
        ContinueWith(task, continuationFunction, state, CancellationToken.None, None, scheduler);

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, object?, TNewResult> continuationFunction, object? state,
        TaskContinuationOptions continuationOptions) =>
        ContinueWith(task, continuationFunction, state, CancellationToken.None, continuationOptions,
            TaskScheduler.Current);

    public static Task<TNewResult> ContinueWith<TResult, TNewResult>(Task<TResult> task,
        Func<Task<TResult>, object?, TNewResult> continuationFunction, object? state,
        CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || continuationFunction == null)
        {
            return task.ContinueWith(continuationFunction!, state, cancellationToken, continuationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForContinuations, task, code =>
            ControlledTask.Controlled(task).ContinueWith(
                (_, s) => code.Run(() => LibraryCode.Call(continuationFunction, task, s)), state, cancellationToken,
                code.Adapt(continuationOptions), code.Scheduler));
    }
}

/// <summary>Replacements for <see cref="TaskExtensions"/>, used by the IL rewriter.</summary>
[Replaces(typeof(TaskExtensions))]
public static class ControlledTaskExtensions
{
    // .NET reacts to the end of both tasks.

    public static Task Unwrap(Task<Task> task)
    {
        using var call = RunContext.BeginCall();
        return InnerOf(task, ControlledTask.KeepOffThreadPool, TaskExtensions.Unwrap) is { } inner
            ? ControlledTask.Track(inner.Unwrap())
            : task.Unwrap();
    }

    public static Task<TResult> Unwrap<TResult>(Task<Task<TResult>> task)
    {
        using var call = RunContext.BeginCall();
        return InnerOf(task, ControlledTask.KeepOffThreadPool, TaskExtensions.Unwrap) is { } inner
            ? ControlledTask.Track(inner.Unwrap())
            : task.Unwrap();
    }

    /// <summary>Null if there is no need to wait for the inner task.</summary>
    /// <param name="unwrap">For a task that has failed.</param>
    private static Task<TTask>? InnerOf<TTask>(Task<TTask> task, Func<TTask, TTask> keepOffThreadPool,
        Func<Task<TTask>, TTask> unwrap) where TTask : Task
    {
        if (FrayRuntime.ControlledContext() == null || ControlledTask.Controlled(task) is not { IsCompleted: false } outer)
        {
            return null;
        }
        var inner = new TaskCompletionSource<TTask>();
        ControlledTask.OnCompletion(task, inner.Task, () => ControlledTask.Complete(inner.Task, () =>
            inner.TrySetResult(!outer.IsCompletedSuccessfully ? unwrap(outer)
                : outer.Result == null ? null! : keepOffThreadPool(outer.Result))));
        return inner.Task;
    }
}
