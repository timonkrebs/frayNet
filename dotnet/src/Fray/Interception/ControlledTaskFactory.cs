namespace Fray.Interception;

/// <summary>
/// Replacements for <c>StartNew</c> of <see cref="TaskFactory"/> and
/// <see cref="TaskFactory{TResult}"/>, used by the IL rewriter.
/// </summary>
[Replaces(typeof(TaskFactory), typeof(TaskFactory<>))]
public static class ControlledTaskFactory
{
    private static TaskScheduler SchedulerOf(TaskFactory factory) => factory.Scheduler ?? TaskScheduler.Current;

    private static TaskScheduler SchedulerOf<TResult>(TaskFactory<TResult> factory) =>
        factory.Scheduler ?? TaskScheduler.Current;

    public static Task StartNew(TaskFactory factory, Action action) =>
        StartNew(factory, action, factory.CancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task StartNew(TaskFactory factory, Action action, CancellationToken cancellationToken) =>
        StartNew(factory, action, cancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task StartNew(TaskFactory factory, Action action, TaskCreationOptions creationOptions) =>
        StartNew(factory, action, factory.CancellationToken, creationOptions, SchedulerOf(factory));

    public static Task StartNew(TaskFactory factory, Action action, CancellationToken cancellationToken,
        TaskCreationOptions creationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || action == null)
        {
            return factory.StartNew(action!, cancellationToken, creationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForTasks, antecedent: null, code =>
            factory.StartNew(() => code.Run(action), cancellationToken,
                code.Adapt(creationOptions), code.Scheduler));
    }

    public static Task StartNew(TaskFactory factory, Action<object?> action, object? state) =>
        StartNew(factory, action, state, factory.CancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task StartNew(TaskFactory factory, Action<object?> action, object? state,
        CancellationToken cancellationToken) =>
        StartNew(factory, action, state, cancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task StartNew(TaskFactory factory, Action<object?> action, object? state,
        TaskCreationOptions creationOptions) =>
        StartNew(factory, action, state, factory.CancellationToken, creationOptions, SchedulerOf(factory));

    public static Task StartNew(TaskFactory factory, Action<object?> action, object? state,
        CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || action == null)
        {
            return factory.StartNew(action!, state, cancellationToken, creationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForTasks, antecedent: null, code =>
            factory.StartNew(s => code.Run(() => LibraryCode.Call(action, s)), state, cancellationToken,
                code.Adapt(creationOptions), code.Scheduler));
    }

    public static Task<TResult> StartNew<TResult>(TaskFactory factory, Func<TResult> function) =>
        StartNew(factory, function, factory.CancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory factory, Func<TResult> function,
        CancellationToken cancellationToken) =>
        StartNew(factory, function, cancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory factory, Func<TResult> function,
        TaskCreationOptions creationOptions) =>
        StartNew(factory, function, factory.CancellationToken, creationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory factory, Func<TResult> function,
        CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || function == null)
        {
            return factory.StartNew(function!, cancellationToken, creationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForTasks, antecedent: null, code =>
            factory.StartNew(() => code.Run(function), cancellationToken,
                code.Adapt(creationOptions), code.Scheduler));
    }

    public static Task<TResult> StartNew<TResult>(TaskFactory factory, Func<object?, TResult> function,
        object? state) =>
        StartNew(factory, function, state, factory.CancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory factory, Func<object?, TResult> function, object? state,
        CancellationToken cancellationToken) =>
        StartNew(factory, function, state, cancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory factory, Func<object?, TResult> function, object? state,
        TaskCreationOptions creationOptions) =>
        StartNew(factory, function, state, factory.CancellationToken, creationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory factory, Func<object?, TResult> function, object? state,
        CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler)
    {
        if (FrayRuntime.ControlledContext() == null || function == null)
        {
            return factory.StartNew(function!, state, cancellationToken, creationOptions, scheduler);
        }
        return TaskCode.Create(scheduler, CarrierScheduler.ForTasks, antecedent: null, code =>
            factory.StartNew(s => code.Run(() => LibraryCode.Call(function, s)), state, cancellationToken,
                code.Adapt(creationOptions), code.Scheduler));
    }

    public static Task<TResult> StartNew<TResult>(TaskFactory<TResult> factory, Func<TResult> function) =>
        StartNew(factory, function, factory.CancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory<TResult> factory, Func<TResult> function,
        CancellationToken cancellationToken) =>
        StartNew(factory, function, cancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory<TResult> factory, Func<TResult> function,
        TaskCreationOptions creationOptions) =>
        StartNew(factory, function, factory.CancellationToken, creationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory<TResult> factory, Func<TResult> function,
        CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler) =>
        StartNew(Task.Factory, function, cancellationToken, creationOptions, scheduler);

    public static Task<TResult> StartNew<TResult>(TaskFactory<TResult> factory, Func<object?, TResult> function,
        object? state) =>
        StartNew(factory, function, state, factory.CancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory<TResult> factory, Func<object?, TResult> function,
        object? state, CancellationToken cancellationToken) =>
        StartNew(factory, function, state, cancellationToken, factory.CreationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory<TResult> factory, Func<object?, TResult> function,
        object? state, TaskCreationOptions creationOptions) =>
        StartNew(factory, function, state, factory.CancellationToken, creationOptions, SchedulerOf(factory));

    public static Task<TResult> StartNew<TResult>(TaskFactory<TResult> factory, Func<object?, TResult> function,
        object? state, CancellationToken cancellationToken, TaskCreationOptions creationOptions,
        TaskScheduler scheduler) =>
        StartNew(Task.Factory, function, state, cancellationToken, creationOptions, scheduler);
}
