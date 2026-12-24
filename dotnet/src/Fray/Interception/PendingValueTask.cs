using System.Threading.Tasks.Sources;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// What a <see cref="ValueTask"/> stands for if no task is behind it in .NET either: its
/// result can be used only once, and nobody can block until it is there.
/// </summary>
internal interface IPendingValueTask
{
    /// <summary>For reports: what somebody who awaits it waits for.</summary>
    ResourceType Type { get; }

    /// <summary>Returns what completes at the same time. Throws if somebody else awaits it already.</summary>
    Task StartAwaiting();
}

/// <inheritdoc cref="IPendingValueTask"/>
/// <typeparam name="TResult">Does not matter if there is no result.</typeparam>
internal sealed class PendingValueTask<TResult> : IPendingValueTask, IValueTaskSource<TResult>, IValueTaskSource
{
    private readonly Task _task;
    private bool _isAwaited;
    private bool _isUsed;

    /// <param name="task">Threads under Fray's control complete it.</param>
    public PendingValueTask(Task task, ResourceType type)
    {
        _task = task;
        Type = type;
    }

    public ResourceType Type { get; }

    public Task StartAwaiting()
    {
        ThrowIfUsed();
        if (_isAwaited)
        {
            throw new InvalidOperationException("Another continuation was already registered.");
        }
        _isAwaited = true;
        return _task;
    }

    private void ThrowIfUsed()
    {
        if (_isUsed)
        {
            throw new InvalidOperationException(
                "The result of the operation was already consumed and may not be used again.");
        }
    }

    public ValueTaskSourceStatus GetStatus(short token)
    {
        ThrowIfUsed();
        return _task.Status switch
        {
            TaskStatus.RanToCompletion => ValueTaskSourceStatus.Succeeded,
            TaskStatus.Faulted => ValueTaskSourceStatus.Faulted,
            TaskStatus.Canceled => ValueTaskSourceStatus.Canceled,
            _ => ValueTaskSourceStatus.Pending,
        };
    }

    public TResult GetResult(short token)
    {
        ThrowIfUsed();
        if (!_task.IsCompleted)
        {
            throw new InvalidOperationException("The asynchronous operation has not completed.");
        }
        _isUsed = true;
        _task.GetAwaiter().GetResult();
        return _task is Task<TResult> task ? task.Result : default!;
    }

    void IValueTaskSource.GetResult(short token) => GetResult(token);

    /// <summary>
    /// Only code that was not rewritten calls this, such as the async methods of Fray itself.
    /// They go on on a thread under Fray's control.
    /// </summary>
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        void Resume() => continuation(state);
        var resume = flags.HasFlag(ValueTaskSourceOnCompletedFlags.UseSchedulingContext)
            ? ControlledAsync.CaptureContext(Resume)
            : null;
        StartAwaiting().ContinueWith(_ => (resume ?? Resume)(), CancellationToken.None,
            TaskContinuationOptions.HideScheduler, CarrierScheduler.ForContinuations);
    }
}

/// <summary>For the async methods of Fray itself, which work with and without control.</summary>
internal static class PendingValueTask
{
    /// <summary>What to return instead of the result of an async method that must be awaited only once.</summary>
    public static ValueTask<TResult> Of<TResult>(ValueTask<TResult> result, ResourceType type) =>
        FrayRuntime.ControlledContext() == null || result.IsCompleted
            ? result
            : new ValueTask<TResult>(new PendingValueTask<TResult>(ControlledTask.Track(result.AsTask()), type), 0);

    /// <summary>What to await instead of the argument.</summary>
    public static ValueTask Await(Task task) =>
        FrayRuntime.ControlledContext() == null || task.IsCompleted
            ? new ValueTask(task)
            : new ValueTask(new PendingValueTask<bool>(ControlledTask.RequireControl(task), ResourceType.Task), 0);

    /// <inheritdoc cref="Await(Task)"/>
    public static ValueTask Await(ValueTask valueTask) =>
        FrayRuntime.ControlledContext() == null || valueTask.IsCompleted
            ? valueTask
            : TaskBehind(valueTask) is { } task
                ? Await(task)
                : valueTask;

    /// <inheritdoc cref="Await(Task)"/>
    public static ValueTask<TResult> Await<TResult>(ValueTask<TResult> valueTask) =>
        FrayRuntime.ControlledContext() == null || valueTask.IsCompleted
            ? valueTask
            : TaskBehind(valueTask) is { } task
                ? new ValueTask<TResult>(new PendingValueTask<TResult>(ControlledTask.RequireControl(task), ResourceType.Task), 0)
                : valueTask;

    /// <summary>Null if the value task can be awaited as it is.</summary>
    private static Task? TaskBehind(object valueTask) => ControlledAsync.GetValueTaskBacking(valueTask) switch
    {
        Task task => task,
        IPendingValueTask => null,
        var source => throw new NotSupportedException(
            $"Fray: await on a value task that {source?.GetType().Name} provides is not controlled."),
    };
}
