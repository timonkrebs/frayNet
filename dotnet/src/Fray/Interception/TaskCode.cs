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

    /// <param name="scheduler">Null is left to .NET, which rejects it.</param>
    /// <param name="carriers">Used instead of the default scheduler.</param>
    /// <param name="antecedent">What the task has to wait for before it can run.</param>
    public TaskCode(TaskScheduler scheduler, CarrierScheduler carriers, Task? antecedent = null)
    {
        _runsOnCarrier = scheduler == TaskScheduler.Default;
        Scheduler = _runsOnCarrier ? carriers : scheduler;
        _isUncontrolled = !_runsOnCarrier && scheduler != null && !IsControlled(scheduler);
        if (antecedent != null)
        {
            var controlled = ControlledTask.Controlled(antecedent);
            ControlledTask.BeforeContinuation(controlled, callsScheduler: !_runsOnCarrier);
            // The stand-in for a task does not have its options.
            _mustNotRunInline = !controlled.IsCompleted &&
                antecedent.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously);
        }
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
            code();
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
            return code();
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
        _task = task;
        return _isUncontrolled ? task : ControlledTask.Track(task, _hidesScheduler);
    }
}
