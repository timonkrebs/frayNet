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

    /// <summary>What code that was not rewritten will do as soon as it is complete, if it awaits this.</summary>
    object? Awaiting => null;
}

/// <inheritdoc cref="IPendingValueTask"/>
/// <typeparam name="TResult">Does not matter if there is no result.</typeparam>
internal sealed class PendingValueTask<TResult> : IPendingValueTask, IValueTaskSource<TResult>, IValueTaskSource
{
    private readonly Task _task;
    private readonly Task? _foreignTask;
    private bool _isAwaited;
    private bool _isUsed;

    /// <param name="task">Threads under Fray's control complete it.</param>
    public PendingValueTask(Task task, ResourceType type)
    {
        _task = task;
        Type = type;
    }

    /// <param name="foreignTask">Its original is what .NET would return to somebody who wants a task instead.</param>
    public PendingValueTask(ForeignTasks.ForeignTask foreignTask) : this(foreignTask.StandIn, ResourceType.Task) =>
        _foreignTask = foreignTask.Original;

    public ResourceType Type { get; }

    public object? Awaiting { get; private set; }

    /// <summary>Has to be called before the test looks at the value task or awaits it.</summary>
    public void OnUse() => ControlledTask.Controlled(_foreignTask);

    public Task StartAwaiting()
    {
        OnUse();
        ThrowIfUsed();
        if (_isAwaited)
        {
            throw new InvalidOperationException("Another continuation was already registered.");
        }
        _isAwaited = true;
        return _task;
    }

    /// <summary>Null if .NET has to create a task that completes later than this.</summary>
    public Task? AsTask()
    {
        if (_foreignTask != null)
        {
            StartAwaiting();
            _isUsed = true;
        }
        return _foreignTask;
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
        Awaiting = state;
        var end = StartAwaiting().ContinueWith((_, _) => (resume ?? Resume)(), this, CancellationToken.None,
            TaskContinuationOptions.HideScheduler, CarrierScheduler.ForContinuations);
        FrayRuntime.ControlledContext()?.ForeignTasks.AddOwn(end);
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
        FrayRuntime.ControlledContext() == null || ControlledTask.Controlled(task) is not { IsCompleted: false } controlled
            ? new ValueTask(task)
            : new ValueTask(new PendingValueTask<bool>(controlled, ResourceType.Task), 0);

    /// <inheritdoc cref="Await(Task)"/>
    /// <param name="valueTask">What code of the test, or of a library, has just returned.</param>
    public static ValueTask Await(ValueTask valueTask)
    {
        valueTask = TaskHooks.OnValueTask(valueTask);
        ControlledValueTask.TakeControl(ref valueTask);
        return FrayRuntime.ControlledContext() == null || valueTask.IsCompleted ||
            ControlledAsync.GetValueTaskBacking(valueTask) is IPendingValueTask
                ? valueTask
                : Await(ControlledValueTask.AsTask(ref valueTask));
    }

    /// <inheritdoc cref="Await(ValueTask)"/>
    public static ValueTask<TResult> Await<TResult>(ValueTask<TResult> valueTask)
    {
        valueTask = TaskHooks.OnValueTaskWithResult(valueTask);
        ControlledValueTask.TakeControl(ref valueTask);
        return FrayRuntime.ControlledContext() == null || valueTask.IsCompleted ||
            ControlledAsync.GetValueTaskBacking(valueTask) is IPendingValueTask
                ? valueTask
                : new ValueTask<TResult>(new PendingValueTask<TResult>(
                    ControlledValueTask.AsTask(ref valueTask), ResourceType.Task), 0);
    }
}
