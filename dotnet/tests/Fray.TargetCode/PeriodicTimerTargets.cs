using System.Runtime.CompilerServices;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that uses <see cref="PeriodicTimer"/> in all possible ways.</summary>
public static class PeriodicTimerTargets
{
    private static readonly TimeSpan Forever = Timeout.InfiniteTimeSpan;
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(1);

    // -----------------------------------------------------------------
    // Ticks
    // -----------------------------------------------------------------

    public static void TicksUntilItIsDisposed()
    {
        foreach (var create in new Func<PeriodicTimer>[]
        {
            () => new PeriodicTimer(Soon), () => new PeriodicTimer(Soon, TimeProvider.System),
            () => new PeriodicTimer(Soon, new Tomorrow()), () => new PeriodicTimer(Soon, new SlowTime()),
            () => new PeriodicTimer(Forever) { Period = Soon },
        })
        {
            var ticks = 0;
            async Task Count(PeriodicTimer timer)
            {
                while (await timer.WaitForNextTickAsync())
                {
                    if (++ticks == 3)
                    {
                        timer.Dispose();
                    }
                }
                Expect(!await timer.WaitForNextTickAsync(), "It still ticks.");
            }

            Count(create()).Wait();
            Expect(ticks == 3, $"It has ticked {ticks} times.");
        }
    }

    public static void EveryWayToWaitForATick()
    {
        using var timer = new PeriodicTimer(Soon);
        foreach (var wait in new Func<Task<bool>>[]
        {
            async () => await timer.WaitForNextTickAsync(),
            async () => await timer.WaitForNextTickAsync().ConfigureAwait(false),
            async () => await timer.WaitForNextTickAsync(new CancellationTokenSource().Token),
            () => timer.WaitForNextTickAsync().AsTask(),
            () => timer.WaitForNextTickAsync().Preserve().AsTask(),
            () => Task.Run(() => timer.WaitForNextTickAsync().AsTask()),
            async () => await await Task.WhenAny(timer.WaitForNextTickAsync().AsTask(),
                new TaskCompletionSource<bool>().Task),
            () =>
            {
                var next = timer.WaitForNextTickAsync();
                while (!next.IsCompleted)
                {
                    Thread.Sleep(1);
                }
                return Task.FromResult(next.Result);
            },
            () =>
            {
                var source = new TaskCompletionSource<bool>();
                var awaiter = timer.WaitForNextTickAsync().GetAwaiter();
                awaiter.OnCompleted(() => source.SetResult(awaiter.GetResult()));
                return source.Task;
            },
            () =>
            {
                var source = new TaskCompletionSource<bool>();
                var awaiter = timer.WaitForNextTickAsync().ConfigureAwait(false).GetAwaiter();
                awaiter.UnsafeOnCompleted(() => source.SetResult(awaiter.GetResult()));
                return source.Task;
            },
        })
        {
            Expect(wait().Result, "It has stopped.");
            Expect(wait().Result, "It has stopped after a tick.");
        }
    }

    /// <summary>Somebody else can be the one who waits for it in the end.</summary>
    public static void AStreamOfTicks()
    {
        async IAsyncEnumerable<int> Ticks(int count)
        {
            using var timer = new PeriodicTimer(Soon);
            for (var i = 0; i < count && await timer.WaitForNextTickAsync(); i++)
            {
                yield return i;
            }
        }

        var sum = 0;
        Parallel.ForEachAsync(Ticks(3), async (tick, _) =>
        {
            await Task.Yield();
            Interlocked.Add(ref sum, tick);
        }).Wait();
        Expect(sum == 3, $"The sum is {sum}.");
        Expect(Ticks(4).ToBlockingEnumerable().Sum() == 6, "Not every tick has arrived.");
        Parallel.ForEachAsync(new Countdown(3), (tick, _) =>
        {
            Interlocked.Add(ref sum, tick);
            return default;
        }).Wait();
        Expect(sum == 6, $"In the end, the sum is {sum}.");
    }

    private sealed class Countdown : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private readonly PeriodicTimer _timer = new(Soon);

        public Countdown(int start) => Current = start;

        public int Current { get; private set; }

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            if (--Current == 0)
            {
                _timer.Dispose();
            }
            return _timer.WaitForNextTickAsync();
        }

        public ValueTask DisposeAsync() => default;
    }

    public static void TestsCanHaveTheirOwnTime()
    {
        var time = new ManualTime();
        var timer = new PeriodicTimer(TimeSpan.FromHours(1), time);
        var ticks = 0;
        async Task Count()
        {
            while (await timer.WaitForNextTickAsync())
            {
                Interlocked.Increment(ref ticks);
            }
        }

        var counting = Count();
        for (var i = 1; i <= 3; i++)
        {
            time.Elapse();
            while (Volatile.Read(ref ticks) < i)
            {
                Thread.Yield();
            }
        }
        timer.Dispose();
        counting.Wait();
        Expect(ticks == 3, $"It has ticked {ticks} times.");
    }

    // -----------------------------------------------------------------
    // Time. Only Fray can tell exactly how much of it passes.
    // -----------------------------------------------------------------

    public static void TicksInTime()
    {
        var ticks = 0;
        var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        async Task Count()
        {
            while (await timer.WaitForNextTickAsync())
            {
                ticks++;
            }
        }

        var counting = Count();
        Thread.Sleep(35_000);
        Expect(ticks == 3, $"It has ticked {ticks} times.");
        timer.Period = TimeSpan.FromSeconds(100);
        Thread.Sleep(150_000);
        Expect(ticks == 4, $"After the change, it has ticked {ticks} times.");
        timer.Period = Forever;
        Thread.Sleep(1_000_000);
        Expect(ticks == 4, $"It should not tick anymore, but it has done so {ticks} times.");
        timer.Dispose();
        counting.Wait();
    }

    /// <summary>One tick waits for whoever is late, all others are lost.</summary>
    public static void RemembersASingleTick()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        Thread.Sleep(35_000);
        var first = timer.WaitForNextTickAsync();
        Expect(first.IsCompleted && first.Result, "It has forgotten the tick.");
        var second = timer.WaitForNextTickAsync();
        Expect(!second.IsCompleted, "It has remembered more than one tick.");
        Thread.Sleep(30_000);
        // Until somebody uses the result, further ticks do not count.
        Expect(second.IsCompleted && second.Result, "It has not ticked.");
        var third = timer.WaitForNextTickAsync();
        Expect(!third.IsCompleted, "It has remembered a tick that nobody was interested in.");
        // The task uses the result as soon as there is one.
        var task = third.AsTask();
        Thread.Sleep(30_000);
        Expect(task.IsCompleted && timer.WaitForNextTickAsync().IsCompleted, "It has not remembered the last tick.");
    }

    public static void StartedLongAgo(PeriodicTimer timer)
    {
        for (var i = 0; i < 3; i++)
        {
            Expect(timer.WaitForNextTickAsync().AsTask().Result, "It has stopped.");
        }
        timer.Period = TimeSpan.FromSeconds(10);
        // There can be one that nobody has waited for.
        timer.WaitForNextTickAsync(new CancellationToken(true));
        Thread.Sleep(15_000);
        Expect(timer.WaitForNextTickAsync().AsTask().Result, "It does not tick in this test.");
        timer.Dispose();
        Expect(!timer.WaitForNextTickAsync().AsTask().Result, "It still ticks.");
    }

    /// <summary>Always fails, so that there is something to replay.</summary>
    /// <param name="collects">Whether the garbage collector notices that nobody has the timer anymore.</param>
    public static void AbandonsATimer(bool collects)
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Abandon() => _ = new PeriodicTimer(Soon);

        Abandon();
        if (collects)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Thread.Sleep(20);
        Expect(false, "This is the end.");
    }

    public static PeriodicTimer Create() => new(Soon);

    /// <param name="deliver">Gets every tick.</param>
    public static PeriodicTimer CreateWithSlowTicks(Action<Action> deliver) => new(Soon, new SlowTicks(deliver));

    private sealed class SlowTicks : TimeProvider
    {
        private readonly Action<Action> _deliver;

        public SlowTicks(Action<Action> deliver) => _deliver = deliver;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(tick => _deliver(() => callback(tick)), state, dueTime, period);
    }

    public static bool WaitsFor(PeriodicTimer timer)
    {
        async Task<bool> Wait() => await timer.WaitForNextTickAsync();
        return Wait().Result;
    }

    public static bool TicksAgain(PeriodicTimer timer)
    {
        timer.Period = Soon;
        // There can be a tick that nobody has waited for.
        return WaitsFor(timer) && WaitsFor(timer);
    }

    /// <summary>Whoever waits for a tick goes on right there.</summary>
    public static void OnTheNextTick(PeriodicTimer timer, Action goOn)
    {
        var tick = timer.WaitForNextTickAsync().GetAwaiter();
        tick.UnsafeOnCompleted(() =>
        {
            tick.GetResult();
            goOn();
        });
    }

    public static void WaitsWhile(PeriodicTimer timer, Action somethingHappens)
    {
        // There can be a tick that nobody has waited for.
        WaitsFor(timer);
        Run(
            () => Expect(WaitsFor(timer) && WaitsFor(timer), "It has stopped."),
            () => somethingHappens());
    }

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    public static void AWaitCanBeCanceled()
    {
        using var timer = new PeriodicTimer(Forever);
        using var source = new CancellationTokenSource();
        var waiting = timer.WaitForNextTickAsync(source.Token).AsTask();
        source.Cancel();
        Expect(Throws<OperationCanceledException>(() => waiting.GetAwaiter().GetResult()).CancellationToken ==
            source.Token, "Something else has canceled it.");
        Expect(timer.WaitForNextTickAsync(source.Token).IsCanceled, "It does not matter that it was canceled before.");

        using var another = new CancellationTokenSource();
        var tick = timer.WaitForNextTickAsync(another.Token);
        Expect(!tick.IsCompleted && !tick.IsCanceled, "It should wait.");
        another.Cancel();
        Expect(tick is { IsCompleted: true, IsCanceled: true, IsCompletedSuccessfully: false, IsFaulted: false },
            "It should know that it was canceled.");
        Throws<OperationCanceledException>(() => _ = tick.Result);

        using var soon = new CancellationTokenSource(Soon);
        async Task Wait() => await timer.WaitForNextTickAsync(soon.Token);
        var canceled = Wait();
        Throws<AggregateException>(() => canceled.Wait());
        Expect(canceled.IsCanceled, "It has failed for another reason.");

        // This only concerns those who waited.
        timer.Period = Soon;
        Expect(timer.WaitForNextTickAsync().AsTask().Result, "It has stopped.");
    }

    public static void OnlyOneCanWait()
    {
        using var timer = new PeriodicTimer(Forever);
        var first = timer.WaitForNextTickAsync();
        Throws<InvalidOperationException>(() => timer.WaitForNextTickAsync());
        // It is too early. But .NET takes it for used from now on.
        Throws<InvalidOperationException>(() => first.GetAwaiter().GetResult());
        Throws<InvalidOperationException>(() => _ = first.IsCompleted);

        var second = timer.WaitForNextTickAsync();
        var task = second.AsTask();
        Throws<InvalidOperationException>(() => second.AsTask());
        timer.Period = Soon;
        Expect(task.Result, "It has stopped.");
        Throws<InvalidOperationException>(() => _ = second.Result);
    }

    public static void RejectsWhatDotNetRejects()
    {
        var timer = new PeriodicTimer(Forever);
        Expect(timer.Period == Forever, "Another period.");
        foreach (var bad in new[]
        {
            TimeSpan.Zero, TimeSpan.FromMilliseconds(-2), TimeSpan.FromMilliseconds(0.9),
            TimeSpan.FromMilliseconds(4294967295),
        })
        {
            foreach (var (call, parameter) in new (Action, string)[]
            {
                (() => _ = new PeriodicTimer(bad), "period"), (() => _ = new PeriodicTimer(bad, new ManualTime()), "period"),
                (() => _ = new PeriodicTimer(bad, null!), "period"), (() => timer.Period = bad, "value"),
            })
            {
                Expect(Throws<ArgumentOutOfRangeException>(call).ParamName == parameter, $"Not because of {parameter}.");
            }
        }
        Expect(Throws<ArgumentNullException>(() => _ = new PeriodicTimer(Soon, null!)).ParamName == "timeProvider",
            "Not because of the clock.");
        Expect(timer.Period == Forever, "It has changed although this has failed.");
        timer.Period = TimeSpan.FromMilliseconds(4294967294);
        timer.Dispose();
        Throws<ObjectDisposedException>(() => timer.Period = Soon);
        Expect(timer.Period == Soon, "It should have changed although this has failed.");
    }

    public static void WhoeverWaitsLearnsAboutTheEnd()
    {
        foreach (var end in new Action<PeriodicTimer>[]
        {
            timer => timer.Dispose(), timer => ((IDisposable)timer).Dispose(),
            timer =>
            {
                using (timer)
                {
                }
            },
        })
        {
            foreach (var time in new[] { TimeProvider.System, new ManualTime() })
            {
                var timer = new PeriodicTimer(Forever, time);
                var waiting = timer.WaitForNextTickAsync().AsTask();
                end(timer);
                end(timer);
                Expect(!waiting.Result, "It has ticked.");
                var next = timer.WaitForNextTickAsync();
                Expect(next.IsCompletedSuccessfully && !next.Result, "It has not ended.");
                Expect(timer.WaitForNextTickAsync(new CancellationToken(true)).IsCanceled, "The token does not matter.");
            }
        }
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>A bug: another thread uses the counter as well.</summary>
    public static void CountsWithoutALock()
    {
        var count = 0;
        using var timer = new PeriodicTimer(Soon);
        async Task Count()
        {
            for (var i = 0; i < 2; i++)
            {
                await timer.WaitForNextTickAsync();
                count++;
            }
        }

        var counting = Count();
        Thread.Sleep(1);
        count++;
        counting.Wait();
        Expect(count == 3, $"Lost update: {count} instead of 3.");
    }

    /// <summary>A bug: the loop may still be busy with the last tick.</summary>
    public static void AssumesThatDisposeWaits()
    {
        var isOpen = true;
        var timer = new PeriodicTimer(Soon);
        async Task Work()
        {
            while (await timer.WaitForNextTickAsync())
            {
                Thread.Yield();
                Expect(Volatile.Read(ref isOpen), "It is already closed.");
            }
        }

        var working = Work();
        Thread.Sleep(2);
        timer.Dispose();
        Volatile.Write(ref isOpen, false);
        working.Wait();
    }

    /// <summary>A bug: only one of them can wait at the same time.</summary>
    public static void TwoLoopsShareATimer()
    {
        using var timer = new PeriodicTimer(Soon);
        async Task Work() => await timer.WaitForNextTickAsync();
        Task.WaitAll(Task.Run(Work), Task.Run(Work));
    }

    /// <summary>A deadlock, although the timer always goes on.</summary>
    public static void NobodyEndsTheLoop()
    {
        using var timer = new PeriodicTimer(Soon);
        async Task Work()
        {
            while (await timer.WaitForNextTickAsync())
            {
                await Task.Yield();
            }
        }

        Work().Wait();
    }

    /// <summary>The main thread goes on with every tick, so nothing is wrong.</summary>
    public static void EveryTickMatters()
    {
        using var timer = new PeriodicTimer(Soon);
        for (var i = 0; i < 1500; i++)
        {
            Expect(timer.WaitForNextTickAsync().AsTask().Result, "It has stopped.");
        }
    }
}
