using System.Diagnostics;
using Fray.Core.Operations;
using Fray.Core.Randomness;

namespace Fray.Core;

/// <summary>
/// The threads that wait somewhere without Fray. A library may hold a lock while it calls the test: one for dependency
/// injection does that when it creates a singleton, for example. If Fray lets another thread go on in the middle of that,
/// and this one needs something from the library as well, it really has to wait, although it is its turn. Nobody
/// would go on then.
///
/// The test runner notices that (see <see cref="Lookout"/>), and lets the others go on: the thread is away. As soon as
/// its code gets to Fray again, it waits there until the scheduler chooses it (see <see cref="Presence"/>). When exactly
/// this happens depends on the machine. So Fray notes down at which steps threads were away. A replay does the same.
/// </summary>
internal sealed class Absences
{
    /// <summary>
    /// After so many steps of the others, not every single one is followed by the question whether it lets the thread go on.
    /// </summary>
    private const int StepsWithQuestion = 50;

    /// <summary>How long a thread may take to get to Fray once it no longer waits.</summary>
    private const double MaxTimeToArriveMs = 2;

    private readonly RunContext _runContext;
    private readonly Lookout _lookout;
    private readonly Elsewhere _elsewhere;
    private readonly List<Absence> _all = new();
    private double _patienceWithTimeMs;
    private double _patienceWithLocksMs;

    /// <summary>Counts how many there were.</summary>
    private int _count;

    /// <summary>Whether the current thread has done something that ends the wait of another one.</summary>
    private bool _isReturnExpected;

    /// <summary>Nobody else can go on, so one of them has its turn, although it still waits.</summary>
    private bool _isLastResort;

    public Absences(RunContext runContext, Lookout lookout, Elsewhere elsewhere)
    {
        _runContext = runContext;
        _lookout = lookout;
        _elsewhere = elsewhere;
        _patienceWithTimeMs = lookout.WithTime.Milliseconds;
        _patienceWithLocksMs = lookout.WithLocks.Milliseconds;
    }

    /// <summary>Whether any thread is away, as far as the execution knows.</summary>
    public bool HasAny => _all.Count > 0;

    /// <summary>Whether one of them waits for its turn by now.</summary>
    public bool AnyIsBack => _all.Exists(static absence => absence.Thread.Presence.IsBack);

    private ControlledRandom? Recording => _runContext.Randomness as ControlledRandom;

    public bool Contains(ThreadContext thread) => _all.Exists(absence => absence.Thread == thread);

    /// <summary>It is no longer the turn of the thread, because it really waits without Fray.</summary>
    public void Begin(ThreadContext thread, AbsenceReason reason)
    {
        Recording?.OnAbsence(new Absent(_runContext.Decisions, thread.Presence.VisitsBeforeAbsence));
        _all.Add(new Absence(thread, reason, Stopwatch.GetTimestamp()));
        _count++;
        thread.PendingOperation = new LibraryWaitBlocked();
        thread.State = FrayThreadState.Blocked;
    }

    /// <summary>The scheduler can choose the thread again.</summary>
    private void End(Absence absence)
    {
        _all.Remove(absence);
        var thread = absence.Thread;
        thread.WakesAt = _runContext.Now;
        thread.PendingOperation = new ThreadResumeOperation(noTimeout: true);
        thread.State = FrayThreadState.Runnable;
    }

    /// <summary>In a replay: how often the thread that is chosen now gets to Fray until it is away. Otherwise null.</summary>
    /// <param name="decision">Counts how often Fray has chosen a thread.</param>
    public int? VisitsUntilAbsence(int decision) => Recording?.FindAbsence(decision)?.Visits;

    // -----------------------------------------------------------------
    // Coming back
    // -----------------------------------------------------------------

    /// <summary>Called by a thread that is back.</summary>
    public void OnReturn() => _elsewhere.Notify();

    /// <summary>One of them is probably about to come back, because the current thread has just done something for that.</summary>
    public void ExpectReturn() => _isReturnExpected = true;

    /// <summary>
    /// The current thread goes on. If a library has called it, others that wait for this library can only come back once this
    /// call has ended.
    /// </summary>
    public void OnTurn(ThreadContext thread)
    {
        if (thread.AbsencesSeen != _count && _all.Exists(static absence => absence.Reason.IsHeldUp))
        {
            thread.AbsencesSeen = _count;
            thread.LibraryCalls = LibraryCalls.OfCurrentThread();
        }
    }

    /// <summary>Called at every step, because some of them may be back.</summary>
    /// <param name="current">The thread that has had its turn until now.</param>
    public void Look(ThreadContext current)
    {
        if (HasAny)
        {
            FindReturned(() =>
            {
                if (IsReturnLikely(current))
                {
                    WaitBriefly();
                }
            }, except: current);
        }
    }

    private bool IsReturnLikely(ThreadContext current)
    {
        var isLikely = _isReturnExpected;
        var mayBeLock = false;
        _isReturnExpected = false;
        foreach (var absence in _all.Where(absence => absence.Thread != current))
        {
            var step = absence.StepsOfOthers++;
            if (step % (step / StepsWithQuestion + 1) == 0)
            {
                mayBeLock |= absence.Reason.IsHeldUp;
                // If it is no lock, nobody knows which step of the others does what the thread waits for.
                isLikely |= !absence.Reason.IsHeldUp;
            }
        }
        return (mayBeLock && Thread.CurrentThread == current.Thread && LibraryCalls.HaveEnded(current)) || isLikely;
    }

    /// <summary>
    /// Called when no thread can run before <paramref name="deadline"/>. Returns whether one of them can now.
    /// </summary>
    /// <param name="deadline">Null if nobody will ever run unless one of them comes back.</param>
    public bool WaitUntil(long? deadline) => HasAny && FindReturned(() => WaitForAny(deadline - _runContext.Now));

    /// <summary>
    /// Called when the execution is over, and all other threads have come to their end. Those that are away get some time to
    /// do so, too. After that, nobody waits for them anymore.
    /// </summary>
    /// <param name="main">The thread that has to end the execution.</param>
    public void WaitAtEnd(ThreadContext main)
    {
        if (FindReturned(LetThemEnd))
        {
            return;
        }
        foreach (var absence in _all.ToList())
        {
            if (absence.Thread != main && absence.Thread.Presence.TryForget())
            {
                _all.Remove(absence);
                _runContext.Forget(absence.Thread);
            }
            else
            {
                End(absence);
            }
        }
    }

    /// <summary>
    /// Whether some of them are back. A replay does the same as the original execution, even if they take more or less time.
    /// </summary>
    /// <param name="wait">Gives them the time to come back.</param>
    /// <param name="except">This one has just begun to wait.</param>
    private bool FindReturned(Action wait, ThreadContext? except = null)
    {
        var hasWaited = false;
        var found = false;
        foreach (var absence in _all.ToList())
        {
            if (absence.Thread == except)
            {
                continue;
            }
            if (Recording?.NextObservation() is not { } isBack)
            {
                if (!hasWaited)
                {
                    wait();
                    hasWaited = true;
                }
                isBack = absence.Thread.Presence.IsBack || _isLastResort;
                _isLastResort = false;
                Recording?.Observe(isBack);
            }
            if (isBack)
            {
                Learn(absence);
                End(absence);
                found = true;
            }
        }
        return found;
    }

    /// <summary>What to do the next time that a thread waits, although nothing tells that others keep it from going on.</summary>
    private static void Learn(Absence absence)
    {
        if (absence is not { Reason.Patience: { } patience, Thread.Presence.IsBack: true })
        {
            return;
        }
        if (Stopwatch.GetElapsedTime(absence.Start).TotalMilliseconds < patience.Milliseconds)
        {
            // Before, it had waited in vain for longer than that. So it did have to wait for the others.
            patience.Lose();
        }
        else
        {
            patience.Renew();
        }
    }

    // -----------------------------------------------------------------
    // Waiting for them
    // -----------------------------------------------------------------

    /// <summary>
    /// The current thread may have done what they wait for. It takes a moment until they go on. If others went on first, this
    /// would hide what happens if they do not.
    /// </summary>
    private void WaitBriefly()
    {
        using var engineScope = FrayRuntime.EnterEngine();
        var start = Stopwatch.GetTimestamp();
        var limitMs = _lookout.WithReturn.Milliseconds;
        var spinner = new SpinWait();
        while (true)
        {
            // Several of them can go on at once, for example if they only want to read.
            var isAnyAwake = _all.Exists(static absence => absence.Thread.Presence is { IsBack: false, ReallyWaits: false });
            var isAnyBack = AnyIsBack;
            var time = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if ((isAnyBack && !isAnyAwake) || time > (isAnyAwake ? Math.Max(limitMs, MaxTimeToArriveMs) : limitMs))
            {
                if (isAnyBack)
                {
                    _lookout.WithReturn.Renew(time);
                }
                else
                {
                    _lookout.WithReturn.Lose();
                }
                return;
            }
            spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    /// <param name="milliseconds">Null if there is nothing else that the test could wait for.</param>
    private void WaitForAny(long? milliseconds)
    {
        var areForLocks = _all.TrueForAll(static absence => absence.Reason.IsForLock);
        if (milliseconds == null)
        {
            var patience = _lookout.WithDeadlocks;
            // If a library has not called anybody else, they probably wait for something that just takes longer, such as the
            // answer of a server.
            _isLastResort = !Wait(patience, areForLocks ? patience.Milliseconds : patience.MaxMilliseconds) &&
                !IsAnybodyCalledByLibrary();
        }
        else if (!_all.TrueForAll(static absence => absence.Reason.IsHeldUp))
        {
            WaitInVain(_lookout.WithTime, ref _patienceWithTimeMs, milliseconds.Value);
        }
        else if (!areForLocks)
        {
            WaitInVain(_lookout.WithLocks, ref _patienceWithLocksMs, milliseconds.Value);
        }
    }

    private bool Wait(LearnedPatience patience, double milliseconds)
    {
        var isBack = _elsewhere.Wait(() => AnyIsBack, milliseconds);
        if (isBack)
        {
            patience.Renew();
        }
        else
        {
            patience.Lose();
        }
        return isBack;
    }

    /// <summary>An execution does this only for a limited time.</summary>
    private void WaitInVain(LearnedPatience patience, ref double patienceLeftMs, long milliseconds)
    {
        if (patienceLeftMs <= 0)
        {
            return;
        }
        var start = Stopwatch.GetTimestamp();
        if (_elsewhere.Wait(() => AnyIsBack, Math.Min(milliseconds, patienceLeftMs)))
        {
            patience.Renew();
            return;
        }
        patienceLeftMs -= Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (patienceLeftMs <= 0)
        {
            patience.Lose();
        }
    }

    private void LetThemEnd()
    {
        if (Wait(_lookout.WithEnd, _lookout.WithEnd.Milliseconds))
        {
            return;
        }
        // Whatever they wait for, nobody does that anymore. The others were unwound as well.
        foreach (var thread in _all.Select(absence => absence.Thread).Where(thread => thread.StaticConstructorDepth == 0))
        {
            thread.IsAborted = true;
            thread.Presence.Interrupt();
        }
        Wait(_lookout.WithInterrupt, _lookout.WithInterrupt.Milliseconds);
    }

    /// <summary>
    /// Whether a library has called one of the others, so that it may hold a lock. If not, nobody knows what those
    /// that are away wait for.
    /// </summary>
    /// <param name="except">The one that waits.</param>
    public bool IsAnybodyCalledByLibrary(ThreadContext? except = null) => LibraryCalls.ExistIn(_runContext.RunningThreads.FindAll(thread =>
        thread != except && thread.State != FrayThreadState.Created && !thread.Presence.IsAway && !Contains(thread)));

    /// <param name="Thread">The thread.</param>
    /// <param name="Reason">What it probably waits for.</param>
    /// <param name="Start">Since when the others go on without it.</param>
    private sealed record Absence(ThreadContext Thread, AbsenceReason Reason, long Start)
    {
        /// <summary>How many steps they have made.</summary>
        public int StepsOfOthers { get; set; }
    }
}

/// <summary>What a thread probably waits for without Fray.</summary>
/// <param name="IsHeldUp">Whether a library has called one of the others, so that this one may hold a lock.</param>
/// <param name="IsForLock">Whether .NET has counted that somebody has to wait for a lock.</param>
/// <param name="Patience">How long the others have waited if nothing told that they keep the thread from going on.</param>
internal readonly record struct AbsenceReason(bool IsHeldUp, bool IsForLock, LearnedPatience? Patience);
