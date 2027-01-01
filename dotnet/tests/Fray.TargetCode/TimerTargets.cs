using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that uses <see cref="Timer"/> in all possible ways.</summary>
public static class TimerTargets
{
    private const int Never = Timeout.Infinite;
    private static readonly TimeSpan Forever = Timeout.InfiniteTimeSpan;
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(1);

    // -----------------------------------------------------------------
    // Ticks
    // -----------------------------------------------------------------

    public static void EveryWayToStartATimer()
    {
        foreach (var start in new Func<TimerCallback, object, IDisposable>[]
        {
            (callback, state) => new Timer(callback, state, 1, Never),
            (callback, state) => new Timer(callback, state, 0, 0),
            (callback, state) => new Timer(callback, state, 1L, Never),
            (callback, state) => new Timer(callback, state, 1u, uint.MaxValue),
            (callback, state) => new Timer(callback, state, Soon, Forever),
            (callback, state) => new Timer(callback, state, Soon / 2, Soon / 2),
            (callback, state) => TimeProvider.System.CreateTimer(callback, state, Soon, Forever),
            (callback, state) => new Tomorrow().CreateTimer(callback, state, Soon, Forever),
            (callback, state) => new SlowTime().CreateTimer(callback, state, Soon, Forever),
        })
        {
            TicksOnce(callback => start(callback, "state"), "state");
        }
        foreach (var change in new Func<Timer, bool>[]
        {
            timer => timer.Change(1, Never), timer => timer.Change(1L, Never), timer => timer.Change(1u, uint.MaxValue),
            timer => timer.Change(Soon, Forever), timer => ((ITimer)timer).Change(Soon, Forever),
        })
        {
            TicksOnce(callback =>
            {
                var timer = new Timer(callback, "state", Never, 1);
                Expect(change(timer), "It cannot be changed.");
                return timer;
            }, "state");
        }

        object? itself = null;
        TicksOnce(callback =>
        {
            var timer = new Timer(callback);
            itself = timer;
            timer.Change(0, Never);
            return timer;
        }, null, state => state == itself);
        TicksOnce(callback =>
        {
            var timer = TimeProvider.System.CreateTimer(callback, "state", Forever, Forever);
            Expect(timer.Change(Soon, Forever), "The timer of the system cannot be changed.");
            return timer;
        }, "state");
    }

    private static void TicksOnce(Func<TimerCallback, IDisposable> start, object? expected,
        Func<object?, bool>? isExpected = null)
    {
        var ticks = 0;
        object? seen = null;
        using var ticked = new ManualResetEventSlim();
        using var timer = start(state =>
        {
            seen = state;
            Interlocked.Increment(ref ticks);
            ticked.Set();
        });
        ticked.Wait();
        Thread.Sleep(5);
        Expect(ticks == 1, $"It has ticked {ticks} times.");
        Expect(isExpected?.Invoke(seen) ?? Equals(seen, expected), $"The state is {seen}.");
    }

    public static void TicksAgainAndAgain()
    {
        foreach (var start in new Func<TimerCallback, IDisposable>[]
        {
            callback => new Timer(callback, null, 0, 1), callback => new Timer(callback, null, 5L, 1),
            callback => new Timer(callback, null, 0u, 2), callback => new Timer(callback, null, Soon, Soon * 1.5),
            callback => TimeProvider.System.CreateTimer(callback, null, Soon, Soon),
            callback =>
            {
                Timer timer = null!;
                timer = new Timer(state =>
                {
                    callback(state);
                    timer.Change(1, Never);
                });
                timer.Change(1, Never);
                return timer;
            },
        })
        {
            var ticks = 0;
            using var signal = new ManualResetEventSlim();
            using var timer = start(_ =>
            {
                if (Interlocked.Increment(ref ticks) == 5)
                {
                    signal.Set();
                }
            });
            signal.Wait();
        }
    }

    public static void DoesNotTick()
    {
        var ticks = 0;
        void Count(object? state) => Interlocked.Increment(ref ticks);
        using var one = new Timer(Count);
        using var two = new Timer(Count, null, Never, 1);
        using var three = new Timer(Count, null, uint.MaxValue, 1);
        using var four = new Timer(Count, null, 60_000, 1);
        four.Change(Never, 1);
        using var five = TimeProvider.System.CreateTimer(Count, null, Forever, Soon);
        using (new Timer(Count, null, 60_000, 1))
        {
        }
        Thread.Sleep(20);
        Expect(ticks == 0, $"There were {ticks} ticks.");
    }

    public static void StopsFromWithin()
    {
        foreach (var stop in new Action<Timer>[] { timer => timer.Change(Never, Never), timer => timer.Dispose() })
        {
            var ticks = 0;
            var gate = new object();
            using var stopped = new ManualResetEventSlim();
            Timer timer = null!;
            timer = new Timer(_ =>
            {
                // Another tick may already be on its way.
                lock (gate)
                {
                    if (++ticks == 3)
                    {
                        stop(timer);
                        stopped.Set();
                    }
                }
            });
            timer.Change(0, 1);
            stopped.Wait();
            // Whatever is on its way still ticks, but not forever.
            for (var last = 0; last != ticks; Thread.Sleep(20))
            {
                last = ticks;
            }
        }
    }

    public static void ACallbackKnowsWhereItsTimerComesFrom()
    {
        var local = new AsyncLocal<string>();
        string See(Func<TimerCallback, IDisposable> create, Action<IDisposable> start)
        {
            var result = "";
            using var ticked = new ManualResetEventSlim();
            local.Value = "created";
            using var timer = create(_ =>
            {
                result = $"{local.Value ?? "nothing"}, {SynchronizationContext.Current == null}, " +
                    $"{TaskScheduler.Current == TaskScheduler.Default}, {Task.CurrentId == null}";
                local.Value = "changed by the callback";
                ticked.Set();
            });
            local.Value = "started";
            start(timer);
            ticked.Wait();
            Expect(local.Value == "started", "The callback has changed it.");
            return result;
        }

        static void Start(IDisposable timer) => ((ITimer)timer).Change(Soon, Forever);
        Expect(See(callback => new Timer(callback), Start) == "created, True, True, True", "Not in a new timer.");
        Expect(See(callback => new Timer(callback, null, 0, Never), _ => { }) == "created, True, True, True",
            "Not in a timer that starts at once.");
        Expect(See(callback => TimeProvider.System.CreateTimer(callback, null, Forever, Forever), Start) ==
            "created, True, True, True", "Not in a timer of the system.");
        Expect(See(callback =>
        {
            using (ExecutionContext.SuppressFlow())
            {
                return new Timer(callback);
            }
        }, Start) == "nothing, True, True, True", "It should not know.");
    }

    public static void OthersWaitForTheTimer()
    {
        using var auto = new AutoResetEvent(false);
        using var slim = new SemaphoreSlim(0);
        var promise = new TaskCompletionSource();
        using var timer = new Timer(_ =>
        {
            auto.Set();
            slim.Release();
            promise.TrySetResult();
        }, null, 10, Never);
        Expect(auto.WaitOne(60_000) && slim.Wait(60_000) && promise.Task.Wait(60_000), "It has not ticked in time.");
        using var never = new Timer(_ => auto.Set(), null, 60_000, 60_000);
        Expect(!auto.WaitOne(1), "It has ticked too early.");
    }

    /// <summary>Whatever takes a clock starts its timers.</summary>
    public static void TheClockOfATimeoutCanBeAnother()
    {
        foreach (var clock in new TimeProvider[] { new Tomorrow(), new SlowTime() })
        {
            var never = new TaskCompletionSource().Task;
            Task.Delay(Soon, clock).Wait();
            Throws<TimeoutException>(() => never.WaitAsync(Soon, clock).GetAwaiter().GetResult());
            using var source = new CancellationTokenSource(Soon, clock);
            Throws<TaskCanceledException>(() => never.WaitAsync(source.Token).GetAwaiter().GetResult());
        }
    }

    public static void ActiveTimersAreCounted()
    {
        // Without Fray, other tests may have timers as well.
        var before = Timer.ActiveCount;
        var timers = Enumerable.Range(0, 100).Select(_ => new Timer(_ => { }, null, 60_000, 60_000)).ToList();
        Expect(Timer.ActiveCount >= timers.Count, $"There are only {Timer.ActiveCount} timers.");
        timers.ForEach(timer => timer.Dispose());
        Expect(Timer.ActiveCount < before + timers.Count, $"There are still {Timer.ActiveCount} timers.");
    }

    // -----------------------------------------------------------------
    // Arguments
    // -----------------------------------------------------------------

    public static void RejectsWhatDotNetRejects()
    {
        TimerCallback nothing = _ => { };
        var bad = TimeSpan.FromMilliseconds(-2);
        var tooLong = TimeSpan.FromDays(50);
        using var timer = new Timer(nothing);
        var disposed = new Timer(nothing);
        disposed.Dispose();
        foreach (var (call, parameter) in new (Action, string)[]
        {
            (() => _ = new Timer(null!, null, -2, 0), "dueTime"),
            (() => _ = new Timer(nothing, null, 0, -2), "period"),
            (() => _ = new Timer(nothing, null, -2L, 0), "dueTime"),
            (() => _ = new Timer(nothing, null, 0, 4294967295L), "period"),
            (() => _ = new Timer(nothing, null, bad, Forever), "dueTime"),
            (() => _ = new Timer(nothing, null, Forever, tooLong), "period"),
            (() => timer.Change(-2, 0), "dueTime"), (() => timer.Change(0, -2), "period"),
            (() => timer.Change(4294967295L, 0), "dueTime"), (() => timer.Change(0, -2L), "period"),
            (() => timer.Change(tooLong, Forever), "dueTime"), (() => timer.Change(Forever, bad), "period"),
            (() => ((ITimer)timer).Change(bad, Forever), "dueTime"), (() => disposed.Change(-2, 0), "dueTime"),
            (() => TimeProvider.System.CreateTimer(nothing, null, bad, Forever), "dueTime"),
        })
        {
            Expect(Throws<ArgumentOutOfRangeException>(call).ParamName == parameter, $"Not because of {parameter}.");
        }
        foreach (var (call, parameter) in new (Action, string)[]
        {
            (() => _ = new Timer(null!), "callback"), (() => _ = new Timer(null!, null, 0, 0), "callback"),
            (() => TimeProvider.System.CreateTimer(null!, null, bad, Forever), "callback"),
            (() => new SlowTime().CreateTimer(null!, null, bad, Forever), "callback"),
            (() => timer.Dispose(null!), "notifyObject"),
        })
        {
            Expect(Throws<ArgumentNullException>(call).ParamName == parameter, $"Not because of {parameter}.");
        }
        Expect(timer.Change(Never, Never), "It is disposed although this has failed.");
        using var longest = new Timer(nothing, null, 4294967294L, 4294967294L);
        Expect(longest.Change(4294967294u, 4294967294u), "The longest time is too long.");
    }

    // -----------------------------------------------------------------
    // The end
    // -----------------------------------------------------------------

    private static readonly Func<Timer, Task>[] WaysToEnd =
    {
        async timer => await timer.DisposeAsync(),
        async timer => await ((IAsyncDisposable)timer).DisposeAsync().ConfigureAwait(false),
        async timer =>
        {
            await using (timer)
            {
            }
        },
        async timer =>
        {
            await using (timer.ConfigureAwait(false))
            {
            }
        },
        timer =>
        {
            timer.DisposeAsync().AsTask().Wait();
            return Task.CompletedTask;
        },
        timer =>
        {
            timer.Dispose();
            return timer.DisposeAsync().AsTask();
        },
        timer =>
        {
            using var signal = new ManualResetEvent(false);
            Expect(timer.Dispose(signal), "It was already disposed.");
            signal.WaitOne();
            return Task.CompletedTask;
        },
        timer =>
        {
            using var signal = new EventWaitHandle(false, EventResetMode.AutoReset);
            Expect(timer.Dispose(signal) && signal.WaitOne(60_000), "The last callback has not ended.");
            return Task.CompletedTask;
        },
    };

    /// <summary>Whoever wants to clean up has to wait until no callback runs anymore.</summary>
    public static void NoCallbackAfterTheEnd()
    {
        foreach (var end in WaysToEnd)
        {
            using var used = new SemaphoreSlim(1);
            var hasEnded = false;
            var timer = new Timer(_ =>
            {
                used.Wait();
                used.Release();
                Expect(!hasEnded, "A callback is still running.");
            }, null, 0, 1);
            Thread.Sleep(2);
            end(timer).Wait();
            hasEnded = true;
            Thread.Sleep(5);
        }
    }

    /// <summary>What the methods return once the timer is disposed.</summary>
    public static void ATimerEndsOnce()
    {
        using var signal = new ManualResetEvent(false);
        TimerCallback nothing = _ => { };
        foreach (var end in new Action<Timer>[]
        {
            timer => timer.Dispose(), timer => ((IDisposable)timer).Dispose(),
            timer => Expect(timer.DisposeAsync().IsCompletedSuccessfully, "Nothing runs."),
            timer => Expect(timer.Dispose(new ManualResetEvent(false)), "It was not disposed before."),
        })
        {
            var timer = new Timer(nothing, null, 60_000, 1);
            end(timer);
            Expect(!timer.Change(0, 0) && !timer.Change(0L, 0) && !timer.Change(0u, 0) &&
                !timer.Change(Soon, Soon) && !((ITimer)timer).Change(Soon, Soon), "It can be changed.");
            timer.Dispose();
            Expect(!timer.Dispose(signal) && !signal.WaitOne(0), "It can be disposed again.");
        }

        var system = TimeProvider.System.CreateTimer(nothing, null, Soon, Soon);
        system.DisposeAsync().AsTask().Wait();
        Expect(!system.Change(Soon, Soon), "The timer of the system can be changed.");

        var handled = new Timer(nothing);
        Expect(handled.Dispose(signal) && signal.WaitOne(0), "Nothing runs, so the signal comes at once.");
        Throws<InvalidOperationException>(() => handled.DisposeAsync().AsTask().GetAwaiter().GetResult());
        var other = new Timer(nothing);
        signal.Dispose();
        Throws<ObjectDisposedException>(() => other.Dispose(signal));
        Expect(!other.Change(0, 0), "It is disposed nevertheless.");
    }

    public static void EverybodyCanWaitForTheLastCallback()
    {
        using var isRunning = new ManualResetEventSlim();
        using var mayEnd = new ManualResetEventSlim();
        using var tooLate = new ManualResetEvent(false);
        var timer = new Timer(_ =>
        {
            isRunning.Set();
            mayEnd.Wait();
        }, null, 0, Never);
        isRunning.Wait();
        var end = timer.DisposeAsync().AsTask();
        var again = timer.DisposeAsync().AsTask();
        Expect(!end.IsCompleted && !again.IsCompleted, "The callback is still running.");
        Expect(end.CreationOptions == TaskCreationOptions.RunContinuationsAsynchronously,
            "Whatever waits for it can run within the callback.");
        Expect(!timer.Dispose(tooLate), "It is already disposed.");
        mayEnd.Set();
        Task.WaitAll(end, again);
        Expect(!tooLate.WaitOne(0), "Nobody should signal this.");
    }

    public static void OnlyTheFirstCanChooseHowToWait()
    {
        using var isRunning = new ManualResetEventSlim();
        using var mayEnd = new ManualResetEventSlim();
        using var end = new ManualResetEvent(false);
        var timer = new Timer(_ =>
        {
            isRunning.Set();
            mayEnd.Wait();
        }, null, 0, Never);
        isRunning.Wait();
        Expect(timer.Dispose(end) && !end.WaitOne(0), "The callback is still running.");
        Throws<InvalidOperationException>(() => timer.DisposeAsync().AsTask().GetAwaiter().GetResult());
        mayEnd.Set();
        end.WaitOne();
    }

    /// <summary>Whether the code after the block runs where the code before it did.</summary>
    public static void TheEndOfABlockCanLeaveTheScheduler()
    {
        foreach (var stays in new[] { true, false })
        {
            using var isRunning = new ManualResetEventSlim();
            using var mayEnd = new ManualResetEventSlim();
            var timer = new Timer(_ =>
            {
                isRunning.Set();
                mayEnd.Wait();
            }, null, 0, Never);
            isRunning.Wait();
            var scheduler = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
            var end = Task.Factory.StartNew(async () =>
            {
                await using (timer.ConfigureAwait(stays))
                {
                }
                return TaskScheduler.Current == scheduler;
            }, CancellationToken.None, TaskCreationOptions.None, scheduler).Result;
            Expect(!end.IsCompleted, "The callback is still running.");
            mayEnd.Set();
            Expect(end.Result == stays, $"With {stays}, it is the other way round.");
        }
    }

    /// <summary>Like a library that Fray does not control.</summary>
    public static void AnybodyCanDisposeATimer()
    {
        var ticks = 0;
        using var ticked = new ManualResetEventSlim();
        var timer = new Timer(_ =>
        {
            Interlocked.Increment(ref ticks);
            ticked.Set();
        }, null, 0, 1);
        ticked.Wait();
        typeof(Timer).GetMethod(nameof(Timer.Dispose), Type.EmptyTypes)!.Invoke(timer, null);
        timer.DisposeAsync().AsTask().Wait();
        var last = ticks;
        Thread.Sleep(20);
        Expect(ticks == last && !timer.Change(0, 1), "It is still ticking.");
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    public static void CountsWithoutALock()
    {
        var counter = 0;
        using var ticked = new ManualResetEventSlim();
        using var timer = new Timer(_ =>
        {
            var tmp = counter;
            counter = tmp + 1;
            ticked.Set();
        }, null, 10, Never);
        Thread.Sleep(10);
        var tmp = counter;
        counter = tmp + 1;
        ticked.Wait();
        Expect(counter == 2, $"Lost update: counter is {counter}.");
    }

    /// <summary>The next tick does not wait for the end of the callback.</summary>
    public static void TicksOverlap()
    {
        var running = 0;
        var ticks = 0;
        using var done = new ManualResetEventSlim();
        using var timer = new Timer(_ =>
        {
            Expect(Interlocked.Increment(ref running) == 1, "Two callbacks run at the same time.");
            Interlocked.Decrement(ref running);
            if (Interlocked.Increment(ref ticks) == 3)
            {
                done.Set();
            }
        }, null, 0, 50);
        done.Wait();
    }

    /// <summary>With a longer period, this only happens to callbacks that wait for something.</summary>
    public static void SlowCallbacksOverlap()
    {
        var running = 0;
        using var done = new ManualResetEventSlim();
        using var timer = new Timer(_ =>
        {
            Expect(Interlocked.Increment(ref running) == 1, "Two callbacks run at the same time.");
            Thread.Sleep(3_000);
            Interlocked.Decrement(ref running);
            done.Set();
        }, null, 0, 1_000);
        done.Wait();
    }

    public static void RareTicksDoNotOverlap()
    {
        var running = 0;
        var ticks = 0;
        using var done = new ManualResetEventSlim();
        using var timer = new Timer(_ =>
        {
            Expect(Interlocked.Increment(ref running) == 1, "Two callbacks run at the same time.");
            Interlocked.Decrement(ref running);
            if (Interlocked.Increment(ref ticks) == 3)
            {
                done.Set();
            }
        }, null, 0, 1_000);
        done.Wait();
    }

    public static void TheOldTimeIsForgotten()
    {
        var ticks = 0;
        using var timer = new Timer(_ => Interlocked.Increment(ref ticks), null, 10_000, 10_000);
        timer.Change(30_000, Never);
        Thread.Sleep(20_000);
        Expect(ticks == 0, "It still ticks as before.");
        Thread.Sleep(20_000);
        Expect(ticks == 1, $"It has ticked {ticks} times.");
        timer.Change(10_000, 10_000);
        timer.Change(Never, 10_000);
        Thread.Sleep(20_000);
        Expect(ticks == 1, "It ticks although it is stopped.");
    }

    /// <summary>Some of them have much more time than others.</summary>
    public static void EveryTimerHasItsOwnTime()
    {
        using ManualResetEventSlim early = new(), later = new();
        using var first = new Timer(_ => early.Set(), null, 20, Never);
        using var second = new Timer(_ => later.Set(), null, 600, Never);
        using var third = new Timer(_ => throw new FormatException("It has ticked too early."), null, 60_000, Never);
        early.Wait();
        later.Wait();
    }

    /// <summary>With a due time of 0, the callback can run before the next statement.</summary>
    public static void AssumesThatChangeIsFaster()
    {
        using var timer = new Timer(_ => throw new FormatException("It has already ticked."), null, 0, Never);
        timer.Change(Never, Never);
        Thread.Sleep(1);
    }

    public static void AssumesThatDisposeIsFaster()
    {
        new Timer(_ => throw new FormatException("It has already ticked."), null, 0, Never).Dispose();
        Thread.Sleep(1);
    }

    public static void AssumesThatAnEmptyBlockIsFaster()
    {
        using (new Timer(_ => throw new FormatException("It has already ticked."), null, 0, Never))
        {
        }
        Thread.Sleep(1);
    }

    /// <summary>The callback has done everything, but its thread still has to leave it.</summary>
    public static void AssumesThatTheCallbackIsOver()
    {
        using var ticked = new ManualResetEventSlim();
        var timer = new Timer(_ => ticked.Set(), null, 0, Never);
        ticked.Wait();
        Expect(timer.DisposeAsync().AsTask().IsCompleted, "The callback has not ended yet.");
    }

    public static void AssumesThatDisposeWaits()
    {
        var signal = new SemaphoreSlim(0);
        using (new Timer(_ => signal.Release(), null, 10, 10))
        {
            Thread.Sleep(50);
        }
        signal.Dispose();
        Thread.Sleep(50);
    }

    /// <summary>A callback that is about to start does not notice that the timer was stopped.</summary>
    public static void AssumesThatChangeWaits()
    {
        var isStopped = false;
        using var timer = new Timer(_ => Expect(!isStopped, "It ticks although it is stopped."),
            null, 0, 10);
        Thread.Sleep(1);
        timer.Change(Never, Never);
        isStopped = true;
        Thread.Sleep(1);
    }

    public static void AssumesThatTimersArePunctual()
    {
        var order = "";
        using var done = new CountdownLatch(2);
        using var one = new Timer(_ => Add("1"), null, 10, Never);
        using var two = new Timer(_ => Add("2"), null, 20, Never);
        void Add(string number)
        {
            lock (done)
            {
                order += number;
            }
            done.Signal();
        }

        done.Wait();
        Expect(order == "12", $"The order is {order}.");
    }

    private sealed class CountdownLatch : IDisposable
    {
        private readonly ManualResetEventSlim _done = new();
        private int _count;

        public CountdownLatch(int count) => _count = count;

        public void Signal()
        {
            if (Interlocked.Decrement(ref _count) == 0)
            {
                _done.Set();
            }
        }

        public void Wait() => _done.Wait();

        public void Dispose() => _done.Dispose();
    }

    public static void FailsInACallback()
    {
        using var never = new ManualResetEventSlim();
        using var timer = new Timer(_ => throw new FormatException("Failed in a callback."), null, 1, Never);
        never.Wait();
    }

    /// <summary>The callback needs the lock of the thread that waits for its end.</summary>
    public static void EndsWithinTheLockOfTheCallback()
    {
        var gate = new object();
        using var end = new ManualResetEvent(false);
        var timer = new Timer(_ =>
        {
            lock (gate)
            {
            }
        }, null, 0, Never);
        lock (gate)
        {
            timer.Dispose(end);
            end.WaitOne();
        }
    }

    public static void WaitsNextToAHeartbeat()
    {
        var beats = 0;
        using var never = new ManualResetEventSlim();
        using var timer = new Timer(_ => Interlocked.Increment(ref beats), null, 0, 100);
        never.Wait();
    }

    /// <summary>Like a library that Fray does not control.</summary>
    public static void WaitsAfterTheLastBeat()
    {
        using var never = new ManualResetEventSlim();
        var timer = new Timer(_ => { }, null, 0, 100);
        typeof(Timer).GetMethod(nameof(Timer.Dispose), Type.EmptyTypes)!.Invoke(timer, null);
        never.Wait();
    }

    /// <summary>Whatever a callback starts does not help either.</summary>
    public static void WaitsNextToABusyHeartbeat()
    {
        var beats = 0;
        using var never = new ManualResetEventSlim();
        using var timer = new Timer(_ => Task.Run(() => Interlocked.Increment(ref beats)), null, 0, 100);
        never.Wait();
    }

    /// <summary>The callbacks queue up behind the lock.</summary>
    public static void WaitsWithinTheLockOfAHeartbeat()
    {
        var beats = 0;
        var gate = new object();
        using var never = new ManualResetEventSlim();
        using var timer = new Timer(_ =>
        {
            lock (gate)
            {
                beats++;
            }
        }, null, 0, 100);
        lock (gate)
        {
            never.Wait();
        }
    }

    public static void GivesUpNextToAHeartbeat()
    {
        var beats = 0;
        using var never = new ManualResetEventSlim();
        using var timer = new Timer(_ => Interlocked.Increment(ref beats), null, 0, 100);
        Expect(!never.Wait(TimeSpan.FromDays(1)), "Who has set it?");
        Expect(beats > 100, $"There were only {beats} beats.");
    }

    public static void EveryTickMatters()
    {
        const int count = 1_100;
        // The last callback can still be running at the end, so nobody disposes of it.
        var ticks = new SemaphoreSlim(0);
        using var timer = new Timer(_ => ticks.Release(), null, 0, 1);
        async Task WorkAsync()
        {
            for (var i = 0; i < count; i++)
            {
                await ticks.WaitAsync();
            }
        }

        WorkAsync().Wait();
        for (var i = 0; i < count; i++)
        {
            ticks.Wait();
        }
    }

    /// <summary>The method does not belong to the timer, although it always goes on within a callback.</summary>
    public static void AMethodWaitsForEveryTick()
    {
        var tick = new TaskCompletionSource();
        async Task Count()
        {
            for (var i = 0; i < 1_100; i++)
            {
                await tick.Task;
                tick = new TaskCompletionSource();
            }
        }
        var end = Count();
        using var timer = new Timer(_ => tick.TrySetResult(), null, 0, 100);
        end.Wait();
    }

    /// <summary>The main thread runs the rest of a callback, but it still has work of its own.</summary>
    public static void HelpsTheTimer()
    {
        var source = new TaskCompletionSource();
        async Task Callback() => await source.Task;
        using var isWaiting = new ManualResetEventSlim();
        using var once = new Timer(_ =>
        {
            _ = Callback();
            isWaiting.Set();
        }, null, 0, Never);
        isWaiting.Wait();
        source.SetResult();
        EveryTickMatters();
    }

    // -----------------------------------------------------------------
    // Timers from elsewhere
    // -----------------------------------------------------------------

    public static Timer CreateFor(ManualResetEventSlim ticked) => new(_ => ticked.Set(), null, 0, 1);

    public static void StartAndWait(Timer timer, ManualResetEventSlim ticked)
    {
        ticked.Reset();
        Expect(timer.Change(1, 1), "It is disposed.");
        ticked.Wait();
        timer.DisposeAsync().AsTask().Wait();
    }

    public static void StartOnce(Timer timer) => timer.Change(0, Never);
}
