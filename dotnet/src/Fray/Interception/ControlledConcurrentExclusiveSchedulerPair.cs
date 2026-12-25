namespace Fray.Interception;

/// <summary>
/// Replacements for the constructors of <see cref="ConcurrentExclusiveSchedulerPair"/>,
/// used by the IL rewriter. .NET runs its tasks on another scheduler, by default on
/// the thread pool.
/// </summary>
[Replaces(typeof(ConcurrentExclusiveSchedulerPair))]
public static class ControlledConcurrentExclusiveSchedulerPair
{
    public static ConcurrentExclusiveSchedulerPair Create() => Create(TaskScheduler.Default);

    /// <summary>By default, as many tasks as the machine has processors can run at the same time.</summary>
    public static ConcurrentExclusiveSchedulerPair Create(TaskScheduler taskScheduler) =>
        Create(taskScheduler, FrayRuntime.ControlledContext()?.ProcessorCount ?? Environment.ProcessorCount);

    public static ConcurrentExclusiveSchedulerPair Create(TaskScheduler taskScheduler, int maxConcurrencyLevel) =>
        new(InsteadOf(taskScheduler), maxConcurrencyLevel);

    public static ConcurrentExclusiveSchedulerPair Create(TaskScheduler taskScheduler, int maxConcurrencyLevel,
        int maxItemsPerTask) =>
        new(InsteadOf(taskScheduler), maxConcurrencyLevel, maxItemsPerTask);

    /// <summary>Also outside of a test, because it may be used in one later.</summary>
    private static TaskScheduler InsteadOf(TaskScheduler scheduler) =>
        scheduler == TaskScheduler.Default ? CarrierScheduler.ForTasks : scheduler;
}
