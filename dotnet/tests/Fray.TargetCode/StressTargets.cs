using System.Diagnostics;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Threads work until somebody tells them after some time to stop.</summary>
public static class StressTargets
{
    // -----------------------------------------------------------------
    // How they get to know that it is over. Returns how much they have done.
    // -----------------------------------------------------------------

    public static int UntilASleepIsOver(TimeSpan duration)
    {
        var isOver = false;
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
        });
    }

    public static int UntilADelayIsOver(TimeSpan duration)
    {
        var isOver = false;
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            Task.Delay(duration).Wait();
            Volatile.Write(ref isOver, true);
        });
    }

    public static int UntilAnAwaitedDelayIsOver(TimeSpan duration)
    {
        var isOver = false;
        async Task Wait()
        {
            await Task.Delay(duration);
            Volatile.Write(ref isOver, true);
        }

        return Stress(() => Volatile.Read(ref isOver), () => Wait().Wait());
    }

    public static int UntilManySleepsAreOver(TimeSpan duration)
    {
        var isOver = false;
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            for (var i = 0; i < 10; i++)
            {
                Thread.Sleep(duration / 10);
            }
            Volatile.Write(ref isOver, true);
        });
    }

    public static int UntilATimerTicks(TimeSpan duration)
    {
        var isOver = false;
        using var timer = new Timer(_ => Volatile.Write(ref isOver, true), null, duration, Timeout.InfiniteTimeSpan);
        return Stress(() => Volatile.Read(ref isOver), () => { });
    }

    public static int UntilATimersTimerElapses(TimeSpan duration)
    {
        var isOver = false;
        using var timer = new System.Timers.Timer(duration.TotalMilliseconds) { AutoReset = false };
        timer.Elapsed += (_, _) => Volatile.Write(ref isOver, true);
        timer.Start();
        return Stress(() => Volatile.Read(ref isOver), () => { });
    }

    public static int UntilATokenIsCanceled(TimeSpan duration)
    {
        using var source = new CancellationTokenSource(duration);
        var token = source.Token;
        return Stress(() => token.IsCancellationRequested, () => { });
    }

    public static int UntilALinkedTokenIsCanceled(TimeSpan duration)
    {
        using var source = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
        source.CancelAfter(duration);
        return Stress(() => linked.IsCancellationRequested, () => { });
    }

    public static int UntilATokenThrows(TimeSpan duration)
    {
        using var source = new CancellationTokenSource(duration);
        return Stress(() =>
        {
            try
            {
                source.Token.ThrowIfCancellationRequested();
                return false;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }, () => { });
    }

    public static int UntilATokenIsCanceledAfterASleep(TimeSpan duration)
    {
        using var source = new CancellationTokenSource();
        return Stress(() => source.IsCancellationRequested, () =>
        {
            Thread.Sleep(duration);
            source.Cancel();
        });
    }

    public static int UntilAStopwatchSaysSo(TimeSpan duration)
    {
        var isOver = false;
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < duration)
            {
            }
            Volatile.Write(ref isOver, true);
        });
    }

    public static int UntilTheirOwnStopwatchSaysSo(TimeSpan duration)
    {
        var stopwatch = Stopwatch.StartNew();
        return Stress(() => stopwatch.Elapsed >= duration, () => { });
    }

    private static int Stress(Func<bool> isOver, Action wait)
    {
        var total = 0;
        var counts = new int[3];
        var workers = Enumerable.Range(0, counts.Length).Select(i => Task.Run(() =>
        {
            while (!isOver())
            {
                counts[i]++;
                Interlocked.Increment(ref total);
            }
        })).ToArray();
        wait();
        Task.WaitAll(workers);
        Expect(counts.Sum() == total, "An increment is missing.");
        return total;
    }

    // -----------------------------------------------------------------
    // A bug
    // -----------------------------------------------------------------

    public static void IncrementsWithoutALock()
    {
        var isOver = false;
        int total = 0, expected = 0;
        var workers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                total++;
                Interlocked.Increment(ref expected);
            }
        })).ToArray();
        Thread.Sleep(10_000);
        Volatile.Write(ref isOver, true);
        Task.WaitAll(workers);
        Expect(total == expected, "An increment is missing.");
    }

    // -----------------------------------------------------------------
    // Long work that comes to its end by itself. A timeout for that does not elapse.
    // -----------------------------------------------------------------

    public static void LongWorkIsFasterThanATimeout() =>
        Expect(Task.WaitAll(StartLongWork(), 5_000), "Gave up.");

    public static void LongWorkIsFasterThanADelay()
    {
        var work = Task.WhenAll(StartLongWork());
        Expect(Task.WhenAny(work, Task.Delay(5_000)).Result == work, "Gave up.");
    }

    public static void LongWorkIsFasterThanACancellation()
    {
        using var source = new CancellationTokenSource(5_000);
        Task.WaitAll(StartLongWork(), source.Token);
    }

    public static void LongWorkIsFasterThanItsOwnToken()
    {
        using var source = new CancellationTokenSource(10_000);
        Task.WaitAll(StartLongWork(() => source.Token.ThrowIfCancellationRequested()));
    }

    /// <summary>They only look at the clock to measure how long something takes.</summary>
    public static void LongWorkWithManyMeasurementsIsFasterThanATimeout()
    {
        long total = 0;
        Expect(Task.WaitAll(StartLongWork(() =>
        {
            var start = Stopwatch.GetTimestamp();
            Interlocked.Add(ref total, Stopwatch.GetTimestamp() - start);
        }), 5_000), "Gave up.");
    }

    public static void LongWorkIsFasterThanASleep()
    {
        var work = StartLongWork();
        Thread.Sleep(10_000);
        Expect(work.All(task => task.IsCompleted), "It was not fast enough.");
    }

    private static Task[] StartLongWork(Action? check = null)
    {
        var number = 0;
        return Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 1_000; i++)
            {
                check?.Invoke();
                Interlocked.Increment(ref number);
            }
        })).ToArray();
    }
}
