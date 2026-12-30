using System.Collections.Concurrent;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>
/// Somebody does something again and again after some time, next to threads that do not stop working. In reality,
/// they all run at the same time, so that this is hardly ever late.
/// </summary>
public static class PunctualityTargets
{
    /// <summary>So often it could happen until the end.</summary>
    private const int Times = 20;

    // -----------------------------------------------------------------
    // How it gets to know that it is time. All of these return how often this has worked.
    // -----------------------------------------------------------------

    public static int WaitsWithATimeout(TimeSpan duration) => Count(duration, Freely, OnAThread(TryWait));

    public static int Sleeps(TimeSpan duration) => Count(duration, Freely, OnAThread((period, isOver) =>
    {
        Thread.Sleep(period);
        return !isOver.WaitOne(0);
    }));

    public static int AwaitsADelay(TimeSpan duration) => Count(duration, Freely, async (act, period, isOver) =>
    {
        while (!isOver.WaitOne(0))
        {
            await Task.Delay(period);
            act();
        }
    });

    public static int AwaitsAPeriodicTimer(TimeSpan duration) => Count(duration, UsingALock(), async (act, period, isOver) =>
    {
        using var timer = new PeriodicTimer(period);
        while (await timer.WaitForNextTickAsync() && !isOver.WaitOne(0))
        {
            act();
        }
    });

    public static int IsCalledByATimer(TimeSpan duration) => Count(duration, UsingALock(), async (act, period, isOver) =>
    {
        await using var timer = new Timer(_ => act(), null, period, period);
        await Task.Run(isOver.WaitOne);
    });

    public static int IsWokenByATimer(TimeSpan duration)
    {
        var signal = new AutoResetEvent(false);
        return Count(duration, UsingALock(), WithATimer(() => signal.Set(), OnAThread((_, isOver) =>
        {
            signal.WaitOne();
            return !isOver.WaitOne(0);
        })));
    }

    /// <summary>The timer needs the same lock as the thread that it wakes.</summary>
    public static int IsPulsedByATimer(TimeSpan duration)
    {
        var ticks = new Queue<int>();
        return Count(duration, Freely, WithATimer(() =>
        {
            lock (ticks)
            {
                ticks.Enqueue(1);
                Monitor.Pulse(ticks);
            }
        }, OnAThread((_, isOver) =>
        {
            lock (ticks)
            {
                while (ticks.Count == 0)
                {
                    Monitor.Wait(ticks);
                }
                ticks.Dequeue();
            }
            return !isOver.WaitOne(0);
        })));
    }

    /// <summary>The code goes on wherever the timer has completed what it waits for.</summary>
    public static int AwaitsASignalOfATimer(TimeSpan duration)
    {
        var signal = new SemaphoreSlim(0);
        return Count(duration, UsingALock(), WithATimer(() => signal.Release(), async (act, _, isOver) =>
        {
            while (!isOver.WaitOne(0))
            {
                await signal.WaitAsync();
                act();
            }
        }));
    }

    /// <summary>Only another thread can answer, and the others keep it busy.</summary>
    public static int AsksAnotherThread(TimeSpan duration)
    {
        using var requests = new BlockingCollection<TaskCompletionSource<int>>(4);
        var server = Task.Run(() =>
        {
            var answers = 0;
            foreach (var request in requests.GetConsumingEnumerable())
            {
                request.SetResult(++answers);
            }
        });

        Task<int> Ask()
        {
            var request = new TaskCompletionSource<int>();
            requests.Add(request);
            return request.Task;
        }

        var times = Count(duration, Freely, async (act, period, isOver) =>
        {
            while (!isOver.WaitOne(0))
            {
                await Task.Delay(period);
                await Ask();
                act();
            }
        }, work: () => Ask().Wait());
        requests.CompleteAdding();
        server.Wait();
        return times;
    }

    // -----------------------------------------------------------------
    // What it shares with the others
    // -----------------------------------------------------------------

    public static int NeedsALock(TimeSpan duration) => Count(duration, UsingALock(), OnAThread(TryWait));

    public static int NeedsALockForLong(TimeSpan duration) => Count(duration, UsingALock(), OnAThread(TryWait), steps: 50);

    public static int NeedsAWriterLock(TimeSpan duration)
    {
        var gate = new ReaderWriterLockSlim();
        return Count(duration, act =>
        {
            gate.EnterWriteLock();
            act();
            gate.ExitWriteLock();
        }, OnAThread(TryWait));
    }

    public static int NeedsASemaphore(TimeSpan duration)
    {
        var gate = new SemaphoreSlim(1);
        return Count(duration, act =>
        {
            gate.Wait();
            act();
            gate.Release();
        }, OnAThread(TryWait));
    }

    /// <summary>Whoever has the semaphore goes on on another thread, and so does whoever waits for it.</summary>
    public static int NeedsAnAsynchronousLock(TimeSpan duration)
    {
        var gate = new SemaphoreSlim(1);
        var isOver = false;
        int times = 0, total = 0;

        async Task Exclusively(Action act)
        {
            await gate.WaitAsync();
            act();
            await Task.Yield();
            gate.Release();
        }

        async Task Act()
        {
            while (!Volatile.Read(ref isOver))
            {
                await Task.Delay(duration / Times);
                await Exclusively(() => times++);
            }
        }

        async Task Work()
        {
            while (!Volatile.Read(ref isOver))
            {
                await Exclusively(() => total++);
            }
        }

        var all = new[] { Task.Run(Act), Task.Run(Work), Task.Run(Work) };
        Thread.Sleep(duration);
        var result = Volatile.Read(ref times);
        Volatile.Write(ref isOver, true);
        Task.WaitAll(all);
        return result;
    }

    // -----------------------------------------------------------------
    // The others
    // -----------------------------------------------------------------

    /// <summary>During a pause, everybody does something.</summary>
    public static void NobodyStarves(TimeSpan duration)
    {
        var isOver = false;
        var counts = new int[6];
        var workers = StartThreads(counts.Length, i =>
        {
            while (!Volatile.Read(ref isOver))
            {
                Interlocked.Increment(ref counts[i]);
            }
        });
        for (var round = 0; round < 5; round++)
        {
            var before = counts.Select((_, i) => Volatile.Read(ref counts[i])).ToArray();
            Thread.Sleep(duration / 5);
            for (var i = 0; i < counts.Length; i++)
            {
                Expect(Volatile.Read(ref counts[i]) > before[i], $"In round {round}, thread {i} has done nothing.");
            }
        }
        Volatile.Write(ref isOver, true);
        Array.ForEach(workers, worker => worker.Join());
    }

    /// <summary>They tell what time it is, so the clock does not wait for them.</summary>
    public static void EverybodyIsAlive(TimeSpan duration)
    {
        var isOver = false;
        var latest = Enumerable.Repeat(Environment.TickCount64, 3).ToArray();
        var workers = StartThreads(latest.Length, i =>
        {
            while (!Volatile.Read(ref isOver))
            {
                Volatile.Write(ref latest[i], Environment.TickCount64);
            }
        });
        for (var round = 0; round < 10; round++)
        {
            Thread.Sleep(duration / 10);
            for (var i = 0; i < latest.Length; i++)
            {
                var time = Environment.TickCount64 - Volatile.Read(ref latest[i]);
                Expect(time < 4 * duration.TotalMilliseconds / 10, $"In round {round}, thread {i} was silent for {time} ms.");
            }
        }
        Volatile.Write(ref isOver, true);
        Array.ForEach(workers, worker => worker.Join());
    }

    /// <summary>The thread pool of .NET would start some of them later.</summary>
    private static Thread[] StartThreads(int count, Action<int> body)
    {
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() => body(i))).ToArray();
        Array.ForEach(threads, thread => thread.Start());
        return threads;
    }

    // -----------------------------------------------------------------

    private static bool TryWait(TimeSpan period, ManualResetEvent isOver) => !isOver.WaitOne(period);

    private static void Freely(Action act) => act();

    private static Action<Action> UsingALock()
    {
        var gate = new object();
        return act =>
        {
            lock (gate)
            {
                act();
            }
        };
    }

    /// <param name="wait">Returns whether to do it once more.</param>
    private static Func<Action, TimeSpan, ManualResetEvent, Task> OnAThread(Func<TimeSpan, ManualResetEvent, bool> wait) =>
        (act, period, isOver) => Task.Run(() =>
        {
            while (wait(period, isOver))
            {
                act();
            }
        });

    private static Func<Action, TimeSpan, ManualResetEvent, Task> WithATimer(Action tick,
        Func<Action, TimeSpan, ManualResetEvent, Task> serve) => async (act, period, isOver) =>
        {
            await using var timer = new Timer(_ => tick(), null, period, period);
            await serve(act, period, isOver);
        };

    /// <param name="duration">When everything ends.</param>
    /// <param name="exclusively">What everybody needs for whatever they do.</param>
    /// <param name="serve">Does something again and again after some time.</param>
    /// <param name="steps">How many steps that takes.</param>
    /// <param name="work">What the others do all the time.</param>
    private static int Count(TimeSpan duration, Action<Action> exclusively,
        Func<Action, TimeSpan, ManualResetEvent, Task> serve, int steps = 0, Action? work = null)
    {
        var isOver = false;
        int times = 0, step = 0, total = 0;
        using var end = new ManualResetEvent(false);
        var service = serve(() => exclusively(() =>
        {
            for (var i = 0; i < steps; i++)
            {
                Volatile.Write(ref step, i);
            }
            Interlocked.Increment(ref times);
        }), duration / Times, end);
        work ??= () => exclusively(() => Interlocked.Increment(ref total));
        var workers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                work();
            }
        })).ToArray();
        Thread.Sleep(duration);
        var result = Volatile.Read(ref times);
        Volatile.Write(ref isOver, true);
        end.Set();
        Task.WaitAll(workers);
        service.Wait();
        return result;
    }
}
