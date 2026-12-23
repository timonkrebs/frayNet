using Fray.Core.Operations;
using Fray.Core.Randomness;

namespace Fray.Core;

/// <summary>
/// The time of one execution. Unless the configuration asks for the real one, it
/// stands still while threads can run and then jumps to the next deadline: a test
/// neither has to wait nor depends on the speed of the machine.
///
/// Threads that check for something in a loop never stop running. If that is all
/// they do, a millisecond passes with every round, so that a loop which waits for
/// a timeout ends.
/// </summary>
internal sealed class Clock
{
    /// <summary>
    /// Threads are not punctual: deadlines that are no further apart can be
    /// reached in any order. This finds tests that put events in order by
    /// sleeping, and still keeps a long timeout from elapsing only because
    /// another thread sleeps for a moment.
    /// </summary>
    private const int ToleranceMs = 500;

    /// <summary>
    /// A timer that ticks again and again would keep an execution going in which all
    /// other threads are stuck. After so many ticks without any of them continuing,
    /// time passes as if there were no such timers.
    /// </summary>
    private const int MaxTicksInVain = 1000;

    private readonly IRandomness _randomness;
    private readonly bool _isReal;
    private readonly int _toleranceMs;
    private readonly List<ModelTimer> _timers = new();
    private long _now;
    private int _ticksInVain;
    private int _round;

    public Clock(FrayConfiguration config, IRandomness randomness)
    {
        _randomness = randomness;
        _isReal = !config.IgnoreTimedBlock && !config.VirtualClock;
        _toleranceMs = config.IgnoreTimedBlock ? ToleranceMs : 0;
    }

    /// <summary>In milliseconds.</summary>
    public long Now => _isReal ? Environment.TickCount64 : _now;

    public int TimerCount => _timers.Count;

    /// <summary>Whether no thread waits for a tick, as far as one can tell.</summary>
    public bool IgnoresTicks => _ticksInVain >= MaxTicksInVain;

    /// <summary>A thread continues that does more than what timers have started.</summary>
    public void OnProgress() => _ticksInVain = 0;

    public bool HasPassed(long deadline) => deadline != BlockedOperation.NotTimed && deadline <= Now;

    /// <summary>Calls <paramref name="elapsed"/> at the deadline, if any thread still waits for something then.</summary>
    /// <param name="isTick">Whether it belongs to a timer that can start itself again.</param>
    public ModelTimer StartTimer(long deadline, Action elapsed, bool isTick = false)
    {
        var timer = new ModelTimer(this, deadline, elapsed, isTick);
        _timers.Add(timer);
        return timer;
    }

    /// <summary>For a timer that is not needed anymore.</summary>
    public void Stop(ModelTimer timer) => _timers.Remove(timer);

    /// <summary>A thread continues that could not do so before <paramref name="time"/>.</summary>
    public void MoveTo(long time) => _now = Math.Max(_now, time);

    /// <summary>Wakes the threads whose timeouts have elapsed. Time passes if it has to.</summary>
    public void Advance(IReadOnlyList<ThreadContext> threads)
    {
        if (AllPoll(threads))
        {
            _now++;
            foreach (var thread in threads)
            {
                thread.HasPolled = false;
            }
        }
        Elapse(threads, Now);
        while (NextDeadline(threads) is { } next)
        {
            MoveTo(next);
            // The real clock is coarse and may lag behind the sleep.
            while (_isReal && Now < next)
            {
                Thread.Sleep((int)Math.Clamp(next - Now, 1, int.MaxValue));
            }
            Elapse(threads, Now + _toleranceMs);
        }
    }

    private static bool AllPoll(IReadOnlyList<ThreadContext> threads)
    {
        var anyPolls = false;
        foreach (var thread in threads)
        {
            if (thread.State == FrayThreadState.Runnable)
            {
                if (!thread.HasPolled)
                {
                    return false;
                }
                anyPolls = true;
            }
        }
        return anyPolls;
    }

    /// <summary>Null if there is none, if a thread can run, or if no thread waits for anything.</summary>
    private long? NextDeadline(IReadOnlyList<ThreadContext> threads)
    {
        var anyWaits = false;
        long? next = null;
        foreach (var thread in threads)
        {
            if (thread.State == FrayThreadState.Runnable)
            {
                return null;
            }
            if (thread.State == FrayThreadState.Blocked)
            {
                anyWaits = true;
                if (thread.PendingOperation is BlockedOperation { IsTimed: true } operation)
                {
                    next = Math.Min(next ?? long.MaxValue, operation.BlockedUntil);
                }
            }
        }
        foreach (var timer in _timers)
        {
            if (!timer.IsTick || !IgnoresTicks)
            {
                next = Math.Min(next ?? long.MaxValue, timer.Deadline);
            }
        }
        return anyWaits ? next : null;
    }

    private void Elapse(IReadOnlyList<ThreadContext> threads, long until)
    {
        foreach (var thread in threads)
        {
            if (thread.State == FrayThreadState.Blocked &&
                thread.PendingOperation is BlockedOperation { IsTimed: true } operation &&
                operation.BlockedUntil <= until)
            {
                thread.WakesAt = operation.BlockedUntil;
                operation.Unblock(thread, InterruptionType.Timeout);
            }
        }
        if (_timers.Count == 0)
        {
            return;
        }
        var now = _now;
        _round++;
        // A timer that ticks has a new deadline, which may have been reached as well.
        while (_timers.Where(timer => timer.Deadline <= until && timer.Round != _round).ToList() is { Count: > 0 } due)
        {
            foreach (var timer in due.OrderBy(timer =>
                _toleranceMs > 0 && due.Count > 1 ? _randomness.NextInt() : timer.Deadline))
            {
                timer.Round = _round;
                // The threads that were woken run in any order, and so do they with regard to timers.
                var isLate = _toleranceMs > 0 && threads.Any(thread => thread.State == FrayThreadState.Runnable) &&
                    _randomness.NextInt() % 2 == 0;
                if (!isLate && _timers.Remove(timer))
                {
                    // Whatever it wakes cannot continue at an earlier time.
                    _now = Math.Max(now, timer.Deadline);
                    _ticksInVain += timer.IsTick ? 1 : 0;
                    timer.Elapsed();
                }
            }
        }
        _now = now;
    }
}

/// <summary>Something that happens at a certain time without a thread that waits for it.</summary>
internal sealed class ModelTimer
{
    private readonly Clock _clock;

    public ModelTimer(Clock clock, long deadline, Action elapsed, bool isTick)
    {
        _clock = clock;
        Deadline = deadline;
        Elapsed = elapsed;
        IsTick = isTick;
    }

    public long Deadline { get; }

    public Action Elapsed { get; }

    public bool IsTick { get; }

    /// <summary>When the clock has last looked at it.</summary>
    public int Round { get; set; }

    public void Stop() => _clock.Stop(this);
}
