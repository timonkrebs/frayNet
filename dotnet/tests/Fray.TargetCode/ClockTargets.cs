using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code in which time matters.</summary>
public static class ClockTargets
{
    // Whoever gives up only after five seconds does not do so because another
    // thread sleeps for a moment.

    public static void LongEventWait() =>
        WhileAnotherThreadSleeps(new ManualResetEventSlim(), e => e.Set(), e => Expect(e.Wait(5_000), "Gave up."));

    public static void LongHandleWait() =>
        WhileAnotherThreadSleeps(new AutoResetEvent(false), e => e.Set(), e => Expect(e.WaitOne(5_000), "Gave up."));

    public static void LongSemaphoreWait() =>
        WhileAnotherThreadSleeps(new SemaphoreSlim(0), s => s.Release(), s => Expect(s.Wait(5_000), "Gave up."));

    public static void LongMonitorWait()
    {
        var isDone = false;
        WhileAnotherThreadSleeps(new object(), gate =>
        {
            lock (gate)
            {
                isDone = true;
                Monitor.PulseAll(gate);
            }
        }, gate =>
        {
            lock (gate)
            {
                while (!isDone)
                {
                    Expect(Monitor.Wait(gate, 5_000), "Gave up.");
                }
            }
        });
    }

    /// <summary>The time does not pass any faster because of delays that nobody waits for.</summary>
    public static void LongWaitDuringForgottenDelays()
    {
        using var isDone = new ManualResetEventSlim();
        var worker = new Thread(() =>
        {
            for (var i = 0; i < 30; i++)
            {
                _ = Task.Delay(400);
                Thread.Sleep(10);
            }
            isDone.Set();
        });
        worker.Start();
        Expect(isDone.Wait(5_000), "Gave up.");
        worker.Join();
    }

    public static void LongLockWait()
    {
        var gate = new object();
        using var isLocked = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            lock (gate)
            {
                isLocked.Set();
                Thread.Sleep(10);
            }
        });
        owner.Start();
        isLocked.Wait();
        Expect(Monitor.TryEnter(gate, 5_000), "Gave up.");
        Monitor.Exit(gate);
        owner.Join();
    }

    public static void LongJoin()
    {
        var sleeper = new Thread(() => Thread.Sleep(10));
        sleeper.Start();
        Expect(sleeper.Join(5_000), "Gave up.");
    }

    public static void LongTaskWait()
    {
        static async Task WaitAMoment() => await Task.Delay(10);

        Expect(WaitAMoment().Wait(5_000), "Gave up.");
    }

    // Loops that only ask for something end once it has happened.

    public static void PollsADelay()
    {
        var delay = Task.Delay(10);
        while (!delay.IsCompleted)
        {
        }
    }

    public static void PollsAnEvent() =>
        WhileAnotherThreadSleeps(new ManualResetEventSlim(), e => e.Set(), e =>
        {
            while (!e.IsSet)
            {
            }
        });

    public static void PollsAnEventByWaiting() =>
        WhileAnotherThreadSleeps(new ManualResetEvent(false), e => e.Set(), e =>
        {
            while (!e.WaitOne(0))
            {
            }
        });

    public static void PollsASemaphore() =>
        WhileAnotherThreadSleeps(new SemaphoreSlim(0), s => s.Release(), s =>
        {
            while (s.CurrentCount == 0)
            {
            }
            while (!s.Wait(0))
            {
            }
        });

    public static void PollsASemaphoreAsynchronously() =>
        WhileAnotherThreadSleeps(new SemaphoreSlim(0), s => s.Release(), s =>
        {
            while (!s.WaitAsync(0).Result)
            {
            }
        });

    public static void PollsALazyValue() =>
        WhileAnotherThreadSleeps(new Lazy<int>(() => 1), lazy => _ = lazy.Value, lazy =>
        {
            while (!lazy.IsValueCreated)
            {
            }
        });

    public static void PollsALock() =>
        WhileAnotherThreadSleeps(new object(), Monitor.Exit, gate =>
        {
            while (!Monitor.TryEnter(gate))
            {
            }
        }, Monitor.Enter);

    public static void PollsAThread()
    {
        var sleeper = new Thread(() => Thread.Sleep(10));
        sleeper.Start();
        while (!sleeper.Join(0))
        {
        }
    }

    public static void PollsAFieldAndYields()
    {
        var isDone = false;
        WhileAnotherThreadSleeps(new object(), _ => isDone = true, _ =>
        {
            while (!isDone)
            {
                Thread.Yield();
            }
        });
    }

    /// <summary>Whoever reads from an array does not give the others a turn, but whoever sleeps does.</summary>
    public static void PollsAnArrayAndSleepsForNoTime()
    {
        static void End(object? state) => ((bool[])state!)[0] = true;

        var isDone = new bool[1];
        var other = new Thread(End);
        other.Start(isDone);
        while (!isDone[0])
        {
            Thread.Sleep(0);
        }
        other.Join();
    }

    /// <summary>A loop that only looks at a field lets no time pass, but there is something that will end it.</summary>
    public static void SpinsUntilATimeoutElapses()
    {
        var isOver = false;
        using var source = new CancellationTokenSource(10);
        source.Token.Register(() => isOver = true);
        while (!isOver)
        {
        }
    }

    /// <summary>Always fails, while timers are running and other threads wait for them.</summary>
    public static void FailsWhileOthersPoll()
    {
        for (var i = 0; i < 3; i++)
        {
            var source = new CancellationTokenSource(2 + i);
            source.Token.Register(() => Thread.Yield());
            var delay = Task.Delay(2 + i);
            delay.ContinueWith(_ => Thread.Yield());
            new Thread(() =>
            {
                while (!delay.IsCompleted || !source.IsCancellationRequested)
                {
                }
            }).Start();
        }
        Thread.Yield();
        Expect(false, "Always fails.");
    }

    // Two threads that wake up at nearly the same time may do so in any order.

    public static void SleepsInsteadOfWaiting()
    {
        var isDone = false;
        WhileAnotherThreadSleeps(new object(), _ => isDone = true, _ =>
        {
            Thread.Sleep(100);
            Expect(isDone, "The other thread was not fast enough.");
        });
    }

    public static void ExpectsATimeout() =>
        Expect(!WaitsForAPulseThatComesLate(), "Got the pulse.");

    public static void ExpectsAPulse() =>
        Expect(WaitsForAPulseThatComesLate(), "Missed the pulse.");

    private static bool WaitsForAPulseThatComesLate()
    {
        var gate = new object();
        var pulser = new Thread(() =>
        {
            Thread.Sleep(20);
            lock (gate)
            {
                Monitor.Pulse(gate);
            }
        });
        lock (gate)
        {
            pulser.Start();
            return Monitor.Wait(gate, 10);
        }
    }

    /// <summary>A thread that does not want to wait does not depend on what others do.</summary>
    public static void ZeroTimeoutsDoNotWait()
    {
        var gate = new object();
        using var neverSet = new ManualResetEventSlim();
        using var empty = new SemaphoreSlim(0);
        using var isDone = new ManualResetEventSlim();
        var pending = new TaskCompletionSource();
        var asker = new Thread(() =>
        {
            Expect(!Monitor.TryEnter(gate, 0), "Two threads hold the lock.");
            Expect(!neverSet.Wait(0), "The event is set.");
            Expect(!empty.Wait(0), "The semaphore is free.");
            Expect(!pending.Task.Wait(0), "The task is completed.");
            isDone.Set();
        });
        lock (gate)
        {
            asker.Start();
            isDone.Wait();
        }
        asker.Join();
        Expect(asker.Join(0), "The thread is still running.");
    }

    // After the last operation of a task or a thread, others may notice that
    // it has not ended yet.

    public static void ExpectsTheTaskToBeCompleted()
    {
        using var isDone = new ManualResetEventSlim();
        var task = Task.Run(isDone.Set);
        isDone.Wait();
        Expect(task.IsCompleted, "The task is still running.");
    }

    public static void ExpectsTheThreadToHaveEnded()
    {
        using var isDone = new ManualResetEventSlim();
        var thread = new Thread(isDone.Set);
        thread.Start();
        isDone.Wait();
        Expect(thread.Join(0), "The thread is still running.");
    }

    public static void ExpectsTheDelayToBeOver()
    {
        var delay = Task.Delay(50);
        Thread.Sleep(100);
        Expect(delay.IsCompleted, "The delay is not over yet.");
    }

    public static void ExpectsTheDelayNotToBeOver()
    {
        var delay = Task.Delay(100);
        Thread.Sleep(50);
        Expect(!delay.IsCompleted, "The delay is already over.");
    }

    public static void ExpectsDelaysToEndInOrder()
    {
        var shorter = Task.Delay(50);
        var longer = Task.Delay(100);
        longer.Wait();
        Expect(shorter.IsCompleted, "The longer delay was faster.");
    }

    private static void WhileAnotherThreadSleeps<T>(T shared, Action<T> afterwards, Action<T> wait,
        Action<T>? before = null)
    {
        using var isReady = new ManualResetEventSlim();
        var sleeper = new Thread(() =>
        {
            before?.Invoke(shared);
            isReady.Set();
            Thread.Sleep(10);
            afterwards(shared);
        });
        sleeper.Start();
        isReady.Wait();
        wait(shared);
        sleeper.Join();
    }
}
