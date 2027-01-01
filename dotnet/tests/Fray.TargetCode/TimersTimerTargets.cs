using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Timers;
using static Fray.TargetCode.Check;
using Timer = System.Timers.Timer;

namespace Fray.TargetCode;

/// <summary>Plain code that uses <see cref="Timer"/>, whose ticks are events, in all possible ways.</summary>
public static class TimersTimerTargets
{
    // -----------------------------------------------------------------
    // Ticks
    // -----------------------------------------------------------------

    public static void EveryWayToStartATimer()
    {
        foreach (var create in new Func<Timer>[]
        {
            () => new Timer(1), () => new Timer(0.5), () => new Timer(TimeSpan.FromMilliseconds(1)),
            () => new Timer { Interval = 1 },
        })
        {
            TicksOnce(create(), timer => timer.Start());
        }
        foreach (var start in new Action<Timer>[]
        {
            timer => timer.Enabled = true,
            timer =>
            {
                timer.BeginInit();
                timer.Enabled = true;
                Expect(!timer.Enabled, "It has started too early.");
                timer.EndInit();
            },
            timer =>
            {
                timer.Interval = 60_000;
                timer.Start();
                timer.Start();
                timer.Interval = 1;
            },
            timer =>
            {
                timer.Start();
                timer.Stop();
                timer.Start();
            },
        })
        {
            TicksOnce(new Timer(1), start);
        }
        TicksOnce(new Heartbeat(), timer => ((Heartbeat)timer).Begin());
    }

    private static void TicksOnce(Timer timer, Action<Timer> start)
    {
        var ticks = 0;
        using var ticked = new ManualResetEventSlim();
        timer.AutoReset = false;
        timer.Elapsed += (sender, e) =>
        {
            Interlocked.Increment(ref ticks);
            Expect(!timer.Enabled, "It should know that this is the last tick.");
            Expect(sender == timer && e.SignalTime > DateTime.Today.AddDays(-1), "The arguments are wrong.");
            Expect(Thread.CurrentThread.IsThreadPoolThread, "It is not a thread of the pool.");
            ticked.Set();
        };
        var before = ticks;
        start(timer);
        ticked.Wait();
        while (timer.Enabled)
        {
        }
        Thread.Sleep(5);
        // In between, it can have been started more than once.
        Expect(Volatile.Read(ref ticks) - before is 1 or 2, $"It has ticked {ticks} times.");
        timer.Dispose();
    }

    /// <summary>Within a derived class, the compiler treats the methods of the base class differently.</summary>
    private sealed class Heartbeat : Timer
    {
        public Heartbeat() : base(1)
        {
            AutoReset = false;
        }

        public void Begin()
        {
            Start();
            Stop();
            base.Enabled = true;
        }

        protected override void Dispose(bool disposing)
        {
            Stop();
            base.Dispose(disposing);
        }
    }

    public static void TicksAgainAndAgain()
    {
        foreach (var end in new Action<Timer>[]
        {
            timer => timer.Stop(), timer => timer.Enabled = false, timer => timer.Close(), timer => timer.Dispose(),
            timer => ((IDisposable)timer).Dispose(), timer => ((Component)timer).Dispose(), timer => timer.BeginInit(),
            timer => timer.AutoReset = false,
            timer =>
            {
                using (timer)
                {
                }
            },
            timer =>
            {
                using var container = new Container();
                container.Add(timer);
            },
        })
        {
            var ticks = 0;
            using var signal = new ManualResetEventSlim();
            // It takes a whole millisecond.
            var timer = new Timer { Interval = 0.5 };
            timer.Elapsed += (_, _) =>
            {
                if (Interlocked.Increment(ref ticks) == 3)
                {
                    signal.Set();
                }
            };
            timer.Start();
            signal.Wait();
            Expect(timer.Enabled, "It should go on.");
            end(timer);
            while (timer.Enabled)
            {
                Thread.Sleep(1);
            }
            // Some callbacks can still be on their way.
            int before;
            do
            {
                before = Volatile.Read(ref ticks);
                Thread.Sleep(20);
            }
            while (before != Volatile.Read(ref ticks));
        }
    }

    public static void DoesNotTick()
    {
        var ticks = 0;
        Timer Create(double interval)
        {
            var timer = new Timer(interval);
            timer.Elapsed += (_, _) => Interlocked.Increment(ref ticks);
            return timer;
        }

        using var one = Create(1);
        one.Interval = 2;
        one.AutoReset = false;
        using var two = Create(1);
        two.BeginInit();
        two.Start();
        using var three = Create(60_000);
        three.Start();
        three.Interval = 70_000;
        using var four = Create(60_000);
        four.Start();
        four.Stop();
        four.Interval = 1;
        using (var five = Create(60_000))
        {
            five.Start();
        }
        using var six = Create(1);
        six.EndInit();
        Thread.Sleep(20);
        Expect(ticks == 0, $"It has ticked {ticks} times.");
        Expect(three.Enabled && !one.Enabled && !two.Enabled && !four.Enabled && !six.Enabled, "Something else has started.");
    }

    /// <summary>Unlike a <see cref="System.Threading.Timer"/>, it does not matter where it was created.</summary>
    public static void AHandlerKnowsWhoHasStartedTheTimer()
    {
        var local = new AsyncLocal<string> { Value = "created" };
        using var timer = new Timer(1) { AutoReset = false };
        using var ticked = new AutoResetEvent(false);
        var seen = "";
        local.Value = "added";
        timer.Elapsed += (_, _) =>
        {
            seen = local.Value;
            local.Value = "changed by the handler";
            ticked.Set();
        };
        local.Value = "started";
        timer.Start();
        local.Value = "later";
        ticked.WaitOne();
        Expect(seen == "started", $"It has seen {seen}.");
        // It is still the same one, although it has ticked for the last time.
        timer.Start();
        ticked.WaitOne();
        Expect(seen == "started", $"After the second start, it has seen {seen}.");
        timer.Start();
        timer.Stop();
        local.Value = "started anew";
        timer.Start();
        do
        {
            ticked.WaitOne();
        }
        while (seen != "started anew");
        Expect(local.Value == "started anew", "The handler has changed it.");
    }

    public static void SettingsMatterAtOnce()
    {
        var ticks = 0;
        using var ticked = new AutoResetEvent(false);
        using var timer = new Timer(60_000);
        ElapsedEventHandler count = (_, _) =>
        {
            Interlocked.Increment(ref ticks);
            ticked.Set();
        };
        timer.Elapsed += count;
        timer.Start();
        Expect(timer is { AutoReset: true, Interval: 60_000 }, "The settings are wrong.");
        timer.AutoReset = false;
        timer.AutoReset = false;
        timer.Interval = 1;
        ticked.WaitOne();
        while (timer.Enabled)
        {
            Thread.Sleep(1);
        }
        Expect(ticks == 1, "It was the last tick.");

        // Before .NET 11, it ticks again, even though it is not enabled.
        timer.Interval = 2;
        if (Environment.Version.Major < 11)
        {
            ticked.WaitOne();
        }
        Expect(!ticked.WaitOne(20) && !timer.Enabled, "It has started.");
        timer.Interval = 60_000;
        timer.Start();
        timer.Elapsed -= count;
        timer.Interval = 1;
        while (timer.Enabled)
        {
            Thread.Sleep(1);
        }
        Expect(!ticked.WaitOne(5), "The handler has not been removed.");
    }

    /// <summary>For a user interface, whose thread runs the handlers.</summary>
    private sealed class Loop : ISynchronizeInvoke
    {
        private readonly Queue<Action> _calls = new();

        public bool InvokeRequired => true;

        public IAsyncResult BeginInvoke(Delegate method, object?[]? args)
        {
            lock (_calls)
            {
                _calls.Enqueue(() => method.DynamicInvoke(args));
                Monitor.PulseAll(_calls);
            }
            return Task.CompletedTask;
        }

        public void RunNext()
        {
            Action call;
            lock (_calls)
            {
                while (_calls.Count == 0)
                {
                    Monitor.Wait(_calls);
                }
                call = _calls.Dequeue();
            }
            call();
        }

        public object EndInvoke(IAsyncResult result) => throw new NotSupportedException();

        public object Invoke(Delegate method, object?[]? args) => throw new NotSupportedException();
    }

    public static void HandlersCanRunElsewhere()
    {
        var loop = new Loop();
        var here = Environment.CurrentManagedThreadId;
        var ticks = 0;
        using var timer = new Timer(1) { SynchronizingObject = loop };
        timer.Elapsed += (_, _) => ticks += Environment.CurrentManagedThreadId == here ? 1 : 1000;
        timer.Start();
        loop.RunNext();
        loop.RunNext();
        Expect(ticks == 2, $"The handlers run somewhere else: {ticks}.");
    }

    /// <summary>.NET does not care about exceptions here.</summary>
    public static void AFailingHandlerDoesNotStopTheTimer()
    {
        var ticks = 0;
        using var signal = new ManualResetEventSlim();
        using var timer = new Timer(1);
        timer.Elapsed += (_, _) =>
        {
            if (Interlocked.Increment(ref ticks) == 3)
            {
                signal.Set();
            }
            throw new TimeoutException();
        };
        timer.Elapsed += (_, _) => Interlocked.Add(ref ticks, 1000);
        timer.Start();
        signal.Wait();
        timer.Stop();
        Expect(ticks < 1000, "The second handler has run, too.");
    }

    // -----------------------------------------------------------------
    // Time. Only Fray can tell exactly how much of it passes.
    // -----------------------------------------------------------------

    public static void TicksInTime()
    {
        var ticks = 0;
        using var timer = new Timer(10_000);
        timer.Elapsed += (_, _) => ticks++;
        timer.Start();
        Thread.Sleep(35_000);
        Expect(ticks == 3, $"It has ticked {ticks} times.");
        timer.Interval = 20_000;
        Thread.Sleep(15_000);
        Expect(ticks == 3, "The new interval starts when it is set.");
        // None of this changes anything.
        timer.Start();
        timer.Enabled = true;
        timer.AutoReset = true;
        Thread.Sleep(30_000);
        Expect(ticks == 5, $"With the new interval, it has ticked {ticks} times.");
        timer.AutoReset = false;
        Thread.Sleep(1_000_000);
        Expect(ticks == 6 && !timer.Enabled, $"In the end, it has ticked {ticks} times.");
        timer.Start();
        Thread.Sleep(1_000);
        timer.Stop();
        Thread.Sleep(100_000);
        Expect(ticks == 6, "It was stopped in time.");

        // The handler is late, but it gets to know when the timer has ticked.
        var loop = new Loop();
        var times = new List<DateTime>();
        using var other = new Timer(10_000) { SynchronizingObject = loop };
        other.Elapsed += (_, e) => times.Add(e.SignalTime);
        other.Start();
        Thread.Sleep(25_000);
        loop.RunNext();
        loop.RunNext();
        Expect((times[1] - times[0]).TotalSeconds is >= 10 and < 11 && (DateTime.Now - times[1]).TotalSeconds is >= 5 and < 6,
            $"It has ticked at {times[0]:O} and {times[1]:O}.");
    }

    public static Timer CreateFor(ManualResetEventSlim ticked)
    {
        var timer = new Timer(1);
        timer.Elapsed += (_, _) => ticked.Set();
        timer.Start();
        return timer;
    }

    public static void StartedLongAgo(Timer timer)
    {
        Expect(timer.Enabled, "It has not started.");
        // From now on, it ticks in this test.
        using var ticked = new AutoResetEvent(false);
        timer.Elapsed += (_, _) => ticked.Set();
        ticked.WaitOne();
        timer.Interval = 10_000;
        while (ticked.WaitOne(5_000))
        {
        }
        Expect(ticked.WaitOne(6_000), "It does not tick anymore.");
        timer.Dispose();
        Expect(!ticked.WaitOne(60_000), "It still ticks.");
    }

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    public static void RejectsWhatDotNetRejects()
    {
        const double tooLong = int.MaxValue + 1.0;
        foreach (var bad in new[] { 0, -1, double.NegativeInfinity })
        {
            Throws<ArgumentException>(() => _ = new Timer(bad));
            Throws<ArgumentException>(() => new Timer().Interval = bad);
        }
        Throws<ArgumentException>(() => _ = new Timer(tooLong));

        using var timer = new Timer { Interval = tooLong, AutoReset = false };
        using var longest = new Timer(int.MaxValue);
        longest.Start();
        Expect(longest.Interval == int.MaxValue && timer.Interval == tooLong, "The intervals are wrong.");
        if (Environment.Version.Major < 9 &&
            RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86)
        {
            // Otherwise, a number that is too large becomes the largest one.
            Throws<ArgumentOutOfRangeException>(() => timer.Start());
            Throws<ArgumentOutOfRangeException>(() => longest.Interval = tooLong);
        }
        else
        {
            timer.Start();
            longest.Interval = tooLong;
        }
        Expect(timer.Enabled && timer.Interval == tooLong && longest.Interval == tooLong, "It should have changed.");

        timer.Dispose();
        Throws<ObjectDisposedException>(() => timer.Start());
        Expect(timer.Enabled, "It should claim that it is running.");
        timer.Start();
        timer.Stop();
        timer.Interval = 1;
        Throws<ObjectDisposedException>(() => timer.Enabled = true);
        timer.Close();
        timer.EndInit();
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>A bug: another thread uses the counter as well.</summary>
    public static void CountsWithoutALock()
    {
        var count = 0;
        using var ticked = new ManualResetEventSlim();
        using var timer = new Timer(1) { AutoReset = false };
        timer.Elapsed += (_, _) =>
        {
            count++;
            ticked.Set();
        };
        timer.Start();
        Thread.Sleep(1);
        count++;
        ticked.Wait();
        Expect(count == 2, $"Lost update: {count} instead of 2.");
    }

    /// <summary>A bug: if a handler is slow, the next one does not wait for it.</summary>
    public static void HandlersOverlap()
    {
        var running = 0;
        var overlap = false;
        using var timer = new Timer(1);
        timer.Elapsed += (_, _) =>
        {
            overlap |= Interlocked.Increment(ref running) > 1;
            Thread.Sleep(1);
            Interlocked.Decrement(ref running);
        };
        timer.Start();
        Thread.Sleep(5);
        timer.Stop();
        Expect(!overlap, "Two handlers run at the same time.");
    }

    /// <summary>A bug: a handler can still be running, or even start after that.</summary>
    public static void AssumesThatStopWaits()
    {
        var isOpen = true;
        var isUsedTooLate = false;
        using var timer = new Timer(1);
        timer.Elapsed += (_, _) => isUsedTooLate |= !Volatile.Read(ref isOpen);
        timer.Start();
        Thread.Sleep(2);
        timer.Stop();
        Volatile.Write(ref isOpen, false);
        Thread.Sleep(5);
        Expect(!isUsedTooLate, "It was used although it is closed.");
    }

    /// <summary>A bug: the handler can still be busy.</summary>
    public static void AssumesThatTheHandlerIsOver()
    {
        var isDone = false;
        using var timer = new Timer(1) { AutoReset = false };
        timer.Elapsed += (_, _) => isDone = true;
        timer.Start();
        while (timer.Enabled)
        {
        }
        Expect(isDone, "The handler has not ended yet.");
    }

    /// <summary>A bug: unlike the exceptions of other handlers, this one ends the process.</summary>
    public static void FailsInAnAsyncHandler()
    {
        using var ticked = new ManualResetEventSlim();
        using var timer = new Timer(1) { AutoReset = false };
        timer.Elapsed += async (_, _) =>
        {
            ticked.Set();
            await Task.Yield();
            throw new TimeoutException("Failed in a handler.");
        };
        timer.Start();
        ticked.Wait();
        Thread.Sleep(5);
    }

    public static void WaitsInAHandler(Task task)
    {
        using var done = new ManualResetEventSlim();
        using var timer = new Timer(1) { AutoReset = false };
        timer.Elapsed += (_, _) =>
        {
            task.Wait();
            done.Set();
        };
        timer.Start();
        done.Wait();
    }

    /// <summary>A deadlock, although the timer always goes on.</summary>
    public static void WaitsNextToAHeartbeat()
    {
        using var timer = new Timer(1);
        timer.Elapsed += (_, _) => { };
        timer.Start();
        new ManualResetEventSlim().Wait();
    }
}
