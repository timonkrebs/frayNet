using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Operations;
using Fray.Core.Randomness;

namespace Fray.Interception;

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

    /// <summary>An upper limit for the steps until Fray looks at a task for the first time.</summary>
    private const int MaxStepsToFirstLook = 1000;

    private readonly RunContext _runContext;
    private readonly ConditionalWeakTable<Task, ForeignTask> _all = new();

    /// <summary>Those that had to wait for something, but were over as soon as the test could look at them.</summary>
    private readonly ConditionalWeakTable<Task, object?> _over = new();

    /// <summary>Those whose stand-ins have not completed yet and will not do so by themselves.</summary>
    private readonly List<ForeignTask> _pending = new();

    /// <summary>What code that was not rewritten may wait for. Contains more than what is still pending.</summary>
    private readonly HashSet<object> _ownTasks = new(ReferenceEqualityComparer.Instance);
    private int _ownTasksToCheck = 64;

    /// <summary>
    /// The tasks of libraries that are going on on threads under Fray's control. Each of these may have to
    /// wait itself, for example because the library calls the test.
    /// </summary>
    private readonly List<(Thread Thread, HashSet<object> Tasks)> _heldUp = new();

    private readonly Elsewhere _elsewhere;
    private readonly Lookout _lookout;
    private readonly Patience _patience;
    private double _patienceLeftMs;

    public ForeignTasks(RunContext runContext, Patience patience, Lookout lookout, Elsewhere elsewhere)
    {
        _runContext = runContext;
        _patience = patience;
        _patienceLeftMs = patience.Milliseconds;
        _lookout = lookout;
        _elsewhere = elsewhere;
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
        using var call = RunContext.BeginCall();
        if (ControlledTask.IsTracked(task) || _all.TryGetValue(task, out _))
        {
            return task;
        }
        var method = TaskDependencies.FindStateMachine(task.GetType());
        if (method != null && !UncontrolledCode.IsLibrary(method))
        {
            return task;
        }
        // An async method only has such a task if it was suspended.
        var hadToWait = method != null || TaskDependencies.IsRuntimeAsync(task);
        if (HasEndedAtOnce(hadToWait && !_over.TryGetValue(task, out _), () => task.IsCompleted))
        {
            if (hadToWait)
            {
                // It must not look as if it was still going on when the test gets it once more.
                _over.AddOrUpdate(task, null);
            }
            return task;
        }
        if (task.IsCompleted && !hadToWait)
        {
            // Others may get the same task for the same result.
            task = (TTask)ForeignTask.Copy(task);
        }
        Add(task);
        return task;
    }

    /// <summary>
    /// Whether the test learns at once that a method has done everything. This is noted down for replays, because
    /// another thread may just have been fast enough for that.
    /// </summary>
    /// <param name="hadToWait">
    /// Whether something was still going on when the method was about to return, as far as one can tell. It may be over by
    /// now. The test sees that sometimes at once, and sometimes later, as if it had taken longer.
    /// </param>
    /// <param name="isCompleted">Whether everything is done by the time of the call.</param>
    public bool HasEndedAtOnce(bool hadToWait, Func<bool> isCompleted)
    {
        // The code for this can belong to a library.
        var hasEnded = isCompleted();
        using var call = RunContext.BeginCall();
        var looksAtOnce = _runContext.Randomness.NextInt() % 2 == 0;
        var recording = _runContext.Recording;
        if (recording?.NextObservation() is not { } hadEnded)
        {
            hasEnded &= looksAtOnce || !hadToWait;
            recording?.Observe(hasEnded);
            return hasEnded;
        }
        if (hadEnded)
        {
            using var engineScope = FrayRuntime.EnterEngine();
            RealWait.Uninterrupted(() => SpinWait.SpinUntil(isCompleted, LongWaitMs));
        }
        return hadEnded;
    }

    /// <summary>What the test gets to see instead of the task. It looks at it now, or waits for it.</summary>
    public TTask StandInFor<TTask>(TTask task) where TTask : Task
    {
        using var call = RunContext.BeginCall();
        return FindStandIn(task) ?? Use<TTask>(Add(task));
    }

    /// <summary>Null if the task has not been here before.</summary>
    public TTask? FindStandIn<TTask>(TTask task) where TTask : Task
    {
        using var call = RunContext.BeginCall();
        return HasAny && _all.TryGetValue(task, out var foreign) ? Use<TTask>(foreign) : null;
    }

    /// <param name="source">What is behind the value task for which the task stands, if there is one.</param>
    /// <param name="look">Asks that value task whether it has completed.</param>
    public ForeignTask Add(Task task, object? source = null, Func<bool>? look = null)
    {
        using var call = RunContext.BeginCall();
        HasAny = true;
        var foreign = new ForeignTask(_runContext, task, look)
        {
            Source = source,
            NextLook = _runContext.Step + StepsToFirstLook(),
        };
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
    /// the thread, the code runs later, on another one.
    /// </summary>
    public static Action Defer(Resumption code)
    {
        var signal = new TaskCompletionSource();
        Hook.Add(ControlledTask.Controlled(signal.Task), code.Run, afterOthers: true);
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
                using var call = RunContext.BeginCall();
                _pending.Remove(foreign);
                if (IsEndOfAsyncMethod(foreign.Original))
                {
                    LibraryCode.Call(foreign.CompleteStandIn);
                    return;
                }
                // Whoever completes the task may hold a lock at that moment.
                CallbackHooks.Enter();
                try
                {
                    LibraryCode.Call(foreign.CompleteStandIn);
                }
                finally
                {
                    CallbackHooks.Leave();
                }
                return;
            }
            foreign.HasCompleted = true;
            _elsewhere.Notify();
        }
        Hook.Add(foreign.Original, OnCompleted, afterOthers: false);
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
        _pending.RemoveAll(static foreign => foreign.IsForgotten);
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
            Wait(AnyHasCompleted, LongWaitMs);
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
        var recording = _runContext.Recording;
        if (recording?.NextObservation() is not { } hasCompleted)
        {
            wait();
            hasCompleted = foreign.HasCompleted;
            recording?.Observe(hasCompleted);
        }
        else if (hasCompleted)
        {
            hasCompleted = _elsewhere.Wait(() => foreign.HasCompleted, LongWaitMs);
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

    /// <summary>
    /// Returns whether the condition is met in time. If anybody comes back who has waited without Fray, there is no reason to
    /// wait any longer. And the execution must not run out of time before it can tell what it has waited for.
    /// </summary>
    private bool Wait(Func<bool> condition, long milliseconds) =>
        _elsewhere.Wait(() => condition() || _runContext.Absences.AnyIsBack, Math.Min(milliseconds, _lookout.RemainingMs)) &&
        condition();

    /// <summary>For reports: what the test waits for.</summary>
    /// <param name="waitsForTest">Whether the test holds it up itself.</param>
    public List<string> FindOverdue(bool waitsForTest)
    {
        var dependent = FindDependentOnTest();
        return _pending.Where(foreign => foreign.IsWanted && dependent.Contains(foreign.Original) == waitsForTest)
            .Select(foreign => TaskDependencies.NameOf(foreign.Source ?? foreign.Original)).Distinct().ToList();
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
        using var call = RunContext.BeginCall();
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
        using var call = RunContext.BeginCall();
        if (_pending.Count > 0 && !own.IsCompleted && TaskDependencies.IsAwaitedByLibrary(own))
        {
            var heldUp = (Thread.CurrentThread, TaskDependencies.FindDependentOn(new[] { own }));
            _heldUp.Add(heldUp);
            Hook.Add(own, () => NoLongerHoldsUp(heldUp), afterOthers: true);
        }
    }

    /// <summary>Lets code of a library go on on the current thread.</summary>
    /// <param name="waiting">What has been waiting, such as the task of an async method.</param>
    public void GoOn(object waiting, Action code)
    {
        if (_pending.Count == 0)
        {
            code();
            return;
        }
        (Thread, HashSet<object>) heldUp;
        using (RunContext.BeginCall())
        {
            heldUp = (Thread.CurrentThread, TaskDependencies.FindDependentOn(new[] { waiting }));
            _heldUp.Add(heldUp);
        }
        try
        {
            code();
        }
        finally
        {
            NoLongerHoldsUp(heldUp);
        }
    }

    private void NoLongerHoldsUp((Thread, HashSet<object>) entry)
    {
        using var call = RunContext.BeginCall();
        _heldUp.Remove(entry);
    }

    /// <summary>
    /// Whether the current thread completes a task of a library only because something has happened
    /// for which async methods have been waiting. These do not hold any lock when they end.
    /// </summary>
    private bool IsEndOfAsyncMethod(Task task) =>
        _heldUp.Exists(entry => entry.Thread == Thread.CurrentThread && entry.Tasks.Contains(task));

    private HashSet<object> FindDependentOnTest() => TaskDependencies.FindDependentOn(
        _ownTasks.Where(TaskDependencies.IsPending).Concat(_heldUp.SelectMany(entry => entry.Tasks)));

    /// <summary>A task and its stand-in.</summary>
    internal sealed class ForeignTask
    {
        private static readonly ConcurrentDictionary<Type, Func<Task, (Task, Action)>> Followers = new();

        private readonly Func<ThreadContext> _startCompletion;
        private readonly Func<bool>? _look;

        public ForeignTask(RunContext runContext, Task original, Func<bool>? look)
        {
            Original = original;
            _look = look;
            (StandIn, CompleteStandIn) = Follow(original);
            ControlledTask.Track(StandIn);
            StartTime = runContext.Now;
            FirstStep = runContext.Step;
            _startCompletion = ControlledCarrier.StartLater(runContext, CompleteStandIn, "foreign-task");
        }

        public Task Original { get; }

        /// <summary>What is behind the value task if the original only tells when that one completes.</summary>
        public object? Source { get; init; }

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

        /// <summary>
        /// Whether nobody will ever learn that it has completed: the source of the value task has been used for something
        /// else in the meantime. An async iterator does that if somebody asks for the next item too early.
        /// </summary>
        public bool IsForgotten
        {
            get
            {
                if (HasCompleted || _look == null)
                {
                    return false;
                }
                try
                {
                    _look();
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }
        }

        public void StartCompletion() => _startCompletion();

        /// <summary>The original task must have completed: the stand-in has the same result.</summary>
        public Action CompleteStandIn { get; }

        /// <summary>Returns another task with the same result as one that has completed.</summary>
        public static Task Copy(Task task)
        {
            var (copy, complete) = Follow(task);
            // Only now, because .NET does not wrap a task if nobody has to wait for it.
            complete();
            return copy;
        }

        /// <summary>Returns a task, and what makes it end like the original one.</summary>
        private static (Task StandIn, Action Complete) Follow(Task original) =>
            Followers.GetOrAdd(original.GetType(), static type => TaskDependencies.ResultOf(type) is { } result
                ? typeof(ForeignTask).GetMethod(nameof(FollowWithResult), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(result).CreateDelegate<Func<Task, (Task, Action)>>()
                : FollowWithoutResult)(original);

        private static (Task, Action) FollowWithoutResult(Task original)
        {
            var outer = new TaskCompletionSource<Task>();
            return (outer.Task.Unwrap(), () => outer.SetResult(original));
        }

        private static (Task, Action) FollowWithResult<TResult>(Task original)
        {
            var outer = new TaskCompletionSource<Task<TResult>>();
            return (outer.Task.Unwrap(), () => outer.SetResult((Task<TResult>)original));
        }
    }
}
