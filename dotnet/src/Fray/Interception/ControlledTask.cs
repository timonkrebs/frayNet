using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Contexts;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="Task"/>, used by the IL rewriter.
/// User code keeps holding real <see cref="Task"/> objects: Fray decides when
/// they run, on dedicated carrier threads, and waits for them in the model, but
/// how they end is up to .NET. Tasks of rewritten <c>async</c> methods and of a
/// <see cref="TaskCompletionSource"/> participate through promise entries (see
/// <see cref="ControlledAsync"/> and <see cref="ControlledTaskCompletionSource"/>).
/// </summary>
[Replaces(typeof(Task), typeof(Task<>))]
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

    /// <summary>Returns whether <paramref name="complete"/> has completed the task.</summary>
    internal static bool Complete(Task task, Func<bool> complete)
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

    /// <summary>
    /// For a task of .NET that one of the threads under control completes, for
    /// example because a test has its own <see cref="TimeProvider"/>.
    /// </summary>
    private static TTask Adopt<TTask>(TTask task) where TTask : Task
    {
        if (FrayRuntime.ControlledContext() is { } runContext && !task.IsCompleted)
        {
            EnsurePromiseEntry(task);
            task.ContinueWith(_ =>
            {
                if (FrayRuntime.ControlledContext() == runContext)
                {
                    HasCompleted(runContext, task);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return task;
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
        RequireControlled(task);
        if (!task.IsCompleted && (blockedUntil != BlockedOperation.NotTimed || cancellationToken.CanBeCanceled))
        {
            // It depends on the others whether the task completes in time.
            runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
        }
        return runContext.WaitUntil(task, ResourceType.Task, () => task.IsCompleted, blockedUntil, cancellationToken);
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
    /// Runs <paramref name="body"/> as a task on a carrier. It must call its
    /// argument, which waits until it is the turn of the carrier. Whatever it
    /// does before still happens while the caller waits.
    /// </summary>
    internal static Task RunLater(RunContext runContext, Action<Action> body, string name)
    {
        Task task = null!;
        Action waitForItsTurn = null!;
        task = Task.Factory.StartNew(() =>
        {
            try
            {
                body(waitForItsTurn);
            }
            finally
            {
                BeforeCompletion(runContext, task);
            }
        }, CancellationToken.None, RunOptions, CarrierScheduler.Instance);
        EnsurePromiseEntry(task);
        ControlledCarrier.Start(runContext, wait =>
        {
            waitForItsTurn = wait;
            CarrierScheduler.Instance.Execute(task);
            HasCompleted(runContext, task);
        }, name);
        return task;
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
        timeProvider == TimeProvider.System
            ? Delay(delay, cancellationToken)
            : Adopt(Task.Delay(delay, timeProvider, cancellationToken));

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
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EnsurePromiseEntry(completion.Task);
        CompleteLater(runContext, completion.Task, milliseconds, () => completion.TrySetResult(),
            () => completion.TrySetCanceled(cancellationToken), cancellationToken);
        return completion.Task;
    }

    /// <summary>
    /// Completes a promise once the time is up or the token is canceled, unless
    /// somebody else does so before.
    /// </summary>
    internal static void CompleteLater(RunContext runContext, Task task, long milliseconds, Func<bool> timeOut,
        Func<bool> cancel, CancellationToken cancellationToken)
    {
        ModelTimer? timer = null;
        var registration = cancellationToken.UnsafeRegister(_ =>
        {
            if (FrayRuntime.ControlledContext() == runContext && Complete(task, cancel))
            {
                timer?.Stop();
            }
        }, null);
        if (milliseconds != Timeout.Infinite)
        {
            timer = runContext.StartTimer(runContext.DeadlineFor(milliseconds), () =>
            {
                registration.Unregister();
                if (timeOut())
                {
                    HasCompleted(runContext, task);
                }
            });
        }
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
    private static bool HasToWait(Task[]? tasks) =>
        tasks != null && !tasks.Contains(null) && tasks.Any(task => !task.IsCompleted);

    /// <summary>What <c>WaitAll(a, b)</c> means since .NET 9.</summary>
    public static void WaitAll(ReadOnlySpan<Task> tasks) => WaitAll(tasks.ToArray());

    /// <summary>What <c>WaitAll(list)</c> means since .NET 9.</summary>
    public static void WaitAll(IEnumerable<Task> tasks, CancellationToken cancellationToken) =>
        WaitAll(tasks.ToArray(), cancellationToken);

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
        CancellationToken cancellationToken)
    {
        if (!HasToWaitInModel(task, timeout, timeProvider, cancellationToken))
        {
            var result = task.WaitAsync(timeout, timeProvider, cancellationToken);
            return result == task ? task : Adopt(result);
        }
        var runContext = FrayRuntime.ControlledContext()!;
        var deadline = runContext.DeadlineFor(timeout.ToMilliseconds());
        var outer = Task.Factory.StartNew(
            () => WaitInVain<object>(runContext, task, deadline, cancellationToken) ?? task,
            CancellationToken.None, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, outer, outer.Unwrap(), "wait-async");
    }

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
        CancellationToken cancellationToken)
    {
        if (!HasToWaitInModel(task, timeout, timeProvider, cancellationToken))
        {
            var result = task.WaitAsync(timeout, timeProvider, cancellationToken);
            return result == task ? task : Adopt(result);
        }
        var runContext = FrayRuntime.ControlledContext()!;
        var deadline = runContext.DeadlineFor(timeout.ToMilliseconds());
        var outer = Task.Factory.StartNew(
            () => WaitInVain<TResult>(runContext, task, deadline, cancellationToken) ?? task,
            CancellationToken.None, RunOptions, CarrierScheduler.Instance);
        return StartCarrier(runContext, outer, outer.Unwrap(), "wait-async");
    }

    private static bool HasToWaitInModel(Task task, TimeSpan timeout, TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() == null || timeProvider != TimeProvider.System)
        {
            return false;
        }
        // Rejects what .NET rejects, but does not start anything. Without a
        // timeout and a token, it returns the task itself.
        _ = task.WaitAsync(timeout, timeProvider, Canceled);
        return !GetIsCompleted(task) && timeout.ToMilliseconds() != 0 && !cancellationToken.IsCancellationRequested &&
            (timeout.ToMilliseconds() != Timeout.Infinite || cancellationToken.CanBeCanceled);
    }

    /// <summary>Null if the task has completed in time.</summary>
    private static Task<TResult>? WaitInVain<TResult>(RunContext runContext, Task task, long deadline,
        CancellationToken cancellationToken)
    {
        try
        {
            return Join(runContext, task, deadline, cancellationToken)
                ? null
                : Task.FromException<TResult>(new TimeoutException());
        }
        catch (OperationCanceledException)
        {
            return Task.FromCanceled<TResult>(cancellationToken);
        }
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
}
