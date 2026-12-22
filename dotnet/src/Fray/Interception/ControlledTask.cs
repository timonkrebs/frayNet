using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Contexts;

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

    /// <summary>
    /// A scheduling point if others know the task: they may notice that it has not
    /// completed yet, even after the last operation of its code.
    /// </summary>
    internal static void BeforeCompletion(RunContext runContext, Task task)
    {
        if (Entries.TryGetValue(task, out _))
        {
            runContext.BeforeObjectOperation(task, MemoryOpType.MemoryWrite);
        }
    }

    /// <summary>Has to be called once the real task has completed: wakes the threads that wait for it.</summary>
    internal static void HasCompleted(RunContext runContext, Task task)
    {
        GetEntry(task).CompletionNumber = Interlocked.Increment(ref _completedTasks);
        runContext.Wake(task);
    }

    /// <summary>
    /// Waits for a task in the model without surfacing its fault. The real task
    /// has completed afterwards and does not block anymore.
    /// </summary>
    internal static void JoinSilently(RunContext runContext, Task task) => Join(runContext, task, Timeout.Infinite);

    /// <summary>Returns whether the task has completed in time.</summary>
    private static bool Join(RunContext runContext, Task task, int millisecondsTimeout)
    {
        var blockedUntil = runContext.DeadlineFor(millisecondsTimeout);
        RequireControlled(task);
        if (!task.IsCompleted && millisecondsTimeout != Timeout.Infinite)
        {
            // It depends on the others whether the task completes in time.
            runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
        }
        return runContext.WaitUntil(task, ResourceType.Task, () => task.IsCompleted, blockedUntil);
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
        ArgumentNullException.ThrowIfNull(action);
        return StartNew(runContext, action, cancellationToken, "task-worker");
    }

    public static Task<TResult> Run<TResult>(Func<TResult> function) => Run(function, CancellationToken.None);

    public static Task<TResult> Run<TResult>(Func<TResult> function, CancellationToken cancellationToken)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Task.Run(function, cancellationToken);
        }
        ArgumentNullException.ThrowIfNull(function);
        return StartNew(runContext, function, cancellationToken, "task-worker");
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

    private static Task StartNew(RunContext runContext, Action body, CancellationToken cancellationToken, string name)
    {
        Task task = null!;
        task = Task.Factory.StartNew(() =>
        {
            try
            {
                body();
            }
            finally
            {
                BeforeCompletion(runContext, task);
            }
        }, cancellationToken, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, task, task, name);
    }

    private static Task<TResult> StartNew<TResult>(RunContext runContext, Func<TResult> body,
        CancellationToken cancellationToken, string name)
    {
        Task<TResult> task = null!;
        task = Task.Factory.StartNew(() =>
        {
            try
            {
                return body();
            }
            finally
            {
                BeforeCompletion(runContext, task);
            }
        }, cancellationToken, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, task, task, name);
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
            ControlledCarrier.Start(runContext, () =>
            {
                CarrierScheduler.Instance.Execute(work);
                HasCompleted(runContext, result);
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
        var deadline = runContext.DeadlineFor(millisecondsDelay);
        if (millisecondsDelay == 0)
        {
            return Task.CompletedTask;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EnsurePromiseEntry(completion.Task);
        if (millisecondsDelay != Timeout.Infinite)
        {
            runContext.StartTimer(deadline, () =>
            {
                completion.SetResult();
                HasCompleted(runContext, completion.Task);
            });
        }
        return completion.Task;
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
        return Join(runContext, task, millisecondsTimeout) && task.Wait(0);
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

    private static Task StartContinuation(RunContext runContext, Task antecedent, Action continuation) =>
        StartNew(runContext, () =>
        {
            JoinSilently(runContext, antecedent);
            continuation();
        }, CancellationToken.None, "continuation");

    private static Task<TResult> StartContinuation<TResult>(RunContext runContext, Task antecedent,
        Func<TResult> continuation) =>
        StartNew(runContext, () =>
        {
            JoinSilently(runContext, antecedent);
            return continuation();
        }, CancellationToken.None, "continuation");

    public static bool GetIsCompleted(Task task)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null || task.IsCompleted || !Entries.TryGetValue(task, out _))
        {
            return task.IsCompleted;
        }
        runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
        return runContext.Polled(task.IsCompleted);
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

    /// <summary>Returns whether <paramref name="complete"/> has completed the task.</summary>
    private static bool Complete(Task task, Func<bool> complete)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return complete();
        }
        runContext.BeforeObjectOperation(task, MemoryOpType.MemoryWrite);
        var hasCompleted = complete();
        if (hasCompleted)
        {
            HasCompleted(runContext, task);
        }
        return hasCompleted;
    }

    private static void Complete(Task task, Action complete) =>
        Complete(task, () =>
        {
            complete();
            return true;
        });

    public static void SetResult(TaskCompletionSource source) =>
        Complete(source.Task, () => source.SetResult());

    public static bool TrySetResult(TaskCompletionSource source) =>
        Complete(source.Task, () => source.TrySetResult());

    public static void SetResult<TResult>(TaskCompletionSource<TResult> source, TResult result) =>
        Complete(source.Task, () => source.SetResult(result));

    public static bool TrySetResult<TResult>(TaskCompletionSource<TResult> source, TResult result) =>
        Complete(source.Task, () => source.TrySetResult(result));

    public static void SetException(TaskCompletionSource source, Exception exception) =>
        Complete(source.Task, () => source.SetException(exception));

    public static bool TrySetException(TaskCompletionSource source, Exception exception) =>
        Complete(source.Task, () => source.TrySetException(exception));

    public static void SetException<TResult>(TaskCompletionSource<TResult> source, Exception exception) =>
        Complete(source.Task, () => source.SetException(exception));

    public static bool TrySetException<TResult>(TaskCompletionSource<TResult> source, Exception exception) =>
        Complete(source.Task, () => source.TrySetException(exception));
}
