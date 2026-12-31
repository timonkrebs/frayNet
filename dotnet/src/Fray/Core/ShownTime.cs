using System.Diagnostics;
using Fray.Core.Randomness;

namespace Fray.Core;

/// <summary>What the clocks of .NET show at the beginning of an execution. A replay begins at the same time.</summary>
/// <param name="UtcNow">The date and the time of day.</param>
/// <param name="TickCount">See <see cref="Environment.TickCount64"/>.</param>
/// <param name="Timestamp">See <see cref="Stopwatch.GetTimestamp"/>, but independent of the machine.</param>
public sealed record ClockStart(DateTime UtcNow, TimeSpan TickCount, TimeSpan Timestamp)
{
    /// <summary>What the real clocks show.</summary>
    internal static ClockStart Now => new(DateTime.UtcNow, TimeSpan.FromMilliseconds(Environment.TickCount64),
        Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp()));

    internal ClockStart Add(long ticks) =>
        new(UtcNow.AddTicks(ticks), TickCount + new TimeSpan(ticks), Timestamp + new TimeSpan(ticks));

    /// <summary>The later one of both, for every clock by itself.</summary>
    internal ClockStart OrLater(ClockStart other) => new(
        other.UtcNow > UtcNow ? other.UtcNow : UtcNow,
        other.TickCount > TickCount ? other.TickCount : TickCount,
        other.Timestamp > Timestamp ? other.Timestamp : Timestamp);
}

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

    /// <summary>How much later the next look is. What a static constructor sees is in between.</summary>
    private const int TicksPerLook = 2;

    private static readonly TimeSpan MaxLead = TimeSpan.FromDays(10_000);

    /// <summary>
    /// The latest that any execution has shown. A static field can have it from then on, so the next execution
    /// must not begin before that.
    /// </summary>
    private static ClockStart? _latestOfAll;
    private static readonly object Gate = new();

    private readonly ClockStart _start;
    private long _looks;
    private long _latest;
    private int _decisionOfLatest = -2;
    private int _looksOfStaticConstructors;

    public ShownTime(IRandomness randomness)
    {
        var recording = randomness as ControlledRandom;
        _start = recording?.Start ?? StartNow();
        if (recording != null)
        {
            recording.Start = _start;
        }
    }

    private static ClockStart StartNow()
    {
        var now = ClockStart.Now;
        lock (Gate)
        {
            if (_latestOfAll?.UtcNow - now.UtcNow > MaxLead)
            {
                _latestOfAll = null;
            }
            return _latestOfAll == null ? now : now.OrLater(_latestOfAll);
        }
    }

    /// <summary>A thread looks at a clock.</summary>
    /// <param name="thread">It never sees the same time twice.</param>
    /// <param name="now">What the <see cref="Clock"/> says, in milliseconds.</param>
    /// <param name="decision">Counts how often Fray has chosen a thread.</param>
    public Moment Look(ThreadContext thread, long now, int decision)
    {
        // If two threads look one right after the other, that can be at the same moment in reality. If nothing at all
        // happens in between, a test does not need to see two different times: it can also look a step later.
        var isSameMoment = decision == _decisionOfLatest + 1 && At(now) == _latest && thread.LatestLook < _latest;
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

    private long At(long now) => now * TimeSpan.TicksPerMillisecond + _looks * TicksPerLook;

    private Moment Show(long ticksSinceStart)
    {
        var shown = _start.Add(ticksSinceStart);
        lock (Gate)
        {
            _latestOfAll = _latestOfAll?.OrLater(shown) ?? shown;
        }
        return new Moment(_start, ticksSinceStart);
    }
}
