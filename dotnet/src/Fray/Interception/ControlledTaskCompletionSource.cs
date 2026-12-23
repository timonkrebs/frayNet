namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="TaskCompletionSource"/>, used by
/// the IL rewriter. The real source completes its task. Fray then wakes the
/// threads that wait for it.
/// </summary>
[Replaces(typeof(TaskCompletionSource), typeof(TaskCompletionSource<>))]
public static class ControlledTaskCompletionSource
{
    private static void Complete(Task task, Action complete) =>
        ControlledTask.Complete(task, () =>
        {
            complete();
            return true;
        });

    public static Task GetTask(TaskCompletionSource source)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.EnsurePromiseEntry(source.Task);
        }
        return source.Task;
    }

    public static Task<TResult> GetTask<TResult>(TaskCompletionSource<TResult> source)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.EnsurePromiseEntry(source.Task);
        }
        return source.Task;
    }

    public static void SetResult(TaskCompletionSource source) =>
        Complete(source.Task, () => source.SetResult());

    public static bool TrySetResult(TaskCompletionSource source) =>
        ControlledTask.Complete(source.Task, () => source.TrySetResult());

    public static void SetResult<TResult>(TaskCompletionSource<TResult> source, TResult result) =>
        Complete(source.Task, () => source.SetResult(result));

    public static bool TrySetResult<TResult>(TaskCompletionSource<TResult> source, TResult result) =>
        ControlledTask.Complete(source.Task, () => source.TrySetResult(result));

    public static void SetException(TaskCompletionSource source, Exception exception) =>
        Complete(source.Task, () => source.SetException(exception));

    public static void SetException(TaskCompletionSource source, IEnumerable<Exception> exceptions) =>
        Complete(source.Task, () => source.SetException(exceptions));

    public static bool TrySetException(TaskCompletionSource source, Exception exception) =>
        ControlledTask.Complete(source.Task, () => source.TrySetException(exception));

    public static bool TrySetException(TaskCompletionSource source, IEnumerable<Exception> exceptions) =>
        ControlledTask.Complete(source.Task, () => source.TrySetException(exceptions));

    public static void SetException<TResult>(TaskCompletionSource<TResult> source, Exception exception) =>
        Complete(source.Task, () => source.SetException(exception));

    public static void SetException<TResult>(TaskCompletionSource<TResult> source, IEnumerable<Exception> exceptions) =>
        Complete(source.Task, () => source.SetException(exceptions));

    public static bool TrySetException<TResult>(TaskCompletionSource<TResult> source, Exception exception) =>
        ControlledTask.Complete(source.Task, () => source.TrySetException(exception));

    public static bool TrySetException<TResult>(TaskCompletionSource<TResult> source,
        IEnumerable<Exception> exceptions) =>
        ControlledTask.Complete(source.Task, () => source.TrySetException(exceptions));

    public static void SetCanceled(TaskCompletionSource source) =>
        Complete(source.Task, () => source.SetCanceled());

    public static void SetCanceled(TaskCompletionSource source, CancellationToken cancellationToken) =>
        Complete(source.Task, () => source.SetCanceled(cancellationToken));

    public static bool TrySetCanceled(TaskCompletionSource source) =>
        ControlledTask.Complete(source.Task, () => source.TrySetCanceled());

    public static bool TrySetCanceled(TaskCompletionSource source, CancellationToken cancellationToken) =>
        ControlledTask.Complete(source.Task, () => source.TrySetCanceled(cancellationToken));

    public static void SetCanceled<TResult>(TaskCompletionSource<TResult> source) =>
        Complete(source.Task, () => source.SetCanceled());

    public static void SetCanceled<TResult>(TaskCompletionSource<TResult> source, CancellationToken cancellationToken) =>
        Complete(source.Task, () => source.SetCanceled(cancellationToken));

    public static bool TrySetCanceled<TResult>(TaskCompletionSource<TResult> source) =>
        ControlledTask.Complete(source.Task, () => source.TrySetCanceled());

    public static bool TrySetCanceled<TResult>(TaskCompletionSource<TResult> source,
        CancellationToken cancellationToken) =>
        ControlledTask.Complete(source.Task, () => source.TrySetCanceled(cancellationToken));

#if NET9_0_OR_GREATER
    public static void SetFromTask(TaskCompletionSource source, Task completedTask) =>
        Complete(source.Task, () => source.SetFromTask(completedTask));

    public static bool TrySetFromTask(TaskCompletionSource source, Task completedTask) =>
        ControlledTask.Complete(source.Task, () => source.TrySetFromTask(completedTask));

    public static void SetFromTask<TResult>(TaskCompletionSource<TResult> source, Task<TResult> completedTask) =>
        Complete(source.Task, () => source.SetFromTask(completedTask));

    public static bool TrySetFromTask<TResult>(TaskCompletionSource<TResult> source, Task<TResult> completedTask) =>
        ControlledTask.Complete(source.Task, () => source.TrySetFromTask(completedTask));
#endif
}
