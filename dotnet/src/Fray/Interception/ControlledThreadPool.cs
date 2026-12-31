using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the methods of <see cref="ThreadPool"/> that run code, used by
/// the IL rewriter. Every item runs on a controlled thread of its own.
/// </summary>
[Replaces(typeof(ThreadPool))]
public static class ControlledThreadPool
{
    private const string ThreadName = "pool-worker";

    public static bool QueueUserWorkItem(WaitCallback callBack) => QueueUserWorkItem(callBack, null);

    public static bool QueueUserWorkItem(WaitCallback callBack, object? state) =>
        FrayRuntime.ControlledContext() is { } runContext && callBack != null
            ? Start(runContext, () => LibraryCode.Call(callBack.Invoke, state))
            : ThreadPool.QueueUserWorkItem(callBack!, state);

    public static bool QueueUserWorkItem<TState>(Action<TState> callBack, TState state, bool preferLocal) =>
        FrayRuntime.ControlledContext() is { } runContext && callBack != null
            ? Start(runContext, () => LibraryCode.Call(callBack.Invoke, state))
            : ThreadPool.QueueUserWorkItem(callBack!, state, preferLocal);

    public static bool UnsafeQueueUserWorkItem(WaitCallback callBack, object? state) =>
        FrayRuntime.ControlledContext() is { } runContext && callBack != null
            ? UnsafeStart(runContext, () => LibraryCode.Call(callBack.Invoke, state))
            : ThreadPool.UnsafeQueueUserWorkItem(callBack!, state);

    public static bool UnsafeQueueUserWorkItem<TState>(Action<TState> callBack, TState state, bool preferLocal) =>
        FrayRuntime.ControlledContext() is { } runContext && callBack != null
            ? UnsafeStart(runContext, () => LibraryCode.Call(callBack.Invoke, state))
            : ThreadPool.UnsafeQueueUserWorkItem(callBack!, state, preferLocal);

    public static bool UnsafeQueueUserWorkItem(IThreadPoolWorkItem callBack, bool preferLocal) =>
        // .NET rejects a task.
        FrayRuntime.ControlledContext() is { } runContext && callBack is not (null or Task)
            ? UnsafeStart(runContext, callBack.Execute)
            : ThreadPool.UnsafeQueueUserWorkItem(callBack!, preferLocal);

    private static bool Start(RunContext runContext, Action body)
    {
        ControlledCarrier.Start(runContext, body, ThreadName);
        return true;
    }

    private static bool UnsafeStart(RunContext runContext, Action body)
    {
        ControlledCarrier.UnsafeStart(runContext, body, ThreadName);
        return true;
    }
}
