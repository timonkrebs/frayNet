using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Contexts;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="Task"/>, used by the IL rewriter.
/// The tasks are real: .NET decides when they run, how they end and what this sets
/// off. Fray only provides the threads (see <see cref="CarrierScheduler"/>), waits in
/// the model, and adds scheduling points.
/// </summary>
[Replaces(typeof(Task), typeof(Task<>))]
public static class ControlledTask
{
    /// <summary>Exists for every task that Fray can wait for, because threads under its control complete it.</summary>
    private sealed class Entry
    {
        /// <summary>Whether its completion wakes the threads that wait for it.</summary>
        public bool WakesThreads;

        /// <summary>Whether Fray has added <see cref="TaskCreationOptions.HideScheduler"/>.</summary>
        public bool HidesScheduler;

        /// <summary>Whether its completion calls a scheduler that the test implements.</summary>
        public bool CallsScheduler;
    }

    private static readonly ConditionalWeakTable<Task, Entry> Entries = new();

    /// <summary>For tasks that threads under Fray's control complete. It fails to wait for others.</summary>
    internal static TTask Track<TTask>(TTask task, bool hidesScheduler = false) where TTask : Task
    {
        Entries.GetValue(task, _ => new Entry { HidesScheduler = hidesScheduler });
        return task;
    }

    /// <summary>
    /// A scheduling point if others know the task: they may notice that it has not
    /// completed yet, even after the last operation of its code.
    /// </summary>
    internal static void BeforeCompletion(Task task)
    {
        if (Entries.TryGetValue(task, out _))
        {
            FrayRuntime.ControlledContext()?.BeforeObjectOperation(task, MemoryOpType.MemoryWrite);
        }
    }

    /// <summary>
    /// A scheduling point: whether the task has already completed can decide on
    /// which thread its continuation runs.
    /// </summary>
    internal static void BeforeContinuation(Task task, bool callsScheduler)
    {
        if (IsPending(task))
        {
            FrayRuntime.ControlledContext()?.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
            RequireControlled(task).CallsScheduler |= callsScheduler;
        }
    }

    /// <summary>
    /// Waits for a task in the model without surfacing its fault. The real task
    /// has completed afterwards and does not block anymore.
    /// </summary>
    internal static void JoinSilently(RunContext runContext, Task task) =>
        Join(runContext, task, BlockedOperation.NotTimed, CancellationToken.None);

    /// <summary>Returns whether the task has completed in time.</summary>
    private static bool Join(RunContext runContext, Task task, long blockedUntil, CancellationToken cancellationToken)
    {
        if (!task.IsCompleted)
        {
            if (blockedUntil != BlockedOperation.NotTimed || cancellationToken.CanBeCanceled)
            {
                // It depends on the others whether the task completes in time.
                runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
            }
            else
            {
                RunInline(task);
            }
        }
        return Await(runContext, task, ResourceType.Task, blockedUntil, cancellationToken);
    }

    /// <summary>
    /// If a thread waits for a task, .NET asks its scheduler whether the task can run
    /// right there. The thread pool agrees at most for tasks that this thread has queued.
    /// </summary>
    private static void RunInline(Task task)
    {
        if (!task.IsCompleted && SchedulerOf(task) is { } scheduler and not CarrierScheduler &&
            scheduler != TaskScheduler.Default)
        {
            TryRunInline(task);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_taskScheduler")]
    private static extern ref TaskScheduler? SchedulerOf(Task task);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WrappedTryRunInline")]
    private static extern bool TryRunInline(Task task);

    /// <summary>Like <see cref="JoinSilently"/>, for code that would not block a thread.</summary>
    internal static bool Await(RunContext runContext, Task task, ResourceType type = ResourceType.Task,
        long blockedUntil = BlockedOperation.NotTimed, CancellationToken cancellationToken = default)
    {
        if (!task.IsCompleted)
        {
            var entry = RequireControlled(task);
            if (!entry.WakesThreads)
            {
                entry.WakesThreads = true;
                // Without ExecuteSynchronously, this happens before any code of the
                // test that the completion runs, as with the threads that .NET wakes.
                task.ContinueWith(_ => FrayRuntime.ControlledContext()?.Wake(task), CancellationToken.None,
                    TaskContinuationOptions.None, CarrierScheduler.Inline);
            }
        }
        return runContext.WaitUntil(task, type, () => task.IsCompleted, blockedUntil, cancellationToken);
    }

    /// <summary>
    /// For methods of .NET that react to the end of the task. If the thread that
    /// completes the task must not do so, .NET would use the real thread pool.
    /// </summary>
    internal static Task KeepOffThreadPool(Task task)
    {
        RequireControlled(task);
        return task.IsCompleted || !task.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously)
            ? task
            : task.ContinueWith(completed => completed, CancellationToken.None, TaskContinuationOptions.None,
                CarrierScheduler.ForContinuations).Unwrap();
    }

    /// <inheritdoc cref="KeepOffThreadPool(Task)"/>
    internal static Task<TResult> KeepOffThreadPool<TResult>(Task<TResult> task)
    {
        RequireControlled(task);
        return task.IsCompleted || !task.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously)
            ? task
            : task.ContinueWith(completed => completed, CancellationToken.None, TaskContinuationOptions.None,
                CarrierScheduler.ForContinuations).Unwrap();
    }

    /// <summary>
    /// For what .NET itself does when a task has completed. The thread that completes
    /// it does so, unless the task does not want that. Until then, others can already see
    /// that the task has completed.
    /// </summary>
    /// <param name="changed">What the reaction changes.</param>
    internal static void OnCompletion(Task task, object changed, Action reaction)
    {
        RequireControlled(task);
        void React()
        {
            try
            {
                FrayRuntime.ControlledContext()?.BeforeObjectOperation(changed, MemoryOpType.MemoryWrite);
            }
            catch (TargetTerminateException)
            {
                return; // The thread notices it again after the completion.
            }
            reaction();
        }
        task.ContinueWith(_ => React(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.HideScheduler,
            task.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously)
                ? CarrierScheduler.ForContinuations
                : CarrierScheduler.Inline);
    }

    /// <summary>Whether a thread under Fray's control will complete the task.</summary>
    internal static bool IsPending(Task task) => !task.IsCompleted && TryFind(task, out _);

    private static bool TryFind(Task task, [NotNullWhen(true)] out Entry? entry)
    {
        if (!Entries.TryGetValue(task, out entry) && !task.IsCompleted && ValueTaskSources.IsOfAsyncLinq(task))
        {
            entry = Entries.GetValue(task, _ => new Entry());
        }
        return entry != null;
    }

    /// <summary>Returns the task. Throws if no thread under Fray's control will complete it.</summary>
    internal static Task RequireControl(Task task)
    {
        RequireControlled(task);
        return task;
    }

    /// <summary>Waiting on an uncontrolled, unfinished task would stall the whole run.</summary>
    private static Entry RequireControlled(Task task)
    {
        if (!TryFind(task, out var entry) && !task.IsCompleted)
        {
            throw UncontrolledCode.Reject(
                "Fray: cannot wait for a Task that was not created through a controlled API " +
                "(Task.Run/Task.Delay/TaskCompletionSource/async methods in rewritten code). " +
                "If a library has returned it, it may help to rewrite that library as well, " +
                "such as xunit.assert.dll for Assert.ThrowsAsync.");
        }
        return entry ?? new Entry();
    }

    // -----------------------------------------------------------------
    // Task.Run
    // -----------------------------------------------------------------

    public static Task Run(Action action) => Run(action, CancellationToken.None);

    public static Task Run(Action action, CancellationToken cancellationToken) =>
        ControlledTaskFactory.StartNew(Task.Factory, action, cancellationToken, TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);

    public static Task<TResult> Run<TResult>(Func<TResult> function) => Run(function, CancellationToken.None);

    public static Task<TResult> Run<TResult>(Func<TResult> function, CancellationToken cancellationToken) =>
        ControlledTaskFactory.StartNew(Task.Factory, function, cancellationToken, TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);

    public static Task Run(Func<Task?> function) => Run(function, CancellationToken.None);

    public static Task Run(Func<Task?> function, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() == null || function == null || cancellationToken.IsCancellationRequested)
        {
            return Task.Run(function!, cancellationToken);
        }
        var code = new TaskCode(TaskScheduler.Default, CarrierScheduler.ForTasks);
        return code.Of(Task.Factory.StartNew(
            () => RunAsync(code, function, FromException<object>) is { } task ? KeepOffThreadPool(task) : null!,
            cancellationToken, code.Adapt(TaskCreationOptions.DenyChildAttach), code.Scheduler).Unwrap());
    }

    public static Task<TResult> Run<TResult>(Func<Task<TResult>?> function) => Run(function, CancellationToken.None);

    public static Task<TResult> Run<TResult>(Func<Task<TResult>?> function, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() == null || function == null || cancellationToken.IsCancellationRequested)
        {
            return Task.Run(function!, cancellationToken);
        }
        var code = new TaskCode(TaskScheduler.Default, CarrierScheduler.ForTasks);
        return code.Of(Task.Factory.StartNew(
            () => RunAsync(code, function, FromException<TResult>) is { } task ? KeepOffThreadPool(task) : null!,
            cancellationToken, code.Adapt(TaskCreationOptions.DenyChildAttach), code.Scheduler).Unwrap());
    }

    /// <summary>Runs an async delegate up to the point where it has to wait.</summary>
    private static TTask? RunAsync<TTask>(TaskCode code, Func<TTask?> function, Func<Exception, TTask> fromException)
        where TTask : Task
    {
        TTask? task;
        try
        {
            task = function();
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            task = fromException(e);
        }
        if (task is not { IsCompleted: false })
        {
            code.HasEnded();
        }
        return task;
    }

    /// <summary>
    /// What an async method that throws returns. Unlike <see cref="Task.FromException(Exception)"/>,
    /// it is canceled if the exception says so.
    /// </summary>
    private static Task<TResult> FromException<TResult>(Exception exception)
    {
        var builder = AsyncTaskMethodBuilder<TResult>.Create();
        builder.SetException(exception);
        return builder.Task;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_stateFlags")]
    private static extern ref int StateFlags(Task task);

    /// <summary>
    /// Adds <see cref="TaskCreationOptions.HideScheduler"/> to a task that is about to
    /// start. Before that, nobody knows on which scheduler it will run.
    /// </summary>
    internal static void HideScheduler(Task task)
    {
        if (task.Status == TaskStatus.Created && !task.CreationOptions.HasFlag(TaskCreationOptions.HideScheduler))
        {
            Interlocked.Or(ref StateFlags(task), (int)TaskCreationOptions.HideScheduler);
            RequireControlled(task).HidesScheduler = true;
        }
    }

    public static TaskCreationOptions GetCreationOptions(Task task) =>
        Entries.TryGetValue(task, out var entry) && entry.HidesScheduler
            ? task.CreationOptions & ~TaskCreationOptions.HideScheduler
            : task.CreationOptions;

    // -----------------------------------------------------------------
    // Delay
    // -----------------------------------------------------------------

    private static readonly CancellationToken Canceled = new(canceled: true);

    public static Task Delay(int millisecondsDelay) => Delay(millisecondsDelay, CancellationToken.None);

    public static Task Delay(int millisecondsDelay, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return Task.Delay(millisecondsDelay, cancellationToken);
        }
        // Rejects what .NET rejects, but does not start anything.
        _ = Task.Delay(millisecondsDelay, Canceled);
        return Delay(runContext, millisecondsDelay, cancellationToken);
    }

    public static Task Delay(TimeSpan delay) => Delay(delay, CancellationToken.None);

    public static Task Delay(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return Task.Delay(delay, cancellationToken);
        }
        _ = Task.Delay(delay, Canceled);
        return Delay(runContext, (long)delay.TotalMilliseconds, cancellationToken);
    }

    public static Task Delay(TimeSpan delay, TimeProvider timeProvider) =>
        Delay(delay, timeProvider, CancellationToken.None);

    public static Task Delay(TimeSpan delay, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        ControlledTimeProvider.IsSystem(timeProvider)
            ? Delay(delay, cancellationToken)
            : Track(Task.Delay(delay, timeProvider, cancellationToken));

    private static Task Delay(RunContext runContext, long milliseconds, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }
        if (milliseconds == 0)
        {
            return Task.CompletedTask;
        }
        // The timer must not run any code of the test.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = Entries.GetValue(completion.Task, _ => new Entry());
        // Somebody may cancel it at the same time.
        void Complete() => completion.TrySetResult();
        ModelTimer? timer = null;
        var cancellation = cancellationToken.UnsafeRegister(_ =>
        {
            if (FrayRuntime.ControlledContext() == runContext)
            {
                BeforeCompletion(completion.Task);
                if (completion.TrySetCanceled(cancellationToken))
                {
                    timer?.Stop();
                }
            }
        }, null);
        if (milliseconds != Timeout.Infinite)
        {
            timer = ControlledCarrier.StartAt(runContext, runContext.DeadlineFor(milliseconds), () =>
            {
                cancellation.Unregister();
                if (!entry.CallsScheduler)
                {
                    Complete();
                }
                return entry.CallsScheduler;
            }, Complete, "delay");
        }
        return completion.Task;
    }

    // -----------------------------------------------------------------
    // Waiting
    // -----------------------------------------------------------------

    public static void Wait(Task task) => Wait(task, Timeout.Infinite, CancellationToken.None);

    public static void Wait(Task task, CancellationToken cancellationToken) =>
        Wait(task, Timeout.Infinite, cancellationToken);

    public static bool Wait(Task task, int millisecondsTimeout) =>
        Wait(task, millisecondsTimeout, CancellationToken.None);

    public static bool Wait(Task task, TimeSpan timeout) => Wait(task, timeout, CancellationToken.None);

    public static bool Wait(Task task, TimeSpan timeout, CancellationToken cancellationToken) =>
        Wait(task, timeout.ToMilliseconds(), cancellationToken);

    public static bool Wait(Task task, int millisecondsTimeout, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return task.Wait(millisecondsTimeout, cancellationToken);
        }
        if (millisecondsTimeout == 0)
        {
            // Does not even look at the token.
            GetIsCompleted(task);
        }
        else if (!Join(runContext, task, runContext.DeadlineFor(millisecondsTimeout), cancellationToken))
        {
            return false;
        }
        // Throws if the task has failed or was canceled.
        return task.Wait(0, cancellationToken);
    }

    public static TResult GetResult<TResult>(Task<TResult> task)
    {
        Wait(task);
        return task.Result;
    }

    public static void WaitAll(params Task[] tasks) => WaitAll(tasks, Timeout.Infinite, CancellationToken.None);

    public static void WaitAll(Task[] tasks, CancellationToken cancellationToken) =>
        WaitAll(tasks, Timeout.Infinite, cancellationToken);

    public static bool WaitAll(Task[] tasks, int millisecondsTimeout) =>
        WaitAll(tasks, millisecondsTimeout, CancellationToken.None);

    public static bool WaitAll(Task[] tasks, TimeSpan timeout) => WaitAll(tasks, timeout.ToMilliseconds());

    public static bool WaitAll(Task[] tasks, int millisecondsTimeout, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is { } runContext && HasToWait(tasks) &&
            millisecondsTimeout >= Timeout.Infinite)
        {
            var blockedUntil = runContext.DeadlineFor(millisecondsTimeout);
            if (blockedUntil == BlockedOperation.NotTimed && !cancellationToken.CanBeCanceled)
            {
                // The first ones may need the last ones to complete.
                for (var i = tasks.Length - 1; i >= 0; i--)
                {
                    RunInline(tasks[i]);
                }
            }
            // Whatever is still missing in the end is missing for good.
            millisecondsTimeout = 0;
            if (!tasks.All(task => Join(runContext, task, blockedUntil, cancellationToken)))
            {
                return false;
            }
        }
        return Task.WaitAll(tasks, millisecondsTimeout, cancellationToken);
    }

    /// <summary>False also for arguments that .NET rejects at once.</summary>
    internal static bool HasToWait(Task[]? tasks) =>
        tasks != null && !tasks.Contains(null) && tasks.Any(task => !task.IsCompleted);

    /// <summary>What <c>WaitAll(a, b)</c> means since .NET 9.</summary>
    public static void WaitAll(ReadOnlySpan<Task> tasks) => WaitAll(tasks.ToArray());

    /// <summary>What <c>WaitAll(list)</c> means since .NET 9.</summary>
    public static void WaitAll(IEnumerable<Task> tasks, CancellationToken cancellationToken) =>
        WaitAll(tasks?.ToArray()!, cancellationToken);

    public static int WaitAny(params Task[] tasks) => WaitAny(tasks, Timeout.Infinite, CancellationToken.None);

    public static int WaitAny(Task[] tasks, CancellationToken cancellationToken) =>
        WaitAny(tasks, Timeout.Infinite, cancellationToken);

    public static int WaitAny(Task[] tasks, int millisecondsTimeout) =>
        WaitAny(tasks, millisecondsTimeout, CancellationToken.None);

    public static int WaitAny(Task[] tasks, TimeSpan timeout) => WaitAny(tasks, timeout.ToMilliseconds());

    public static int WaitAny(Task[] tasks, int millisecondsTimeout, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || ControlledTaskCombinators.FirstOf(tasks) is not { } first)
        {
            return Task.WaitAny(tasks, millisecondsTimeout, cancellationToken);
        }
        return Wait(first, millisecondsTimeout, cancellationToken) ? Array.IndexOf(tasks, first.Result) : -1;
    }

    // -----------------------------------------------------------------
    // WaitAsync
    // -----------------------------------------------------------------

    public static Task WaitAsync(Task task, CancellationToken cancellationToken) =>
        WaitAsync(task, Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken);

    public static Task WaitAsync(Task task, TimeSpan timeout) =>
        WaitAsync(task, timeout, TimeProvider.System, CancellationToken.None);

    public static Task WaitAsync(Task task, TimeSpan timeout, TimeProvider timeProvider) =>
        WaitAsync(task, timeout, timeProvider, CancellationToken.None);

    public static Task WaitAsync(Task task, TimeSpan timeout, CancellationToken cancellationToken) =>
        WaitAsync(task, timeout, TimeProvider.System, cancellationToken);

    public static Task WaitAsync(Task task, TimeSpan timeout, TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        HasToWait(task, timeout, cancellationToken, out var runContext)
            ? Track(KeepOffThreadPool(task).WaitAsync(timeout, CarrierTime.InsteadOf(timeProvider, runContext),
                cancellationToken))
            : task.WaitAsync(timeout, timeProvider, cancellationToken);

    public static Task<TResult> WaitAsync<TResult>(Task<TResult> task, CancellationToken cancellationToken) =>
        WaitAsync(task, Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken);

    public static Task<TResult> WaitAsync<TResult>(Task<TResult> task, TimeSpan timeout) =>
        WaitAsync(task, timeout, TimeProvider.System, CancellationToken.None);

    public static Task<TResult> WaitAsync<TResult>(Task<TResult> task, TimeSpan timeout, TimeProvider timeProvider) =>
        WaitAsync(task, timeout, timeProvider, CancellationToken.None);

    public static Task<TResult> WaitAsync<TResult>(Task<TResult> task, TimeSpan timeout,
        CancellationToken cancellationToken) =>
        WaitAsync(task, timeout, TimeProvider.System, cancellationToken);

    public static Task<TResult> WaitAsync<TResult>(Task<TResult> task, TimeSpan timeout, TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        HasToWait(task, timeout, cancellationToken, out var runContext)
            ? Track(KeepOffThreadPool(task).WaitAsync(timeout, CarrierTime.InsteadOf(timeProvider, runContext),
                cancellationToken))
            : task.WaitAsync(timeout, timeProvider, cancellationToken);

    /// <summary>If not, .NET returns the task itself.</summary>
    private static bool HasToWait(Task task, TimeSpan timeout, CancellationToken cancellationToken,
        [NotNullWhen(true)] out RunContext? runContext)
    {
        runContext = FrayRuntime.ControlledContext();
        if (runContext == null || task.IsCompleted ||
            (timeout == Timeout.InfiniteTimeSpan && !cancellationToken.CanBeCanceled))
        {
            return false;
        }
        runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
        return !task.IsCompleted;
    }

    /// <summary>For methods of .NET that start a timer. When it elapses, a controlled thread does the rest.</summary>
    private sealed class CarrierTime : TimeProvider
    {
        private readonly RunContext _runContext;

        private CarrierTime(RunContext runContext) => _runContext = runContext;

        public static TimeProvider InsteadOf(TimeProvider timeProvider, RunContext runContext) =>
            ControlledTimeProvider.IsSystem(timeProvider) ? new CarrierTime(runContext) : timeProvider;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new Timer(ControlledCarrier.StartAt(_runContext, _runContext.DeadlineFor((long)dueTime.TotalMilliseconds),
                () => true, () => callback(state), "timeout"));

        private sealed class Timer : ITimer
        {
            private readonly ModelTimer _timer;

            public Timer(ModelTimer timer) => _timer = timer;

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => _timer.Stop();

            public ValueTask DisposeAsync()
            {
                Dispose();
                return default;
            }
        }
    }

    // -----------------------------------------------------------------
    // Looking at a task
    // -----------------------------------------------------------------

    public static bool GetIsCompleted(Task task)
    {
        BeforeLooking(task);
        return task.IsCompleted;
    }

    public static bool GetIsCompletedSuccessfully(Task task)
    {
        BeforeLooking(task);
        return task.IsCompletedSuccessfully;
    }

    public static bool GetIsFaulted(Task task)
    {
        BeforeLooking(task);
        return task.IsFaulted;
    }

    public static bool GetIsCanceled(Task task)
    {
        BeforeLooking(task);
        return task.IsCanceled;
    }

    public static TaskStatus GetStatus(Task task)
    {
        BeforeLooking(task);
        return task.Status;
    }

    public static AggregateException? GetException(Task task)
    {
        BeforeLooking(task);
        return task.Exception;
    }

    /// <summary>A scheduling point unless the task has completed. Until then, a loop can look again and again.</summary>
    internal static void BeforeLooking(Task task)
    {
        if (IsPending(task) && FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
            runContext.Polled(task.IsCompleted);
        }
    }
}
