using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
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

        /// <summary>Those that Fray has added. The test does not see them.</summary>
        public TaskCreationOptions AddedOptions;

        /// <summary>The code of the test that has awaited it first.</summary>
        public Resumption? FirstAwait;
    }

    private static readonly ConditionalWeakTable<Task, Entry> Entries = new();

    /// <summary>For tasks that threads under Fray's control complete.</summary>
    internal static TTask Track<TTask>(TTask task, bool hidesScheduler = false) where TTask : Task
    {
        using var call = RunContext.BeginCall();
        if (hidesScheduler)
        {
            GetEntry(task).AddedOptions |= TaskCreationOptions.HideScheduler;
        }
        else if (!task.IsCompleted)
        {
            // Otherwise, it may be one that .NET uses for everybody who gets the same result.
            GetEntry(task);
        }
        return task;
    }

    private static Entry GetEntry(Task task)
    {
        if (!Entries.TryGetValue(task, out var entry))
        {
            entry = Entries.GetValue(task, _ => new Entry());
            if (!task.IsCompleted)
            {
                FrayRuntime.ControlledContext()?.ForeignTasks.AddOwn(task);
            }
        }
        return entry;
    }

    /// <summary>Whether a thread under Fray's control completes the task.</summary>
    internal static bool IsTracked(Task task) => Entries.TryGetValue(task, out _);

    /// <summary>
    /// What to look at, and to wait for, instead of the task: the same one, unless it comes from
    /// code that was not rewritten (see <see cref="ForeignTasks"/>). Whoever looks at it afterwards has to do all of that
    /// within one <see cref="RunContext.BeginCall()"/>. Otherwise, others can complete the task in between.
    /// </summary>
    [return: NotNullIfNotNull(nameof(task))]
    internal static TTask? Controlled<TTask>(TTask? task) where TTask : Task
    {
        if (task == null || FrayRuntime.ControlledContext() is not { ForeignTasks: var foreignTasks })
        {
            return task;
        }
        using var call = RunContext.BeginCall();
        if ((task.IsCompleted && !foreignTasks.HasAny) || IsTracked(task))
        {
            return task;
        }
        // One that has already completed when it gets here for the first time is as good as any other.
        return task.IsCompleted ? foreignTasks.FindStandIn(task) ?? task : foreignTasks.StandInFor(task);
    }

    /// <summary>Completes a task of the test.</summary>
    /// <param name="complete">Returns whether it has completed the task.</param>
    internal static bool Complete(Task task, Func<bool> complete)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return complete();
        }
        using var call = RunContext.BeginCall();
        if (task.IsCompleted)
        {
            return complete();
        }
        PrepareCompletion(runContext, task);
        // Whatever waits for the task may go on in there.
        var isFirst = LibraryCode.Call(complete);
        runContext.GoOnUnwinding();
        return isFirst;
    }

    /// <summary>
    /// A scheduling point if others know the task: they may notice that it has not
    /// completed yet, even after the last operation of its code.
    /// </summary>
    internal static void BeforeCompletion(Task task)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return;
        }
        using var call = RunContext.BeginCall();
        if (IsTracked(task))
        {
            runContext.BeforeObjectOperation(task, MemoryOpType.MemoryWrite);
            PrepareCompletion(runContext, task);
        }
    }

    private static void PrepareCompletion(RunContext runContext, Task task)
    {
        using var call = RunContext.BeginCall();
        TakeLibraries(runContext, task);
        runContext.ForeignTasks.BeforeCompletion(task);
    }

    /// <summary>
    /// Libraries that wait for the task must not go on in the real thread pool. If they do so in a place that belongs
    /// to the test, Fray has to know what runs there.
    /// </summary>
    private static void TakeLibraries(RunContext runContext, Task task)
    {
        foreach (var code in TaskDependencies.TakeFromDotNet(task, awaited => HasFirstAwait(awaited, runContext)))
        {
            void GoOn()
            {
                if (code.Combination != null)
                {
                    TakeLibraries(runContext, code.Combination);
                }
                code.GoOn();
            }
            new Resumption(runContext, GoOn, code.Destination) { Awaiting = code.Waiting }.After(code.Awaited);
            if (code.Next != null)
            {
                TaskDependencies.MoveLastBefore(code.Next, code.Awaited);
            }
        }
    }

    /// <summary>Whether the test has awaited the task before anybody else. A static field can contain tasks of earlier executions.</summary>
    private static bool HasFirstAwait(Task task, RunContext runContext) =>
        Entries.TryGetValue(task, out var entry) && entry.FirstAwait?.RunContext == runContext;

    /// <summary>
    /// Of all the code that awaits a task, .NET only lets the one run on the thread that completes the task
    /// that came first. It must not keep the others waiting.
    /// </summary>
    internal static bool TryBeFirstToAwait(Task task, Resumption code)
    {
        if (HasFirstAwait(task, code.RunContext) || TaskDependencies.IsAwaited(task))
        {
            return false;
        }
        GetEntry(task).FirstAwait = code;
        return true;
    }

    /// <summary>
    /// A scheduling point: whether the task has already completed can decide on
    /// which thread its continuation runs.
    /// </summary>
    internal static void BeforeContinuation(Task task)
    {
        using var call = RunContext.BeginCall();
        if (!task.IsCompleted)
        {
            FrayRuntime.ControlledContext()?.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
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
        using var call = RunContext.BeginCall();
        task = Controlled(task);
        if (task.IsCompleted)
        {
            return true;
        }
        if (blockedUntil != BlockedOperation.NotTimed || cancellationToken.CanBeCanceled)
        {
            // It depends on the others whether the task completes in time.
            runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
        }
        else
        {
            RunInline(task);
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
            LibraryCode.Call(TryRunInline, task);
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
        using var call = RunContext.BeginCall();
        task = Controlled(task);
        if (!task.IsCompleted)
        {
            var entry = GetEntry(task);
            if (!entry.WakesThreads)
            {
                entry.WakesThreads = true;
                Hook.AddWakeUp(task, () => FrayRuntime.ContextOfCallback()?.Wake(task));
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
        using var call = RunContext.BeginCall();
        var controlled = Controlled(task);
        if (controlled.IsCompleted || !RunsOthersElsewhere(task))
        {
            return controlled;
        }
        Task? end = null;
        return end = controlled.ContinueWith(completed => CompleteWith(completed, end!), CancellationToken.None,
            TaskContinuationOptions.HideScheduler, CarrierScheduler.ForContinuations).Unwrap();
    }

    /// <inheritdoc cref="KeepOffThreadPool(Task)"/>
    internal static Task<TResult> KeepOffThreadPool<TResult>(Task<TResult> task)
    {
        using var call = RunContext.BeginCall();
        var controlled = Controlled(task);
        if (controlled.IsCompleted || !RunsOthersElsewhere(task))
        {
            return controlled;
        }
        Task<TResult>? end = null;
        return end = controlled.ContinueWith(completed => CompleteWith(completed, end!), CancellationToken.None,
            TaskContinuationOptions.HideScheduler, CarrierScheduler.ForContinuations).Unwrap();
    }

    private static TTask CompleteWith<TTask>(TTask completed, Task end) where TTask : Task
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            PrepareCompletion(runContext, end);
        }
        return completed;
    }

    /// <summary>
    /// For what .NET itself does when a task has completed. The thread that completes
    /// it does so, unless the task does not want that. Until then, others can already see
    /// that the task has completed.
    /// </summary>
    /// <param name="changed">What the reaction changes.</param>
    internal static void OnCompletion(Task task, object changed, Action reaction)
    {
        void React()
        {
            try
            {
                FrayRuntime.ContextOfCallback()?.BeforeObjectOperation(changed, MemoryOpType.MemoryWrite);
            }
            catch (TargetTerminateException)
            {
                return; // The thread notices it again after the completion.
            }
            reaction();
        }
        using var call = RunContext.BeginCall();
        var controlled = Controlled(task);
        var isTooLate = controlled.IsCompleted;
        Hook.Add(controlled, () =>
        {
            if (!isTooLate && RunsOthersElsewhere(task))
            {
                Task.Factory.StartNew(React, CancellationToken.None, TaskCreationOptions.HideScheduler,
                    CarrierScheduler.ForContinuations);
            }
            else
            {
                React();
            }
        }, afterOthers: true);
    }

    /// <summary>Whether nothing may run on the thread that completes the task. Some only get this option at the last moment.</summary>
    internal static bool RunsOthersElsewhere(Task task) =>
        task.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously);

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
        if (FrayRuntime.ControlledContext() == null || function == null)
        {
            return Task.Run(function!, cancellationToken);
        }
        using var call = RunContext.BeginCall();
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.Run(function, cancellationToken);
        }
        return TaskCode.Create(TaskScheduler.Default, CarrierScheduler.ForTasks, antecedent: null, code =>
            Task.Factory.StartNew(
                () => RunAsync(code, function, FromException<object>) is { } task ? KeepOffThreadPool(task) : null!,
                cancellationToken, code.Adapt(TaskCreationOptions.DenyChildAttach), code.Scheduler).Unwrap());
    }

    public static Task<TResult> Run<TResult>(Func<Task<TResult>?> function) => Run(function, CancellationToken.None);

    public static Task<TResult> Run<TResult>(Func<Task<TResult>?> function, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() == null || function == null)
        {
            return Task.Run(function!, cancellationToken);
        }
        using var call = RunContext.BeginCall();
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.Run(function, cancellationToken);
        }
        return TaskCode.Create(TaskScheduler.Default, CarrierScheduler.ForTasks, antecedent: null, code =>
            Task.Factory.StartNew(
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
            task = LibraryCode.Call(function);
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            task = fromException(e);
        }
        using var call = RunContext.BeginCall();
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
            GetEntry(task).AddedOptions |= TaskCreationOptions.HideScheduler;
        }
    }

    public static TaskCreationOptions GetCreationOptions(Task task) =>
        Entries.TryGetValue(task, out var entry) ? task.CreationOptions & ~entry.AddedOptions : task.CreationOptions;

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
            : Track(Task.Delay(delay, timeProvider, CancellationTokenHooks.OnToken(cancellationToken)));

    private static Task Delay(RunContext runContext, long milliseconds, CancellationToken cancellationToken)
    {
        using var call = RunContext.BeginCall();
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }
        if (milliseconds == 0)
        {
            return Task.CompletedTask;
        }
        var completion = new TaskCompletionSource();
        Track(completion.Task);
        ModelTimer? timer = null;
        var use = UseOf(runContext, completion.Task);
        var cancellation = CancellationCallbacks.React(runContext, cancellationToken, () =>
        {
            BeforeCompletion(completion.Task);
            if (completion.Task.IsCompleted)
            {
                return;
            }
            // As in .NET. Unlike the timer, whoever cancels the task does not run what waits for it.
            Interlocked.Or(ref StateFlags(completion.Task), (int)TaskCreationOptions.RunContinuationsAsynchronously);
            Complete(completion.Task, () => completion.TrySetCanceled(cancellationToken));
            timer?.PutOff();
        });
        if (milliseconds != Timeout.Infinite)
        {
            timer = ControlledCarrier.StartAt(runContext, runContext.DeadlineFor(milliseconds), () =>
            {
                cancellation.Unregister();
                if (TaskDependencies.OnlyWakes(completion.Task))
                {
                    completion.TrySetResult();
                    return false;
                }
                return true;
            }, () =>
            {
                PrepareCompletion(runContext, completion.Task);
                completion.TrySetResult();
            }, "delay", () => use.IsOneOfSeveral ? WaitKind.Timeout : WaitKind.Pause);
        }
        return completion.Task;
    }

    private sealed class Use
    {
        public bool IsOneOfSeveral { get; set; }
    }

    private static Use UseOf(RunContext runContext, Task task) => runContext.StateOf(task, () => new Use());

    /// <summary>
    /// The test only waits for the first one of these tasks. That makes a timeout of <see cref="Task.Delay(int)"/>, although
    /// it is a pause otherwise.
    /// </summary>
    internal static void OnAnyOf(RunContext runContext, IReadOnlyCollection<Task> tasks)
    {
        using var call = RunContext.BeginCall();
        foreach (var task in tasks)
        {
            UseOf(runContext, task).IsOneOfSeveral |= tasks.Count > 1;
        }
    }

    // -----------------------------------------------------------------
    // await: the test waits for the stand-in of a task that Fray does not control
    // -----------------------------------------------------------------

    public static TaskAwaiter GetAwaiter(Task task) => Controlled(task).GetAwaiter();

    public static TaskAwaiter<TResult> GetAwaiter<TResult>(Task<TResult> task) => Controlled(task).GetAwaiter();

    public static ConfiguredTaskAwaitable ConfigureAwait(Task task, bool continueOnCapturedContext) =>
        Controlled(task).ConfigureAwait(continueOnCapturedContext);

    public static ConfiguredTaskAwaitable ConfigureAwait(Task task, ConfigureAwaitOptions options) =>
        Controlled(task).ConfigureAwait(options);

    public static ConfiguredTaskAwaitable<TResult> ConfigureAwait<TResult>(Task<TResult> task,
        bool continueOnCapturedContext) =>
        Controlled(task).ConfigureAwait(continueOnCapturedContext);

    public static ConfiguredTaskAwaitable<TResult> ConfigureAwait<TResult>(Task<TResult> task,
        ConfigureAwaitOptions options) =>
        Controlled(task).ConfigureAwait(options);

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
        using var call = RunContext.BeginCall();
        task = Controlled(task);
        using var limit = runContext.LimitWait(millisecondsTimeout);
        if (millisecondsTimeout == 0)
        {
            // Does not even look at the token.
            LookAt(task);
        }
        else if (!Join(runContext, task, limit.Deadline, cancellationToken))
        {
            return false;
        }
        // Throws if the task has failed or was canceled.
        return task.Wait(0, cancellationToken);
    }

    public static TResult GetResult<TResult>(Task<TResult> task)
    {
        task = Controlled(task);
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
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return Task.WaitAll(tasks, millisecondsTimeout, cancellationToken);
        }
        using var call = RunContext.BeginCall();
        tasks = ControlledAll(tasks)!;
        if (HasToWait(tasks) && millisecondsTimeout >= Timeout.Infinite)
        {
            using var limit = runContext.LimitWait(millisecondsTimeout);
            var blockedUntil = limit.Deadline;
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

    /// <inheritdoc cref="Controlled{TTask}"/>
    internal static TTask[]? ControlledAll<TTask>(TTask[]? tasks) where TTask : Task =>
        tasks == null || FrayRuntime.ControlledContext() == null ? tasks : Array.ConvertAll(tasks, task => Controlled(task)!);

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
        if (FrayRuntime.ControlledContext() == null)
        {
            return Task.WaitAny(tasks, millisecondsTimeout, cancellationToken);
        }
        using var call = RunContext.BeginCall();
        tasks = ControlledAll(tasks)!;
        if (cancellationToken.IsCancellationRequested || ControlledTaskCombinators.FirstOf(tasks) is not { } first)
        {
            // .NET rejects this at once.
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
        CancellationToken cancellationToken)
    {
        using var call = RunContext.BeginCall();
        return HasToWait(task, timeout, cancellationToken, out var runContext)
            ? Track(CarrierTime.Use(timeProvider, runContext, KeepOffThreadPool(task), (controlled, time) =>
                controlled.WaitAsync(timeout, time, cancellationToken)))
            : task.WaitAsync(timeout, timeProvider, cancellationToken);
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
        using var call = RunContext.BeginCall();
        return HasToWait(task, timeout, cancellationToken, out var runContext)
            ? Track(CarrierTime.Use(timeProvider, runContext, KeepOffThreadPool(task), (controlled, time) =>
                controlled.WaitAsync(timeout, time, cancellationToken)))
            : task.WaitAsync(timeout, timeProvider, cancellationToken);
    }

    /// <summary>If not, .NET returns the task itself.</summary>
    private static bool HasToWait(Task task, TimeSpan timeout, CancellationToken cancellationToken,
        [NotNullWhen(true)] out RunContext? runContext)
    {
        runContext = FrayRuntime.ControlledContext();
        task = Controlled(task);
        if (runContext == null || task.IsCompleted ||
            (timeout == Timeout.InfiniteTimeSpan && !cancellationToken.CanBeCanceled))
        {
            return false;
        }
        runContext.ForeignTimeouts.LookAt(cancellationToken);
        runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
        return !task.IsCompleted;
    }

    /// <summary>For methods of .NET that start a timer. When it elapses, a controlled thread does the rest.</summary>
    private sealed class CarrierTime : TimeProvider
    {
        private readonly RunContext _runContext;

        private CarrierTime(RunContext runContext) => _runContext = runContext;

        /// <summary>Calls the method with this instead of the <see cref="TimeProvider.System"/>. Any other one is not up to Fray.</summary>
        public static TTask Use<TTask>(TimeProvider timeProvider, RunContext runContext, TTask task,
            Func<TTask, TimeProvider, TTask> method) where TTask : Task =>
            ControlledTimeProvider.IsSystem(timeProvider)
                ? method(task, new CarrierTime(runContext))
                : LibraryCode.Call(method, task, timeProvider);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            using var call = RunContext.BeginCall();
            return new Timer(ControlledCarrier.StartAt(_runContext,
                _runContext.DeadlineFor((long)dueTime.TotalMilliseconds), () => true, () => callback(state), "timeout"));
        }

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

    public static bool GetIsCompleted(Task task) => LookAt(task, static task => task.IsCompleted);

    public static bool GetIsCompletedSuccessfully(Task task) => LookAt(task, static task => task.IsCompletedSuccessfully);

    public static bool GetIsFaulted(Task task) => LookAt(task, static task => task.IsFaulted);

    public static bool GetIsCanceled(Task task) => LookAt(task, static task => task.IsCanceled);

    public static TaskStatus GetStatus(Task task) => LookAt(task, static task => task.Status);

    public static AggregateException? GetException(Task task) => LookAt(task, static task => task.Exception);

    private static TResult LookAt<TResult>(Task task, Func<Task, TResult> look)
    {
        using var call = RunContext.BeginCall();
        return look(LookAt(task));
    }

    /// <summary>
    /// A scheduling point unless the task has completed. Until then, a loop can look again and
    /// again. Returns what to look at, as long as nobody else can do anything.
    /// </summary>
    private static Task LookAt(Task task)
    {
        task = Controlled(task);
        if (!task.IsCompleted && FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
            runContext.Polled(task.IsCompleted);
        }
        return task;
    }
}
