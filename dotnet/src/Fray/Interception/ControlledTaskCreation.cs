using System.Runtime.CompilerServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the constructors of <see cref="Task"/> and for the methods that
/// start such a task, used by the IL rewriter.
/// </summary>
[Replaces(typeof(Task), typeof(Task<>))]
public static class ControlledTaskCreation
{
    public static Task Create(Action action) =>
        Create(action, CancellationToken.None, TaskCreationOptions.None);

    public static Task Create(Action action, CancellationToken cancellationToken) =>
        Create(action, cancellationToken, TaskCreationOptions.None);

    public static Task Create(Action action, TaskCreationOptions creationOptions) =>
        Create(action, CancellationToken.None, creationOptions);

    public static Task Create(Action action, CancellationToken cancellationToken,
        TaskCreationOptions creationOptions)
    {
        if (FrayRuntime.ControlledContext() == null || action == null)
        {
            return new Task(action!, cancellationToken, creationOptions);
        }
        using var call = RunContext.BeginCall();
        var code = new TaskCode();
        return code.Of(new Task(() => code.Run(action), cancellationToken, creationOptions));
    }

    public static Task Create(Action<object?> action, object? state) =>
        Create(action, state, CancellationToken.None, TaskCreationOptions.None);

    public static Task Create(Action<object?> action, object? state, CancellationToken cancellationToken) =>
        Create(action, state, cancellationToken, TaskCreationOptions.None);

    public static Task Create(Action<object?> action, object? state, TaskCreationOptions creationOptions) =>
        Create(action, state, CancellationToken.None, creationOptions);

    public static Task Create(Action<object?> action, object? state, CancellationToken cancellationToken,
        TaskCreationOptions creationOptions)
    {
        if (FrayRuntime.ControlledContext() == null || action == null)
        {
            return new Task(action!, state, cancellationToken, creationOptions);
        }
        using var call = RunContext.BeginCall();
        var code = new TaskCode();
        return code.Of(new Task(s => code.Run(() => LibraryCode.Call(action, s)), state, cancellationToken,
            creationOptions));
    }

    public static void Start(Task task) => Start(task, TaskScheduler.Current);

    public static void Start(Task task, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            task.Start(scheduler!);
            return;
        }
        using var call = RunContext.BeginCall();
        BeforeStart(runContext, task);
        if (scheduler == TaskScheduler.Default)
        {
            ControlledTask.HideScheduler(task);
            task.Start(CarrierScheduler.ForTasks);
        }
        else
        {
            LibraryCode.Call(task.Start, scheduler!);
        }
    }

    public static void RunSynchronously(Task task) => RunSynchronously(task, TaskScheduler.Current);

    public static void RunSynchronously(Task task, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || scheduler == null)
        {
            task.RunSynchronously(scheduler!);
            return;
        }
        using var call = RunContext.BeginCall();
        BeforeStart(runContext, task);
        LibraryCode.Call(() => RunSynchronously(task, scheduler, waitForCompletion: false));
        // The scheduler may not run it here, and it may have children.
        ControlledTask.JoinSilently(runContext, task);
    }

    /// <summary>A scheduling point, because others may start or cancel the same task.</summary>
    private static void BeforeStart(RunContext runContext, Task task)
    {
        runContext.BeforeObjectOperation(task, MemoryOpType.MemoryWrite);
        if (task.Status == TaskStatus.Created)
        {
            // Such as one of a derived class.
            ControlledTask.Track(task);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InternalRunSynchronously")]
    private static extern void RunSynchronously(Task task, TaskScheduler scheduler, bool waitForCompletion);
}

/// <summary>Replacements for the constructors of <see cref="Task{TResult}"/>, used by the IL rewriter.</summary>
[Replaces(typeof(Task<>))]
public static class ControlledTaskWithResultCreation
{
    public static Task<TResult> Create<TResult>(Func<TResult> function) =>
        Create(function, CancellationToken.None, TaskCreationOptions.None);

    public static Task<TResult> Create<TResult>(Func<TResult> function, CancellationToken cancellationToken) =>
        Create(function, cancellationToken, TaskCreationOptions.None);

    public static Task<TResult> Create<TResult>(Func<TResult> function, TaskCreationOptions creationOptions) =>
        Create(function, CancellationToken.None, creationOptions);

    public static Task<TResult> Create<TResult>(Func<TResult> function, CancellationToken cancellationToken,
        TaskCreationOptions creationOptions)
    {
        if (FrayRuntime.ControlledContext() == null || function == null)
        {
            return new Task<TResult>(function!, cancellationToken, creationOptions);
        }
        using var call = RunContext.BeginCall();
        var code = new TaskCode();
        return code.Of(new Task<TResult>(() => code.Run(function), cancellationToken, creationOptions));
    }

    public static Task<TResult> Create<TResult>(Func<object?, TResult> function, object? state) =>
        Create(function, state, CancellationToken.None, TaskCreationOptions.None);

    public static Task<TResult> Create<TResult>(Func<object?, TResult> function, object? state,
        CancellationToken cancellationToken) =>
        Create(function, state, cancellationToken, TaskCreationOptions.None);

    public static Task<TResult> Create<TResult>(Func<object?, TResult> function, object? state,
        TaskCreationOptions creationOptions) =>
        Create(function, state, CancellationToken.None, creationOptions);

    public static Task<TResult> Create<TResult>(Func<object?, TResult> function, object? state,
        CancellationToken cancellationToken, TaskCreationOptions creationOptions)
    {
        if (FrayRuntime.ControlledContext() == null || function == null)
        {
            return new Task<TResult>(function!, state, cancellationToken, creationOptions);
        }
        using var call = RunContext.BeginCall();
        var code = new TaskCode();
        return code.Of(new Task<TResult>(s => code.Run(() => LibraryCode.Call(function, s)), state, cancellationToken,
            creationOptions));
    }
}
