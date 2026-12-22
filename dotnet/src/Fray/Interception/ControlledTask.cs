using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Replacements for the task-parallel subset of <see cref="Task"/> and for
/// <see cref="TaskCompletionSource"/>, used by the IL rewriter. Controlled
/// <c>Task.Run</c> bodies execute on dedicated Fray-controlled carrier
/// threads while user code keeps holding a real <see cref="Task"/> object;
/// <c>Wait</c>/<c>Result</c>/<c>WaitAll</c> become model joins. Tasks of
/// rewritten <c>async</c> methods participate through promise entries
/// (see <see cref="ControlledAsync"/>).
/// </summary>
[Replaces(typeof(Task), typeof(Task<>), typeof(TaskCompletionSource), typeof(TaskCompletionSource<>))]
public static class ControlledTask
{
    internal sealed class Entry
    {
        public volatile bool Completed;
        public Exception? Exception;

        // Set for tasks created by Delay, which have no carrier thread: when
        // the delay elapses, or NotTimed if it never does.
        public long? DelayDeadline;
        public TaskCompletionSource? DelayCompletion;
        public bool IsDelay => DelayDeadline.HasValue;

        /// <summary>Ends a delay, also for the awaiters of the real task.</summary>
        public void ElapseDelay()
        {
            Completed = true;
            DelayCompletion!.TrySetResult();
        }
    }

    private static readonly ConditionalWeakTable<Task, Entry> Entries = new();

    /// <summary>Registers a promise entry: a task completed by an explicit signal
    /// (async-method builder, TaskCompletionSource, WhenAll) rather than a carrier.</summary>
    internal static Entry EnsurePromiseEntry(Task task) => Entries.GetValue(task, _ => new Entry());

    /// <summary>
    /// Completes a promise entry and wakes its model waiters, mirroring the
    /// completion protocol of a finishing controlled thread.
    /// </summary>
    internal static void CompletePromise(RunContext runContext, Task task, Exception? exception)
    {
        var entry = EnsurePromiseEntry(task);
        if (entry.Completed)
        {
            return;
        }
        runContext.MonitorEnter(task, shouldRetry: true);
        entry.Exception ??= exception;
        entry.Completed = true;
        runContext.ObjectPulse(task, all: true);
        runContext.MonitorExit(task);
    }

    /// <summary>Model-joins a task without surfacing its fault (used before
    /// resuming an async state machine, which observes faults via GetResult).</summary>
    internal static void JoinSilently(RunContext runContext, Task task)
    {
        if (Entries.TryGetValue(task, out var entry))
        {
            if (entry.IsDelay)
            {
                DelayJoin(runContext, entry, BlockedOperation.NotTimed);
            }
            else
            {
                ControlledThreadLifecycle.Join(runContext, task, () => entry.Completed, BlockedOperation.NotTimed);
            }
            return;
        }
        if (task.IsCompleted)
        {
            return;
        }
        throw NotControlled();
    }

    private static NotSupportedException NotControlled() => new(
        "Fray: cannot wait for a Task that was not created through a controlled API " +
        "(Task.Run/Task.Delay/TaskCompletionSource/async methods in rewritten code). " +
        "Uncontrolled task continuations are not supported.");

    public static Task Run(Action action)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Task.Run(action);
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new Entry();
        Entries.Add(completion.Task, entry);
        ControlledCarrier.Start(runContext, completion.Task, () =>
        {
            try
            {
                action();
            }
            catch (TargetTerminateException)
            {
                throw;
            }
            catch (Exception e)
            {
                // Task semantics: the exception is observed at Wait/Result.
                entry.Exception = e;
            }
        }, () =>
        {
            // Real state first so the fast path (real IsCompleted) never runs
            // ahead of the model.
            if (entry.Exception != null)
            {
                completion.TrySetException(entry.Exception);
            }
            else
            {
                completion.TrySetResult();
            }
            entry.Completed = true;
        }, "task-worker");
        return completion.Task;
    }

    public static Task<TResult> Run<TResult>(Func<TResult> function)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Task.Run(function);
        }
        var completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new Entry();
        Entries.Add(completion.Task, entry);
        TResult result = default!;
        ControlledCarrier.Start(runContext, completion.Task, () =>
        {
            try
            {
                result = function();
            }
            catch (TargetTerminateException)
            {
                throw;
            }
            catch (Exception e)
            {
                entry.Exception = e;
            }
        }, () =>
        {
            if (entry.Exception != null)
            {
                completion.TrySetException(entry.Exception);
            }
            else
            {
                completion.TrySetResult(result);
            }
            entry.Completed = true;
        }, "task-worker");
        return completion.Task;
    }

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
            entry.ElapseDelay();
        }
        Entries.Add(completion.Task, entry);
        return completion.Task;
    }

    public static void Wait(Task task)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            task.Wait();
            return;
        }
        if (!Entries.TryGetValue(task, out var entry))
        {
            RequireCompleted(task);
            task.Wait(); // Returns immediately; throws if the task faulted.
            return;
        }
        WaitMapped(runContext, task, entry, BlockedOperation.NotTimed);
    }

    public static bool Wait(Task task, int millisecondsTimeout)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return task.Wait(millisecondsTimeout);
        }
        if (!Entries.TryGetValue(task, out var entry))
        {
            RequireCompleted(task);
            return task.Wait(millisecondsTimeout);
        }
        return WaitMapped(runContext, task, entry, runContext.DeadlineFor(millisecondsTimeout));
    }

    /// <summary>Waiting on an uncontrolled, unfinished task would stall the whole run.</summary>
    private static void RequireCompleted(Task task)
    {
        if (!task.IsCompleted)
        {
            throw NotControlled();
        }
    }

    private static bool WaitMapped(RunContext runContext, Task task, Entry entry, long blockedUntil)
    {
        if (entry.IsDelay)
        {
            return DelayJoin(runContext, entry, blockedUntil);
        }
        var completed = ControlledThreadLifecycle.Join(runContext, task, () => entry.Completed, blockedUntil);
        if (completed && entry.Exception != null)
        {
            throw new AggregateException(entry.Exception);
        }
        return completed;
    }

    /// <summary>
    /// Waits for a delay to elapse, but not beyond <paramref name="blockedUntil"/>.
    /// Returns whether the delay has elapsed.
    /// </summary>
    private static bool DelayJoin(RunContext runContext, Entry entry, long blockedUntil)
    {
        if (!entry.Completed)
        {
            var deadline = entry.DelayDeadline!.Value;
            var elapsesInTime = deadline != BlockedOperation.NotTimed &&
                (blockedUntil == BlockedOperation.NotTimed || deadline <= blockedUntil);
            runContext.SleepUntil(elapsesInTime ? deadline : blockedUntil);
            if (elapsesInTime)
            {
                entry.ElapseDelay();
            }
        }
        return entry.Completed;
    }

    public static TResult GetResult<TResult>(Task<TResult> task)
    {
        // The completion source is resolved before the join wakes us up, so
        // accessing Result after the controlled wait never blocks.
        Wait(task);
        return task.Result;
    }

    public static void WaitAll(params Task[] tasks)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            Task.WaitAll(tasks);
            return;
        }
        var exceptions = new List<Exception>();
        foreach (var task in tasks)
        {
            try
            {
                Wait(task);
            }
            catch (AggregateException e)
            {
                exceptions.AddRange(e.InnerExceptions);
            }
        }
        if (exceptions.Count > 0)
        {
            throw new AggregateException(exceptions);
        }
    }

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
        if (runContext == null)
        {
            return Task.WhenAll(tasks);
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = EnsurePromiseEntry(completion.Task);
        var children = (Task[])tasks.Clone();
        ControlledCarrier.Start(runContext, new object(), () =>
        {
            var exceptions = new List<Exception>();
            foreach (var child in children)
            {
                JoinSilently(runContext, child);
                if (Entries.TryGetValue(child, out var childEntry) && childEntry.Exception != null)
                {
                    exceptions.Add(childEntry.Exception);
                }
                else if (child.IsFaulted && child.Exception != null)
                {
                    exceptions.AddRange(child.Exception.InnerExceptions);
                }
            }
            if (exceptions.Count > 0)
            {
                completion.TrySetException(exceptions);
            }
            else
            {
                completion.TrySetResult();
            }
            CompletePromise(runContext, completion.Task, exceptions.Count > 0 ? exceptions[0] : null);
        }, () => { }, "whenall-worker");
        return completion.Task;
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
        return ContinuationCore(runContext, task, () => continuationAction(task));
    }

    public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return task.ContinueWith(continuationFunction);
        }
        return ContinuationCore(runContext, task, () => continuationFunction(task));
    }

    public static Task ContinueWith<TAntecedent>(Task<TAntecedent> task, Action<Task<TAntecedent>> continuationAction)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return task.ContinueWith(continuationAction);
        }
        return ContinuationCore(runContext, task, () => continuationAction(task));
    }

    public static Task<TResult> ContinueWith<TAntecedent, TResult>(Task<TAntecedent> task,
        Func<Task<TAntecedent>, TResult> continuationFunction)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return task.ContinueWith(continuationFunction);
        }
        return ContinuationCore(runContext, task, () => continuationFunction(task));
    }

    private static Task ContinuationCore(RunContext runContext, Task antecedent, Action continuation)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new Entry();
        Entries.Add(completion.Task, entry);
        ControlledCarrier.Start(runContext, completion.Task, () =>
        {
            // Continuations run whatever the antecedent's outcome was; its
            // fault stays observable through the antecedent itself.
            JoinSilently(runContext, antecedent);
            try
            {
                continuation();
            }
            catch (TargetTerminateException)
            {
                throw;
            }
            catch (Exception e)
            {
                entry.Exception = e;
            }
        }, () =>
        {
            if (entry.Exception != null)
            {
                completion.TrySetException(entry.Exception);
            }
            else
            {
                completion.TrySetResult();
            }
            entry.Completed = true;
        }, "continuation");
        return completion.Task;
    }

    private static Task<TResult> ContinuationCore<TResult>(RunContext runContext, Task antecedent,
        Func<TResult> continuation)
    {
        var completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new Entry();
        Entries.Add(completion.Task, entry);
        TResult result = default!;
        ControlledCarrier.Start(runContext, completion.Task, () =>
        {
            JoinSilently(runContext, antecedent);
            try
            {
                result = continuation();
            }
            catch (TargetTerminateException)
            {
                throw;
            }
            catch (Exception e)
            {
                entry.Exception = e;
            }
        }, () =>
        {
            if (entry.Exception != null)
            {
                completion.TrySetException(entry.Exception);
            }
            else
            {
                completion.TrySetResult(result);
            }
            entry.Completed = true;
        }, "continuation");
        return completion.Task;
    }

    public static bool GetIsCompleted(Task task)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null || !Entries.TryGetValue(task, out var entry))
        {
            return task.IsCompleted;
        }
        if (entry.IsDelay)
        {
            if (!entry.Completed && entry.DelayDeadline != BlockedOperation.NotTimed &&
                runContext.NowMs >= entry.DelayDeadline)
            {
                entry.ElapseDelay();
            }
        }
        // A scheduling point: spin-waiting on IsCompleted must let the
        // scheduler run other threads.
        runContext.Yield();
        return entry.Completed;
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
            CompletePromise(runContext, source.Task, null);
        }
    }

    public static bool TrySetResult(TaskCompletionSource source)
    {
        var runContext = FrayRuntime.ControlledContext();
        var set = source.TrySetResult();
        if (set && runContext != null)
        {
            CompletePromise(runContext, source.Task, null);
        }
        return set;
    }

    public static void SetResult<TResult>(TaskCompletionSource<TResult> source, TResult result)
    {
        var runContext = FrayRuntime.ControlledContext();
        source.SetResult(result);
        if (runContext != null)
        {
            CompletePromise(runContext, source.Task, null);
        }
    }

    public static bool TrySetResult<TResult>(TaskCompletionSource<TResult> source, TResult result)
    {
        var runContext = FrayRuntime.ControlledContext();
        var set = source.TrySetResult(result);
        if (set && runContext != null)
        {
            CompletePromise(runContext, source.Task, null);
        }
        return set;
    }

    public static void SetException(TaskCompletionSource source, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        source.SetException(exception);
        if (runContext != null)
        {
            CompletePromise(runContext, source.Task, exception);
        }
    }

    public static bool TrySetException(TaskCompletionSource source, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        var set = source.TrySetException(exception);
        if (set && runContext != null)
        {
            CompletePromise(runContext, source.Task, exception);
        }
        return set;
    }

    public static void SetException<TResult>(TaskCompletionSource<TResult> source, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        source.SetException(exception);
        if (runContext != null)
        {
            CompletePromise(runContext, source.Task, exception);
        }
    }

    public static bool TrySetException<TResult>(TaskCompletionSource<TResult> source, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        var set = source.TrySetException(exception);
        if (set && runContext != null)
        {
            CompletePromise(runContext, source.Task, exception);
        }
        return set;
    }
}
