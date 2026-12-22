using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Replacements for the task-parallel subset of <see cref="Task"/> and for
/// <see cref="TaskCompletionSource"/>, used by the IL rewriter. User code keeps
/// holding real <see cref="Task"/> objects: Fray decides when they run, on
/// dedicated carrier threads, and waits for them in the model, but how they end
/// is up to .NET. Tasks of rewritten <c>async</c> methods participate through
/// promise entries (see <see cref="ControlledAsync"/>).
/// </summary>
[Replaces(typeof(Task), typeof(Task<>), typeof(TaskCompletionSource), typeof(TaskCompletionSource<>))]
public static class ControlledTask
{
    /// <summary>
    /// Exists for every task that Fray can wait for: once the real task has
    /// completed, the threads that wait for it in the model are woken.
    /// </summary>
    private sealed class Entry
    {
        /// <summary>Greater than the number of every task that has completed before.</summary>
        public long CompletionNumber;

        // Set for tasks created by Delay, which have no carrier thread: when
        // the delay elapses, or NotTimed if it never does.
        public long? DelayDeadline;
        public TaskCompletionSource? DelayCompletion;
        public bool IsDelay => DelayDeadline.HasValue;
    }

    /// <summary>
    /// Runs real tasks on carrier threads. Queueing does nothing, because
    /// <see cref="StartCarrier"/> has to be called for each of them.
    /// </summary>
    private sealed class CarrierScheduler : TaskScheduler
    {
        public static readonly CarrierScheduler Instance = new();

        public void Execute(Task task) => TryExecuteTask(task);

        protected override void QueueTask(Task task)
        {
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    }

    // Code within the tasks must see the default scheduler as the current one, as in .NET.
    private const TaskCreationOptions RunOptions =
        TaskCreationOptions.DenyChildAttach | TaskCreationOptions.HideScheduler;

    private static readonly ConditionalWeakTable<Task, Entry> Entries = new();

    private static long _completedTasks;

    /// <summary>Registers a promise entry: a task completed by an explicit signal
    /// (async-method builder, TaskCompletionSource) rather than a carrier.</summary>
    internal static void EnsurePromiseEntry(Task task) => GetEntry(task);

    private static Entry GetEntry(Task task) => Entries.GetValue(task, _ => new Entry());

    private static void HasCompleted(Task task) =>
        GetEntry(task).CompletionNumber = Interlocked.Increment(ref _completedTasks);

    /// <summary>
    /// Wakes the model waiters of a promise that has completed, mirroring the
    /// completion protocol of a finishing controlled thread.
    /// </summary>
    internal static void CompletePromise(RunContext runContext, Task task)
    {
        HasCompleted(task);
        runContext.MonitorEnter(task, shouldRetry: true);
        runContext.ObjectPulse(task, all: true);
        runContext.MonitorExit(task);
    }

    /// <summary>
    /// Waits for a task in the model without surfacing its fault. The real task
    /// has completed afterwards and does not block anymore.
    /// </summary>
    internal static void JoinSilently(RunContext runContext, Task task)
    {
        if (!Join(runContext, task, BlockedOperation.NotTimed))
        {
            // Without a timeout, only the end of the execution ends the wait early.
            throw new TargetTerminateException();
        }
    }

    /// <summary>Returns whether the task has completed in time.</summary>
    private static bool Join(RunContext runContext, Task task, long blockedUntil)
    {
        RequireControlled(task);
        if (!Entries.TryGetValue(task, out var entry))
        {
            return true;
        }
        return entry.IsDelay
            ? DelayJoin(runContext, entry, blockedUntil)
            : ControlledThreadLifecycle.Join(runContext, task, () => task.IsCompleted, blockedUntil);
    }

    /// <summary>Waiting on an uncontrolled, unfinished task would stall the whole run.</summary>
    private static void RequireControlled(Task task)
    {
        if (!task.IsCompleted && !Entries.TryGetValue(task, out _))
        {
            throw new NotSupportedException(
                "Fray: cannot wait for a Task that was not created through a controlled API " +
                "(Task.Run/Task.Delay/TaskCompletionSource/async methods in rewritten code). " +
                "Uncontrolled task continuations are not supported.");
        }
    }

    // -----------------------------------------------------------------
    // Task.Run
    // -----------------------------------------------------------------

    public static Task Run(Action action) => Run(action, CancellationToken.None);

    public static Task Run(Action action, CancellationToken cancellationToken)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Task.Run(action, cancellationToken);
        }
        var task = Task.Factory.StartNew(action, cancellationToken, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, task, task, "task-worker");
    }

    public static Task<TResult> Run<TResult>(Func<TResult> function) => Run(function, CancellationToken.None);

    public static Task<TResult> Run<TResult>(Func<TResult> function, CancellationToken cancellationToken)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Task.Run(function, cancellationToken);
        }
        var task = Task.Factory.StartNew(function, cancellationToken, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, task, task, "task-worker");
    }

    public static Task Run(Func<Task?> function) => Run(function, CancellationToken.None);

    public static Task Run(Func<Task?> function, CancellationToken cancellationToken)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Task.Run(function, cancellationToken);
        }
        ArgumentNullException.ThrowIfNull(function);
        var outer = Task.Factory.StartNew(() => RunToEnd(runContext, function, FromException<object>)!,
            cancellationToken, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, outer, outer.Unwrap(), "task-worker");
    }

    public static Task<TResult> Run<TResult>(Func<Task<TResult>?> function) => Run(function, CancellationToken.None);

    public static Task<TResult> Run<TResult>(Func<Task<TResult>?> function, CancellationToken cancellationToken)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Task.Run(function, cancellationToken);
        }
        ArgumentNullException.ThrowIfNull(function);
        var outer = Task.Factory.StartNew(() => RunToEnd(runContext, function, FromException<TResult>)!,
            cancellationToken, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, outer, outer.Unwrap(), "task-worker");
    }

    /// <summary>
    /// Starts the carrier of <paramref name="work"/>, a task for the
    /// <see cref="CarrierScheduler"/>. Its end completes <paramref name="result"/>,
    /// the task that user code gets.
    /// </summary>
    private static TTask StartCarrier<TTask>(RunContext runContext, Task work, TTask result, string name)
        where TTask : Task
    {
        // Otherwise it was canceled before it could start.
        if (!result.IsCompleted)
        {
            EnsurePromiseEntry(result);
            ControlledCarrier.Start(runContext, result, () =>
            {
                CarrierScheduler.Instance.Execute(work);
                HasCompleted(result);
            }, name);
        }
        return result;
    }

    /// <summary>
    /// Runs an async delegate including everything it awaits. The returned task
    /// has completed, so unwrapping it takes effect at once, on this thread.
    /// </summary>
    private static TTask? RunToEnd<TTask>(RunContext runContext, Func<TTask?> function,
        Func<Exception, TTask> fromException) where TTask : Task
    {
        TTask? task;
        try
        {
            task = function();
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            return fromException(e);
        }
        if (task != null)
        {
            JoinSilently(runContext, task);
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

    // -----------------------------------------------------------------
    // Delay
    // -----------------------------------------------------------------

    public static Task Delay(int millisecondsDelay)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Task.Delay(millisecondsDelay);
        }
        return DelayCore(runContext, millisecondsDelay);
    }

    public static Task Delay(TimeSpan delay)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Task.Delay(delay);
        }
        return DelayCore(runContext, (long)delay.TotalMilliseconds);
    }

    private static Task DelayCore(RunContext runContext, long millisecondsDelay)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new Entry
        {
            DelayDeadline = runContext.DeadlineFor(millisecondsDelay),
            DelayCompletion = completion,
        };
        if (millisecondsDelay == 0)
        {
            completion.SetResult();
        }
        Entries.Add(completion.Task, entry);
        return completion.Task;
    }

    /// <summary>
    /// Waits for a delay to elapse, but not beyond <paramref name="blockedUntil"/>.
    /// Returns whether the delay has elapsed.
    /// </summary>
    private static bool DelayJoin(RunContext runContext, Entry entry, long blockedUntil)
    {
        var completion = entry.DelayCompletion!;
        if (!completion.Task.IsCompleted)
        {
            var deadline = entry.DelayDeadline!.Value;
            var elapsesInTime = deadline != BlockedOperation.NotTimed &&
                (blockedUntil == BlockedOperation.NotTimed || deadline <= blockedUntil);
            runContext.SleepUntil(elapsesInTime ? deadline : blockedUntil);
            if (elapsesInTime)
            {
                completion.TrySetResult();
            }
        }
        return completion.Task.IsCompleted;
    }

    // -----------------------------------------------------------------
    // Waiting
    // -----------------------------------------------------------------

    public static void Wait(Task task)
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            JoinSilently(runContext, task);
        }
        task.Wait();
    }

    public static bool Wait(Task task, int millisecondsTimeout)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return task.Wait(millisecondsTimeout);
        }
        // The real wait throws if the task has failed or was canceled.
        return Join(runContext, task, runContext.DeadlineFor(millisecondsTimeout)) && task.Wait(0);
    }

    public static TResult GetResult<TResult>(Task<TResult> task)
    {
        Wait(task);
        return task.Result;
    }

    public static void WaitAll(params Task[] tasks)
    {
        if (FrayRuntime.ControlledContext() is { } runContext && HasToWait(tasks))
        {
            foreach (var task in tasks)
            {
                JoinSilently(runContext, task);
            }
        }
        Task.WaitAll(tasks);
    }

    /// <summary>False also for arguments that .NET rejects at once.</summary>
    private static bool HasToWait(Task[]? tasks) =>
        tasks != null && !tasks.Contains(null) && tasks.Any(task => !task.IsCompleted);

    /// <summary>What <c>WaitAll(a, b)</c> means since .NET 9.</summary>
    public static void WaitAll(ReadOnlySpan<Task> tasks) => WaitAll(tasks.ToArray());

    /// <summary>What <c>WaitAll(list)</c> means since .NET 9.</summary>
    public static void WaitAll(IEnumerable<Task> tasks, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() == null)
        {
            Task.WaitAll(tasks.ToArray(), cancellationToken);
            return;
        }
        if (cancellationToken.CanBeCanceled)
        {
            throw new NotSupportedException("Fray: Task.WaitAll with a CancellationToken is not supported.");
        }
        WaitAll(tasks.ToArray());
    }

    /// <summary>What <c>WhenAll(a, b)</c> means since .NET 9.</summary>
    public static Task WhenAll(ReadOnlySpan<Task> tasks) => WhenAll(tasks.ToArray());

    public static Task WhenAll(IEnumerable<Task> tasks) => WhenAll(tasks.ToArray());

    public static Task WhenAll(params Task[] tasks)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null || !HasToWait(tasks))
        {
            return Task.WhenAll(tasks);
        }
        var children = (Task[])tasks.Clone();
        foreach (var child in children)
        {
            RequireControlled(child);
        }
        var completedBefore = Interlocked.Read(ref _completedTasks);
        var outer = Task.Factory.StartNew(() =>
        {
            foreach (var child in children)
            {
                JoinSilently(runContext, child);
            }
            // .NET collects the exceptions as the tasks complete, after those of
            // the tasks that were completed from the beginning.
            return Task.WhenAll(children.OrderBy(child => Math.Max(completedBefore,
                Entries.TryGetValue(child, out var entry) ? entry.CompletionNumber : 0)));
        }, CancellationToken.None, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, outer, outer.Unwrap(), "whenall-worker");
    }

    // -----------------------------------------------------------------
    // ContinueWith (single-argument overloads; scheduler/options/token
    // variants are not redirected and fail fast when waited on)
    // -----------------------------------------------------------------

    public static Task ContinueWith(Task task, Action<Task> continuationAction)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return task.ContinueWith(continuationAction);
        }
        ArgumentNullException.ThrowIfNull(continuationAction);
        return StartContinuation(runContext, task, () => continuationAction(task));
    }

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return task.ContinueWith(continuationFunction);
        }
        ArgumentNullException.ThrowIfNull(continuationFunction);
        return StartContinuation(runContext, task, () => continuationFunction(task));
    }

    public static Task ContinueWith<TAntecedent>(Task<TAntecedent> task, Action<Task<TAntecedent>> continuationAction)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return task.ContinueWith(continuationAction);
        }
        ArgumentNullException.ThrowIfNull(continuationAction);
        return StartContinuation(runContext, task, () => continuationAction(task));
    }

    public static Task<TResult> ContinueWith<TAntecedent, TResult>(Task<TAntecedent> task,
        Func<Task<TAntecedent>, TResult> continuationFunction)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return task.ContinueWith(continuationFunction);
        }
        ArgumentNullException.ThrowIfNull(continuationFunction);
        return StartContinuation(runContext, task, () => continuationFunction(task));
    }

    private static Task StartContinuation(RunContext runContext, Task antecedent, Action continuation)
    {
        var task = Task.Factory.StartNew(() =>
        {
            JoinSilently(runContext, antecedent);
            continuation();
        }, CancellationToken.None, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, task, task, "continuation");
    }

    private static Task<TResult> StartContinuation<TResult>(RunContext runContext, Task antecedent,
        Func<TResult> continuation)
    {
        var task = Task.Factory.StartNew(() =>
        {
            JoinSilently(runContext, antecedent);
            return continuation();
        }, CancellationToken.None, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, task, task, "continuation");
    }

    public static bool GetIsCompleted(Task task)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null || !Entries.TryGetValue(task, out var entry))
        {
            return task.IsCompleted;
        }
        if (entry.IsDelay && entry.DelayDeadline != BlockedOperation.NotTimed &&
            runContext.NowMs >= entry.DelayDeadline)
        {
            entry.DelayCompletion!.TrySetResult();
        }
        // A scheduling point: spin-waiting on IsCompleted must let the
        // scheduler run other threads.
        runContext.Yield();
        return task.IsCompleted;
    }

    // -----------------------------------------------------------------
    // TaskCompletionSource
    // -----------------------------------------------------------------

    public static Task GetTask(TaskCompletionSource source)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            EnsurePromiseEntry(source.Task);
        }
        return source.Task;
    }

    public static Task<TResult> GetTask<TResult>(TaskCompletionSource<TResult> source)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            EnsurePromiseEntry(source.Task);
        }
        return source.Task;
    }

    public static void SetResult(TaskCompletionSource source)
    {
        var runContext = FrayRuntime.ControlledContext();
        source.SetResult();
        if (runContext != null)
        {
            CompletePromise(runContext, source.Task);
        }
    }

    public static bool TrySetResult(TaskCompletionSource source)
    {
        var runContext = FrayRuntime.ControlledContext();
        var set = source.TrySetResult();
        if (set && runContext != null)
        {
            CompletePromise(runContext, source.Task);
        }
        return set;
    }

    public static void SetResult<TResult>(TaskCompletionSource<TResult> source, TResult result)
    {
        var runContext = FrayRuntime.ControlledContext();
        source.SetResult(result);
        if (runContext != null)
        {
            CompletePromise(runContext, source.Task);
        }
    }

    public static bool TrySetResult<TResult>(TaskCompletionSource<TResult> source, TResult result)
    {
        var runContext = FrayRuntime.ControlledContext();
        var set = source.TrySetResult(result);
        if (set && runContext != null)
        {
            CompletePromise(runContext, source.Task);
        }
        return set;
    }

    public static void SetException(TaskCompletionSource source, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        source.SetException(exception);
        if (runContext != null)
        {
            CompletePromise(runContext, source.Task);
        }
    }

    public static bool TrySetException(TaskCompletionSource source, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        var set = source.TrySetException(exception);
        if (set && runContext != null)
        {
            CompletePromise(runContext, source.Task);
        }
        return set;
    }

    public static void SetException<TResult>(TaskCompletionSource<TResult> source, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        source.SetException(exception);
        if (runContext != null)
        {
            CompletePromise(runContext, source.Task);
        }
    }

    public static bool TrySetException<TResult>(TaskCompletionSource<TResult> source, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        var set = source.TrySetException(exception);
        if (set && runContext != null)
        {
            CompletePromise(runContext, source.Task);
        }
        return set;
    }
}
