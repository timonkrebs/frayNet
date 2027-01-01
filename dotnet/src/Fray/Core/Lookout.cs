using System.Diagnostics;

namespace Fray.Core;

/// <summary>
/// Waits for an execution to come to its end. Meanwhile, it looks at the thread that has its turn from outside. If this one
/// really waits for something in code that Fray does not know, others go on without it (see <see cref="Absences"/>).
///
/// There is one for all executions of a run, because what has happened in one of them will probably happen in the next one, too.
/// </summary>
internal sealed class Lookout
{
    /// <summary>How often it looks if there is no reason to expect anything. On Windows, this takes up to 16 milliseconds.</summary>
    private const int PauseMs = 2;

    /// <summary>The longest time for which it keeps a processor busy after others have gone on without a thread.</summary>
    private const double MaxCloseLookMs = 200;

    /// <summary>
    /// Whoever waits for so long probably does not only wait for somebody who releases a lock right now. It does not matter if
    /// this is wrong.
    /// </summary>
    private const double MinWaitMs = 0.05;

    /// <summary>
    /// The same for somebody who does not seem to wait. Only in a replay, this is enough at the place where it has happened
    /// before.
    /// </summary>
    private const double MinWorkMs = 20;

    /// <summary>
    /// Whoever waits without a pause keeps a processor busy for at least so much of the time. If this process uses less than
    /// that, the machine is busy with something else, and the thread does not even run.
    /// </summary>
    private const double PartForSpinning = 0.25;

    /// <summary>If nobody else can go on, either, it takes at least so long until the next try, and longer and longer.</summary>
    private const double MinPauseInVainMs = 100;

    /// <summary>How much of the time for an execution is left to report what has happened, and to unwind the threads.</summary>
    private const double PartForReport = 0.1;

    /// <summary>The same if there is not much time at all.</summary>
    private const double MinTimeForReportMs = 500;

    /// <summary>How often it asks .NET for the number of <see cref="_contentions"/>.</summary>
    private const double MinMsBetweenCounts = 1;

    /// <summary>A debugger may have stopped the process between two looks. This does not count.</summary>
    private const double MaxStepMs = 50;

    /// <summary>
    /// How much of the time for an execution it may take to find out that somebody waits, or that this does not lead anywhere.
    /// Then the execution itself still gets on.
    /// </summary>
    private const double PartForPatience = 0.1;

    /// <summary>The same if the execution is probably over, because of a deadlock.</summary>
    private const double PartForDeadlock = 0.25;

    private readonly bool _isSingleProcessor = Environment.ProcessorCount == 1;
    private readonly int _timeoutMs;
    private long _start;

    /// <summary>For how long it may keep a processor busy, so that it takes less time to notice something.</summary>
    private double _closeLookMs;

    /// <summary>How long it really takes until it looks again if it does not do that.</summary>
    private double _pauseMs = PauseMs;

    /// <summary>How often anybody had to wait for a lock in this process.</summary>
    private long _contentions;

    private long _latestCount;

    // What the running thread has done since it got to Fray for the last time, as far as one can tell from outside.
    private Presence? _thread;
    private int _visits;
    private bool _isWaiting;
    private long _formerContentions;
    private bool? _isForLock;
    private bool? _isHeldUp;
    private double _waitedMs;
    private double _workedMs;
    private double _nextTryMs;
    private double _nextTryOfWorkMs;
    private (double WorkedMs, double ProcessorMs)? _firstTryOfWork;
    private long _latestLook;

    /// <param name="timeoutMs">How long an execution may take.</param>
    public Lookout(int timeoutMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMs, Timeout.Infinite);
        _timeoutMs = timeoutMs;
        double LimitTo(double milliseconds, double part = PartForPatience) =>
            timeoutMs == Timeout.Infinite ? milliseconds : Math.Min(milliseconds, part * timeoutMs);

        WithWork = new(maxMs: LimitTo(5000), minMs: LimitTo(500));
        WithSpinning = new(maxMs: LimitTo(500), minMs: LimitTo(100));
        WithTime = new(maxMs: LimitTo(5000), minMs: 1, factor: 2);
        WithDeadlocks = new(maxMs: LimitTo(15_000, PartForDeadlock), minMs: LimitTo(500, PartForDeadlock));
    }

    /// <summary>
    /// How long a thread may wait if nothing else tells that others keep it from going on. Usually, it waits for
    /// something that does not take long, such as a file.
    /// </summary>
    public LearnedPatience WithWaiting { get; } = new(maxMs: 100, minMs: 1);

    /// <summary>
    /// The same if .NET does not know that a thread waits, because it does so in a library of the operating system, for
    /// example. Most likely, it still does something.
    /// </summary>
    public LearnedPatience WithWork { get; }

    /// <summary>
    /// The same if one of the others may hold a lock that Fray does not know. There are locks for which one waits without a
    /// pause. If .NET lets a thread wait for the end of a static constructor, one cannot see that, either.
    /// </summary>
    public LearnedPatience WithSpinning { get; }

    /// <summary>
    /// For all threads together that others have gone on without while there is nothing left to do but wait for them, or for
    /// time to pass. If this is too short, timeouts of the test elapse although nobody is late. And nobody can tell for sure
    /// why somebody has come back, above all on a machine that is busy. So one case does not count that much.
    /// </summary>
    public LearnedPatience WithTime { get; }

    /// <summary>The same if they probably wait for a lock that one of the others has.</summary>
    public LearnedPatience WithLocks { get; } = new(maxMs: 50, minMs: 1, factor: 2);

    /// <summary>If they do not come back within that time, this is a deadlock.</summary>
    public LearnedPatience WithDeadlocks { get; }

    /// <summary>After everybody else has come to an end.</summary>
    public LearnedPatience WithEnd { get; } = new(maxMs: 100, minMs: 5);

    /// <summary>After an interrupt. It only helps if .NET knows that the thread waits.</summary>
    public LearnedPatience WithInterrupt { get; } = new(maxMs: 100, minMs: 5);

    /// <summary>For somebody who has waited for a lock, or for a signal, and is probably about to go on.</summary>
    public LearnedPatience WithReturn { get; } = new(maxMs: 5, minMs: 0.2);

    /// <summary>How long the current execution may still wait for something.</summary>
    public double RemainingMs
    {
        get
        {
            if (_timeoutMs == Timeout.Infinite || Debugger.IsAttached)
            {
                return double.PositiveInfinity;
            }
            var reportMs = Math.Max(PartForReport * _timeoutMs, Math.Min(MinTimeForReportMs, _timeoutMs / 2.0));
            return _timeoutMs - reportMs - Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        }
    }

    /// <summary>
    /// The time for an execution begins. Has to be called before its thread starts, because that may ask at once how much is
    /// left.
    /// </summary>
    public void Begin()
    {
        _latestLook = _start = Stopwatch.GetTimestamp();
        _thread = null;
    }

    /// <summary>Waits for the thread that executes the test. Returns whether it has ended in time.</summary>
    public bool WaitForEnd(Thread thread, RunContext execution)
    {
        while (!HasEnded(thread))
        {
            if (_timeoutMs != Timeout.Infinite && Stopwatch.GetElapsedTime(_start).TotalMilliseconds >= _timeoutMs)
            {
                if (!Debugger.IsAttached)
                {
                    return false;
                }
                // A debugger may stop the test for as long as somebody wants to look at it.
                _start = Stopwatch.GetTimestamp();
            }
            Look(execution);
        }
        return true;
    }

    private bool HasEnded(Thread thread)
    {
        if (_closeLookMs > 0 && !_isSingleProcessor)
        {
            Thread.Yield();
            return !thread.IsAlive && thread.Join(Timeout.Infinite);
        }
        var start = Stopwatch.GetTimestamp();
        if (thread.Join(_timeoutMs == Timeout.Infinite ? PauseMs : Math.Min(PauseMs, _timeoutMs)))
        {
            return true;
        }
        _pauseMs = Math.Min(MaxStepMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        return false;
    }

    private void Look(RunContext execution)
    {
        var now = Stopwatch.GetTimestamp();
        var stepMs = Stopwatch.GetElapsedTime(_latestLook, now).TotalMilliseconds;
        _latestLook = now;
        _closeLookMs = Math.Max(0, _closeLookMs - stepMs);
        var formerContentions = _contentions;
        if (Stopwatch.GetElapsedTime(_latestCount, now).TotalMilliseconds >= MinMsBetweenCounts)
        {
            // In this order: if the thread does not wait yet when it is looked at, this does not contain its next wait.
            _contentions = LockContentions.Latest;
            _latestCount = now;
        }
        if (execution.RunningThread?.Presence is not { } thread)
        {
            return;
        }
        var visits = thread.Visits;
        var waits = thread.ReallyWaits;
        if (thread != _thread || visits != _visits || thread.IsInFray)
        {
            (_thread, _visits, _isWaiting, _isForLock, _isHeldUp) = (thread, visits, waits, null, null);
            (_waitedMs, _workedMs, _nextTryMs, _nextTryOfWorkMs) = (0, 0, MinWaitMs, MinWorkMs);
            _formerContentions = formerContentions;
            _firstTryOfWork = null;
            return;
        }
        stepMs = Math.Min(MaxStepMs, stepMs);
        if (!waits)
        {
            _workedMs += stepMs;
            // Somebody who looks for something again and again, and sleeps in between, still waits.
            _waitedMs = _isWaiting ? _waitedMs : 0;
        }
        else if (_isWaiting)
        {
            _waitedMs += stepMs;
        }
        else
        {
            (_formerContentions, _isForLock) = (formerContentions, null);
        }
        _isWaiting = waits;
        if (waits ? _waitedMs >= _nextTryMs : _workedMs >= _nextTryOfWorkMs && !Debugger.IsAttached)
        {
            LetOthersGoOn(execution, thread);
        }
    }

    /// <summary>The thread does not get on. If others can, they go on without it.</summary>
    private void LetOthersGoOn(RunContext execution, Presence thread)
    {
        if (!thread.TryTakeTurn(_visits))
        {
            _thread = null;
            return;
        }
        // From here on, nobody else changes anything about the execution.
        if (_isWaiting && PassInterruptOn(thread))
        {
            // In reality, this ends the wait at once.
            thread.GiveTurnBack();
            _thread = null;
            return;
        }
        _isForLock ??= _isWaiting && HasAnybodyWaitedForLock(thread);
        LearnedPatience? patience = null;
        if (!thread.HasLeftLikeBefore)
        {
            _isHeldUp ??= execution.Absences.IsAnybodyInTheWay(except: thread.Thread);
            var time = _isWaiting ? _waitedMs : _workedMs;
            patience = _isWaiting ? _isHeldUp.Value || _isForLock.Value ? null : WithWaiting
                : _isHeldUp.Value && (Spins() || execution.IsInStaticConstructor) ? WithSpinning : WithWork;
            // In a replay, others go on without a thread where they have done so before. Anywhere else, it probably goes on
            // by itself, as it has done before.
            var limitMs = execution.IsRecorded ? WithWork.MaxMilliseconds : patience?.Milliseconds ?? 0;
            if (time < limitMs || !(_isHeldUp.Value || execution.CanGoOnWithout(thread.Thread)))
            {
                var next = time < limitMs ? limitMs : 2 * Math.Max(time, MinPauseInVainMs);
                (_nextTryMs, _nextTryOfWorkMs) = _isWaiting ? (next, _nextTryOfWorkMs) : (_nextTryMs, next);
                thread.GiveTurnBack();
                return;
            }
        }
        // As long as this happens again and again, it does not cost more time than without.
        _closeLookMs = Math.Min(MaxCloseLookMs, _closeLookMs + 2 * _pauseMs);
        _thread = null;
        // Even if it still does something, it may wait later.
        PassInterruptOn(thread);
        execution.GoOnWithoutOther(thread.Thread, new AbsenceReason(_isHeldUp == true, _isForLock.Value, patience));
    }

    /// <summary>
    /// Code that Fray does not know only notices a real interrupt. Returns whether somebody has interrupted the thread.
    /// </summary>
    private static bool PassInterruptOn(Presence thread)
    {
        if (!thread.Thread.InterruptSignaled)
        {
            return false;
        }
        thread.Thread.InterruptSignaled = false;
        thread.Interrupt();
        return true;
    }

    /// <summary>Whether the thread has probably been running all the time, as far as it did not seem to wait.</summary>
    private bool Spins()
    {
        if (_firstTryOfWork is { } first)
        {
            return ProcessorMs - first.ProcessorMs >= PartForSpinning * (_workedMs - first.WorkedMs);
        }
        _firstTryOfWork = (_workedMs, ProcessorMs);
        // From now on, it takes some time anyway. If the lookout itself kept a processor busy, one could not tell the difference.
        _closeLookMs = 0;
        return true;
    }

    /// <summary>How long the threads of this process have been running, all taken together.</summary>
    private static double ProcessorMs
    {
        get
        {
#if NET9_0_OR_GREATER
            return Environment.CpuUsage.TotalTime.TotalMilliseconds;
#else
            using var process = Process.GetCurrentProcess();
            return process.TotalProcessorTime.TotalMilliseconds;
#endif
        }
    }

    /// <summary>
    /// Whether .NET has counted since the wait of the thread has begun that anybody waits for a lock. Most likely, that is
    /// this thread. But at the same moment, another test could also have to wait for one.
    /// </summary>
    private bool HasAnybodyWaitedForLock(Presence thread) =>
        LockContentions.Count() > Math.Max(thread.FormerContentions, _formerContentions);
}
