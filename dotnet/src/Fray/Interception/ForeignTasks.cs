using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Operations;
using Fray.Core.Randomness;

namespace Fray.Interception;

/// <summary>
/// How long an execution waits, all in all, for tasks that may not matter to it and may never
/// complete, such as a server that waits for its clients. If that was in vain, the
/// next ones are less patient.
/// </summary>
internal sealed class Patience
{
    private const double MaxMilliseconds = 50;
    private const double MinMilliseconds = 5;

    public double Milliseconds { get; private set; } = MaxMilliseconds;

    public void Renew() => Milliseconds = MaxMilliseconds;

    public void Lose() => Milliseconds = Math.Max(MinMilliseconds, Milliseconds / 2);
}

/// <summary>
/// The tasks that one execution gets from code that was not rewritten, such as .NET itself.
/// Instead of the task, everything in the test looks at a stand-in and waits for that.
///
/// If a thread under Fray's control completes the task, the stand-in completes as well. An
/// <c>HttpClient</c> does that, for example, if the handler belongs to the test.
///
/// Otherwise something happens elsewhere, such as reading a file, and takes real time. The
/// test must not notice at just any moment that it is done, or nobody could repeat what has
/// happened. Fray looks at the task now and then. If it has completed, a new thread completes
/// the stand-in, and the scheduler decides when that one runs. As long as other threads
/// can run, that is not necessary. When none of them can, Fray waits for the tasks before any
/// time passes in the model: a timeout does not elapse earlier than it could in reality.
/// </summary>
internal sealed class ForeignTasks
{
    /// <summary>How long what .NET does elsewhere usually takes at most, if it has just been started.</summary>
    private const int ShortWaitMs = 10;

    /// <summary>After that, a task will probably never complete.</summary>
    public const int LongWaitMs = 5000;

    /// <summary>How long to wait before a deadlock is reported, if only the test itself seems to hold up the tasks.</summary>
    private const int LastWaitMs = 500;

    /// <summary>An upper limit for the steps until Fray looks at a task for the first time.</summary>
    private const int MaxStepsToFirstLook = 1000;

    private readonly RunContext _runContext;
    private readonly ConditionalWeakTable<Task, ForeignTask> _all = new();

    /// <summary>Those whose stand-ins have not completed yet and will not do so by themselves.</summary>
    private readonly List<ForeignTask> _pending = new();

    /// <summary>What code that was not rewritten may wait for. Contains more than what is still pending.</summary>
    private readonly HashSet<object> _ownTasks = new(ReferenceEqualityComparer.Instance);
    private int _ownTasksToCheck = 64;

    /// <summary>
    /// The tasks of libraries that are going on on threads under Fray's control. Each of these may have to
    /// wait itself, for example because the library calls the test.
    /// </summary>
    private readonly List<HashSet<object>> _heldUp = new();

    private readonly object _completion = new();
    private readonly Patience _patience;
    private double _patienceLeftMs;

    public ForeignTasks(RunContext runContext, Patience patience)
    {
        _runContext = runContext;
        _patience = patience;
        _patienceLeftMs = patience.Milliseconds;
    }

    /// <summary>Whether the execution knows any such task.</summary>
    public bool HasAny { get; private set; }

    /// <summary>Whether something may still happen that the threads of the test do not cause.</summary>
    public bool HasPending => _pending.Count > 0;

    // -----------------------------------------------------------------
    // The tasks
    // -----------------------------------------------------------------

    /// <summary>
    /// Has to be called when a method has just returned the task, before the test does anything else. What
    /// the task stands for has only begun. If it has already completed all the same, somebody else was
    /// fast. The test must not depend on that, so it learns about it at some later point, like about the others.
    /// </summary>
    /// <returns>What to use as the task from now on.</returns>
    public TTask OnReturn<TTask>(TTask task) where TTask : Task
    {
        var method = TaskDependencies.FindStateMachine(task.GetType());
        if (_all.TryGetValue(task, out _) || (method != null && !UncontrolledCode.IsLibrary(method)))
        {
            return task;
        }
        // An async method only has such a task if it was suspended.
        var wasSuspended = method != null || TaskDependencies.IsRuntimeAsync(task);
        if (HasEndedAtOnce(task.IsCompleted && !wasSuspended, () => task.IsCompleted))
        {
            return task;
        }
        if (task.IsCompleted && !wasSuspended)
        {
            // Others may get the same task for the same result.
            task = (TTask)ForeignTask.Copy(task);
        }
        Add(task);
        return task;
    }

    /// <summary>
    /// Whether a method had done everything when it returned. This is noted down for replays, because another
    /// thread may just have been fast enough for that.
    /// </summary>
    /// <param name="hasEnded">Whether it looks like that now.</param>
    /// <param name="isCompleted">Whether everything is done by the time of the call.</param>
    public bool HasEndedAtOnce(bool hasEnded, Func<bool> isCompleted)
    {
        var recording = _runContext.Randomness as ControlledRandom;
        if (recording?.NextObservation() is not { } hadEnded)
        {
            recording?.Observe(hasEnded);
            return hasEnded;
        }
        if (hadEnded && !hasEnded)
        {
            SpinWait.SpinUntil(isCompleted, LongWaitMs);
        }
        return hadEnded;
    }

    /// <summary>What the test gets to see instead of the task. It looks at it now, or waits for it.</summary>
    public TTask StandInFor<TTask>(TTask task) where TTask : Task => FindStandIn(task) ?? Use<TTask>(Add(task));

    /// <summary>Null if the task has not been here before.</summary>
    public TTask? FindStandIn<TTask>(TTask task) where TTask : Task =>
        HasAny && _all.TryGetValue(task, out var foreign) ? Use<TTask>(foreign) : null;

    public ForeignTask Add(Task task)
    {
        HasAny = true;
        var foreign = new ForeignTask(_runContext, task) { NextLook = _runContext.Step + StepsToFirstLook() };
        _all.Add(task, foreign);
        _pending.Add(foreign);
        Observe(foreign);
        return foreign;
    }

    private TTask Use<TTask>(ForeignTask foreign) where TTask : Task
    {
        if (!foreign.IsWanted)
        {
            if (TaskDependencies.FindStateMachine(foreign.Original.GetType()) is { } method)
            {
                UncontrolledCode.RequireLibrary(method);
            }
            foreign.IsWanted = true;
            CatchUp(foreign);
        }
        return (TTask)foreign.StandIn;
    }

    /// <summary>
    /// Until somebody has asked for the task, time has passed in the model without waiting for it. The
    /// task gets as much time now, and may have completed long ago then.
    /// </summary>
    private void CatchUp(ForeignTask foreign)
    {
        var time = _runContext.Now - foreign.StartTime;
        if (time < Math.Max(1, _runContext.ToleranceMs) || !_pending.Contains(foreign))
        {
            return;
        }
        void WaitForIt()
        {
            if (!FindDependentOnTest().Contains(foreign.Original))
            {
                Wait(() => foreign.HasCompleted, Math.Min(time, LongWaitMs));
            }
        }
        if (HasCompleted(foreign, WaitForIt))
        {
            _pending.Remove(foreign);
            foreign.CompleteStandIn();
        }
    }

    /// <summary>
    /// Returns what an awaiter of a library may call wherever it likes. If Fray does not control
    /// the thread, <paramref name="continuation"/> runs later, on another one.
    /// </summary>
    public static Action Defer(Action continuation)
    {
        var signal = new TaskCompletionSource();
        ControlledTask.Controlled(signal.Task).ContinueWith(_ => continuation(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.HideScheduler, CarrierScheduler.Inline);
        return () => signal.TrySetResult();
    }

    /// <summary>As likely between 1 and 10 as between 10 and 100: nobody knows how many steps are many here.</summary>
    private int StepsToFirstLook() =>
        (int)Math.Pow(MaxStepsToFirstLook, _runContext.Randomness.NextInt() / (double)int.MaxValue);

    private void Observe(ForeignTask foreign)
    {
        var isRegistered = false;
        void OnCompleted()
        {
            if (isRegistered && FrayRuntime.ContextOfCallback() == _runContext)
            {
                _pending.Remove(foreign);
                // Whoever completes the task may hold a lock at that moment.
                CallbackHooks.Enter();
                try
                {
                    foreign.CompleteStandIn();
                }
                finally
                {
                    CallbackHooks.Leave();
                }
                return;
            }
            lock (_completion)
            {
                foreign.HasCompleted = true;
                Monitor.PulseAll(_completion);
            }
        }
        // Must not look like code of the test that runs elsewhere.
        var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        try
        {
            // Runs on the thread that completes the task, before anything else that waits for it.
            foreign.Original.ContinueWith(_ => OnCompleted(), CancellationToken.None, TaskContinuationOptions.None,
                CarrierScheduler.Inline);
        }
        finally
        {
            if (flow != default)
            {
                flow.Undo();
            }
        }
        isRegistered = true;
    }

    // -----------------------------------------------------------------
    // Letting the test notice
    // -----------------------------------------------------------------

    /// <summary>Called at every step. Now and then, a task completes while other threads still have something to do.</summary>
    public void Look(int step)
    {
        for (var i = 0; i < _pending.Count; i++)
        {
            var foreign = _pending[i];
            if (foreign.NextLook <= step)
            {
                Postpone(foreign);
                if (HasCompleted(foreign, () => WaitBriefly(foreign)))
                {
                    Complete(foreign);
                    i--;
                }
            }
        }
    }

    /// <summary>
    /// Called when no thread can run before <paramref name="deadline"/>. Waits for the tasks, but not
    /// longer than until then. Returns whether one has completed, so that a thread can run.
    /// </summary>
    /// <param name="deadline">Null if no thread will ever run unless one of the tasks completes.</param>
    public bool WaitUntil(long? deadline)
    {
        if (_pending.Count == 0)
        {
            return false;
        }
        // Those that were started right before the deadline may complete later than that.
        var tasks = _pending.OrderBy(foreign => foreign.NextLook)
            .Where(foreign => !(deadline - foreign.StartTime < _runContext.ToleranceMs) || _runContext.Randomness.NextInt() % 2 == 0)
            .ToList();
        var hasWaited = false;
        void WaitOnce()
        {
            if (!hasWaited)
            {
                hasWaited = true;
                WaitForAny(tasks, deadline - _runContext.Now);
            }
        }
        var completed = tasks.FindAll(foreign => HasCompleted(foreign, WaitOnce));
        completed.ForEach(Complete);
        if (tasks.Count > 0 && !completed.Contains(tasks[0]))
        {
            Postpone(tasks[0]);
        }
        return completed.Count > 0;
    }

    /// <param name="milliseconds">Null if there is nothing else that the test could wait for.</param>
    private void WaitForAny(List<ForeignTask> tasks, long? milliseconds)
    {
        bool AnyHasCompleted() => tasks.Exists(foreign => foreign.HasCompleted);
        var dependent = FindDependentOnTest();
        var independent = tasks.FindAll(foreign => !dependent.Contains(foreign.Original));
        if (independent.Find(foreign => foreign.IsWanted) is { } first)
        {
            var limit = Math.Min(milliseconds ?? long.MaxValue, LongWaitMs);
            // Whichever is the fastest should not always be the first one for the test.
            _ = Wait(() => first.HasCompleted, Math.Min(limit, ShortWaitMs)) || Wait(AnyHasCompleted, limit);
        }
        else if (milliseconds == null)
        {
            // A library can have a timeout for whatever the test does not do.
            Wait(AnyHasCompleted, LastWaitMs);
        }
        else if (independent.Count > 0)
        {
            WaitInVain(AnyHasCompleted, milliseconds.Value);
        }
    }

    private void WaitBriefly(ForeignTask foreign)
    {
        if (_patienceLeftMs > 0 && !foreign.HasCompleted && !FindDependentOnTest().Contains(foreign.Original))
        {
            WaitInVain(() => foreign.HasCompleted, ShortWaitMs);
        }
    }

    /// <summary>
    /// Whether the test may notice now that the task has completed. A replay does the
    /// same as the original execution, even if the task takes more or less time.
    /// </summary>
    /// <param name="wait">Gives the task the time to complete.</param>
    private bool HasCompleted(ForeignTask foreign, Action wait)
    {
        var recording = _runContext.Randomness as ControlledRandom;
        if (recording?.NextObservation() is not { } hasCompleted)
        {
            wait();
            hasCompleted = foreign.HasCompleted;
            recording?.Observe(hasCompleted);
        }
        else if (hasCompleted)
        {
            hasCompleted = Wait(() => foreign.HasCompleted, LongWaitMs);
        }
        return hasCompleted;
    }

    private void Complete(ForeignTask foreign)
    {
        _pending.Remove(foreign);
        foreign.StartCompletion();
    }

    /// <summary>Lets others go first, and looks less and less often.</summary>
    private void Postpone(ForeignTask foreign) =>
        foreign.NextLook = _runContext.Step + 2 * (_runContext.Step - foreign.FirstStep) + 1;

    /// <summary>For something that may never happen: an execution does this only for a limited time.</summary>
    private void WaitInVain(Func<bool> condition, long milliseconds)
    {
        if (_patienceLeftMs <= 0 || condition())
        {
            return;
        }
        var start = Stopwatch.GetTimestamp();
        if (Wait(condition, (long)Math.Min(milliseconds, Math.Ceiling(_patienceLeftMs))))
        {
            _patience.Renew();
            return;
        }
        _patienceLeftMs -= Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (_patienceLeftMs <= 0)
        {
            _patience.Lose();
        }
    }

    private bool Wait(Func<bool> condition, long milliseconds)
    {
        var start = Stopwatch.GetTimestamp();
        lock (_completion)
        {
            while (!condition())
            {
                var remaining = milliseconds - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (remaining <= 0)
                {
                    return false;
                }
                Monitor.Wait(_completion, (int)Math.Ceiling(remaining));
            }
            return true;
        }
    }

    /// <summary>For reports: what the test waits for although it does not hold it up itself.</summary>
    public List<string> FindOverdue()
    {
        var dependent = FindDependentOnTest();
        return _pending.Where(foreign => foreign.IsWanted && !dependent.Contains(foreign.Original))
            .Select(foreign => TaskDependencies.NameOf(foreign.Original)).Distinct().ToList();
    }

    // -----------------------------------------------------------------
    // What the tasks may wait for themselves
    // -----------------------------------------------------------------

    /// <summary>
    /// Has to be called for whatever threads under Fray's control complete. As long as they have not
    /// done so, it is no use to wait for a task that waits for it.
    /// </summary>
    public void AddOwn(object task)
    {
        _ownTasks.Add(task);
        if (_ownTasks.Count >= _ownTasksToCheck)
        {
            _ownTasks.RemoveWhere(own => !TaskDependencies.IsPending(own));
            _ownTasksToCheck = Math.Max(64, 2 * _ownTasks.Count);
        }
    }

    /// <summary>
    /// Has to be called before a thread under Fray's control completes the task. Libraries that wait for
    /// it go on on that thread.
    /// </summary>
    public void BeforeCompletion(Task own)
    {
        if (_pending.Count > 0 && !own.IsCompleted && TaskDependencies.IsAwaitedByLibrary(own))
        {
            var heldUp = TaskDependencies.FindDependentOn(new[] { own });
            _heldUp.Add(heldUp);
            // Runs after them.
            own.ContinueWith(_ => _heldUp.Remove(heldUp), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, CarrierScheduler.Inline);
        }
    }

    private HashSet<object> FindDependentOnTest() => TaskDependencies.FindDependentOn(
        _ownTasks.Where(TaskDependencies.IsPending).Concat(_heldUp.SelectMany(tasks => tasks)));

    /// <summary>A task and its stand-in.</summary>
    internal sealed class ForeignTask
    {
        private static readonly ConcurrentDictionary<Type, Func<Task, Task, Task>> Followers = new();

        private readonly TaskCompletionSource _mayComplete = new();
        private readonly Func<ThreadContext> _startCompletion;

        public ForeignTask(RunContext runContext, Task original)
        {
            Original = original;
            StandIn = ControlledTask.Track(FollowerFor(original)(_mayComplete.Task, original));
            StartTime = runContext.Now;
            FirstStep = runContext.Step;
            _startCompletion = ControlledCarrier.StartLater(runContext, CompleteStandIn, "foreign-task");
        }

        public Task Original { get; }

        public Task StandIn { get; }

        /// <summary>In the time of the model.</summary>
        public long StartTime { get; }

        public int FirstStep { get; }

        /// <summary>At which step to look whether it has completed.</summary>
        public int NextLook { get; set; }

        /// <summary>Whether something in the test depends on it.</summary>
        public bool IsWanted { get; set; }

        /// <summary>Whether a thread that Fray does not control has completed it. The test does not know it yet.</summary>
        public volatile bool HasCompleted;

        public void StartCompletion() => _startCompletion();

        /// <summary>The original task must have completed: the stand-in has the same result.</summary>
        public void CompleteStandIn() => _mayComplete.SetResult();

        /// <summary>Returns another task with the same result as one that has completed.</summary>
        public static Task Copy(Task task)
        {
            var first = new TaskCompletionSource();
            var copy = FollowerFor(task)(first.Task, task);
            // Only now, because .NET does not wrap a task if nobody has to wait for it.
            first.SetResult();
            return copy;
        }

        private static Func<Task, Task, Task> FollowerFor(Task task) => Followers.GetOrAdd(task.GetType(), FindFollower);

        /// <summary>Returns what creates a task that ends like the second one after the first one has ended.</summary>
        private static Func<Task, Task, Task> FindFollower(Type type) =>
            TaskDependencies.ResultOf(type) is { } result
                ? typeof(ForeignTask).GetMethod(nameof(FollowWithResult), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(result).CreateDelegate<Func<Task, Task, Task>>()
                : Follow;

        private static Task Follow(Task first, Task second) =>
            first.ContinueWith(static (_, second) => (Task)second!, second, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, CarrierScheduler.Inline).Unwrap();

        private static Task FollowWithResult<TResult>(Task first, Task second) =>
            first.ContinueWith(static (_, second) => (Task<TResult>)second!, second, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, CarrierScheduler.Inline).Unwrap();
    }
}
