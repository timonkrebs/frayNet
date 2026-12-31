using System.Collections.Concurrent;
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

    /// <summary>It waits for nothing else, so this is no timeout.</summary>
    public static int UntilTheOnlyDelayIsOver(TimeSpan duration)
    {
        var isOver = false;
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            Task.WhenAny(Task.Delay(duration)).Wait();
            Volatile.Write(ref isOver, true);
        });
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

    /// <summary>They have waited with a timeout before, which would have elapsed earlier.</summary>
    public static int UntilASleepIsOverAfterAWait(TimeSpan duration)
    {
        var isOver = false;
        var isReady = Task.Run(() => { });
        return Stress(() => !isReady.Wait(duration / 2) || Volatile.Read(ref isOver), () =>
        {
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
        });
    }

    /// <summary>It starts after some work, but another one is late.</summary>
    public static int UntilASleepIsOverThatBeginsLater(TimeSpan duration)
    {
        const int Rounds = 3_000;
        var isOver = false;
        var rounds = 0;
        _ = Task.Run(() => Thread.Sleep(duration * 2));
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            for (var i = 0; i < Rounds; i++)
            {
                Interlocked.Increment(ref rounds);
            }
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
        });
    }

    /// <summary>The same in a loop.</summary>
    public static int UntilASleepIsOverAfterAWaitInALoop(TimeSpan duration)
    {
        var isReady = false;
        var isOver = false;
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            Volatile.Write(ref isReady, true);
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
        }, prepare: () =>
        {
            var stopwatch = Stopwatch.StartNew();
            while (!Volatile.Read(ref isReady))
            {
                if (stopwatch.Elapsed > TimeSpan.FromMinutes(1))
                {
                    throw new TimeoutException("Gave up.");
                }
            }
        });
    }

    /// <summary>One of them has waited with a timeout before, but now it does not give up anymore.</summary>
    public static int UntilASleepIsOverNextToALoopAfterAWait(TimeSpan duration)
    {
        var isReady = false;
        var isOver = false;
        var other = Task.Run(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            while (!Volatile.Read(ref isReady) && stopwatch.Elapsed < TimeSpan.FromMinutes(1))
            {
            }
            var rounds = 0;
            for (; !Volatile.Read(ref isOver); rounds++)
            {
                Thread.Yield();
            }
            return rounds;
        });
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            Thread.Sleep(duration / 10);
            Volatile.Write(ref isReady, true);
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
        }) + other.Result;
    }

    /// <summary>
    /// One of them only takes what the others give it, and would give up earlier if they did not give it anything.
    /// </summary>
    public static int UntilASleepIsOverNextToAConsumer(TimeSpan duration)
    {
        var isOver = false;
        var items = new BlockingCollection<int>(5);
        var consumer = Task.Run(() =>
        {
            var count = 0;
            while (!Volatile.Read(ref isOver))
            {
                count += items.TryTake(out _, duration / 10) ? 1 : 0;
            }
            return count;
        });
        return Stress(() =>
        {
            items.TryAdd(1);
            return Volatile.Read(ref isOver);
        }, () =>
        {
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
        }) + consumer.Result;
    }

    /// <summary>
    /// Somebody waits again and again for something that only comes after the sleep. Its timeouts have to elapse, although
    /// Fray does not know that nobody works on what they are for.
    /// </summary>
    public static int UntilASleepIsOverNextToAWaitInVain(TimeSpan duration)
    {
        var isOver = false;
        using var stop = new ManualResetEvent(false);
        var service = Task.Run(() =>
        {
            var rounds = 0;
            while (!stop.WaitOne(duration / 10))
            {
                rounds++;
            }
            return rounds;
        });
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
            stop.Set();
        }) + service.Result;
    }

    /// <summary>
    /// The others wake it all the time, but often take away what they have given it. It goes on waiting until the same
    /// timeout has elapsed.
    /// </summary>
    public static int UntilASleepIsOverNextToASlowConsumer(TimeSpan duration)
    {
        var isOver = false;
        using var permits = new SemaphoreSlim(0);
        var consumer = Task.Run(() =>
        {
            var count = 0;
            while (!Volatile.Read(ref isOver))
            {
                count += permits.Wait(duration / 10) ? 1 : 0;
            }
            return count;
        });
        return Stress(() =>
        {
            permits.Release();
            permits.Wait(0);
            return Volatile.Read(ref isOver);
        }, () =>
        {
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
        }) + consumer.Result;
    }

    /// <summary>One of them does not give away its lock until then. Somebody else needs it earlier, but has to wait.</summary>
    public static int UntilASleepIsOverUnderALock(TimeSpan duration)
    {
        var isOver = false;
        var steps = 0;
        var gate = new object();
        var holder = Task.Run(() =>
        {
            lock (gate)
            {
                while (!Volatile.Read(ref isOver))
                {
                    Interlocked.Increment(ref steps);
                }
            }
        });
        var other = Task.Run(() =>
        {
            Thread.Sleep(duration / 2);
            lock (gate)
            {
            }
        });
        var total = Stress(() => Volatile.Read(ref isOver), () =>
        {
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
        });
        Task.WaitAll(holder, other);
        return total + steps;
    }

    /// <summary>The usual way to sleep if somebody can cancel that.</summary>
    public static int UntilACancelableSleepIsOver(TimeSpan duration)
    {
        using var source = new CancellationTokenSource();
        var isOver = false;
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            Expect(!source.Token.WaitHandle.WaitOne(duration), "Nobody has canceled it.");
            Volatile.Write(ref isOver, true);
        });
    }

    public static int UntilATimerTicks(TimeSpan duration)
    {
        var isOver = false;
        using var timer = new Timer(_ => Volatile.Write(ref isOver, true), null, duration, Timeout.InfiniteTimeSpan);
        return Stress(() => Volatile.Read(ref isOver), () => { });
    }

    /// <summary>Whoever puts off a timer may do so because something has happened in time. Here, nobody does it again.</summary>
    public static int UntilATimerTicksThatWasPutOff(TimeSpan duration)
    {
        var isOver = false;
        using var timer = new Timer(_ => Volatile.Write(ref isOver, true), null, duration, Timeout.InfiniteTimeSpan);
        timer.Change(duration, Timeout.InfiniteTimeSpan);
        return Stress(() => Volatile.Read(ref isOver), () => { });
    }

    public static int UntilATimerHasTickedOften(TimeSpan duration)
    {
        var ticks = 0;
        using var timer = new Timer(_ => Interlocked.Increment(ref ticks), null, 20, 20);
        return Stress(() => Volatile.Read(ref ticks) >= duration.TotalMilliseconds / 20, () => { });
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

    /// <summary>The last one of them tells the others, but it has to wait until the pool has another thread for it.</summary>
    public static int UntilAllOfThemWork(TimeSpan duration)
    {
        const int count = 10;
        var isOver = false;
        int started = 0, total = 0;
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = count }, _ =>
        {
            if (Interlocked.Increment(ref started) == count)
            {
                Volatile.Write(ref isOver, true);
            }
            while (!Volatile.Read(ref isOver))
            {
                Interlocked.Increment(ref total);
            }
        });
        return total;
    }

    /// <summary>Another thread is ready to tell it. Returns how often it has looked until that one has got its turn.</summary>
    public static int UntilItIsTheTurnOfAnotherThread()
    {
        var isOver = false;
        var other = Task.Run(() => Volatile.Write(ref isOver, true));
        var rounds = 0;
        while (!Volatile.Read(ref isOver))
        {
            rounds++;
        }
        other.Wait();
        return rounds;
    }

    // -----------------------------------------------------------------
    // Something would happen earlier if they did not put it off again and again
    // -----------------------------------------------------------------

    /// <summary>A timer tells when nobody has done anything for some time.</summary>
    public static int UntilASleepIsOverNextToAnIdleTimer(TimeSpan duration)
    {
        var ticks = 0;
        using var idle = new Timer(_ => Interlocked.Increment(ref ticks));
        return StressWithoutAPause(duration,
            time => idle.Change(time, Timeout.InfiniteTimeSpan), () => Volatile.Read(ref ticks) > 0);
    }

    /// <summary>The same with another kind of timer.</summary>
    public static int UntilASleepIsOverNextToATimerThatIsRestarted(TimeSpan duration)
    {
        var ticks = 0;
        using var idle = new System.Timers.Timer { AutoReset = false };
        idle.Elapsed += (_, _) => Interlocked.Increment(ref ticks);
        return StressWithoutAPause(duration, time =>
        {
            lock (idle)
            {
                idle.Stop();
                idle.Interval = time.TotalMilliseconds;
                idle.Start();
            }
        }, () => Volatile.Read(ref ticks) > 0);
    }

    /// <summary>Whatever they have done is stored as soon as they do not do anything for some time.</summary>
    public static int UntilASleepIsOverNextToADebouncedTask(TimeSpan duration)
    {
        var gate = new object();
        var isStored = false;
        var latest = new CancellationTokenSource();

        async Task StoreAfter(TimeSpan time, CancellationToken cancellationToken)
        {
            await Task.Delay(time, cancellationToken);
            Volatile.Write(ref isStored, true);
        }

        return StressWithoutAPause(duration, time =>
        {
            lock (gate)
            {
                latest.Cancel();
                latest = new CancellationTokenSource();
                _ = StoreAfter(time, latest.Token);
            }
        }, () => Volatile.Read(ref isStored));
    }

    /// <summary>A token is canceled as soon as they do not do anything for some time.</summary>
    public static int UntilASleepIsOverNextToAWatchdog(TimeSpan duration)
    {
        using var watchdog = new CancellationTokenSource();
        return StressWithoutAPause(duration, watchdog.CancelAfter, () => watchdog.IsCancellationRequested);
    }

    /// <summary>Whatever each of them does must not take long.</summary>
    public static int UntilASleepIsOverNextToTimeouts(TimeSpan duration)
    {
        using var timeout = new ThreadLocal<CancellationTokenSource>(() => new CancellationTokenSource());
        return StressWithoutAPause(duration, time =>
        {
            timeout.Value!.Dispose();
            timeout.Value = new CancellationTokenSource(time);
        }, () => timeout.Value!.IsCancellationRequested);
    }

    /// <param name="duration">How long they work.</param>
    /// <param name="putOff">
    /// Lets something happen after the given time, but not anymore what would have happened because of the previous call.
    /// </param>
    /// <param name="hasHappened">In reality, they are a lot faster.</param>
    private static int StressWithoutAPause(TimeSpan duration, Action<TimeSpan> putOff, Func<bool> hasHappened)
    {
        var isOver = false;
        var step = 0;
        return Stress(() =>
        {
            putOff(duration / 5);
            for (var i = 0; i < 200; i++)
            {
                Volatile.Write(ref step, i);
            }
            Expect(!hasHappened(), "They were too slow.");
            return Volatile.Read(ref isOver);
        }, () =>
        {
            Thread.Sleep(duration);
            Volatile.Write(ref isOver, true);
        });
    }

    /// <summary>The one who waits would give up some time later, and says so.</summary>
    public static int UntilASleepIsOverUnlessAStopwatchIsFaster(TimeSpan duration)
    {
        var isOver = false;
        return Stress(() => Volatile.Read(ref isOver), () =>
        {
            var sleeper = Task.Run(() =>
            {
                Thread.Sleep(duration);
                Volatile.Write(ref isOver, true);
            });
            var stopwatch = Stopwatch.StartNew();
            while (!Volatile.Read(ref isOver))
            {
                if (stopwatch.Elapsed > 10 * duration)
                {
                    throw new TimeoutException("Gave up.");
                }
            }
            sleeper.Wait();
        });
    }

    public static int UntilTheirOwnStopwatchSaysSo(TimeSpan duration)
    {
        var stopwatch = Stopwatch.StartNew();
        return Stress(() => stopwatch.Elapsed >= duration, () => { });
    }

    /// <summary>Only the first execution of the process has to run the static constructor.</summary>
    private static class Setup<T>
    {
        private static int _steps;

        static Setup()
        {
            for (var i = 0; i < 200; i++)
            {
                Interlocked.Increment(ref _steps);
            }
        }

        public static int Steps => _steps;
    }

    /// <summary>One of the others needs the setup while the thread sleeps.</summary>
    public static int UntilASleepIsOverAfterASetup(TimeSpan duration)
    {
        var isOver = false;
        var rounds = 0;
        return Stress(
            () =>
            {
                Expect(Interlocked.Increment(ref rounds) != 1_000 || Setup<int>.Steps == 200, "The setup is not complete.");
                return Volatile.Read(ref isOver);
            },
            () =>
            {
                Thread.Sleep(duration);
                Volatile.Write(ref isOver, true);
            });
    }

    /// <summary>The same if the thread that needs it hardly does anything else during a short sleep.</summary>
    public static int UntilASleepIsOverAfterTheSetupOfTheLastThread(TimeSpan duration)
    {
        const int Sleeps = 20;
        var sleeps = 0;
        var started = 0;
        var isLast = new ThreadLocal<bool>();
        return Stress(
            () =>
            {
                var current = Volatile.Read(ref sleeps);
                Expect(!isLast.Value || current != Sleeps / 2 || Setup<string>.Steps == 200, "The setup is not complete.");
                return current == Sleeps;
            },
            () =>
            {
                for (var i = 0; i < Sleeps; i++)
                {
                    Thread.Sleep(duration / Sleeps);
                    Interlocked.Increment(ref sleeps);
                }
            },
            () => isLast.Value = Interlocked.Increment(ref started) == 3);
    }

    private static int Stress(Func<bool> isOver, Action wait, Action? prepare = null)
    {
        var total = 0;
        var counts = new int[3];
        var workers = Enumerable.Range(0, counts.Length).Select(i => Task.Run(() =>
        {
            prepare?.Invoke();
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

    /// <summary>The other thread has waited for the lock for a long time, but it may still not be the next one that gets it.</summary>
    public static void ExpectsTheOtherOneToGetTheLock()
    {
        var gate = new object();
        int step = 0, count = 0;
        Thread other;
        lock (gate)
        {
            other = new Thread(() =>
            {
                lock (gate)
                {
                    count++;
                }
            });
            other.Start();
            for (var i = 0; i < 1_000; i++)
            {
                Interlocked.Increment(ref step);
            }
        }
        lock (gate)
        {
            Expect(count == 1, "It was too slow.");
        }
        other.Join();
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

    /// <summary>The loop does not have to run until then, so nobody is in a hurry.</summary>
    public static void LongWorkIsFasterThanAWaitingLoop() =>
        WaitInALoop(Task.WhenAll(StartLongWork()), 1_000, () => { });

    /// <summary>It gives up before the end of the sleep.</summary>
    public static void LongWorkIsFasterThanAWaitingLoopNextToASleep()
    {
        _ = Task.Run(() => Thread.Sleep(20_000));
        WaitInALoop(Task.WhenAll(StartLongWork()), 10_000, () => { });
    }

    public static void LongWorkIsFasterThanASleepingLoopNextToASleep()
    {
        _ = Task.Run(() => Thread.Sleep(20_000));
        WaitInALoop(Task.WhenAll(StartLongWork()), 10_000, () => Thread.Sleep(10));
    }

    private static void WaitInALoop(Task work, int timeout, Action pause)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!work.IsCompleted)
        {
            if (stopwatch.ElapsedMilliseconds > timeout)
            {
                throw new TimeoutException("Gave up.");
            }
            pause();
        }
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

    // -----------------------------------------------------------------
    // The same if a timeout comes before the end of a sleep. The thread that waits can always run at first, and
    // some do so again in between.
    // -----------------------------------------------------------------

    public static void WaitsForATask() => WaitNextToASleep(work => Task.WhenAll(work).Wait(5_000));

    public static void WaitsForTasks() => WaitNextToASleep(work => Task.WaitAll(work, 5_000));

    public static void WaitsForAThread() => WaitNextToASleep(work =>
    {
        var thread = new Thread(() => Task.WaitAll(work));
        thread.Start();
        return thread.Join(5_000);
    });

    public static void WaitsForAHandle() => WaitNextToASleep(work =>
    {
        var isDone = new AutoResetEvent(false);
        Then(work, () => isDone.Set());
        return isDone.WaitOne(5_000);
    });

    public static void WaitsForAnEvent() => WaitNextToASleep(work =>
    {
        var isDone = new ManualResetEventSlim();
        Then(work, isDone.Set);
        return isDone.Wait(5_000);
    });

    public static void WaitsForASemaphore() => WaitNextToASleep(work =>
    {
        var done = new SemaphoreSlim(0);
        Then(work, () => done.Release());
        return done.Wait(5_000);
    });

    public static void WaitsForACountdown() => WaitNextToASleep(work =>
    {
        var countdown = new CountdownEvent(1);
        Then(work, () => countdown.Signal());
        return countdown.Wait(5_000);
    });

    public static void WaitsForABarrier() => WaitNextToASleep(work =>
    {
        var barrier = new Barrier(2);
        Then(work, barrier.SignalAndWait);
        return barrier.SignalAndWait(5_000);
    });

    public static void WaitsForAnItem() => WaitNextToASleep(work =>
    {
        var items = new BlockingCollection<int>();
        Then(work, () => items.Add(1));
        return items.TryTake(out _, 5_000);
    });

    public static void WaitsForRoom() => WaitNextToASleep(work =>
    {
        var items = new BlockingCollection<int>(1) { 1 };
        Then(work, () => items.Take());
        return items.TryAdd(2, 5_000);
    });

    public static void WaitsForACondition() =>
        WaitNextToASleep(work => SpinWait.SpinUntil(() => work.All(task => task.IsCompleted), 5_000));

    public static void WaitsForAPulse() => WaitNextToASleep(work =>
    {
        var gate = new object();
        var isDone = false;
        Then(work, () =>
        {
            lock (gate)
            {
                isDone = true;
                Monitor.Pulse(gate);
            }
        });
        lock (gate)
        {
            return isDone || Monitor.Wait(gate, 5_000);
        }
    });

    public static void WaitsForALock() => WaitNextToASleep(work =>
    {
        var gate = new object();
        var hasEntered = new ManualResetEventSlim();
        new Thread(() =>
        {
            lock (gate)
            {
                hasEntered.Set();
                Task.WaitAll(work);
            }
        }).Start();
        hasEntered.Wait();
        return Monitor.TryEnter(gate, 5_000);
    });

    public static void WaitsForAReader() => WaitNextToASleep(work =>
    {
        var gate = new ReaderWriterLockSlim();
        var hasEntered = new ManualResetEventSlim();
        new Thread(() =>
        {
            gate.EnterReadLock();
            hasEntered.Set();
            Task.WaitAll(work);
            gate.ExitReadLock();
        }).Start();
        hasEntered.Wait();
        return gate.TryEnterWriteLock(5_000);
    });

    /// <summary>What counts is how long the others have worked since everybody had to wait.</summary>
    public static void WaitsForWorkWithAPause()
    {
        _ = Task.Run(() => Thread.Sleep(10_000));
        var work = Task.Run(() =>
        {
            Task.WaitAll(StartLongWork(rounds: 400));
            Thread.Sleep(1);
            Task.WaitAll(StartLongWork());
        });
        Expect(work.Wait(5_000), "Gave up.");
    }

    /// <summary>Another thread never stops working. So nobody has to wait, but the pause has to end nevertheless.</summary>
    public static void WaitsForWorkAfterAPauseNextToALoop()
    {
        _ = Task.Run(() => Thread.Sleep(10_000));
        WaitNextToALoop(() =>
        {
            Thread.Sleep(1);
            Task.WaitAll(StartLongWork());
        });
    }

    /// <summary>The first pause ends so late that the timeout has waited for a long time, too, but that was not in vain.</summary>
    public static void WaitsForWorkAfterALatePauseNextToALoop() => WaitNextToALoop(() =>
    {
        Task.WaitAll(StartLongWork(rounds: 1_500));
        Thread.Sleep(1);
        _ = Task.Run(() => Thread.Sleep(10_000));
        Task.WaitAll(StartLongWork(rounds: 2_500));
    });

    private static void WaitNextToALoop(Action act)
    {
        var isOver = false;
        var rounds = 0;
        var other = Task.Run(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                Interlocked.Increment(ref rounds);
            }
        });
        Expect(Task.Run(act).Wait(5_000), "Gave up.");
        Volatile.Write(ref isOver, true);
        other.Wait();
    }

    private static void WaitNextToASleep(Func<Task[], bool> wait)
    {
        _ = Task.Run(() => Thread.Sleep(10_000));
        Expect(wait(StartLongWork()), "Gave up.");
    }

    private static void Then(Task[] work, Action action) => new Thread(() =>
    {
        Task.WaitAll(work);
        action();
    }).Start();

    // -----------------------------------------------------------------
    // How long others can work before a thread that sleeps wakes up
    // -----------------------------------------------------------------

    /// <summary>It does not matter how long they have worked before.</summary>
    public static void LongWorkIsFasterThanALateSleep()
    {
        Task.WaitAll(StartLongWork(rounds: 5_000));
        LongWorkIsFasterThanASleep();
    }

    /// <summary>They can work as long again after everybody has had to wait.</summary>
    public static void LongWorkWithPausesIsFasterThanASleep()
    {
        var isOver = false;
        var sleeper = Task.Run(() =>
        {
            Thread.Sleep(10_000);
            Volatile.Write(ref isOver, true);
        });
        for (var i = 0; i < 6; i++)
        {
            Task.WaitAll(StartLongWork());
            Thread.Sleep(1);
        }
        Expect(!Volatile.Read(ref isOver), "It was not fast enough.");
        sleeper.Wait();
    }

    /// <summary>A loop that waits lets the time pass that the first sleep takes. This one counts as a pause as well.</summary>
    public static void LongWorkBetweenTheEndsOfSleepsIsFastEnough()
    {
        var isLate = false;
        var sleeper = Task.Run(() =>
        {
            Thread.Sleep(10_000);
            Volatile.Write(ref isLate, true);
        });
        var work = Task.Run(() =>
        {
            UntilASleepIsOver(TimeSpan.FromSeconds(5));
            Task.WaitAll(StartLongWork());
            Expect(!Volatile.Read(ref isLate), "It was not fast enough.");
        });
        WaitInALoop(work, 60_000, () => { });
        sleeper.Wait();
    }

    /// <summary>The loop needs so many steps that time passes whenever somebody looks at a clock, but that ends with the pause.</summary>
    public static void WorkWithMeasurementsIsFasterThanATimeoutAfterAPause()
    {
        var end = DateTime.UtcNow.AddSeconds(1);
        Func<bool> isOver = () => DateTime.UtcNow > end;
        while (!isOver())
        {
        }
        Thread.Sleep(1);
        Expect(Task.WaitAll(StartLongWork(() => Stopwatch.GetTimestamp(), rounds: 200), 5_000), "Gave up.");
    }

    public static void LongWorkIsFasterThanASleep()
    {
        var work = StartLongWork();
        Thread.Sleep(10_000);
        Expect(work.All(task => task.IsCompleted), "It was not fast enough.");
    }

    /// <summary>Every round has at least two steps.</summary>
    private static Task[] StartLongWork(Action? check = null, int rounds = 1_000)
    {
        var number = 0;
        return Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < rounds; i++)
            {
                check?.Invoke();
                Interlocked.Increment(ref number);
            }
        })).ToArray();
    }
}
