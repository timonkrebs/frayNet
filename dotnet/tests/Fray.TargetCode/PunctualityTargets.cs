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

    /// <summary>It even needs the lock to find out that it is time.</summary>
    public static int WaitsForAPulse(TimeSpan duration)
    {
        var gate = new object();
        return Count(duration, act =>
        {
            lock (gate)
            {
                act();
            }
        }, OnAThread((period, isOver) =>
        {
            lock (gate)
            {
                if (isOver.WaitOne(0))
                {
                    return false;
                }
                Monitor.Wait(gate, period);
                return true;
            }
        }), stop: () =>
        {
            lock (gate)
            {
                Monitor.PulseAll(gate);
            }
        });
    }

    /// <summary>Only another thread can answer, and the others keep it busy.</summary>
    public static int AsksAnotherThread(TimeSpan duration) => AsksAnotherThread(duration, steps: 0);

    /// <summary>The one who answers may do this for it.</summary>
    public static int DoesMuchWithTheAnswer(TimeSpan duration) => AsksAnotherThread(duration, steps: 50);

    private static int AsksAnotherThread(TimeSpan duration, int steps)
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
        }, steps, work: () => Ask().Wait());
        requests.CompleteAdding();
        server.Wait();
        return times;
    }

    /// <summary>The same, but it does not even block while it waits for the answer.</summary>
    public static int AsksAnotherThreadInALoop(TimeSpan duration)
    {
        int question = 0, answer = 0;
        return Count(duration, Freely, OnAThread((period, isOver) =>
        {
            Thread.Sleep(period);
            var next = Volatile.Read(ref question) + 1;
            Volatile.Write(ref question, next);
            SpinWait.SpinUntil(() => Volatile.Read(ref answer) == next);
            return !isOver.WaitOne(0);
        }), work: () => Volatile.Write(ref answer, Volatile.Read(ref question)));
    }

    /// <summary>The one who answers looks for questions all the time. It also does what comes after the answer.</summary>
    public static int AsksAThreadThatNeverWaits(TimeSpan duration)
    {
        var questions = new ConcurrentQueue<TaskCompletionSource>();
        return Count(duration, Freely, async (act, period, isOver) =>
        {
            while (!isOver.WaitOne(0))
            {
                await Task.Delay(period);
                var question = new TaskCompletionSource();
                questions.Enqueue(question);
                await question.Task;
                act();
            }
        }, steps: 50, work: () =>
        {
            if (questions.TryDequeue(out var question))
            {
                question.SetResult();
            }
        });
    }

    /// <summary>The other one has nothing else to do, but it takes many steps.</summary>
    public static int AsksAnotherThreadForMuch(TimeSpan duration)
    {
        var step = 0;
        using var request = new SemaphoreSlim(0);
        using var answer = new SemaphoreSlim(0);
        var isOver = false;
        var server = Task.Run(() =>
        {
            for (request.Wait(); !Volatile.Read(ref isOver); request.Wait())
            {
                MakeSteps(ref step, 140);
                answer.Release();
            }
        });
        var times = Count(duration, act =>
        {
            request.Release();
            answer.Wait();
            act();
        }, OnAThread(TryWait), work: () => Interlocked.Increment(ref step));
        Volatile.Write(ref isOver, true);
        request.Release();
        server.Wait();
        return times;
    }

    /// <summary>It lets a new thread do it every time.</summary>
    public static int StartsAnotherThread(TimeSpan duration)
    {
        var step = 0;
        return Count(duration, act =>
        {
            var thread = new Thread(() =>
            {
                MakeSteps(ref step, 140);
                act();
            });
            thread.Start();
            thread.Join();
        }, OnAThread(TryWait), work: () => Interlocked.Increment(ref step));
    }

    // -----------------------------------------------------------------
    // What it shares with the others
    // -----------------------------------------------------------------

    public static int NeedsALock(TimeSpan duration) => Count(duration, UsingALock(), OnAThread(TryWait));

    public static int NeedsALockForLong(TimeSpan duration) => Count(duration, UsingALock(), OnAThread(TryWait), steps: 50);

    public static int NeedsAWriterLock(TimeSpan duration) => Count(duration, UsingAWriterLock(), OnAThread(TryWait));

    public static int NeedsASemaphore(TimeSpan duration) => Count(duration, UsingASemaphore(), OnAThread(TryWait));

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
    public static void EverybodyWorks(TimeSpan duration) => EverybodyWorks(duration, Freely);

    public static void EverybodyGetsTheLock(TimeSpan duration) => EverybodyWorks(duration, UsingALock());

    public static void EverybodyGetsTheWriterLock(TimeSpan duration) => EverybodyWorks(duration, UsingAWriterLock());

    public static void EverybodyGetsTheSemaphore(TimeSpan duration) => EverybodyWorks(duration, UsingASemaphore());

    private static void EverybodyWorks(TimeSpan duration, Action<Action> exclusively)
    {
        var counts = new int[6];
        WhileThreadsWork(counts.Length, i => exclusively(() => Interlocked.Increment(ref counts[i])), () =>
        {
            for (var round = 0; round < 5; round++)
            {
                var before = counts.Select((_, i) => Volatile.Read(ref counts[i])).ToArray();
                Thread.Sleep(duration / 5);
                for (var i = 0; i < counts.Length; i++)
                {
                    Expect(Volatile.Read(ref counts[i]) > before[i], $"In round {round}, thread {i} has done nothing.");
                }
            }
        });
    }

    /// <summary>They have to do a lot before they begin.</summary>
    public static void EverybodyIsReady(TimeSpan duration)
    {
        var areReady = new bool[4];
        var step = 0;
        WhileThreadsWork(areReady.Length, i =>
        {
            if (!Volatile.Read(ref areReady[i]))
            {
                MakeSteps(ref step, 140);
                Volatile.Write(ref areReady[i], true);
            }
        }, () =>
        {
            Thread.Sleep(duration);
            for (var i = 0; i < areReady.Length; i++)
            {
                Expect(Volatile.Read(ref areReady[i]), $"Thread {i} is not ready.");
            }
        });
    }

    /// <summary>They tell what time it is, so the clock does not wait for them.</summary>
    public static void EverybodyIsAlive(TimeSpan duration)
    {
        var latest = Enumerable.Repeat(Environment.TickCount64, 3).ToArray();
        WhileThreadsWork(latest.Length, i => Volatile.Write(ref latest[i], Environment.TickCount64), () =>
        {
            for (var round = 0; round < 10; round++)
            {
                Thread.Sleep(duration / 10);
                for (var i = 0; i < latest.Length; i++)
                {
                    var time = Environment.TickCount64 - Volatile.Read(ref latest[i]);
                    Expect(time < 4 * duration.TotalMilliseconds / 10, $"In round {round}, thread {i} was silent for {time} ms.");
                }
            }
        });
    }

    /// <summary>Once they have been woken, they do not stop working, either. The next ones wake up nevertheless.</summary>
    public static void EverybodyWakesUp(TimeSpan duration)
    {
        var counts = new int[20];
        WhileThreadsWork(counts.Length, i =>
        {
            if (Interlocked.Increment(ref counts[i]) == 1)
            {
                Thread.Sleep(duration / 20 * i);
            }
        }, () =>
        {
            Thread.Sleep(duration * 1.5);
            for (var i = 0; i < counts.Length; i++)
            {
                Expect(Volatile.Read(ref counts[i]) > 1, $"Thread {i} has not woken up.");
            }
        });
    }

    /// <param name="count">How many threads there are. The pool of .NET would start some of them later.</param>
    /// <param name="work">What they do again and again.</param>
    /// <param name="act">They stop as soon as it comes to its end.</param>
    private static void WhileThreadsWork(int count, Action<int> work, Action act)
    {
        var isOver = false;
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                work(i);
            }
        })).ToArray();
        Array.ForEach(threads, thread => thread.Start());
        try
        {
            act();
        }
        finally
        {
            Volatile.Write(ref isOver, true);
        }
        Array.ForEach(threads, thread => thread.Join());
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

    private static Action<Action> UsingAWriterLock()
    {
        var gate = new ReaderWriterLockSlim();
        return act =>
        {
            gate.EnterWriteLock();
            act();
            gate.ExitWriteLock();
        };
    }

    private static Action<Action> UsingASemaphore()
    {
        var gate = new SemaphoreSlim(1);
        return act =>
        {
            gate.Wait();
            act();
            gate.Release();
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

    private static void MakeSteps(ref int step, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Volatile.Write(ref step, i);
        }
    }

    /// <param name="duration">When everything ends.</param>
    /// <param name="exclusively">What everybody needs for whatever they do.</param>
    /// <param name="serve">Does something again and again after some time.</param>
    /// <param name="steps">How many steps that takes.</param>
    /// <param name="work">What the others do all the time.</param>
    /// <param name="stop">Tells it that everything is over, unless it finds out on its own.</param>
    private static int Count(TimeSpan duration, Action<Action> exclusively,
        Func<Action, TimeSpan, ManualResetEvent, Task> serve, int steps = 0, Action? work = null, Action? stop = null)
    {
        var isOver = false;
        int times = 0, step = 0, total = 0;
        using var end = new ManualResetEvent(false);
        var service = serve(() => exclusively(() =>
        {
            MakeSteps(ref step, steps);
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
        // It may still need an answer.
        end.Set();
        stop?.Invoke();
        service.Wait();
        Volatile.Write(ref isOver, true);
        Task.WaitAll(workers);
        return result;
    }
}
