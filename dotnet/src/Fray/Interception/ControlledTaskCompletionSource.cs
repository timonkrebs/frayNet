using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="TaskCompletionSource"/>, used by
/// the IL rewriter. The real source completes its task. Fray only adds the
/// scheduling points.
/// </summary>
[Replaces(typeof(TaskCompletionSource), typeof(TaskCompletionSource<>))]
public static class ControlledTaskCompletionSource
{
    private static TSource BeforeCompletion<TSource>(TSource source, Task task)
    {
        // Another thread may complete it, too.
        FrayRuntime.ControlledContext()?.BeforeObjectOperation(task, MemoryOpType.MemoryWrite);
        return source;
    }

    public static Task GetTask(TaskCompletionSource source)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.Track(source.Task);
        }
        return source.Task;
    }

    public static Task<TResult> GetTask<TResult>(TaskCompletionSource<TResult> source)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.Track(source.Task);
        }
        return source.Task;
    }

    public static void SetResult(TaskCompletionSource source) =>
        BeforeCompletion(source, source.Task).SetResult();

    public static bool TrySetResult(TaskCompletionSource source) =>
        BeforeCompletion(source, source.Task).TrySetResult();

    public static void SetResult<TResult>(TaskCompletionSource<TResult> source, TResult result) =>
        BeforeCompletion(source, source.Task).SetResult(result);

    public static bool TrySetResult<TResult>(TaskCompletionSource<TResult> source, TResult result) =>
        BeforeCompletion(source, source.Task).TrySetResult(result);

    public static void SetException(TaskCompletionSource source, Exception exception) =>
        BeforeCompletion(source, source.Task).SetException(exception);

    public static void SetException(TaskCompletionSource source, IEnumerable<Exception> exceptions) =>
        BeforeCompletion(source, source.Task).SetException(exceptions);

    public static bool TrySetException(TaskCompletionSource source, Exception exception) =>
        BeforeCompletion(source, source.Task).TrySetException(exception);

    public static bool TrySetException(TaskCompletionSource source, IEnumerable<Exception> exceptions) =>
        BeforeCompletion(source, source.Task).TrySetException(exceptions);

    public static void SetException<TResult>(TaskCompletionSource<TResult> source, Exception exception) =>
        BeforeCompletion(source, source.Task).SetException(exception);

    public static void SetException<TResult>(TaskCompletionSource<TResult> source, IEnumerable<Exception> exceptions) =>
        BeforeCompletion(source, source.Task).SetException(exceptions);

    public static bool TrySetException<TResult>(TaskCompletionSource<TResult> source, Exception exception) =>
        BeforeCompletion(source, source.Task).TrySetException(exception);

    public static bool TrySetException<TResult>(TaskCompletionSource<TResult> source,
        IEnumerable<Exception> exceptions) =>
        BeforeCompletion(source, source.Task).TrySetException(exceptions);

    public static void SetCanceled(TaskCompletionSource source) =>
        BeforeCompletion(source, source.Task).SetCanceled();

    public static void SetCanceled(TaskCompletionSource source, CancellationToken cancellationToken) =>
        BeforeCompletion(source, source.Task).SetCanceled(cancellationToken);

    public static bool TrySetCanceled(TaskCompletionSource source) =>
        BeforeCompletion(source, source.Task).TrySetCanceled();

    public static bool TrySetCanceled(TaskCompletionSource source, CancellationToken cancellationToken) =>
        BeforeCompletion(source, source.Task).TrySetCanceled(cancellationToken);

    public static void SetCanceled<TResult>(TaskCompletionSource<TResult> source) =>
        BeforeCompletion(source, source.Task).SetCanceled();

    public static void SetCanceled<TResult>(TaskCompletionSource<TResult> source,
        CancellationToken cancellationToken) =>
        BeforeCompletion(source, source.Task).SetCanceled(cancellationToken);

    public static bool TrySetCanceled<TResult>(TaskCompletionSource<TResult> source) =>
        BeforeCompletion(source, source.Task).TrySetCanceled();

    public static bool TrySetCanceled<TResult>(TaskCompletionSource<TResult> source,
        CancellationToken cancellationToken) =>
        BeforeCompletion(source, source.Task).TrySetCanceled(cancellationToken);

#if NET9_0_OR_GREATER
    public static void SetFromTask(TaskCompletionSource source, Task completedTask) =>
        BeforeCompletion(source, source.Task).SetFromTask(completedTask);

    public static bool TrySetFromTask(TaskCompletionSource source, Task completedTask) =>
        BeforeCompletion(source, source.Task).TrySetFromTask(completedTask);

    public static void SetFromTask<TResult>(TaskCompletionSource<TResult> source, Task<TResult> completedTask) =>
        BeforeCompletion(source, source.Task).SetFromTask(completedTask);

    public static bool TrySetFromTask<TResult>(TaskCompletionSource<TResult> source, Task<TResult> completedTask) =>
        BeforeCompletion(source, source.Task).TrySetFromTask(completedTask);
#endif
}
