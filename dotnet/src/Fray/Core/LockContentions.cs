using System.Diagnostics;

namespace Fray.Core;

/// <summary>
/// How often anybody had to wait for a lock in this process. .NET only counts those of <see cref="Monitor"/>. Before .NET 11,
/// it asks every single thread for that, even those that have come to an end since the latest garbage collection. If there
/// were thousands of them, this takes more time than everything else that Fray does for a step.
/// </summary>
internal static class LockContentions
{
    /// <summary>After .NET has counted, it takes at least so many times as much time until it does so again for <see cref="Latest"/>.</summary>
    private const int MinPause = 50;

    /// <summary>If it seems to take longer, something else has kept the thread from running meanwhile.</summary>
    private static readonly long MaxDuration = Stopwatch.Frequency / 1000;

    /// <summary>In less time, others do not even notice that somebody waits (see <see cref="Lookout"/>).</summary>
    private static readonly long MaxAge = Stopwatch.Frequency / 50_000;

    private static long _count;
    private static long _end;

    /// <summary>The number that anybody has got from <see cref="Count"/> for the last time, or a later one.</summary>
    public static long Latest => Stopwatch.GetTimestamp() < Volatile.Read(ref _end) ? Volatile.Read(ref _count) : Count();

    /// <summary>The number by now.</summary>
    public static long Count()
    {
        var start = Stopwatch.GetTimestamp();
        var count = Monitor.LockContentionCount;
        var end = Stopwatch.GetTimestamp();
        for (var former = Volatile.Read(ref _count); former < count;)
        {
            var current = Interlocked.CompareExchange(ref _count, count, former);
            former = current == former ? count : current;
        }
        Volatile.Write(ref _end, end + Math.Max(MaxAge, MinPause * Math.Min(MaxDuration, end - start)));
        return count;
    }
}
