using System.Threading.Tasks.Sources;
using Fray.Core;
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

    /// <summary>What decides in .NET where the code goes on that awaits it.</summary>
    Completer Completer => Completer.Task;

    /// <summary>Whether this can be the thread that completes it.</summary>
    bool MayRunAtOnce => true;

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

    public Completer Completer { get; init; }

    public bool MayRunAtOnce { get; init; } = true;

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
        using var call = RunContext.BeginCall();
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
        using var call = RunContext.BeginCall();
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

    public void OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags) =>
        Resumption.Register(this, StartAwaiting(), continuation, state, flags);
}

/// <summary>For the async methods of Fray itself, which work with and without control.</summary>
internal static class PendingValueTask
{
    /// <summary>What to return instead of the result of an async method that is a part of an async iterator in .NET.</summary>
    public static ValueTask<TResult> Of<TResult>(ValueTask<TResult> result, ResourceType type)
    {
        using var call = RunContext.BeginCall();
        return FrayRuntime.ControlledContext() == null || result.IsCompleted
            ? result
            : new ValueTask<TResult>(new PendingValueTask<TResult>(ControlledTask.Track(result.AsTask()), type)
            {
                Completer = Completer.Source,
            }, 0);
    }

    /// <summary>What to await instead of the argument.</summary>
    public static ValueTask Await(Task task)
    {
        using var call = RunContext.BeginCall();
        return FrayRuntime.ControlledContext() == null || ControlledTask.Controlled(task) is not { IsCompleted: false } controlled
            ? new ValueTask(task)
            : new ValueTask(new PendingValueTask<bool>(controlled, ResourceType.Task), 0);
    }

    /// <inheritdoc cref="Await(Task)"/>
    /// <param name="valueTask">What code of the test, or of a library, has just returned.</param>
    public static ValueTask Await(ValueTask valueTask)
    {
        valueTask = TaskHooks.OnValueTask(valueTask);
        ControlledValueTask.TakeControl(ref valueTask);
        return FrayRuntime.ControlledContext() == null ? valueTask : ControlledAsync.GetValueTaskBacking(valueTask) switch
        {
            null or IPendingValueTask => valueTask,
            Task task => Await(task),
            _ => valueTask.IsCompleted ? valueTask : Await(ControlledValueTask.AsTask(ref valueTask)),
        };
    }

    /// <inheritdoc cref="Await(ValueTask)"/>
    public static ValueTask<TResult> Await<TResult>(ValueTask<TResult> valueTask)
    {
        valueTask = TaskHooks.OnValueTaskWithResult(valueTask);
        ControlledValueTask.TakeControl(ref valueTask);
        return FrayRuntime.ControlledContext() == null ? valueTask : ControlledAsync.GetValueTaskBacking(valueTask) switch
        {
            null or IPendingValueTask => valueTask,
            Task<TResult> task => Await(task),
            _ => valueTask.IsCompleted ? valueTask : Await(ControlledValueTask.AsTask(ref valueTask)),
        };
    }

    private static ValueTask<TResult> Await<TResult>(Task<TResult> task)
    {
        using var call = RunContext.BeginCall();
        return task.IsCompleted
            ? new ValueTask<TResult>(task)
            : new ValueTask<TResult>(new PendingValueTask<TResult>(task, ResourceType.Task), 0);
    }
}
