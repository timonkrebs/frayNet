using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Runs the same code on several threads, as long as there is something to do for another
/// one. This is how <see cref="Parallel"/> works in .NET as well: the first one is the calling
/// thread, tasks do the rest, and each of them starts the next one.
/// </summary>
internal sealed class TaskReplicator
{
    /// <summary>More than that only make bugs harder to find, even if the test allows them.</summary>
    private const int MaxInitialThreads = 8;

    /// <summary>If nobody gets on, the thread pool of .NET adds another one after this time.</summary>
    private const int InjectionDelayMs = 500;

    /// <summary>If so many of them do not get on, another one does not help.</summary>
    private const int MaxInjectedThreads = 100;

    private readonly RunContext _runContext;
    private readonly TaskScheduler _scheduler;
    private readonly Action _code;
    private readonly Func<bool> _hasWork;
    private readonly bool _stopsOnFailure;
    private readonly int _initialThreads;
    private readonly int _maxThreads;
    private readonly Queue<Task> _tasks = new();
    private readonly List<Exception> _exceptions = new();
    private int _threads;
    private int _runningThreads;
    private bool _isOver;

    /// <summary>Starts the next one, which waits for a thread of the pool.</summary>
    private ModelTimer? _injection;

    /// <param name="hasWork">Whether another thread is of any use.</param>
    /// <param name="stopsOnFailure">Whether no other threads start once one of them has failed.</param>
    public TaskReplicator(RunContext runContext, ParallelSettings settings, Action code, Func<bool> hasWork,
        bool stopsOnFailure)
    {
        _runContext = runContext;
        _scheduler = settings.Scheduler;
        _code = code;
        _hasWork = hasWork;
        _stopsOnFailure = stopsOnFailure;
        _maxThreads = settings.MaxThreads ?? int.MaxValue;
        _initialThreads = Math.Min(settings.MaxThreads ?? runContext.ProcessorCount, MaxInitialThreads);
    }

    /// <summary>Returns when all threads are done. Throws what they have thrown.</summary>
    public void Run()
    {
        try
        {
            ControlledTaskCreation.RunSynchronously(CreateTask(), _scheduler);
            while (_tasks.TryDequeue(out var task))
            {
                ControlledTask.Wait(task);
            }
        }
        finally
        {
            _isOver = true;
            _injection?.Stop();
        }
        if (_exceptions.Count > 0)
        {
            throw new AggregateException(_exceptions);
        }
    }

    private Task CreateTask()
    {
        _threads++;
        _runningThreads++;
        var task = ControlledTaskCreation.Create(Execute);
        _tasks.Enqueue(task);
        return task;
    }

    private void Execute()
    {
        if (_runningThreads < _initialThreads)
        {
            StartNext();
        }
        else if (_threads < _maxThreads && _runningThreads < MaxInjectedThreads)
        {
            _injection = ControlledCarrier.StartAt(_runContext, _runContext.DeadlineFor(InjectionDelayMs),
                () => !_isOver, StartNext, "thread-injection", () => DeadlineKind.Pause);
        }
        try
        {
            _code();
            _isOver = true;
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            _exceptions.Add(e);
            _isOver |= _stopsOnFailure;
        }
        _runningThreads--;
        if (_injection != null)
        {
            StartNext();
        }
    }

    private void StartNext()
    {
        _injection?.Stop();
        _injection = null;
        if (!_isOver && _threads < _maxThreads && _hasWork())
        {
            ControlledTaskCreation.Start(CreateTask(), _scheduler);
        }
    }
}

/// <summary>What the <see cref="ParallelOptions"/> mean.</summary>
internal sealed class ParallelSettings
{
    public readonly TaskScheduler Scheduler;

    /// <summary>Null if it depends on the machine.</summary>
    public readonly int? MaxThreads;

    public ParallelSettings(ParallelOptions options)
    {
        Scheduler = options.TaskScheduler ?? TaskScheduler.Current;
        MaxThreads = options.MaxDegreeOfParallelism == -1 ? null : options.MaxDegreeOfParallelism;
        var limit = Scheduler.MaximumConcurrencyLevel;
        if (limit is > 0 and < int.MaxValue)
        {
            MaxThreads = Math.Min(limit, MaxThreads ?? limit);
        }
    }
}
