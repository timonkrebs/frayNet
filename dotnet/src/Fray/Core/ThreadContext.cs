using Fray.Core.Contexts;
using Fray.Core.Operations;
using Fray.Interception;

namespace Fray.Core;

/// <summary>
/// Engine-side state of a controlled thread: its scheduler state, pending
/// operation, and the handoff signal used to park/resume the underlying OS
/// thread. Only one controlled thread executes at a time; all others are
/// parked in <see cref="Block"/>.
///
/// Mirrors <c>org.pastalab.fray.core.ThreadContext</c>.
/// </summary>
public sealed class ThreadContext
{
    private readonly ThreadSignal _signal = new();

    /// <summary>How often it was the turn of the thread since it was parked.</summary>
    private int _turns;

    /// <summary>What the parked thread has to do for others.</summary>
    private Action? _request;

    public RunContext RunContext { get; }
    public Thread Thread { get; }
    public string Name { get; }

    /// <summary>Stable, deterministic id of this thread within the run (registration order).</summary>
    public int Index { get; }

    /// <summary>Index of the thread that created this thread, or -1 for the main thread.</summary>
    public int ParentIndex { get; }

    private FrayThreadState _state = FrayThreadState.Created;

    /// <summary>
    /// The scheduler state. <see cref="FrayThreadState.Completed"/> is final: a
    /// thread that was unwound while blocked may still be registered as a waiter
    /// somewhere, and a later release must not make the dead thread schedulable.
    /// </summary>
    public FrayThreadState State
    {
        get => _state;
        set
        {
            if (_state == FrayThreadState.Completed || _state == value)
            {
                return;
            }
            if (value == FrayThreadState.Blocked)
            {
                OnBlocked();
            }
            else if (value == FrayThreadState.Runnable && _state == FrayThreadState.Running)
            {
                OnProgress();
            }
            else if (value == FrayThreadState.Runnable)
            {
                OnReady();
            }
            _state = value;
        }
    }

    private void OnBlocked()
    {
        _hasTriedInVain = _wasReady;
        _waitsForLock = PendingOperation is BlockedOperation { IsForLock: true };
        BlockedSince = RunContext.Step;
        RunContext.OnWait(Reaction);
    }

    private void OnReady()
    {
        if (!_hasTriedInVain)
        {
            WaitsForTurnSince = RunContext.Decisions;
            if (!_waitsForLock)
            {
                ReadySince = RunContext.Step;
            }
        }
        _wasReady = true;
        if (_state == FrayThreadState.Created)
        {
            Reaction = RunContext.ReactionOfNewThread();
        }
        else if (!_waitsForLock)
        {
            Reaction = RunContext.ReactionAfterWait(BlockedSince, Reaction);
        }
    }

    /// <summary>The thread has done something, and wants to go on.</summary>
    private void OnProgress()
    {
        _wasReady = false;
        // While the others are away, it does not get its turn for its own sake, so this does not count at all.
        WaitsForTurnSince = StandsIn ? WaitsForTurnSince + 1 : RunContext.Decisions;
        if (StaticConstructorDepth == 0)
        {
            Turns.Add(RunContext.Step);
        }
    }

    public Operation PendingOperation { get; set; }
    public bool InterruptSignaled { get; set; }

    /// <summary>
    /// Set if an interrupt has ended the wait of the thread. One that comes after the signal, or after
    /// the timeout, usually only ends the next wait.
    /// </summary>
    internal bool WaitWasInterrupted { get; set; }

    /// <summary>The wait that the thread is in, even if it has already got its signal, unless no interrupt can end it.</summary>
    internal InterruptibleWait? Wait { get; set; }

    public bool IsExiting { get; set; }

    /// <summary>Whether the thread has run all of its code, and only does what is left for Fray.</summary>
    internal bool IsEnding => IsExiting || State == FrayThreadState.MainExiting;

    /// <summary>Set if the thread no longer seems to be alive, but cannot be joined yet.</summary>
    internal bool HasStopped { get; set; }

    /// <summary>When the thread was woken. By the time it continues, the <see cref="Clock"/> has got there.</summary>
    internal long WakesAt { get; set; }

    /// <summary>What the current code of the thread has looked for in vain.</summary>
    internal Polls Polls { get; set; } = new();

    /// <summary>
    /// Since which decision of Fray the thread could run (see <see cref="Fairness"/>). If others have been faster to take
    /// what it needs, it still waits for the same turn.
    /// </summary>
    internal int WaitsForTurnSince { get; private set; }

    /// <summary>Whether it has its turn only because nobody else can run while others are away (see <see cref="Absences"/>).</summary>
    internal bool StandsIn { get; set; }

    /// <summary>
    /// Since which step the thread has not waited for anything but locks, and whatever else others have taken from it
    /// (see <see cref="Clock"/>).
    /// </summary>
    internal int ReadySince { get; private set; }

    /// <summary>In which step the thread was blocked.</summary>
    internal int BlockedSince { get; private set; }

    /// <summary>In which steps the current code of the thread has had its turn.</summary>
    internal Turns Turns { get; set; } = new();

    /// <summary>Whether the thread could have run since it had to wait. Maybe it has not had its turn since then.</summary>
    private bool _wasReady;

    /// <summary>
    /// Whether the thread waits for something that others need again and again: it could have run before, but then
    /// they were faster.
    /// </summary>
    private bool _hasTriedInVain;

    /// <summary>Whether it needs a lock, or did so the last time it had to wait.</summary>
    private bool _waitsForLock;

    /// <summary>What the thread does because time has passed, or what it wants to do but has to wait for others first.</summary>
    internal Reaction Reaction { get; set; }

    /// <summary>
    /// When the thread gives up what it waits for. Even if it can run, it may find out that it has to go on waiting.
    /// </summary>
    internal TimeLimit? Limit { get; set; }

    /// <summary>What the rewriter knows about the place where the thread is about to look at a clock.</summary>
    internal TimedLoop Loop { get; set; }

    /// <summary>What the thread has seen on the clock (see <see cref="ShownTime"/>).</summary>
    internal long LatestLook { get; set; } = -1;

    /// <summary>What the thread has looked at in vain since its last step, although that is no scheduling point.</summary>
    private readonly HashSet<object> _vainLooks = new(ReferenceEqualityComparer.Instance);
    private int _stepOfVainLooks;

    /// <summary>
    /// To be called after such a look. Returns whether this was not the first one since the last step, as in a loop.
    /// </summary>
    internal bool LooksInVainAgain(object resource)
    {
        if (_stepOfVainLooks != RunContext.Step)
        {
            _stepOfVainLooks = RunContext.Step;
            _vainLooks.Clear();
        }
        return !_vainLooks.Add(resource);
    }

    /// <summary>In how many nested static constructors the thread is (see <see cref="StaticConstructorHooks"/>).</summary>
    internal int StaticConstructorDepth { get; set; }

    private int _callbackDepth;

    /// <summary>In how many nested methods like <c>Equals</c> the thread is (see <see cref="CallbackHooks"/>).</summary>
    internal int CallbackDepth
    {
        get => _callbackDepth;
        set
        {
            _callbackDepth = value;
            MayHoldUnknownLock = value == 0 ? false : null;
        }
    }

    /// <summary>
    /// Whether somebody Fray does not know has called such a method and may hold a
    /// lock. It is null until the thread reaches a scheduling point in there.
    /// </summary>
    internal bool? MayHoldUnknownLock { get; set; } = false;

    /// <summary>
    /// Does something for somebody Fray does not know, who may hold a lock. No other thread runs in the meantime, unless
    /// this one has to wait itself.
    /// </summary>
    internal TResult WithUnknownLock<TResult>(Func<TResult> action)
    {
        var before = MayHoldUnknownLock;
        MayHoldUnknownLock = true;
        try
        {
            return action();
        }
        finally
        {
            MayHoldUnknownLock = before;
        }
    }

    /// <summary>
    /// Locks that .NET has taken for a call of this thread (see <see cref="Core.RunContext.CallOfNet"/>),
    /// at least at its last scheduling point. Others can need them for calls that Fray does not know.
    /// </summary>
    internal List<object> LocksOfNet { get; } = new();

    /// <summary>
    /// Whether other threads may only run if this one waits. If it comes back in the middle of a static constructor after
    /// others have gone on without it, they do not have to stop: a replay may come back at the same step, but without one.
    /// </summary>
    internal bool MustNotBeInterrupted =>
        (StaticConstructorDepth > 0 && !Presence.IsBack) || MayHoldUnknownLock == true || LocksOfNet.Count > 0;

    /// <summary>
    /// Set once Fray unwinds this thread. Whatever its code throws afterwards is
    /// a side effect of the abort, not a finding.
    /// </summary>
    internal bool IsAborted { get; set; }

    /// <summary>Whether its code waits somewhere without Fray.</summary>
    internal Presence Presence { get; }

    /// <summary>
    /// The calls of libraries that the thread was in at its latest step while others were away: they have to end before the
    /// others can get a lock that one of the libraries may have.
    /// </summary>
    internal LibraryCalls? LibraryCalls { get; set; }

    /// <summary>How many threads had ever been away when it had its first turn since then.</summary>
    internal int AbsencesSeen { get; set; }

    /// <summary>
    /// Whether the parked thread is in such a call, which cannot change before its next turn. Null as long as nobody has
    /// asked.
    /// </summary>
    internal bool? IsCalledByLibrary { get; set; }

    public HashSet<Acquirable> AcquiredResources { get; } = new();

    /// <summary>The mutexes it would abandon by ending now, in the order in which it got them.</summary>
    internal List<MutexContext> OwnedMutexes { get; } = new();

    /// <summary>
    /// Set for a thread that stands for one of the thread pool. Those live on
    /// after their work, so they never abandon a mutex.
    /// </summary>
    internal bool IsPoolThread { get; set; }

    /// <summary>Whether its current code only runs because a timer has ticked, directly or not.</summary>
    internal bool IsTimerWork { get; set; }

    /// <summary>In how many nested pieces of code the thread is that were waiting for something (see <see cref="Resumption"/>).</summary>
    internal int ResumptionDepth { get; set; }

    /// <summary>What has to be thrown once more (see <see cref="RunContext.GoOnUnwinding()"/>).</summary>
    internal TargetTerminateException? Unwinding { get; set; }

    internal ThreadContext(RunContext runContext, Thread thread, string name, int index, int parentIndex)
    {
        RunContext = runContext;
        Thread = thread;
        Name = name;
        Index = index;
        ParentIndex = parentIndex;
        PendingOperation = new ThreadStartOperation(parentIndex);
        Presence = new Presence(this);
    }

    public bool Schedulable() => State is FrayThreadState.Runnable or FrayThreadState.Running;

    /// <summary>Parks the calling thread until the scheduler picks it again.</summary>
    public void Block()
    {
        // On Windows, .NET can run code of the test meanwhile: a window of the thread may get a message.
        using var engineScope = FrayRuntime.EnterEngine();
        while (true)
        {
            Interlocked.Exchange(ref _request, null)?.Invoke();
            // Its turn may have come before it got here.
            if (Volatile.Read(ref _turns) > 0)
            {
                Interlocked.Decrement(ref _turns);
                return;
            }
            try
            {
                _signal.Wait();
            }
            catch (ThreadInterruptedException)
            {
                // It still is not its turn.
                RealWait.OnInterrupt();
            }
        }
    }

    /// <summary>Allows the (parked) thread to resume.</summary>
    public void Unblock()
    {
        Interlocked.Increment(ref _turns);
        _signal.Give();
    }

    /// <summary>
    /// Lets the parked thread do something that must not throw. Only the thread itself can take a look at its stack, for example.
    /// </summary>
    internal void RunWhileParked(Action request)
    {
        Volatile.Write(ref _request, request);
        _signal.Give();
    }

    /// <summary>
    /// Throws <see cref="ThreadInterruptedException"/> when an interrupt is
    /// pending, clearing the interrupt flag (Java/.NET interrupt semantics).
    /// </summary>
    public void CheckInterrupt()
    {
        if (InterruptSignaled)
        {
            InterruptSignaled = false;
            throw new ThreadInterruptedException();
        }
    }

    /// <summary>The same at the end of a wait, if that was the reason for it.</summary>
    internal void CheckWait()
    {
        if (WaitWasInterrupted)
        {
            WaitWasInterrupted = false;
            CheckInterrupt();
        }
    }

    /// <summary>The thread may never come to its end. The process has to end all the same.</summary>
    internal void LetProcessEnd()
    {
        try
        {
            Thread.IsBackground = true;
        }
        catch (ThreadStateException)
        {
            // It has come to its end after all.
        }
    }

    public override string ToString() => $"{Name}(index={Index}, state={State}, op={PendingOperation})";
}
