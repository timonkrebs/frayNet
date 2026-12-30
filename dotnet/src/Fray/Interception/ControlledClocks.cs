using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>What the clocks show to the current thread. Null if the real ones count, because Fray does not control it.</summary>
internal static class ModelClock
{
    /// <summary>A scheduling point.</summary>
    public static Moment? Look() => FrayRuntime.ContextOfHarmlessCode()?.LookAtClock();

    /// <summary>The time without a scheduling point.</summary>
    public static Moment? Peek() => FrayRuntime.ContextOfCallback()?.PeekAtClock();
}

/// <summary>Replacements for the clock of <see cref="DateTime"/>, used by the IL rewriter.</summary>
[Replaces(typeof(DateTime))]
public static class ControlledDateTime
{
    public static DateTime GetUtcNow() => ModelClock.Look()?.UtcNow ?? DateTime.UtcNow;

    public static DateTime GetNow() => ModelClock.Look()?.UtcNow.ToLocalTime() ?? DateTime.Now;

    public static DateTime GetToday() => GetNow().Date;
}

/// <summary>Replacements for the clock of <see cref="DateTimeOffset"/>, used by the IL rewriter.</summary>
[Replaces(typeof(DateTimeOffset))]
public static class ControlledDateTimeOffset
{
    public static DateTimeOffset GetUtcNow() => ModelClock.Look()?.UtcNow ?? DateTimeOffset.UtcNow;

    public static DateTimeOffset GetNow() => ModelClock.Look()?.UtcNow.ToLocalTime() ?? DateTimeOffset.Now;
}

/// <summary>Replacements for the clock of <see cref="Environment"/>, used by the IL rewriter.</summary>
[Replaces(typeof(Environment))]
public static class ControlledEnvironment
{
    public static long GetTickCount64() => ModelClock.Look()?.TickCount ?? Environment.TickCount64;

    public static int GetTickCount() => (int?)ModelClock.Look()?.TickCount ?? Environment.TickCount;
}

/// <summary>
/// Replacements for the members of <see cref="Stopwatch"/> that look at the clock, used by the IL
/// rewriter. The others only need to know what these have stored in the original.
/// </summary>
[Replaces(typeof(Stopwatch))]
public static class ControlledStopwatch
{
    public static long GetTimestamp() => ModelClock.Look()?.Timestamp ?? Stopwatch.GetTimestamp();

    public static TimeSpan GetElapsedTime(long startingTimestamp) =>
        Stopwatch.GetElapsedTime(startingTimestamp, GetTimestamp());

    public static Stopwatch StartNew()
    {
        var stopwatch = new Stopwatch();
        Start(stopwatch);
        return stopwatch;
    }

    public static void Start(Stopwatch stopwatch)
    {
        var now = GetTimestamp();
        if (!stopwatch.IsRunning)
        {
            StartOf(stopwatch) = now;
            IsRunning(stopwatch) = true;
        }
    }

    public static void Restart(Stopwatch stopwatch)
    {
        var now = GetTimestamp();
        ElapsedOf(stopwatch) = 0;
        StartOf(stopwatch) = now;
        IsRunning(stopwatch) = true;
    }

    public static void Stop(Stopwatch stopwatch)
    {
        ElapsedOf(stopwatch) = GetElapsedTicks(stopwatch);
        IsRunning(stopwatch) = false;
    }

    public static long GetElapsedTicks(Stopwatch stopwatch)
    {
        var now = GetTimestamp();
        // Others can have used it before this thread got to look.
        return ElapsedOf(stopwatch) + (stopwatch.IsRunning ? now - StartOf(stopwatch) : 0);
    }

    public static TimeSpan GetElapsed(Stopwatch stopwatch) => Stopwatch.GetElapsedTime(0, GetElapsedTicks(stopwatch));

    public static long GetElapsedMilliseconds(Stopwatch stopwatch) =>
        GetElapsed(stopwatch).Ticks / TimeSpan.TicksPerMillisecond;

    /// <summary>In the unit of <see cref="Stopwatch.GetTimestamp"/>, like the next one.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_elapsed")]
    private static extern ref long ElapsedOf(Stopwatch stopwatch);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_startTimeStamp")]
    private static extern ref long StartOf(Stopwatch stopwatch);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_isRunning")]
    private static extern ref bool IsRunning(Stopwatch stopwatch);
}

/// <summary>
/// Stands in for <see cref="TimeProvider.System"/> in a test that Fray controls. The test can hand
/// it over to a library, which then has the same time as the test.
/// </summary>
internal sealed class ModelTimeProvider : TimeProvider
{
    public static readonly ModelTimeProvider Instance = new();

    private ModelTimeProvider()
    {
    }

    public override DateTimeOffset GetUtcNow() => ControlledDateTimeOffset.GetUtcNow();

    public override long GetTimestamp() => ControlledStopwatch.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        FrayRuntime.ContextOfCallback() == null
            ? System.CreateTimer(callback, state, dueTime, period)
            : ControlledTimer.Create(callback, state, dueTime, period);
}

/// <summary>
/// Called by rewritten code right before it looks at a clock in a loop that ends as soon as it is
/// late enough. The rewriter keeps the number of rounds in a variable of the method.
/// </summary>
public static class TimedLoopHooks
{
    /// <summary>For a loop that only ends because of the time.</summary>
    public static void EnterRound(ref int rounds) => Enter(ref rounds, endsOtherwise: false);

    /// <summary>For a loop that can also end earlier.</summary>
    public static void EnterRoundOfWait(ref int rounds) => Enter(ref rounds, endsOtherwise: true);

    /// <summary>The method that was called has probably looked at a clock, but maybe not.</summary>
    public static void LeaveRound()
    {
        if (FrayRuntime.CurrentThreadContext is { } thread)
        {
            thread.Loop = default;
        }
    }

    private static void Enter(ref int rounds, bool endsOtherwise)
    {
        if (FrayRuntime.CurrentThreadContext is { } thread)
        {
            rounds++;
            thread.Loop = new TimedLoop(rounds, endsOtherwise);
        }
    }
}
