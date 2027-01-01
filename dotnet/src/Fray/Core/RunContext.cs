using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using Fray.Core.Contexts;
using Fray.Core.Observers;
using Fray.Core.Operations;
using Fray.Core.Randomness;
using Fray.Core.Scheduling;
using Fray.Interception;

namespace Fray.Core;

/// <summary>
/// Central state of one controlled execution: registered threads, resource
/// models, and the scheduling loop. Exactly one controlled thread runs at any
/// time; every controlled primitive funnels through
/// <see cref="ScheduleNextOperation"/>, which consults the scheduler and hands
/// execution over to the chosen thread.
///
/// This is a C# port of <c>org.pastalab.fray.core.RunContext</c>. The major
/// difference: the JVM implementation instruments real concurrency primitives
/// and therefore has to coordinate with them (helper thread, synchronization
/// points). This port models primitives entirely inside the engine — a
/// controlled thread only ever parks on its own <see cref="ThreadContext"/>
/// signal — which removes that machinery.
/// </summary>
public sealed class RunContext
{
    /// <summary>In the report of a deadlock.</summary>
    private const int MaxReportedThreads = 20;

    private readonly List<ThreadContext> _registeredThreads = new();

    /// <summary>
    /// The registered threads that have not ended yet, in the same order. A test can
    /// start thousands of threads one after the other, for example because every
    /// <see cref="Task.Yield"/> continues on a new one, so nothing that happens at every step may
    /// depend on how many there have been.
    /// </summary>
    private readonly List<ThreadContext> _runningThreads = new();

    /// <summary>Code that waits without a thread, such as an async method, in the order in which it began to wait.</summary>
    private readonly LinkedList<Resumption> _suspended = new();

    private readonly List<ThreadContext> _enabledBuffer = new();
    private readonly HashSet<Thread> _interruptedBeforeStart = new();

    private readonly ConditionalWeakTable<object, LockContext> _lockManager = new();
    private readonly ConditionalWeakTable<object, SignalContext> _signalManager = new();
    private readonly ConditionalWeakTable<object, Tuple<ReadLockContext, WriteLockContext>> _rwLockManager = new();
    private readonly ConditionalWeakTable<object, object> _states = new();
    private readonly Fairness _fairness;
    private readonly Clock _clock;
    private readonly ShownTime _shownTime;

    private int _currentThreadIndex = -1;
    private int _mainThreadIndex = -1;
    private bool _mainExiting;

    /// <summary>Whether the threads are unwound, because something has gone wrong.</summary>
    private bool _isOver;

    /// <summary>Whether the main thread does what has to be done after the test itself, no matter how that has ended.</summary>
    private bool _isCleaningUp;

    /// <summary>After how many of them the execution is cut off.</summary>
    private long _maxSteps;

    private volatile ThreadContext? _runningThread;

    /// <summary>The thread that adds to the <see cref="ErrorReport"/> where it is as soon as it runs.</summary>
    private ThreadContext? _reportsPlace;

    /// <summary>How often <see cref="FindUnknownLock"/> may look: this often, and then once for so many decisions.</summary>
    private const int FreeLockSearches = 20;
    private const int DecisionsPerLockSearch = 10;
    private int _lockSearches;

    /// <summary>The same for <see cref="IsCalledByLibrary"/>.</summary>
    private const int FreeLibrarySearches = 20;
    private const int DecisionsPerLibrarySearch = 20;
    private int _librarySearches;
    private bool _librariesCallTest;

    /// <summary>For so many steps, the clock takes a new thread for one that soon comes to its end.</summary>
    private const int StepsToStart = 200;

    public FrayConfiguration Config { get; }
    public IScheduler Scheduler { get; }
    public IRandomness Randomness { get; }
    public IReadOnlyList<IScheduleObserver> Observers { get; }

    public Exception? BugFound { get; private set; }
    public string? ErrorReport { get; private set; }
    public ControlledRandom? RandomSnapshotAtError { get; private set; }
    public int Step { get; private set; }

    private int _stepsOfStaticConstructors;

    /// <summary>How often Fray has chosen a thread.</summary>
    internal int Decisions { get; private set; }

    /// <summary>
    /// True once the execution was cut off at <see cref="FrayConfiguration.MaxScheduledSteps"/>
    /// without a finding. Everything after that only serves to unwind the threads.
    /// </summary>
    public bool StepLimitReached { get; private set; }

    public IReadOnlyList<ThreadContext> RegisteredThreads => _registeredThreads;

    internal ForeignTasks ForeignTasks { get; }

    internal ForeignTimeouts ForeignTimeouts { get; }

    internal Absences Absences { get; }

    /// <summary>The thread whose turn it is. Null before and after the execution.</summary>
    internal ThreadContext? RunningThread => _runningThread;

    /// <summary>Only in a replay.</summary>
    internal ScheduleVerifier? Verifier { get; init; }

    /// <summary>Whether the original execution has already done what comes next.</summary>
    internal bool IsRecorded => Verifier is { KnowsWhatComesNext: true };

    /// <summary>
    /// For what Fray cannot choose: it notes down what has happened, or has the notes of the original execution. Those are of
    /// no use anymore once a replay does something else.
    /// </summary>
    internal ControlledRandom? Recording => Verifier?.Divergence == null ? Randomness as ControlledRandom : null;

    /// <inheritdoc cref="Clock.Now"/>
    internal long Now => _clock.Now;

    /// <inheritdoc cref="Clock.ToleranceMs"/>
    internal int ToleranceMs => _clock.ToleranceMs;

    /// <summary>A copy of those that have not ended yet.</summary>
    internal List<ThreadContext> RunningThreads => Snapshot.Of(_runningThreads);

    /// <summary>Whether any thread is in a static constructor. .NET lets everybody else wait who needs the same type.</summary>
    internal bool IsInStaticConstructor => _runningThreads.Exists(static thread => thread.StaticConstructorDepth > 0);

    /// <summary>True once the execution is only draining remaining threads.</summary>
    internal bool IsWindingDown => _isOver || (_mainExiting && Config.AbortThreadsAfterMainExit);

    /// <summary>
    /// When a timeout that starts now elapses; <see cref="BlockedOperation.NotTimed"/>
    /// for <see cref="Timeout.Infinite"/>. Rejects other negative values like the BCL does.
    /// </summary>
    internal long DeadlineFor(long millisecondsTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeout, Timeout.Infinite);
        return millisecondsTimeout == Timeout.Infinite
            ? BlockedOperation.NotTimed
            : _clock.Now + millisecondsTimeout;
    }

    /// <summary>The current thread begins to wait for something. Dispose the result as soon as it no longer does.</summary>
    /// <param name="millisecondsTimeout">See <see cref="DeadlineFor"/>.</param>
    internal TimeLimit LimitWait(long millisecondsTimeout)
    {
        using var call = BeginCall(out var context);
        return TimeLimit.Begin(context, DeadlineFor(millisecondsTimeout));
    }

    public RunContext(FrayConfiguration config, IScheduler scheduler, IRandomness randomness, IReadOnlyList<IScheduleObserver> observers)
        : this(config, scheduler, randomness, observers, new Patience(config), new Lookout(config.IterationTimeoutMs))
    {
    }

    /// <param name="patience">Shared by all executions of a run.</param>
    /// <param name="lookout">The same.</param>
    internal RunContext(FrayConfiguration config, IScheduler scheduler, IRandomness randomness,
        IReadOnlyList<IScheduleObserver> observers, Patience patience, Lookout lookout)
    {
        Config = config;
        Scheduler = scheduler;
        Randomness = randomness;
        Observers = observers;
        var elsewhere = new Elsewhere();
        Absences = new Absences(this, lookout, elsewhere);
        ForeignTasks = new ForeignTasks(this, patience, lookout, elsewhere);
        ForeignTimeouts = new ForeignTimeouts(this);
        var limits = patience.LimitsFor(randomness);
        _fairness = new Fairness(limits, randomness);
        _clock = new Clock(config, randomness, _fairness, patience, limits, ForeignTasks, ForeignTimeouts, Absences);
        _shownTime = new ShownTime(randomness);
    }

    /// <summary>
    /// The current thread does something in here until the result is disposed. Others do not go on in the middle of that,
    /// even if the machine is busy with something else for a while.
    /// </summary>
    private static Call BeginCall(out ThreadContext thread)
    {
        thread = FrayRuntime.CurrentThreadContext
            ?? throw new FrayInternalException("Controlled operation invoked from an unregistered thread.");
        return new Call(thread.Presence);
    }

    /// <summary>The same for something that can also happen on a thread that Fray does not control.</summary>
    internal static Call BeginCall() => FrayRuntime.CurrentThreadContext is { } thread ? new Call(thread.Presence) : default;

    internal readonly struct Call : IDisposable
    {
        private readonly Presence? _presence;

        public Call(Presence presence)
        {
            _presence = presence;
            presence.ArriveInFray();
        }

        public void Dispose() => _presence?.LeaveFray();
    }

    internal void VerifyOrReport(bool condition, string message)
    {
        if (!condition)
        {
            ReportError(new FrayInternalException(message));
        }
    }

    // ---------------------------------------------------------------------
    // Error reporting
    // ---------------------------------------------------------------------

    /// <summary>
    /// Reports an exception that escaped a controlled thread, unless it is only
    /// a side effect of Fray unwinding that thread.
    /// </summary>
    internal void ReportUnhandled(Exception e)
    {
        using var call = BeginCall(out var context);
        if (!context.IsAborted)
        {
            ReportError(e);
        }
    }

    /// <summary>
    /// The same for an exception of the test itself. Nobody else notices it, so the other threads go on until the
    /// main thread has cleaned up.
    /// </summary>
    internal void ReportFailure(Exception e)
    {
        using var call = BeginCall(out var context);
        if (!context.IsAborted)
        {
            Report(e);
        }
    }

    public void ReportError(Exception e)
    {
        _isOver = true;
        Report(e);
    }

    private void Report(Exception e)
    {
        // Exception.Message and ToString() may be user code. Rewritten code in
        // there must not become a scheduling point while the report is written.
        using var engineScope = FrayRuntime.EnterEngine();

        if (StepLimitReached)
        {
            return;
        }
        // A deadlock between leftover threads while the main thread exits is
        // expected when those threads are about to be aborted.
        if (e is DeadlockException && _mainExiting && Config.AbortThreadsAfterMainExit)
        {
            return;
        }
        if (BugFound != null)
        {
            return;
        }
        BugFound = e;
        RandomSnapshotAtError = (Randomness as ControlledRandom)?.Snapshot();

        var report = new StringBuilder();
        report.Append($"Error: {e.GetType().Name}: {e.Message}\n");
        report.Append($"Found at step {Step}.\n");
        if (e is DeadlockException)
        {
            var blocked = _runningThreads.Where(thread => thread.State == FrayThreadState.Blocked)
                .Select(thread => (thread, (thread.PendingOperation as BlockedOperation)?.ResourceInfo)).ToList();
            foreach (var (thread, resource) in blocked.Take(MaxReportedThreads))
            {
                report.Append($"Blocked thread: {thread.Name} (index {thread.Index}), " + (thread.PendingOperation is LibraryWaitBlocked
                    ? "in code that Fray does not control\n"
                    : $"operation {thread.PendingOperation}, resource {resource}\n"));
            }
            if (blocked.Count > MaxReportedThreads)
            {
                report.Append($"{blocked.Count - MaxReportedThreads} more threads are blocked.\n");
            }
            List<Resumption> suspended;
            lock (_suspended)
            {
                suspended = _suspended.ToList();
            }
            foreach (var code in suspended.Take(MaxReportedThreads))
            {
                report.Append($"Suspended method: {code.Name}, resource {code.Resource}\n");
            }
            if (suspended.Count > MaxReportedThreads)
            {
                report.Append($"{suspended.Count - MaxReportedThreads} more methods are suspended.\n");
            }
            if (blocked.Select(entry => entry.ResourceInfo?.Type)
                .Concat(suspended.Select(code => (ResourceType?)code.Resource.Type))
                .Any(type => type is ResourceType.Event or ResourceType.Semaphore or
                    ResourceType.CountdownLatch or ResourceType.BlockingCollection or ResourceType.Channel))
            {
                report.Append("Fray does not notice signals from elsewhere, such as a callback of the operating " +
                              "system. If anything above waits for one, this is a false alarm.\n");
            }
            if (ForeignTasks.FindOverdue(waitsForTest: false) is { Count: > 0 } overdue)
            {
                report.Append($"Fray does not control {string.Join(", ", overdue)}, but the test waits for it. If this " +
                              $"only takes longer than {ForeignTasks.LongWaitMs / 1000} seconds, it is a false alarm.\n");
            }
            if (ForeignTasks.FindOverdue(waitsForTest: true) is { Count: > 0 } heldUp)
            {
                report.Append($"The test and {string.Join(", ", heldUp)} wait for each other. If a library gives up after " +
                              $"more than {ForeignTasks.LongWaitMs / 1000} seconds, this is a false alarm.\n");
            }
            if (Absences.HasAny)
            {
                report.Append("Libraries can hold locks while they call the test. A thread that needs one of these waits in " +
                              "code that Fray does not control. If it waits for anything else there, such as the answer of " +
                              "a server, and this only takes too long, it is a false alarm.\n");
                report.Append(UncontrolledCode.RewritingHint());
            }
            if (_clock.IgnoresTicks)
            {
                report.Append("A timer kept ticking for a long time, but this did not wake any of them. " +
                              "If one of them waits for a later tick, this is a false alarm.\n");
            }
        }
        else
        {
            report.Append($"Thread: {FrayRuntime.CurrentThreadContext?.Name ?? Thread.CurrentThread.Name ?? "<unknown>"}\n");
            report.Append(e.ToString().WithUnixLineEndings());
            report.Append('\n');
        }
        ErrorReport = report.ToString();

        foreach (var observer in Observers)
        {
            observer.OnReportError(e);
        }
    }

    // ---------------------------------------------------------------------
    // Execution lifecycle
    // ---------------------------------------------------------------------

    /// <summary>Registers the calling thread as the main thread and starts the execution.</summary>
    public void Start()
    {
        Step = 0;
        BugFound = null;
        StepLimitReached = false;
        _isOver = false;
        _isCleaningUp = false;
        _maxSteps = MaxStepsFromHere;
        var context = RegisterThread(Thread.CurrentThread, "fray-main", parentIndex: -1);
        context.Presence.CountContentions();
        _mainThreadIndex = context.Index;
        _currentThreadIndex = context.Index;
        FrayRuntime.CurrentThreadContext = context;
        using var call = BeginCall();
        context.State = FrayThreadState.Runnable;
        foreach (var observer in Observers)
        {
            observer.OnExecutionStart();
        }
        ScheduleNextOperation(true);
    }

    /// <summary>
    /// The main thread is about to do something that has to be done after the test itself, such as to dispose what it has
    /// used, even if the test has failed. As in .NET, the others are still there. Only if something else has gone wrong,
    /// they have to end before, because they would stand in the way. This may take as many steps as the test itself.
    /// </summary>
    internal void BeginCleanUp()
    {
        using var call = BeginCall(out var context);
        if (_isOver)
        {
            LetOthersEnd(context);
            _mainExiting = false;
            _isOver = false;
            context.State = FrayThreadState.Running;
            context.Unwinding = null;
        }
        _isCleaningUp = true;
        _maxSteps = MaxStepsFromHere;
    }

    private long MaxStepsFromHere => Config.MaxScheduledSteps >= 1 ? (long)Step + Config.MaxScheduledSteps : long.MaxValue;

    /// <summary>
    /// Called by the main thread after the test body returned: keeps scheduling
    /// the remaining threads until they all finished (or get aborted).
    /// </summary>
    public void WaitForAllThreadsToFinish()
    {
        using var call = BeginCall(out var context);
        _isOver |= BugFound != null || StepLimitReached;
        LetOthersEnd(context);
    }

    private void LetOthersEnd(ThreadContext context)
    {
        while (_runningThreads.Any(t => t.State != FrayThreadState.Created && t != context) ||
            (_suspended.Count > 0 && !Config.AbortThreadsAfterMainExit && !IsWindingDown))
        {
            try
            {
                context.State = FrayThreadState.MainExiting;
                _mainExiting = true;
                ScheduleNextOperation(true);
            }
            catch (TargetTerminateException e)
            {
                // If a deadlock is detected, force-unblock the blocked threads;
                // they will observe the abort at their next schedule point.
                if (e is DeadlockException)
                {
                    ForceUnblockAllBlockedThreads();
                }
            }
        }
    }

    public void MainExit()
    {
        using var call = BeginCall(out var context);
        End(context);
        _runningThread = null;
        Done();
    }

    private void Done()
    {
        foreach (var observer in Observers)
        {
            observer.OnExecutionDone(BugFound);
        }
        _mainExiting = false;
    }

    // ---------------------------------------------------------------------
    // Thread lifecycle
    // ---------------------------------------------------------------------

    private ThreadContext RegisterThread(Thread thread, string name, int parentIndex)
    {
        var context = new ThreadContext(this, thread, name, _registeredThreads.Count, parentIndex)
        {
            WakesAt = _clock.Now,
            InterruptSignaled = _interruptedBeforeStart.Remove(thread),
        };
        _registeredThreads.Add(context);
        _runningThreads.Add(context);
        return context;
    }

    private void End(ThreadContext context)
    {
        context.State = FrayThreadState.Completed;
        _runningThreads.Remove(context);
    }

    /// <summary>The thread is still somewhere without Fray, but nobody waits for it anymore.</summary>
    internal void Forget(ThreadContext context)
    {
        End(context);
        context.LetProcessEnd();
    }

    /// <summary>Registers a child thread, created by the currently running thread unless stated otherwise.</summary>
    public ThreadContext ThreadCreate(Thread thread, string name, ThreadContext? parent = null)
    {
        using var call = BeginCall();
        parent ??= FrayRuntime.CurrentThreadContext!;
        var context = RegisterThread(thread, name, parent.Index);
        context.IsTimerWork = parent.IsTimerWork;
        return context;
    }

    /// <summary>
    /// Entry point of a controlled child thread: registers itself on its own OS
    /// thread, signals the parent, and parks until the scheduler picks it.
    /// </summary>
    internal void ThreadRun(ThreadContext context, ThreadSignal started)
    {
        FrayRuntime.CurrentThreadContext = context;
        UncontrolledCode.ExcludeCurrentThread();
        context.State = FrayThreadState.Runnable;
        started.Give();
        context.Block();
    }

    /// <summary>
    /// The last thing that a controlled thread does: hands execution to the next
    /// thread without parking, because the OS thread is about to die.
    /// </summary>
    public void ThreadCompleted(ThreadContext context)
    {
        End(context);
        try
        {
            ScheduleNextOperationAndCheckDeadlock(false);
        }
        catch (TargetTerminateException)
        {
        }
    }

    /// <summary>Null if Fray does not control the thread.</summary>
    internal ThreadContext? FindThread(Thread thread) => _registeredThreads.Find(context => context.Thread == thread);

    /// <summary>
    /// Wakes the thread, or lets it fail as soon as it has to wait. It may not
    /// even have been started.
    /// </summary>
    internal void Interrupt(Thread thread)
    {
        using var call = BeginCall();
        // The thread may still get further before.
        BeforeObjectOperation(thread, MemoryOpType.MemoryWrite);
        if (FindThread(thread) is { } target)
        {
            if (target.Presence.IsAway)
            {
                Absences.Interrupt(target);
                return;
            }
            target.InterruptSignaled = true;
            target.WaitWasInterrupted |= InterruptEndsWait(target);
        }
        else if (thread.ThreadState.HasFlag(ThreadState.Unstarted))
        {
            _interruptedBeforeStart.Add(thread);
        }
        else
        {
            thread.Interrupt();
        }
    }

    /// <summary>A scheduling point of a thread that has nothing better to do.</summary>
    public void Yield() => Yield(milliseconds: 1);

    /// <param name="milliseconds">What passes if the others have nothing to do either.</param>
    internal void Yield(int milliseconds)
    {
        using var call = BeginCall(out var context);
        _clock.Poll(context, milliseconds);
        BeforeObjectOperation(context, MemoryOpType.MemoryRead);
    }

    /// <summary>The current thread has looked for something in a loop, but does not do that any more.</summary>
    internal void StopPolling()
    {
        using var call = BeginCall(out var context);
        _clock.StopPolling(context);
    }

    /// <summary>What code does that the current thread wakes, or the clock.</summary>
    private Reaction CurrentReaction => _clock.CurrentReaction ?? _registeredThreads[_currentThreadIndex].Reaction;

    /// <summary>What a thread does at first hardly takes any time in reality, either. But it may never stop.</summary>
    internal Reaction ReactionOfNewThread() => CurrentReaction.Or(new Reaction(Step, StepsToStart));

    /// <summary>What code does that goes on because of the current thread, or because of the time.</summary>
    /// <param name="since">
    /// In which step it had to wait. If time has passed before, it probably waits for a lock that others need again
    /// and again, and not for whatever comes with the time.
    /// </param>
    /// <param name="before">What it has done until then.</param>
    internal Reaction ReactionAfterWait(int since, Reaction before)
    {
        var current = CurrentReaction;
        return since <= current.Since ? current.Or(before) : before;
    }

    /// <summary>Code has to wait for something.</summary>
    /// <param name="reaction">What it does.</param>
    internal void OnWait(Reaction reaction) => _clock.OnWait(reaction, Step);

    /// <summary>Whether a timeout has elapsed (see <see cref="DeadlineFor"/>).</summary>
    internal bool HasPassed(long deadline) => _clock.HasPassed(deadline);

    public void ThreadSleep(long milliseconds)
    {
        using var call = BeginCall(out var context);
        // Even the shortest sleep lets the others go first.
        var deadline = DeadlineFor(milliseconds == 0 ? 1 : milliseconds);
        context.CheckInterrupt();
        // An infinite sleep must not return, so it cannot be modeled as a yield.
        if (Config.SleepAsYield && deadline != BlockedOperation.NotTimed)
        {
            context.WakesAt = deadline;
            BeforeObjectOperation(context, MemoryOpType.MemoryRead);
            context.CheckInterrupt();
            return;
        }
        WaitUntil(context, ResourceType.Sleep, () => false, deadline);
    }

    // ---------------------------------------------------------------------
    // Waiting
    // ---------------------------------------------------------------------

    /// <summary>
    /// For how many processors <see cref="Parallel"/> and others plan in this execution. That depends
    /// on the machine in .NET, and with it what can run at the same time. A replay has to do the same
    /// on every machine.
    /// </summary>
    internal int ProcessorCount
    {
        get
        {
            using var call = BeginCall();
            return _processorCount ??= 2 + (int)((uint)Randomness.NextInt() % 3);
        }
    }

    private int? _processorCount;

    /// <summary>From now on, the code waits for something.</summary>
    internal void Suspend(Resumption code)
    {
        lock (_suspended)
        {
            code.Place = _suspended.AddLast(code);
        }
    }

    /// <summary>The code can go on, if it has been waiting. A thread that Fray does not control may call this, too.</summary>
    internal void Resume(Resumption code)
    {
        lock (_suspended)
        {
            if (code.Place is { List: not null } place)
            {
                _suspended.Remove(place);
            }
        }
    }

    /// <summary>What this execution knows about an object. Every iteration starts anew.</summary>
    internal TState StateOf<TState>(object obj, Func<TState> create) where TState : class =>
        (TState)_states.GetValue(obj, _ => create());

    /// <summary>
    /// A scheduling point: the current thread is about to look at or to change
    /// an object that threads wait for, or several of them in a single step.
    /// </summary>
    internal void BeforeObjectOperation(object obj, MemoryOpType type, params object[] others)
    {
        using var call = BeginCall(out var context);
        context.PendingOperation = new ObjectOperation(obj, type, others);
        context.State = FrayThreadState.Runnable;
        ScheduleNextOperation(true);
    }

    /// <summary>
    /// Returns the answer to a question that the current thread has asked. If it
    /// is no, the thread may ask again until it changes (see <see cref="Clock"/>).
    /// </summary>
    internal bool Polled(bool answer)
    {
        if (!answer)
        {
            using var call = BeginCall(out var context);
            _clock.Poll(context);
        }
        return answer;
    }

    /// <summary>The current thread gives up a wait. If that took no time, it has only looked for something.</summary>
    /// <param name="start">When the wait began (see <see cref="Now"/>).</param>
    private bool GaveUp(long start) => Now == start && Polled(false);

    /// <summary>
    /// A scheduling point: the current thread is about to look at a clock. Returns
    /// what all of them show then, or null if these are the real ones.
    /// </summary>
    internal Moment? LookAtClock()
    {
        using var call = BeginCall(out var thread);
        var loop = thread.Loop;
        thread.Loop = default;
        if (ShowsRealTime)
        {
            // It does not depend on any other thread, and a loop may look at it a million times.
            return null;
        }
        if (thread.StaticConstructorDepth > 0)
        {
            return _shownTime.LookFromStaticConstructor(_clock.Now);
        }
        // A loop has to let others go on, no matter who has called it.
        return loop.Round == 0 && IsCalledByLibrary() ? thread.WithUnknownLock(Look) : Look();

        Moment? Look()
        {
            BeforeObjectOperation(_shownTime, MemoryOpType.MemoryWrite);
            _clock.OnLook(thread, loop, canWait: CanTimePass, Step);
            return _shownTime.Look(thread, _clock.Now, Decisions);
        }
    }

    /// <summary>The same for a call of code that was not rewritten. It may hold a lock that Fray does not know.</summary>
    internal Moment? LookAtClockForLibrary()
    {
        using var call = BeginCall(out var thread);
        return ShowsRealTime ? null : thread.WithUnknownLock<Moment?>(() =>
        {
            BeforeObjectOperation(_shownTime, MemoryOpType.MemoryWrite);
            _clock.OnLookOfLibrary(Step, Decisions);
            return _shownTime.Look(thread, _clock.Now, Decisions);
        });
    }

    /// <summary>
    /// Whether code that was not rewritten has called the current code of the test, and may hold a lock meanwhile. A library
    /// for dependency injection creates objects like that. This takes the time of several steps, so it does not search every
    /// time if a test looks at the clock very often: when in doubt, it is the case if it has been the case before.
    /// </summary>
    private bool IsCalledByLibrary()
    {
        if (_librarySearches > FreeLibrarySearches + Decisions / DecisionsPerLibrarySearch)
        {
            return _librariesCallTest;
        }
        _librarySearches++;
        var isCalled = CallbackHooks.IsCalledByLibrary();
        _librariesCallTest |= isCalled;
        return isCalled;
    }

    /// <summary>Whether the current thread can wait for others, so that time passes if they have nothing to do.</summary>
    internal bool CanTimePass
    {
        get
        {
            using var call = BeginCall(out var context);
            return _clock.IsReal || (!IsWindingDown && !context.MustNotBeInterrupted);
        }
    }

    /// <summary>What the clocks show without a look at them. Null if they are the real ones.</summary>
    internal Moment? PeekAtClock() => ShowsRealTime ? null : _shownTime.Peek(_clock.Now);

    private bool ShowsRealTime => _clock.IsReal || Config.RealClocks;

    /// <summary>
    /// Blocks the current thread until <paramref name="attempt"/> succeeds. It is
    /// repeated whenever somebody calls <see cref="Wake(object)"/> for the
    /// resource, and a last time once the timeout has elapsed or the wait was
    /// canceled. Returns whether it succeeded. This is no scheduling point unless
    /// the thread has to block.
    /// </summary>
    /// <param name="callsTest">Whether an attempt may call the test, which can really wait then.</param>
    internal bool WaitUntil(object resource, ResourceType type, Func<bool> attempt,
        long blockedUntil = BlockedOperation.NotTimed, CancellationToken cancellationToken = default,
        Interrupts interrupts = Interrupts.All, bool callsTest = false)
    {
        // If it does not, others cannot go on in the middle of it.
        using var wholeCall = callsTest ? default : BeginCall();
        var presence = FrayRuntime.CurrentThreadContext!.Presence;
        long? start = null;
        var registration = default(CancellationTokenRegistration);
        try
        {
            while (true)
            {
                var returns = presence.Returns;
                if (attempt())
                {
                    return true;
                }
                using var call = BeginCall(out var context);
                if (presence.Returns != returns)
                {
                    // Others may have changed the resource. They could not wake a thread that was not waiting yet.
                    continue;
                }
                if (start == null)
                {
                    start = Now;
                    registration = CancellationCallbacks.React(this, cancellationToken, () => Wake(context));
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (_clock.HasPassed(blockedUntil))
                {
                    return GaveUp(start.Value);
                }
                Block(context, new WaitBlocked(resource, type, blockedUntil, interrupts), interrupts);
            }
        }
        finally
        {
            registration.Unregister();
        }
    }

    /// <summary>
    /// Whatever comes first ends the wait. That is the interrupt as well if the thread could go on, but has
    /// not done so yet, because it is not punctual, or because it may not have noticed the signal.
    /// </summary>
    private bool InterruptEndsWait(ThreadContext thread)
    {
        if (thread.PendingOperation is BlockedOperation blocked)
        {
            blocked.Unblock(thread, InterruptionType.Interrupt);
            if (thread.PendingOperation != blocked)
            {
                return true;
            }
        }
        return thread.Wait is { } wait &&
            (_clock.Now <= wait.UnsureUntil ||
                (wait.BlockedUntil != BlockedOperation.NotTimed && thread.WakesAt >= wait.BlockedUntil)) &&
            // It cannot go on before the interrupt if somebody else has the lock that it needs, but then,
            // it may still be so slow that it only looks once it has got the lock.
            (thread.State != FrayThreadState.Blocked || Randomness.NextInt() % 2 == 0);
    }

    /// <summary>Lets the threads that wait for the resource try again.</summary>
    internal void Wake(object resource)
    {
        using var call = BeginCall();
        foreach (var thread in _runningThreads)
        {
            if (thread.PendingOperation is WaitBlocked wait && wait.Resource == resource)
            {
                Wake(thread);
            }
        }
    }

    /// <summary>Lets the thread try again if it waits.</summary>
    internal void Wake(ThreadContext thread)
    {
        using var call = BeginCall();
        if (thread is { State: FrayThreadState.Blocked, PendingOperation: WaitBlocked wait })
        {
            thread.WakesAt = _clock.Now;
            wait.Unblock(thread, InterruptionType.ResourceAvailable);
        }
    }

    /// <summary>
    /// Parks the current thread until something wakes it. An interrupt only takes
    /// effect here: a thread that does not have to block keeps it for later.
    /// </summary>
    private void Block(ThreadContext context, BlockedOperation operation, Interrupts interrupts)
    {
        if (interrupts == Interrupts.All)
        {
            context.CheckInterrupt();
        }
        context.PendingOperation = operation;
        context.State = FrayThreadState.Blocked;
        Park(context, interrupts switch
        {
            Interrupts.None => null,
            Interrupts.DuringTheWait => new InterruptibleWait(operation.BlockedUntil, InterruptibleWait.Never),
            // Only right at the start: the thread has just decided to wait, but looks for interrupts first.
            _ when operation.ResourceInfo.Type is ResourceType.Lock or ResourceType.ReaderWriterLock =>
                new InterruptibleWait(operation.BlockedUntil, _clock.Now + _clock.ToleranceMs),
            _ => new InterruptibleWait(operation.BlockedUntil, InterruptibleWait.Always),
        });
        context.CheckWait();
    }

    /// <param name="wait">Null if no interrupt can end it.</param>
    private void Park(ThreadContext context, InterruptibleWait? wait)
    {
        context.Wait = wait;
        try
        {
            ScheduleNextOperation(true);
        }
        finally
        {
            context.Wait = null;
        }
    }

    /// <summary>
    /// Calls <paramref name="elapsed"/> at the deadline, on whatever thread is
    /// about to be suspended then: it must not contain a scheduling point.
    /// </summary>
    /// <param name="isTick">Whether it belongs to a timer that can start itself again.</param>
    /// <param name="kind">See <see cref="Clock.StartTimer"/>.</param>
    internal ModelTimer StartTimer(long deadline, Action elapsed, bool isTick = false, Func<WaitKind>? kind = null)
    {
        using var call = BeginCall();
        return _clock.StartTimer(deadline, elapsed, isTick, kind);
    }

    internal int TimerCount => _clock.TimerCount;

    // ---------------------------------------------------------------------
    // Monitor / lock operations
    // ---------------------------------------------------------------------

    private LockContext GetLockContext(object lockObject) =>
        _lockManager.GetValue(lockObject, o => new ReentrantLockContext(o));

    private ObjectNotifyContext GetObjectNotifyContext(object obj) =>
        (ObjectNotifyContext)_signalManager.GetValue(obj, o =>
        {
            var lockContext = GetLockContext(o);
            var signalContext = new ObjectNotifyContext(lockContext);
            lockContext.SignalContexts.Add(signalContext);
            return signalContext;
        });

    // Unlike Java's synchronized, .NET's Monitor.Enter (and thus the C# lock
    // statement) responds to Thread.Interrupt if it has to wait.
    public void MonitorEnter(object lockObject) => LockLock(lockObject, canInterrupt: true);

    public void MonitorExit(object lockObject)
    {
        using var call = BeginCall(out var context);
        var lockContext = GetLockContext(lockObject);
        if (!lockContext.IsLockHolder(context))
        {
            throw new SynchronizationLockException("Monitor is not held by the current thread.");
        }
        UnlockImpl(lockContext, context, unlockBecauseOfWait: false);
    }

    public bool ObjectWait(object lockObject, int millisecondsTimeout, bool canInterrupt) =>
        WaitImpl(GetObjectNotifyContext(lockObject), ObjectIds.Of(lockObject), millisecondsTimeout, canInterrupt);

    public void ObjectPulse(object lockObject, bool all) => ObjectPulseImpl(lockObject, all, checkHolder: true);

    private void ObjectPulseImpl(object lockObject, bool all, bool checkHolder)
    {
        using var call = BeginCall(out var context);
        var lockContext = GetLockContext(lockObject);
        if (checkHolder && !lockContext.IsLockHolder(context))
        {
            throw new SynchronizationLockException("Monitor is not held by the current thread.");
        }
        if (_signalManager.TryGetValue(lockObject, out var signalContext))
        {
            signalContext.Signal(Randomness, all);
        }
    }

    public void LockLock(object lockObject, bool canInterrupt) =>
        LockImpl(GetLockContext(lockObject), lockObject, canInterrupt, BlockedOperation.NotTimed);

    public bool LockTryLock(object lockObject, int millisecondsTimeout)
    {
        using var limit = LimitWait(millisecondsTimeout);
        return LockImpl(GetLockContext(lockObject), lockObject, canInterrupt: true, limit.Deadline);
    }

    public void LockUnlock(object lockObject)
    {
        using var call = BeginCall(out var context);
        var lockContext = GetLockContext(lockObject);
        if (!lockContext.IsLockHolder(context))
        {
            throw new SynchronizationLockException("Lock is not held by the current thread.");
        }
        UnlockImpl(lockContext, context, unlockBecauseOfWait: false);
    }

    /// <summary>Whether the current thread holds the lock, which no other thread can change.</summary>
    public bool LockIsHeld(object lockObject)
    {
        using var call = BeginCall(out var context);
        return GetLockContext(lockObject).IsLockHolder(context);
    }

    public void RegisterCondition(object condition, object lockObject)
    {
        var lockContext = GetLockContext(lockObject);
        var conditionContext = new ConditionSignalContext(lockContext, condition);
        lockContext.SignalContexts.Add(conditionContext);
        _signalManager.AddOrUpdate(condition, conditionContext);
    }

    private ConditionSignalContext GetConditionContext(object condition, object lockObject)
    {
        if (!_signalManager.TryGetValue(condition, out var signalContext))
        {
            RegisterCondition(condition, lockObject);
            _signalManager.TryGetValue(condition, out signalContext);
        }
        return (ConditionSignalContext)signalContext!;
    }

    public bool ConditionAwait(object condition, object lockObject, int millisecondsTimeout, bool canInterrupt) =>
        WaitImpl(GetConditionContext(condition, lockObject), ObjectIds.Of(condition), millisecondsTimeout, canInterrupt);

    public void ConditionSignal(object condition, object lockObject, bool all)
    {
        using var call = BeginCall(out var context);
        var signalContext = GetConditionContext(condition, lockObject);
        if (!signalContext.LockContext.IsLockHolder(context))
        {
            throw new SynchronizationLockException("Lock is not held by the current thread.");
        }
        signalContext.Signal(Randomness, all);
    }

    /// <summary>
    /// The wait protocol shared by monitor waits and condition awaits: a
    /// schedule point, releasing the lock, parking until signaled *and*
    /// scheduled, then reacquiring the lock.
    /// </summary>
    private bool WaitImpl(SignalContext signalContext, int resourceId, int millisecondsTimeout, bool canInterrupt)
    {
        using var call = BeginCall(out var context);
        using var limit = LimitWait(millisecondsTimeout);
        var lockContext = signalContext.LockContext;

        context.PendingOperation = new ObjectWaitOperation(resourceId);
        context.State = FrayThreadState.Runnable;
        ScheduleNextOperation(true);

        if (canInterrupt)
        {
            context.CheckInterrupt();
        }
        if (!lockContext.IsLockHolder(context))
        {
            throw new SynchronizationLockException("Wait requires the lock to be held by the current thread.");
        }

        var start = Now;
        signalContext.AddWaitingThread(context, limit.Deadline, canInterrupt);
        UnlockImpl(lockContext, context, unlockBecauseOfWait: true);

        // Spurious wakeups are allowed by both JVM and .NET monitor semantics;
        // exploring them finds bugs in code that does not re-check conditions.
        if (Config.AllowSpuriousWakeups && Randomness.NextInt() % 2 == 0)
        {
            signalContext.UnblockThread(context, InterruptionType.ResourceAvailable);
            if (limit.Deadline != BlockedOperation.NotTimed)
            {
                // It does the same as if its time had come.
                context.Reaction = _clock.NewReaction;
            }
        }

        CheckDeadlock(() =>
        {
            signalContext.UnblockThread(context, InterruptionType.Force);
            var locked = lockContext.Lock(context, shouldBlock: false, lockBecauseOfWait: true, canInterrupt: false);
            VerifyOrReport(locked, "Lock must be available after forced wakeup.");
            context.PendingOperation = new ThreadResumeOperation(true, lockContext);
            context.State = FrayThreadState.Running;
        });

        // Parks until a signal (or timeout/interrupt) made this thread runnable
        // and the scheduler picked it again.
        try
        {
            Park(context, canInterrupt ? new InterruptibleWait(limit.Deadline, InterruptibleWait.Always) : null);
        }
        catch (TargetTerminateException)
        {
            // Unwound in the middle of the wait: this thread will not reacquire
            // the lock anymore, so the lock must not keep track of it either.
            lockContext.WakingThreads.Remove(context.Index);
            throw;
        }
        finally
        {
            // Until now, a signal could still reach it, even after the timeout.
            signalContext.WaitingThreads.Remove(context);
        }

        var pendingOperation = context.PendingOperation;
        VerifyOrReport(pendingOperation is ThreadResumeOperation, "Wait resumed with unexpected operation.");
        // By invariant the lock is reacquirable when a waiting thread is
        // rescheduled; the loop only spins during forced wind-down recovery.
        try
        {
            while (!lockContext.Lock(context, shouldBlock: true, lockBecauseOfWait: true, canInterrupt: false))
            {
                context.PendingOperation = new LockBlocked(BlockedOperation.NotTimed, lockContext);
                context.State = FrayThreadState.Blocked;
                ScheduleNextOperationAndCheckDeadlock(true);
            }
        }
        finally
        {
            lockContext.RemoveWaiter(context);
        }
        if (canInterrupt)
        {
            context.CheckWait();
        }
        return pendingOperation is not ThreadResumeOperation { NoTimeout: false } || GaveUp(start);
    }

    private bool LockImpl(LockContext lockContext, object lockObject, bool canInterrupt, long blockedUntil)
    {
        using var call = BeginCall(out var context);
        context.PendingOperation = new LockLockOperation(lockObject);
        context.State = FrayThreadState.Runnable;
        ScheduleNextOperation(true);

        var start = Now;
        try
        {
            // A loop is required: even when an unlock made this thread runnable, a
            // third thread may have acquired the lock before this thread ran.
            while (true)
            {
                var canWait = !_clock.HasPassed(blockedUntil);
                if (lockContext.Lock(context, canWait, lockBecauseOfWait: false, canInterrupt && canWait))
                {
                    return true;
                }
                if (!canWait)
                {
                    return GaveUp(start);
                }
                Block(context, new LockBlocked(blockedUntil, lockContext), canInterrupt ? Interrupts.All : Interrupts.None);
            }
        }
        finally
        {
            lockContext.RemoveWaiter(context);
        }
    }

    private void UnlockImpl(LockContext lockContext, ThreadContext context, bool unlockBecauseOfWait) =>
        lockContext.Unlock(context, unlockBecauseOfWait, BugFound != null);

    // ---------------------------------------------------------------------
    // Reader-writer locks
    // ---------------------------------------------------------------------

    private (ReadLockContext Read, WriteLockContext Write) GetRwLockContexts(object rwLock)
    {
        var pair = _rwLockManager.GetValue(rwLock, o =>
        {
            var readContext = new ReadLockContext(o);
            var writeContext = new WriteLockContext(o);
            readContext.WriteLockContext = writeContext;
            writeContext.ReadLockContext = readContext;
            return Tuple.Create(readContext, writeContext);
        });
        return (pair.Item1, pair.Item2);
    }

    public void RwLockLock(object rwLock, bool isWrite)
    {
        using var call = BeginCall(out var context);
        var (read, write) = GetRwLockContexts(rwLock);
        if (isWrite && read.IsHeldBy(context) && !write.IsHeldBy(context))
        {
            // As in .NET: two readers upgrading at the same time would wait
            // for each other forever.
            throw new LockRecursionException(
                "The write lock cannot be acquired while the current thread holds the read lock. " +
                "Release the read lock first.");
        }
        LockImpl(isWrite ? write : read, rwLock, canInterrupt: false, BlockedOperation.NotTimed);
    }

    public void RwLockUnlock(object rwLock, bool isWrite)
    {
        using var call = BeginCall(out var context);
        var lockContext = GetRwLockContext(rwLock, isWrite);
        if (!lockContext.IsLockHolder(context))
        {
            throw new SynchronizationLockException("Reader-writer lock is not held by the current thread.");
        }
        UnlockImpl(lockContext, context, unlockBecauseOfWait: false);
    }

    private LockContext GetRwLockContext(object rwLock, bool isWrite)
    {
        var (read, write) = GetRwLockContexts(rwLock);
        return isWrite ? write : (LockContext)read;
    }

    // ---------------------------------------------------------------------
    // Wait handles
    // ---------------------------------------------------------------------

    private readonly ConditionalWeakTable<WaitHandle, WaitHandleContext> _waitHandleManager = new();
    private readonly Dictionary<string, MutexContext> _namedMutexes = new();

    /// <summary>The model of the handle in this execution.</summary>
    internal WaitHandleContext GetWaitHandleContext(WaitHandle waitHandle, Func<RunContext, WaitHandleContext> create) =>
        _waitHandleManager.GetValue(waitHandle, _ => create(this));

    /// <summary>A scheduling point: the current thread is about to use the handles.</summary>
    internal void BeforeHandleOperation(params WaitHandleContext[] handles)
    {
        using var call = BeginCall(out var context);
        context.PendingOperation = new HandleOperation(handles);
        context.State = FrayThreadState.Runnable;
        ScheduleNextOperation(true);
    }

    /// <summary>
    /// Waits for one or for all of the handles. This is no scheduling point
    /// unless the thread has to block. Returns null if it took too long.
    /// </summary>
    internal HandleWait? WaitForHandles(IReadOnlyList<WaitHandleContext> handles, bool all, int millisecondsTimeout,
        bool ignoresInterrupts = false)
    {
        using var call = BeginCall(out var context);
        var start = Now;
        using var limit = LimitWait(millisecondsTimeout);
        context.CheckInterrupt();
        if (all && OperatingSystem.IsWindows() && handles.Count(handle => handle is MutexContext) > 1)
        {
            // Nobody can say in which order the thread gets them there. If it never releases them, others get
            // them in the same order.
            handles = handles.OrderBy(_ => Randomness.NextInt()).ToArray();
        }
        var wait = new HandleWait(context, handles, all, ignoresInterrupts);
        while (!wait.TryEnd())
        {
            if (_clock.HasPassed(limit.Deadline))
            {
                GaveUp(start);
                return null;
            }
            if (!wait.IgnoresInterrupts)
            {
                context.CheckInterrupt();
            }
            wait.Block();
            context.PendingOperation = new HandleWaitBlocked(wait, limit.Deadline);
            context.State = FrayThreadState.Blocked;
            try
            {
                Park(context, wait.IgnoresInterrupts ? null : new InterruptibleWait(limit.Deadline,
                    wait.CollectsHandles ? InterruptibleWait.Always : InterruptibleWait.Never));
            }
            finally
            {
                wait.Leave();
            }
            context.CheckWait();
        }
        return wait;
    }

    /// <summary>Lets others have the mutexes that the thread still owns at its end.</summary>
    internal void AbandonMutexes(ThreadContext thread)
    {
        if (thread.IsPoolThread || thread.OwnedMutexes.Count == 0)
        {
            return;
        }
        var mutexes = thread.OwnedMutexes.ToArray();
        if (Environment.Version.Major >= 11 && !OperatingSystem.IsWindows())
        {
            // .NET 11 no longer leaves this to its platform layer and starts with the last one.
            Array.Reverse(mutexes);
        }
        // Others may notice that it still owns them, even if they already know that it has ended. On Windows, they
        // can already have one of them while it still owns the next one.
        foreach (var together in mutexes.Chunk(OperatingSystem.IsWindows() ? 1 : mutexes.Length))
        {
            BeforeHandleOperation(together);
            foreach (var mutex in together)
            {
                mutex.Abandon();
            }
        }
    }

    /// <summary>The mutex with this name, if this execution uses one at the moment.</summary>
    internal MutexContext? FindNamedMutex(string name) =>
        _namedMutexes.TryGetValue(name, out var mutex) && mutex.Exists ? mutex : null;

    /// <summary>The model that <paramref name="instance"/> shares with all others of the same name.</summary>
    internal MutexContext GetNamedMutex(string name, bool isForCurrentUserOnly, WaitHandle instance)
    {
        var mutex = FindNamedMutex(name) ?? new MutexContext(instance)
        {
            IsNamed = true,
            IsForCurrentUserOnly = isForCurrentUserOnly,
        };
        _namedMutexes[name] = mutex;
        mutex.AddInstance(instance);
        return mutex;
    }

    // ---------------------------------------------------------------------
    // Memory operations
    // ---------------------------------------------------------------------

    public void MemoryOperation(int resourceId, MemoryOpType type)
    {
        using var call = BeginCall(out var context);
        if (FindUnknownLock(context))
        {
            return;
        }
        context.PendingOperation = new MemoryOperation(resourceId, type);
        context.State = FrayThreadState.Runnable;
        ScheduleNextOperation(true);
    }

    // ---------------------------------------------------------------------
    // Collections
    // ---------------------------------------------------------------------

    /// <summary>
    /// The current thread is about to call a method of .NET that uses collections or streams, for
    /// example. For that, .NET takes <paramref name="locks"/>, which the test can use as well, like
    /// that of <see cref="Console.Out"/>. While it has them, it may call methods of the test.
    /// </summary>
    internal void CallOfNet<TOperation>(IEnumerable<object> locks, IEnumerable<TOperation> operations)
        where TOperation : Operation, IUnsafeOperation
    {
        var taken = new List<object>();
        try
        {
            foreach (var lockObject in locks)
            {
                MonitorEnter(lockObject);
                taken.Add(lockObject);
            }
            foreach (var operation in operations)
            {
                UnsafeOperation(operation);
            }
        }
        finally
        {
            // Only from now on, it depends on .NET how long the thread has them.
            using var call = BeginCall(out var context);
            context.LocksOfNet.AddRange(taken);
        }
    }

    /// <summary>Whether .NET still has one of the locks for the current thread. See <see cref="CallOfNet"/>.</summary>
    private bool HoldsLockOfNet(ThreadContext currentThread)
    {
        if (currentThread.LocksOfNet.Count == 0)
        {
            return false;
        }
        currentThread.LocksOfNet.RemoveAll(lockObject =>
        {
            var isReleased = !Monitor.IsEntered(lockObject);
            if (isReleased)
            {
                UnlockImpl(GetLockContext(lockObject), currentThread, unlockBecauseOfWait: false);
            }
            return isReleased;
        });
        return currentThread.LocksOfNet.Count > 0;
    }

    /// <summary>
    /// A scheduling point. If another thread is about to use the same object, nothing keeps them
    /// from doing so at the same time.
    /// </summary>
    internal void UnsafeOperation<TOperation>(TOperation operation) where TOperation : Operation, IUnsafeOperation
    {
        using var call = BeginCall(out var context);
        // A static constructor only runs once, so a replay might not find anything in there.
        if (!Config.AllowCollectionRaces && !IsWindingDown && context.StaticConstructorDepth == 0 &&
            _runningThreads.Find(thread => thread is { State: FrayThreadState.Runnable, PendingOperation: IUnsafeOperation other } &&
                operation.ConflictsWith(other)) is { } first)
        {
            ReportError(CreateCollectionRace(operation, (IUnsafeOperation)first.PendingOperation));
            _reportsPlace = first;
            throw Abort(context, new TargetTerminateException());
        }
        if (FindUnknownLock(context))
        {
            return;
        }
        context.PendingOperation = operation;
        context.State = FrayThreadState.Runnable;
        try
        {
            ScheduleNextOperation(true);
        }
        finally
        {
            if (_reportsPlace == context)
            {
                // Nobody else can find out where a thread is.
                _reportsPlace = null;
                ErrorReport += $"Thread: {context.Name}\n{TestStackTrace.OfCurrentThread()}\n";
            }
        }
    }

    private static CollectionRaceException CreateCollectionRace(IUnsafeOperation operation, IUnsafeOperation earlier) =>
        new($"{operation.DescribeConflictWith(earlier)}: " +
            $"one calls {operation.Method}, and the other one calls {earlier.Method}. " +
            $"In reality, {operation.Consequences}. " +
            "If this does not matter for the test, set AllowCollectionRaces to true.",
            TestStackTrace.OfCurrentThread());

    // ---------------------------------------------------------------------
    // Scheduling
    // ---------------------------------------------------------------------

    private void ForceUnblockAllBlockedThreads()
    {
        foreach (var thread in _runningThreads)
        {
            if (thread.State == FrayThreadState.Blocked && thread.PendingOperation is BlockedOperation blocked)
            {
                blocked.Unblock(thread, InterruptionType.Force);
            }
        }
    }

    public void ScheduleNextOperationAndCheckDeadlock(bool shouldBlockCurrentThread)
    {
        try
        {
            ScheduleNextOperation(shouldBlockCurrentThread);
        }
        catch (DeadlockException)
        {
            ForceUnblockAllBlockedThreads();
            ScheduleNextOperation(shouldBlockCurrentThread);
        }
    }

    /// <summary>Reports a deadlock when no thread can make progress, after running <paramref name="cleanUp"/>.</summary>
    public void CheckDeadlock(Action cleanUp)
    {
        var deadlock = false;
        if (_runningThreads.All(t => !t.Schedulable()))
        {
            GetEnabledOperations();
            deadlock = _runningThreads.All(t => !t.Schedulable());
        }
        if (deadlock)
        {
            var e = new DeadlockException();
            ReportError(e);
            cleanUp();
            throw Abort(_registeredThreads[_currentThreadIndex], e);
        }
    }

    /// <summary>Whether everything is over, except for threads that still wait without Fray.</summary>
    private bool OnlyAbsentAreLeft => IsWindingDown && Absences.HasAny && _runningThreads.TrueForAll(thread =>
        Absences.Contains(thread) || thread.State is FrayThreadState.Created or FrayThreadState.MainExiting);

    public IReadOnlyList<ThreadContext> GetEnabledOperations()
    {
        // At the end, threads do not have to wait anymore: they are unwound.
        if (!IsWindingDown)
        {
            Absences.Look(_registeredThreads[_currentThreadIndex]);
            ForeignTasks.Look(Step);
            _clock.Advance(_runningThreads, _suspended.Count > 0, Step);
        }
        else if (OnlyAbsentAreLeft)
        {
            Absences.WaitAtEnd(_registeredThreads[_mainThreadIndex]);
        }
        _enabledBuffer.Clear();
        foreach (var thread in _runningThreads)
        {
            if (thread.State == FrayThreadState.Runnable)
            {
                if (thread.MustNotBeInterrupted)
                {
                    _enabledBuffer.Clear();
                    _enabledBuffer.Add(thread);
                    return _enabledBuffer;
                }
                _enabledBuffer.Add(thread);
            }
        }
        // _runningThreads is in index order, so the buffer already is too.
        return _enabledBuffer;
    }

    /// <summary>
    /// The scheduling point: asks the scheduler for the next thread, hands
    /// execution over, and (optionally) parks the calling thread until it is
    /// picked again.
    /// </summary>
    public void ScheduleNextOperation(bool shouldBlockCurrentThread)
    {
        var currentThread = _registeredThreads[_currentThreadIndex];
        VerifyOrReport(_runningThreads.All(t => t.State != FrayThreadState.Running),
            "No thread may be in Running state at a schedule point.");

        LeaveBeforeStep(currentThread);
        AbortIfWindingDown(currentThread);
        GoOnUnwinding(currentThread);

        FindUnknownLock(currentThread);
        if (currentThread.MustNotBeInterrupted && currentThread.State == FrayThreadState.Runnable)
        {
            // There is nothing to choose. Not asking the scheduler keeps the
            // schedule independent of whether the constructor, which runs only
            // once per process, already ran before.
            CountStep(currentThread);
            currentThread.State = FrayThreadState.Running;
            BeforeResume(currentThread);
            return;
        }

        var nextThread = ChooseNextThread(currentThread, isAway: false);
        if (nextThread == null || (nextThread != currentThread && !shouldBlockCurrentThread))
        {
            return;
        }
        if (nextThread != currentThread)
        {
            currentThread.Block();
            // The execution may have started to wind down while this thread was
            // parked. Being woken then does not mean that it got what it was
            // waiting for (see ForceUnblockAllBlockedThreads).
            AbortIfWindingDown(currentThread);
        }
        Absences.OnTurn(currentThread);
    }

    /// <summary>
    /// In a replay: others have gone on without the current thread before it has got here, but this time, it did not have
    /// to wait. The steps of a static constructor do not count, because the original execution may not have run it.
    /// </summary>
    private static void LeaveBeforeStep(ThreadContext currentThread)
    {
        if (currentThread is { Presence.IsLeaving: true, State: FrayThreadState.Runnable, PendingOperation: var operation } &&
            currentThread.StaticConstructorDepth == 0)
        {
            currentThread.Presence.Leave();
            currentThread.PendingOperation = operation;
            currentThread.State = FrayThreadState.Runnable;
        }
    }

    /// <summary>
    /// Whether anything can happen without the thread that has its turn, as far as the others are concerned.
    /// </summary>
    internal bool CanGoOnWithout(ThreadContext thread) =>
        Absences.HasAny || ForeignTasks.HasPending || _clock.HasDeadline(_runningThreads) ||
        _runningThreads.Exists(other => other != thread && (other.State == FrayThreadState.Runnable ||
            (IsWindingDown && other.State == FrayThreadState.Blocked)));

    /// <summary>
    /// Others go on, because the thread that has its turn waits for something without Fray (see <see cref="Core.Absences"/>).
    /// </summary>
    internal void GoOnWithout(ThreadContext thread, AbsenceReason reason)
    {
        thread.Presence.EnterFray();
        try
        {
            Absences.Begin(thread, reason);
            ChooseNextThread(thread, isAway: true);
        }
        catch (DeadlockException)
        {
            ForceUnblockAllBlockedThreads();
            ChooseNextThread(thread, isAway: true);
        }
        finally
        {
            thread.Presence.LeaveFray();
        }
    }

    /// <summary>The same for a thread that Fray does not control. It acts on behalf of the other one.</summary>
    internal void GoOnWithoutOther(ThreadContext thread, AbsenceReason reason)
    {
        FrayRuntime.CurrentThreadContext = thread;
        try
        {
            GoOnWithout(thread, reason);
        }
        finally
        {
            FrayRuntime.CurrentThreadContext = null;
        }
    }

    /// <summary>
    /// Asks the scheduler for the next thread, and lets it run. Returns that thread, or null if there is nothing left to do
    /// for any but the main thread.
    /// </summary>
    /// <param name="currentThread">The one that has had its turn until now.</param>
    /// <param name="isAway">Whether its turn is over although it has not got to its next step.</param>
    private ThreadContext? ChooseNextThread(ThreadContext currentThread, bool isAway)
    {
        var enabledOperations = GetEnabledOperations();

        if (enabledOperations.Count == 0)
        {
            if (OnlyAbsentAreLeft)
            {
                // The main thread is one of them, and does not come back. The time limit puts an end to this.
                return null;
            }
            if (_runningThreads.All(t => t.State != FrayThreadState.Blocked) &&
                (_currentThreadIndex != _mainThreadIndex || _suspended.Count == 0))
            {
                // Nothing left to run: hand control back to the main thread.
                if (_currentThreadIndex != _mainThreadIndex)
                {
                    _currentThreadIndex = _mainThreadIndex;
                    BeginTurn(_registeredThreads[_mainThreadIndex], isParked: true);
                }
                return null;
            }
            var deadlock = new DeadlockException();
            var mayEnd = _isCleaningUp && !IsWindingDown;
            ReportError(deadlock);
            if (mayEnd)
            {
                // The others are unwound now. That may be all that the main thread waits for.
                ForceUnblockAllBlockedThreads();
                return ChooseNextThread(currentThread, isAway);
            }
            if (!isAway && !currentThread.IsEnding)
            {
                // This unwinds the thread, like the others.
                currentThread.IsAborted = true;
            }
            throw deadlock;
        }

        if (!isAway)
        {
            CountStep(currentThread);
        }
        Decisions++;

        ThreadContext nextThread;
        try
        {
            nextThread = Scheduler.ScheduleNextOperation(_fairness.Choose(enabledOperations, Decisions), _runningThreads);
        }
        catch (Exception e)
        {
            ReportError(e);
            nextThread = enabledOperations[0];
        }

        foreach (var observer in Observers)
        {
            observer.OnNewSchedule(_runningThreads, nextThread);
        }
        _currentThreadIndex = nextThread.Index;
        nextThread.StandsIn = enabledOperations.Count == 1 && Absences.HasAny;
        nextThread.State = FrayThreadState.Running;
        _fairness.OnStep(nextThread);
        _clock.MoveTo(nextThread.WakesAt);
        if (!nextThread.IsTimerWork)
        {
            _clock.OnProgress();
        }
        if (currentThread != nextThread)
        {
            foreach (var observer in Observers)
            {
                observer.OnContextSwitch(currentThread, nextThread);
            }
        }
        BeforeResume(nextThread);
        BeginTurn(nextThread, isParked: isAway || currentThread != nextThread);
        return nextThread;
    }

    /// <param name="isParked">Whether the thread waits for its turn.</param>
    private void BeginTurn(ThreadContext nextThread, bool isParked)
    {
        nextThread.IsCalledByLibrary = null;
        _runningThread = nextThread;
        nextThread.Presence.BeginTurn(Absences.VisitsUntilAbsence(Decisions));
        if (isParked)
        {
            nextThread.Presence.CountContentions();
            nextThread.Unblock();
        }
    }

    /// <summary>
    /// Finds out about <see cref="ThreadContext.LocksOfNet"/> and
    /// <see cref="ThreadContext.MayHoldUnknownLock"/>. The latter takes the time of several
    /// steps, so tests that compare a lot do not look every time: when in doubt, the thread
    /// is not interrupted.
    /// </summary>
    private bool FindUnknownLock(ThreadContext currentThread)
    {
        if (currentThread.StaticConstructorDepth > 0)
        {
            // It is not interrupted anyway, and nothing may depend on whether the
            // constructor has already run before.
            return false;
        }
        return HoldsLockOfNet(currentThread) || (currentThread.MayHoldUnknownLock ??=
            _lockSearches++ > FreeLockSearches + Decisions / DecisionsPerLockSearch ||
            CallbackHooks.AreUnderLock(currentThread.CallbackDepth));
    }

    private void CountStep(ThreadContext currentThread)
    {
        // Nothing may depend on whether a static constructor has already run before.
        var steps = currentThread.StaticConstructorDepth > 0 ? ++_stepsOfStaticConstructors : ++Step;
        if (steps > _maxSteps && !currentThread.IsEnding)
        {
            throw Abort(currentThread, CutOff());
        }
    }

    /// <summary>
    /// Unwinds the thread once a bug was found or the main thread exited. The
    /// main thread is exempt because it finishes the execution, and so are
    /// threads that already run their completion protocol.
    /// </summary>
    private void AbortIfWindingDown(ThreadContext thread)
    {
        if (IsWindingDown && !thread.IsExiting && thread.Index != _mainThreadIndex)
        {
            throw Abort(thread, new TargetTerminateException());
        }
    }

    /// <summary>
    /// Throws again what has ended code that ran while the current thread was completing a task: .NET does
    /// not pass on the exception.
    /// </summary>
    internal void GoOnUnwinding()
    {
        using var call = BeginCall(out var context);
        GoOnUnwinding(context);
    }

    private static void GoOnUnwinding(ThreadContext thread)
    {
        if (thread is { Unwinding: { } reason, IsEnding: false })
        {
            thread.Unwinding = null;
            throw Abort(thread, reason);
        }
    }

    /// <summary>Ends an execution that takes too many steps, as a finding if it is conclusive.</summary>
    private LivenessException CutOff()
    {
        var reason = new LivenessException(Config.MaxScheduledSteps);
        var timeoutPending = _clock.TimerCount > 0 || ForeignTasks.HasPending || Absences.HasAny || _runningThreads.Any(t =>
            t.Limit != null || t.Polls.StepsOfLoop > 0 ||
            (t.State == FrayThreadState.Blocked && t.PendingOperation is BlockedOperation { IsTimed: true }));
        if (Config.ReportLivelocks && !timeoutPending)
        {
            // Shows where the loop is.
            ExceptionDispatchInfo.SetCurrentStackTrace(reason);
            ReportError(reason);
        }
        StepLimitReached = BugFound == null;
        _isOver = true;
        return reason;
    }

    internal static TargetTerminateException Abort(ThreadContext thread, TargetTerminateException reason)
    {
        thread.State = FrayThreadState.Running;
        thread.IsAborted = true;
        return reason;
    }

    private static void BeforeResume(ThreadContext nextThread)
    {
        // Threads woken from a wait reacquire the lock when they resume; the
        // resume operation carries the timeout flag.
        switch (nextThread.PendingOperation)
        {
            case ObjectWakeBlocked wake:
                nextThread.PendingOperation = new ThreadResumeOperation(wake.NoTimeout, wake.ObjectContext.LockContext);
                break;
            case ConditionWakeBlocked wake:
                nextThread.PendingOperation = new ThreadResumeOperation(wake.NoTimeout, wake.ConditionContext.LockContext);
                break;
        }
    }
}
