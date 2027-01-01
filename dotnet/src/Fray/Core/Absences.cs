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

    /// <summary>
    /// After so many, the others may only be waiting for the thread. If they do so in a loop, Fray does not have to know that.
    /// </summary>
    private const int StepsInVain = 1000;

    /// <summary>How long a thread may take to get to Fray once it no longer waits.</summary>
    private const double MaxTimeToArriveMs = 2;

    /// <summary>
    /// The same for somebody who wakes up by itself while the machine is busy. On Windows, the next one does so 15.6 ms later.
    /// </summary>
    private const double MaxDelayMs = 10;

    /// <summary>It is not worth more than this part of the time for which the others have waited before.</summary>
    private const double PartForDelay = 0.2;

    /// <summary>
    /// If somebody waits for something that is none of the business of the others, it takes at most so many times as much
    /// time as it should. No timeout elapses before that.
    /// </summary>
    private const int MaxSlowness = 10;

    private readonly RunContext _runContext;
    private readonly Lookout _lookout;
    private readonly Elsewhere _elsewhere;
    private readonly List<Absence> _all = new();
    private double _patienceWithTimeMs;
    private double _patienceWithLocksMs;

    /// <summary>Counts how many there were.</summary>
    private int _count;

    /// <summary>Whether one of them is probably about to come back, because its wait has just been interrupted.</summary>
    private bool _isReturnExpected;

    /// <summary>Since when they had some time to come back, if none has done so meanwhile. Otherwise 0.</summary>
    private long _latestTry;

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

    private ControlledRandom? Recording => _runContext.Recording;

    public bool Contains(ThreadContext thread) => _all.Exists(absence => absence.Thread == thread);

    /// <summary>
    /// Whether the thread waits for something at the moment. Others may also have gone on without it because a library has
    /// a lot to do.
    /// </summary>
    public bool IsWaiting(ThreadContext thread)
    {
        if (!Contains(thread))
        {
            return thread.State == FrayThreadState.Blocked;
        }
        if (Recording?.NextObservation() is not { } isWaiting)
        {
            // In this order, because it also waits once it is back.
            isWaiting = thread.Presence.ReallyWaits && thread.Presence.IsAway;
            Recording?.Observe(isWaiting);
        }
        return isWaiting;
    }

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

    /// <summary>Ends whatever the thread waits for.</summary>
    public void Interrupt(ThreadContext thread)
    {
        thread.Presence.Interrupt();
        _isReturnExpected = true;
    }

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
        if (_all.Exists(absence => absence.Thread != current))
        {
            FindReturned(() =>
            {
                if (IsReturnLikely(current, out var isWanted))
                {
                    WaitBriefly();
                }
                if (isWanted && !AnyIsBack && !IsAnybodyInTheWay())
                {
                    WaitInVain(_lookout.WithTime, ref _patienceWithTimeMs);
                }
            }, isAfterStep: true, except: current);
        }
    }

    private bool IsReturnLikely(ThreadContext current, out bool isWanted)
    {
        isWanted = false;
        var isLikely = _isReturnExpected;
        var mayBeLock = false;
        _isReturnExpected = false;
        foreach (var absence in _all.Where(absence => absence.Thread != current))
        {
            var step = absence.StepsOfOthers++;
            isWanted |= step % StepsInVain == StepsInVain - 1;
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
        foreach (var absence in _all.Where(absence => absence.Thread != main && absence.Thread.Presence.TryForget()).ToList())
        {
            _all.Remove(absence);
            _runContext.Forget(absence.Thread);
        }
        FindReturned(WaitUntilTimeIsOver);
    }

    /// <summary>
    /// Whether some of them are back. A replay does the same as the original execution, even if they take more or less time.
    /// </summary>
    /// <param name="wait">Gives them the time to come back.</param>
    /// <param name="isAfterStep">Whether somebody else has just done something.</param>
    /// <param name="except">This one has just begun to wait.</param>
    private bool FindReturned(Action wait, bool isAfterStep = false, ThreadContext? except = null)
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
                isBack = absence.Thread.Presence.IsBack;
                Recording?.Observe(isBack);
            }
            else if (isBack)
            {
                isBack = _elsewhere.Wait(() => absence.Thread.Presence.IsBack, _lookout.RemainingMs);
            }
            if (isBack)
            {
                Learn(absence, isAfterStep);
                End(absence);
                found = true;
            }
        }
        return found;
    }

    /// <summary>What to do the next time that a thread waits.</summary>
    private void Learn(Absence absence, bool isAfterStep)
    {
        if (isAfterStep)
        {
            // Without that step, one could have waited forever.
            absence.InVain?.Lose();
        }
        if (_latestTry != 0)
        {
            _lookout.WithReturn.Renew(Stopwatch.GetElapsedTime(_latestTry).TotalMilliseconds);
            _latestTry = 0;
        }
        if (absence.Reason.Patience is not { } patience)
        {
            return;
        }
        // Nothing has told that others keep it from going on.
        var milliseconds = Stopwatch.GetElapsedTime(absence.Start).TotalMilliseconds;
        if (milliseconds < patience.Milliseconds)
        {
            // Before, it had waited in vain for longer than that. So it did have to wait for the others.
            patience.Lose();
        }
        else
        {
            patience.Renew(milliseconds);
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
                if (!isAnyBack)
                {
                    _lookout.WithReturn.Lose();
                }
                _latestTry = start;
                return;
            }
            Pause(ref spinner);
        }
    }

    /// <param name="milliseconds">Null if there is nothing else that the test could wait for.</param>
    private void WaitForAny(long? milliseconds)
    {
        var areForLocks = _all.TrueForAll(static absence => absence.Reason.IsForLock);
        if (milliseconds == null)
        {
            // If it does not look like a lock, they may wait for something that just takes longer, such as the answer of a
            // server. In doubt, this gets all the time that there is, at least once.
            var patience = _lookout.WithDeadlocks;
            var isLimited = patience.HasLost || (areForLocks && IsAnybodyInTheWay());
            Wait(patience, Math.Min(isLimited ? patience.Milliseconds : double.PositiveInfinity, _lookout.RemainingMs));
        }
        else if (!IsAnybodyInTheWay())
        {
            WaitInVain(_lookout.WithTime, ref _patienceWithTimeMs, MaxSlowness * milliseconds.Value);
        }
        else if (!areForLocks)
        {
            WaitInVain(_lookout.WithLocks, ref _patienceWithLocksMs, MaxSlowness * milliseconds.Value);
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
    private void WaitInVain(LearnedPatience patience, ref double patienceLeftMs, long milliseconds = long.MaxValue)
    {
        if (patienceLeftMs <= 0)
        {
            return;
        }
        var start = Stopwatch.GetTimestamp();
        var isBack = _elsewhere.Wait(() => AnyIsBack, Math.Min(milliseconds, patienceLeftMs)) || ArrivesAtTheSameTime(start);
        var time = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (isBack)
        {
            // At the beginning, the latest step of the others may have helped.
            if (time > MaxTimeToArriveMs)
            {
                patience.Win();
            }
            return;
        }
        patienceLeftMs -= time;
        var isOver = patienceLeftMs <= 0;
        if (isOver)
        {
            patience.Lose();
        }
        // It only counts once.
        _all.ForEach(absence => absence.InVain = isOver ? null : patience);
    }

    /// <summary>
    /// Whoever only waits for time to pass often wakes up at the same moment as the one that has just waited in vain, above
    /// all on Windows. Otherwise, it would look as if the next step of the others had helped.
    /// </summary>
    /// <param name="start">When the wait has begun.</param>
    private bool ArrivesAtTheSameTime(long start)
    {
        var end = Stopwatch.GetTimestamp();
        var limitMs = Math.Min(MaxDelayMs, PartForDelay * Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
        var spinner = new SpinWait();
        while (!AnyIsBack)
        {
            if (Stopwatch.GetElapsedTime(end).TotalMilliseconds > limitMs)
            {
                return false;
            }
            Pause(ref spinner);
        }
        return true;
    }

    /// <summary>Lets others run, but does not sleep.</summary>
    private static void Pause(ref SpinWait spinner)
    {
        using var engineScope = FrayRuntime.EnterEngine();
        try
        {
            spinner.SpinOnce(sleep1Threshold: -1);
        }
        catch (ThreadInterruptedException)
        {
            RealWait.OnInterrupt();
        }
    }

    private void WaitUntilTimeIsOver() => _elsewhere.Wait(() => AnyIsBack, _lookout.RemainingMs);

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
    /// Whether one of the others may hold a lock that Fray does not know: a library has called it, or .NET lets everybody wait
    /// for the end of its static constructor. If not, nobody knows what those that are away wait for.
    /// </summary>
    /// <param name="except">The one that waits.</param>
    public bool IsAnybodyInTheWay(ThreadContext? except = null)
    {
        var parked = _runContext.RunningThreads.FindAll(thread =>
            thread != except && thread.State != FrayThreadState.Created && !thread.Presence.IsAway && !Contains(thread));
        return parked.Exists(static thread => thread.StaticConstructorDepth > 0) || LibraryCalls.ExistIn(parked);
    }

    /// <param name="Thread">The thread.</param>
    /// <param name="Reason">What it probably waits for.</param>
    /// <param name="Start">Since when the others go on without it.</param>
    private sealed record Absence(ThreadContext Thread, AbsenceReason Reason, long Start)
    {
        /// <summary>How many steps they have made.</summary>
        public int StepsOfOthers { get; set; }

        /// <summary>For how long they have waited for it although they had nothing else to do, if it was in vain.</summary>
        public LearnedPatience? InVain { get; set; }
    }
}

/// <summary>What a thread probably waits for without Fray.</summary>
/// <param name="IsHeldUp">Whether one of the others may hold a lock that Fray does not know.</param>
/// <param name="IsForLock">Whether .NET has counted that somebody has to wait for a lock.</param>
/// <param name="Patience">How long the others have waited if nothing told that they keep the thread from going on.</param>
internal readonly record struct AbsenceReason(bool IsHeldUp, bool IsForLock, LearnedPatience? Patience);
