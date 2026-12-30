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
    // Counting handoff signal: an Unblock may arrive just before the thread
    // parks itself, so a plain event is not enough (mirrors core's Sync).
    private readonly SemaphoreSlim _signal = new(0);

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
            if (_state == FrayThreadState.Completed)
            {
                return;
            }
            if (value == FrayThreadState.Runnable && _state != value)
            {
                WaitsForTurnSince = RunContext.Decisions;
                if (_state != FrayThreadState.Running)
                {
                    _readySince = RunContext.Step;
                    Reaction = _state == FrayThreadState.Created
                        ? RunContext.ReactionOfNewThread()
                        : RunContext.ReactionAfterWait(BlockedSince, Reaction);
                }
            }
            if (value == FrayThreadState.Blocked && _state != value)
            {
                BlockedSince = RunContext.Step;
                RunContext.OnWait(this);
            }
            _state = value;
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

    /// <summary>Set if the thread no longer seems to be alive, but cannot be joined yet.</summary>
    internal bool HasStopped { get; set; }

    /// <summary>When the thread was woken. By the time it continues, the <see cref="Clock"/> has got there.</summary>
    internal long WakesAt { get; set; }

    /// <summary>What the current code of the thread has looked for in vain.</summary>
    internal Polls Polls { get; set; } = new();

    /// <summary>Since which decision of Fray the thread could run (see <see cref="Fairness"/>).</summary>
    internal int WaitsForTurnSince { get; private set; }

    /// <summary>In which step the thread was blocked (see <see cref="Clock"/>).</summary>
    internal int BlockedSince { get; private set; }

    /// <summary>What the thread does because time has passed, or what it wants to do but has to wait for others first.</summary>
    internal Reaction Reaction { get; set; }

    // The latest steps of the thread, beginning with the oldest at this index.
    private readonly int[] _latestTurns = new int[10];
    private int _oldestTurn;
    private int _readySince;

    /// <summary>Whether the thread could run ever since then, but has hardly had its turn.</summary>
    internal bool HasStarvedSince(int step) => _readySince <= step && _latestTurns[_oldestTurn] <= step;

    /// <summary>The thread makes a step.</summary>
    internal void OnTurn()
    {
        _latestTurns[_oldestTurn] = RunContext.Step;
        _oldestTurn = (_oldestTurn + 1) % _latestTurns.Length;
        Reaction = Reaction.AfterStep();
    }

    /// <summary>
    /// When the thread gives up what it waits for. Even if it can run, it may find out that it has to go on waiting.
    /// </summary>
    internal TimeLimit? Limit { get; set; }

    /// <summary>What the rewriter knows about the place where the thread is about to look at a clock.</summary>
    internal TimedLoop Loop { get; set; }

    /// <summary>What the thread has seen on the clock (see <see cref="ShownTime"/>).</summary>
    internal long LatestLook { get; set; } = -1;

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
    /// Locks that .NET has taken for a call of this thread (see <see cref="Core.RunContext.CallOfNet"/>),
    /// at least at its last scheduling point. Others can need them for calls that Fray does not know.
    /// </summary>
    internal List<object> LocksOfNet { get; } = new();

    /// <summary>Whether other threads may only run if this one waits.</summary>
    internal bool MustNotBeInterrupted => StaticConstructorDepth > 0 || MayHoldUnknownLock == true || LocksOfNet.Count > 0;

    /// <summary>
    /// Set once Fray unwinds this thread. Whatever its code throws afterwards is
    /// a side effect of the abort, not a finding.
    /// </summary>
    internal bool IsAborted { get; set; }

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
    }

    public bool Schedulable() => State is FrayThreadState.Runnable or FrayThreadState.Running;

    /// <summary>Parks the calling thread until the scheduler picks it again.</summary>
    public void Block()
    {
        // On Windows, .NET can run code of the test meanwhile: a window of the thread may get a message.
        using var engineScope = FrayRuntime.EnterEngine();
        while (true)
        {
            try
            {
                _signal.Wait();
                return;
            }
            catch (ThreadInterruptedException)
            {
                // It still is not its turn. After the time limit of a test, its own code does this as well.
                UncontrolledCode.Current?.OnForeignInterrupt();
            }
        }
    }

    /// <summary>Allows the (parked) thread to resume.</summary>
    public void Unblock() => _signal.Release();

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

    public override string ToString() => $"{Name}(index={Index}, state={State}, op={PendingOperation})";
}
