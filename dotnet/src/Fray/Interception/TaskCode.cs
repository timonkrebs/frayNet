using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// The code that a test passes to a task. When it has ended, others get a turn
/// before the task has completed. It does not notice on which scheduler it runs.
/// </summary>
internal sealed class TaskCode
{
    private readonly bool _runsOnCarrier;
    private readonly bool _isUncontrolled;
    private readonly bool _mustNotRunInline;
    private bool _hidesScheduler;
    private Task? _task;

    /// <summary>For a task that is started later.</summary>
    public TaskCode()
    {
    }

    private TaskCode(TaskScheduler scheduler, CarrierScheduler carriers, Task? antecedent)
    {
        _runsOnCarrier = scheduler == TaskScheduler.Default;
        Scheduler = _runsOnCarrier ? carriers : scheduler;
        _isUncontrolled = !_runsOnCarrier && scheduler != null && !IsControlled(scheduler);
        if (antecedent != null)
        {
            var controlled = ControlledTask.Controlled(antecedent);
            ControlledTask.BeforeContinuation(controlled);
            // The stand-in for a task does not have its options.
            _mustNotRunInline = !controlled.IsCompleted &&
                antecedent.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>
    /// Creates a task that runs as soon as it does not have to wait for anything. Nobody else can do anything in the
    /// meantime, unless the scheduler belongs to the test or to a library.
    /// </summary>
    /// <param name="scheduler">Null is left to .NET, which rejects it.</param>
    /// <param name="carriers">Used instead of the default scheduler.</param>
    /// <param name="antecedent">What the task has to wait for.</param>
    /// <param name="create">Has to use the scheduler and the options of its argument.</param>
    public static TTask Create<TTask>(TaskScheduler scheduler, CarrierScheduler carriers, Task? antecedent,
        Func<TaskCode, TTask> create) where TTask : Task
    {
        using var call = RunContext.BeginCall();
        var code = new TaskCode(scheduler, carriers, antecedent);
        return code.Of(code._runsOnCarrier ? create(code) : LibraryCode.Call(create, code));
    }

    /// <summary>The schedulers of a library use threads that Fray does not know, those of .NET itself do not.</summary>
    private static bool IsControlled(TaskScheduler scheduler)
    {
        var assembly = scheduler.GetType().Assembly;
        return assembly == typeof(TaskScheduler).Assembly ||
            assembly.IsDefined(typeof(FrayRewrittenAttribute), inherit: false);
    }

    public TaskScheduler Scheduler { get; } = null!;

    /// <summary>The options for the real task.</summary>
    public TaskCreationOptions Adapt(TaskCreationOptions options)
    {
        _hidesScheduler = _runsOnCarrier && !options.HasFlag(TaskCreationOptions.HideScheduler);
        return _hidesScheduler ? options | TaskCreationOptions.HideScheduler : options;
    }

    /// <inheritdoc cref="Adapt(TaskCreationOptions)"/>
    public TaskContinuationOptions Adapt(TaskContinuationOptions options)
    {
        if (_mustNotRunInline)
        {
            options &= ~TaskContinuationOptions.ExecuteSynchronously;
        }
        _hidesScheduler = _runsOnCarrier && !options.HasFlag(TaskContinuationOptions.HideScheduler);
        return _hidesScheduler ? options | TaskContinuationOptions.HideScheduler : options;
    }

    public void Run(Action code)
    {
        try
        {
            LibraryCode.Call(code);
        }
        finally
        {
            HasEnded();
        }
    }

    public TResult Run<TResult>(Func<TResult> code)
    {
        try
        {
            return LibraryCode.Call(code);
        }
        finally
        {
            HasEnded();
        }
    }

    public void HasEnded()
    {
        // Without a task, the code has run before anybody could know it.
        if (_task != null)
        {
            ControlledTask.BeforeCompletion(_task);
        }
    }

    /// <summary>Has to be called with the task that the test gets.</summary>
    public TTask Of<TTask>(TTask task) where TTask : Task
    {
        using var call = RunContext.BeginCall();
        _task = task;
        return _isUncontrolled ? task : ControlledTask.Track(task, _hidesScheduler);
    }
}
