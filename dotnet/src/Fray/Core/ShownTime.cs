using System.Diagnostics;
using Fray.Core.Randomness;

namespace Fray.Core;

/// <summary>What the clocks of .NET show at the beginning of an execution. A replay begins at the same time.</summary>
/// <param name="UtcNow">The date and the time of day.</param>
/// <param name="TickCount">See <see cref="Environment.TickCount64"/>.</param>
/// <param name="Timestamp">See <see cref="Stopwatch.GetTimestamp"/>, but independent of the machine.</param>
public sealed record ClockStart(DateTime UtcNow, TimeSpan TickCount, TimeSpan Timestamp);

/// <summary>What all the clocks of .NET show at the same moment.</summary>
internal readonly struct Moment
{
    private readonly ClockStart _start;

    public Moment(ClockStart start, long ticksSinceStart)
    {
        _start = start;
        TicksSinceStart = ticksSinceStart;
    }

    public long TicksSinceStart { get; }

    public DateTime UtcNow => _start.UtcNow.AddTicks(TicksSinceStart);

    public long TickCount => (_start.TickCount.Ticks + TicksSinceStart) / TimeSpan.TicksPerMillisecond;

    public long Timestamp =>
        (long)((Int128)(_start.Timestamp.Ticks + TicksSinceStart) * Stopwatch.Frequency / TimeSpan.TicksPerSecond);
}

/// <summary>
/// The time that the clocks of .NET show to a test. It begins with the real one and then passes
/// like that of the <see cref="Clock"/>: a timeout of a second takes a second, and work takes no
/// time. Only every look at a clock takes a moment, so that the next one shows more.
/// </summary>
internal sealed class ShownTime
{
    /// <summary>
    /// It depends on the process whether a static constructor runs at all, so the others must not notice
    /// that it looks at a clock. But a loop has to end there as well.
    /// </summary>
    private const int LooksOutsideOfTime = 100;

    /// <summary>A static field can have a time from an earlier execution. This one must not begin before that.</summary>
    private static ShownTime? _previous;

    private static readonly TimeSpan MaxLead = TimeSpan.FromDays(10_000);

    private readonly IRandomness _randomness;
    private readonly ClockStart _start;
    private long _looks;
    private long _latest;
    private long _latestForAnyone;
    private int _decisionOfLatest = -2;
    private int _looksOfStaticConstructors;

    public ShownTime(IRandomness randomness)
    {
        _randomness = randomness;
        var recording = randomness as ControlledRandom;
        _start = recording?.Start ?? StartNow();
        if (recording != null)
        {
            recording.Start = _start;
        }
        _previous = this;
    }

    private static ClockStart StartNow()
    {
        var now = new ClockStart(DateTime.UtcNow, TimeSpan.FromMilliseconds(Environment.TickCount64),
            Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp()));
        if (_previous is not { } previous)
        {
            return now;
        }
        var ticks = previous._latestForAnyone + 1;
        var end = new ClockStart(previous._start.UtcNow.AddTicks(ticks), previous._start.TickCount + new TimeSpan(ticks),
            previous._start.Timestamp + new TimeSpan(ticks));
        return end.UtcNow - now.UtcNow > MaxLead ? now : new ClockStart(
            end.UtcNow > now.UtcNow ? end.UtcNow : now.UtcNow,
            end.TickCount > now.TickCount ? end.TickCount : now.TickCount,
            end.Timestamp > now.Timestamp ? end.Timestamp : now.Timestamp);
    }

    /// <summary>A thread looks at a clock.</summary>
    /// <param name="thread">It never sees the same time twice.</param>
    /// <param name="now">What the <see cref="Clock"/> says, in milliseconds.</param>
    /// <param name="decision">Counts how often Fray has chosen a thread.</param>
    public Moment Look(ThreadContext thread, long now, int decision)
    {
        // If two threads look one right after the other, that can be at the same moment in reality.
        var isSameMoment = decision == _decisionOfLatest + 1 && At(now) == _latest && thread.LatestLook < _latest &&
            _randomness.NextInt() % 2 == 0;
        if (!isSameMoment)
        {
            _looks++;
        }
        _latest = At(now);
        _decisionOfLatest = decision;
        thread.LatestLook = _latest;
        return Show(_latest);
    }

    /// <summary>A static constructor looks at a clock.</summary>
    public Moment LookFromStaticConstructor(long now)
    {
        if (++_looksOfStaticConstructors > LooksOutsideOfTime)
        {
            _looks += _looksOfStaticConstructors;
        }
        return Show(At(now) + 1);
    }

    /// <summary>The time without anybody looking at a clock.</summary>
    public Moment Peek(long now) => Show(At(now));

    private long At(long now) => now * TimeSpan.TicksPerMillisecond + _looks;

    private Moment Show(long ticksSinceStart)
    {
        _latestForAnyone = Math.Max(_latestForAnyone, ticksSinceStart);
        return new Moment(_start, ticksSinceStart);
    }
}
