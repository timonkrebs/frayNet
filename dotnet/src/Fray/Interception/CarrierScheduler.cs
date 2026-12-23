namespace Fray.Interception;

/// <summary>
/// Stands in for the default scheduler: a task that .NET queues runs on a
/// controlled thread of its own instead of one of the thread pool. When it is
/// queued is up to .NET, for example once the task that it continues has completed.
/// </summary>
internal sealed class CarrierScheduler : TaskScheduler
{
    public static readonly CarrierScheduler ForTasks = new("task-worker");
    public static readonly CarrierScheduler ForContinuations = new("continuation");

    /// <summary>Runs a task at once, on the thread that queues it.</summary>
    public static readonly CarrierScheduler Inline = new(null);

    private readonly string? _threadName;

    private CarrierScheduler(string? threadName) => _threadName = threadName;

    /// <summary>Whether user code would find its tasks on the default scheduler.</summary>
    public static bool IsDefault(TaskScheduler scheduler) =>
        scheduler == TaskScheduler.Default || scheduler is CarrierScheduler;

    protected override void QueueTask(Task task)
    {
        if (_threadName == null)
        {
            TryExecuteTask(task);
        }
        else if (FrayRuntime.ControlledContext() is { } runContext)
        {
            ControlledCarrier.Start(runContext, () => TryExecuteTask(task), _threadName,
                isPoolThread: !task.CreationOptions.HasFlag(TaskCreationOptions.LongRunning));
        }
        else if (FrayRuntime.CurrentThreadContext == null)
        {
            // It continues a task that a thread beyond Fray's control has completed.
            ThreadPool.UnsafeQueueUserWorkItem(_ => TryExecuteTask(task), null);
        }
        // Otherwise the execution is over.
    }

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => TryExecuteTask(task);

    protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
}
