using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fray.TargetLibrary;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that looks at the clocks of .NET.</summary>
public static class TimeTargets
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    /// <summary>There is one for all iterations, and it may even be older than the first one.</summary>
    private static readonly Stopwatch SinceStart = Stopwatch.StartNew();

    // -----------------------------------------------------------------
    // How long something takes, according to every clock
    // -----------------------------------------------------------------

    public static TimeSpan DateTimeUtcNow(Action action)
    {
        var start = DateTime.UtcNow;
        action();
        return DateTime.UtcNow - start;
    }

    public static TimeSpan DateTimeNow(Action action)
    {
        var start = DateTime.Now;
        action();
        return DateTime.Now.Subtract(start);
    }

    public static TimeSpan DateTimeOffsetUtcNow(Action action)
    {
        var start = DateTimeOffset.UtcNow;
        action();
        return DateTimeOffset.UtcNow - start;
    }

    public static TimeSpan DateTimeOffsetNow(Action action)
    {
        var start = DateTimeOffset.Now;
        action();
        return DateTimeOffset.Now - start;
    }

    public static TimeSpan TickCount(Action action)
    {
        var start = Environment.TickCount;
        action();
        return TimeSpan.FromMilliseconds(unchecked(Environment.TickCount - start));
    }

    public static TimeSpan TickCount64(Action action)
    {
        var start = Environment.TickCount64;
        action();
        return TimeSpan.FromMilliseconds(Environment.TickCount64 - start);
    }

    public static TimeSpan Timestamp(Action action)
    {
        var start = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start);
    }

    public static TimeSpan Timestamps(Action action)
    {
        var start = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start, Stopwatch.GetTimestamp());
    }

    public static TimeSpan Elapsed(Action action)
    {
        var stopwatch = Stopwatch.StartNew();
        action();
        return stopwatch.Elapsed;
    }

    public static TimeSpan ElapsedMilliseconds(Action action)
    {
        var stopwatch = new Stopwatch();
        stopwatch.Start();
        action();
        return TimeSpan.FromMilliseconds(stopwatch.ElapsedMilliseconds);
    }

    public static TimeSpan ElapsedTicks(Action action)
    {
        var stopwatch = new Stopwatch();
        for (var i = 0; i < 2; i++)
        {
            stopwatch.Restart();
            action();
            stopwatch.Stop();
        }
        return Stopwatch.GetElapsedTime(0, stopwatch.ElapsedTicks);
    }

    public static TimeSpan ElapsedWithoutPauses(Action action)
    {
        var stopwatch = Stopwatch.StartNew();
        stopwatch.Stop();
        action();
        stopwatch.Start();
        action();
        stopwatch.Stop();
        action();
        return stopwatch.Elapsed;
    }

    public static TimeSpan SystemUtcNow(Action action)
    {
        var start = TimeProvider.System.GetUtcNow();
        action();
        return TimeProvider.System.GetUtcNow() - start;
    }

    public static TimeSpan SystemLocalNow(Action action)
    {
        var time = TimeProvider.System;
        var start = time.GetLocalNow();
        action();
        return time.GetLocalNow() - start;
    }

    public static TimeSpan SystemTimestamp(Action action)
    {
        var time = TimeProvider.System;
        var start = time.GetTimestamp();
        action();
        return time.GetElapsedTime(start);
    }

    public static TimeSpan SystemTimestamps(Action action)
    {
        var time = TimeProvider.System;
        var start = time.GetTimestamp();
        action();
        return time.GetElapsedTime(start, time.GetTimestamp());
    }

    public static TimeSpan OwnUtcNow(Action action) => UtcNowOf(new Tomorrow(), action);

    public static TimeSpan OwnLocalNow(Action action) => LocalNowOf(new Tomorrow(), action);

    public static TimeSpan OwnTimestamp(Action action) => TimestampOf(new Tomorrow(), action);

    public static TimeSpan InheritedUtcNow(Action action) => UtcNowOf(new Elsewhere(), action);

    public static TimeSpan InheritedLocalNow(Action action) => LocalNowOf(new Elsewhere(), action);

    public static TimeSpan InheritedTimestamp(Action action) => TimestampOf(new Elsewhere(), action);

    private static TimeSpan UtcNowOf(TimeProvider time, Action action)
    {
        var start = time.GetUtcNow();
        action();
        return time.GetUtcNow() - start;
    }

    private static TimeSpan LocalNowOf(TimeProvider time, Action action)
    {
        var start = time.GetLocalNow();
        action();
        return time.GetLocalNow() - start;
    }

    private static TimeSpan TimestampOf(TimeProvider time, Action action)
    {
        var start = time.GetTimestamp();
        action();
        return time.GetElapsedTime(start);
    }

    public static TimeSpan ThroughADelegate(Action action)
    {
        Func<long> clock = Stopwatch.GetTimestamp;
        var start = clock();
        action();
        return Stopwatch.GetElapsedTime(start, clock());
    }

    public static TimeSpan OnAnotherThread(Action action)
    {
        var start = DateTime.UtcNow;
        action();
        return Task.Run(() => DateTime.UtcNow).Result - start;
    }

    public static TimeSpan InAnAsyncMethod(Action action)
    {
        static async Task<TimeSpan> Measure(Action action)
        {
            var start = DateTime.UtcNow;
            await Task.Run(action);
            return DateTime.UtcNow - start;
        }

        return Measure(action).Result;
    }

    public static TimeSpan SinceAnEarlierIteration(Action action)
    {
        var start = SinceStart.Elapsed;
        Expect(start > TimeSpan.Zero, "It has not been started yet.");
        action();
        return SinceStart.Elapsed - start;
    }

    // -----------------------------------------------------------------
    // What the clocks show
    // -----------------------------------------------------------------

    public static void TheClocksAgree()
    {
        var utc = DateTime.UtcNow;
        var local = DateTime.Now;
        var offset = DateTimeOffset.Now;
        var utcOffset = DateTimeOffset.UtcNow;
        Expect(utc.Kind == DateTimeKind.Utc && local.Kind == DateTimeKind.Local, "The kind is wrong.");
        Expect(offset.Offset == TimeZoneInfo.Local.GetUtcOffset(utc) && utcOffset.Offset == TimeSpan.Zero, "The offset is wrong.");
        Expect(utc <= local.ToUniversalTime() && local.ToUniversalTime() <= offset.UtcDateTime && offset <= utcOffset,
            "Some clocks are slower.");
        var today = DateTime.Today;
        Expect(today is { Hour: 0, Minute: 0, Second: 0, Millisecond: 0, Kind: DateTimeKind.Local } &&
            today >= local.Date && today <= DateTime.Now, "Today is wrong.");
        var tickCount = Environment.TickCount64;
        Expect(Math.Abs(unchecked(Environment.TickCount - (int)tickCount)) < 1_000, "The number of ticks is wrong.");
        Expect(TimeProvider.System.LocalTimeZone.Equals(TimeZoneInfo.Local) &&
            TimeProvider.System.TimestampFrequency == Stopwatch.Frequency, "The provider is wrong.");
        Expect((new Tomorrow().GetUtcNow() - TimeProvider.System.GetUtcNow()).TotalHours is > 23 and < 25 &&
            Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), new Tomorrow().GetTimestamp()).TotalHours is > 23 and < 25,
            "Tomorrow is wrong.");
        var elsewhere = new Elsewhere().GetLocalNow();
        Expect(elsewhere.Offset == new TimeSpan(5, 45, 0) && elsewhere >= offset && elsewhere <= DateTimeOffset.UtcNow,
            "The time is wrong elsewhere.");
    }

    public static void StopwatchesKnowTheirState()
    {
        var stopwatch = new Stopwatch();
        Expect(!stopwatch.IsRunning && stopwatch is { ElapsedTicks: 0, ElapsedMilliseconds: 0 }, "It runs too early.");
        stopwatch.Stop();
        Expect(!stopwatch.IsRunning && stopwatch.Elapsed == TimeSpan.Zero, "It runs after a stop.");
        stopwatch.Start();
        Expect(stopwatch.IsRunning, "It does not run.");
        Thread.Sleep(20);
        stopwatch.Start(); // Changes nothing.
        stopwatch.Stop();
        var elapsed = stopwatch.Elapsed;
        Expect(!stopwatch.IsRunning && elapsed.TotalMilliseconds >= 20, "It has started anew.");
        Thread.Sleep(20);
        stopwatch.Stop();
        Expect(stopwatch.Elapsed == elapsed && stopwatch.ToString() == elapsed.ToString(), "It still runs.");
        stopwatch.Reset();
        Expect(!stopwatch.IsRunning && stopwatch.ElapsedTicks == 0, "It was not reset.");
        stopwatch.Restart();
        Thread.Sleep(20);
        Expect(stopwatch.IsRunning && stopwatch.Elapsed.TotalMilliseconds >= 20, "It was not restarted.");
        stopwatch.Reset();
        Expect(!stopwatch.IsRunning && stopwatch.ElapsedTicks == 0, "It was not reset while it was running.");
    }

    public static void TimeNeverGoesBackwards()
    {
        var gate = new object();
        var latest = DateTime.MinValue;
        var latestTimestamp = long.MinValue;
        void Look()
        {
            for (var i = 0; i < 5; i++)
            {
                lock (gate)
                {
                    var now = DateTime.UtcNow;
                    var timestamp = Stopwatch.GetTimestamp();
                    Expect(now >= latest && timestamp >= latestTimestamp, "The time has gone backwards.");
                    latest = now;
                    latestTimestamp = timestamp;
                }
            }
        }

        Run(Look, Look, Look);
    }

    public static void ALibraryHasTheSameTime()
    {
        var cache = new Cache(TimeProvider.System, Second);
        cache.Fill();
        Expect(cache.IsFull, "The cache has already forgotten everything.");
        Expect((cache.Now - DateTimeOffset.Now).Duration() < Second, "The library has another time.");
        using var isOver = new ManualResetEventSlim();
        using var timer = cache.CallAfter(Second, isOver.Set);
        isOver.Wait();
        Thread.Sleep(100);
        Expect(!cache.IsFull, "The cache has not forgotten anything.");
    }

    /// <summary>The library looks at the clock while it holds a lock that Fray does not know.</summary>
    public static void ALibraryLooksAtTheClockUnderItsLock()
    {
        var cache = new Cache(TimeProvider.System, Second);
        void Use()
        {
            for (var i = 0; i < 10; i++)
            {
                cache.Fill();
                Expect(cache.IsFull, "The cache has already forgotten everything.");
            }
        }

        Run(Use, Use);
    }

    /// <summary>In reality, it would forget everything while it works.</summary>
    public static void ALibraryTakesALotOfTime()
    {
        var cache = new Cache(TimeProvider.System, Second / 20);
        cache.Fill();
        cache.Work(Second / 5);
        Expect(cache.IsFull, "The cache has already forgotten everything.");
    }

    private sealed class Report
    {
        public DateTime Created { get; } = DateTime.UtcNow;
    }

    /// <summary>The library holds such a lock while it creates an object of the test.</summary>
    public static void ALibraryCreatesObjectsUnderItsLock()
    {
        var start = DateTime.UtcNow;
        var report = new Singleton<Report>(() => new Report());
        void Read() => Expect(report.Value.Created >= start, "It is too old.");

        Run(Read, Read);
    }

    public static void ALibraryCallsTheTestUnderItsLock()
    {
        using var alarm = new Alarm(TimeProvider.System, () => Expect(DateTime.UtcNow.Year > 2_000, "It is too early."));
        void Start()
        {
            for (var i = 0; i < 5; i++)
            {
                alarm.Start(TimeSpan.Zero);
            }
        }

        Run(Start, Start);
    }

    /// <summary>Tells the test whether another thread has run while it has looked at the clock.</summary>
    private static void NextToAnotherThread(Action<Func<bool>> test)
    {
        var isOver = false;
        var worker = new Thread(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                Counter.Increment();
            }
        });
        worker.Start();

        test(() =>
        {
            var before = Counter.Value;
            _ = DateTime.UtcNow;
            return Counter.Value != before;
        });

        isOver = true;
        worker.Join();
    }

    /// <summary>Fray cannot search for the library every time.</summary>
    /// <param name="onLook">Gets whether another thread has run meanwhile.</param>
    public static void LooksAtTheClockVeryOften(bool isUnderALock, Action<bool> onLook) => NextToAnotherThread(hasSwitched =>
    {
        void LookOften()
        {
            for (var i = 0; i < 500; i++)
            {
                onLook(hasSwitched());
            }
        }

        if (isUnderALock)
        {
            new Guarded(LookOften).Run();
        }
        else
        {
            LookOften();
        }
    });

    /// <summary>.NET can call it, as if it had optimized its own code.</summary>
    private sealed class StateMachine : IAsyncStateMachine
    {
        private readonly Action _run;

        public StateMachine(Action run) => _run = run;

        public void MoveNext() => _run();

        public void MoveNext(object? state) => MoveNext();

        public void SetStateMachine(IAsyncStateMachine stateMachine)
        {
        }
    }

    /// <summary>In many ways, a library calls the test under its lock, and in some others, nobody does.</summary>
    /// <param name="onLook">
    /// Gets the way, whether another thread has run while the test has looked at the clock, and who has called the library.
    /// </param>
    public static void LooksAtTheClockInManyWays(Action<string, bool, Type?> onLook) => NextToAnotherThread(hasSwitched =>
    {
        void Look(string way) => onLook(way, hasSwitched(), new StackTrace(fNeedFileInfo: false).GetFrames()
            .Select(frame => frame.GetMethod()?.DeclaringType).OfType<Type>()
            .SkipWhile(type => type != typeof(Guarded)).FirstOrDefault(type => type != typeof(Guarded)));

        void Try(string way, Action<Guarded> call)
        {
            using var isDone = new ManualResetEventSlim();
            call(new Guarded(() =>
            {
                Look(way);
                isDone.Set();
            }));
            isDone.Wait();
        }

        void TryToken(string way, Action<Guarded, CancellationToken> register) => Try(way, library =>
        {
            using var source = new CancellationTokenSource();
            register(library, source.Token);
            source.Cancel();
        });

        Try("Thread", library => new Thread(library.Run).Start());
        Try("Thread with a parameter", library => new Thread(library.RunWith).Start(null));
        Try("ThreadPool", library => ThreadPool.QueueUserWorkItem(library.RunWith));
        Try("ThreadPool with an item", library => ThreadPool.UnsafeQueueUserWorkItem(library, preferLocal: false));
        Try("SynchronizationContext", library => new SynchronizationContext().Post(library.RunWith, null));

        Try("Task.Run", library => Task.Run(library.Run).Wait());
        Try("Task.Run with a result", library => Task.Run(library.Get).Wait());
        Try("Task.Run with a task", library => Task.Run(library.RunAsync).Wait());
        Try("StartNew", library => Task.Factory.StartNew(library.RunWith, null).Wait());
        Try("ContinueWith", library => Task.CompletedTask.ContinueWith(library.RunWith).Wait());

        Timer? timer = null;
        Try("Timer", library => timer = new Timer(library.RunWith, null, 0, Timeout.Infinite));
        timer!.Dispose();

        TryToken("Register", (library, token) => token.Register(library.Run));
        TryToken("Register with a state", (library, token) => token.Register(library.RunWith, null));
        TryToken("Register with the token", (library, token) => token.Register(library.RunWithToken, null));
        TryToken("Register of .NET", (library, token) => library.RunOnCancellation(token));
        using (var source = new CancellationTokenSource())
        {
            Guarded.OnCancellation(source.Token, () => Look("Register of .NET, although the library is missing"));
            source.Cancel();
        }

        Try("ContinueWith of .NET", library =>
        {
            var source = new TaskCompletionSource();
            _ = library.RunAfter(source.Task);
            source.SetResult();
        });
        var first = new TaskCompletionSource();
        _ = Guarded.After(first.Task, _ => Look("ContinueWith of .NET, although the library is missing"));
        first.SetResult();

        Try("Parallel.For", library => Parallel.For(0, 1, library.RunFor));
        Try("Parallel.ForEach", library => Parallel.ForEach(new[] { 1 }, library.RunFor));
        Try("Parallel.ForEachAsync", library => Parallel.ForEachAsync(new[] { 1 }, library.RunForAsync).Wait());
        Try("Parallel.Invoke", library => Parallel.Invoke(library.Run));

        Try("Lazy", library => _ = new Lazy<string>(library.GetText).Value);
        string? text = null;
        Try("LazyInitializer", library => LazyInitializer.EnsureInitialized(ref text, library.GetText));
        Try("GetOrAdd", library => new ConcurrentDictionary<int, string>().GetOrAdd(1, library.GetTextFor));
        Try("AddOrUpdate", library => new ConcurrentDictionary<int, string>().AddOrUpdate(1, library.GetTextFor, (_, old) => old));
        Try("SpinUntil", library => SpinWait.SpinUntil(library.Get));

        Try("Dispose", library =>
        {
            using (library)
            {
            }
        });
        Try("DisposeAsync", library => Dispose(library).Wait());
        async Task Dispose(IAsyncDisposable library)
        {
            await using (library)
            {
            }
        }

        var thread = new Thread(() => Look("own Thread"));
        thread.Start();
        thread.Join();
        Task.Run(() => Look("own Task.Run")).Wait();
        Task.CompletedTask.ContinueWith(_ => Look("own ContinueWith")).Wait();
        using (var source = new CancellationTokenSource())
        {
            source.Token.Register(() => Look("own Register"));
            source.Cancel();
        }
        Parallel.For(0, 1, _ => Look("own Parallel.For"));
        foreach (var options in new[] { TaskCreationOptions.None, TaskCreationOptions.RunContinuationsAsynchronously })
        {
            var signal = new TaskCompletionSource(options);
            var waiting = Wait(signal.Task, $"own await, {options}");
            signal.SetResult();
            waiting.Wait();
        }
        async Task Wait(Task signal, string way)
        {
            await signal;
            Look(way);
        }

        ExecutionContext.Run(ExecutionContext.Capture()!, new StateMachine(() => Look("own state machine")).MoveNext, null);
    });

    /// <summary>It waits until others have done something, and would give up earlier if they did not do anything.</summary>
    public static void ALibraryCallsCodeThatWaits()
    {
        var step = 0;
        var worker = Task.Run(() =>
        {
            for (var i = 0; i < 3_000; i++)
            {
                Interlocked.Increment(ref step);
            }
        });
        var result = new Singleton<string>(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            while (Volatile.Read(ref step) < 3_000 && stopwatch.Elapsed < Second)
            {
            }
            return Volatile.Read(ref step) < 3_000 ? "Gave up" : "Done";
        });
        Expect(result.Value == "Done", "It has given up.");
        worker.Wait();
    }

    public static void ALibraryWaitsInALoop() => ALibraryWaits(sleeps: false);

    public static void ALibrarySleepsInALoop() => ALibraryWaits(sleeps: true);

    private static void ALibraryWaits(bool sleeps)
    {
        var cache = new Cache(TimeProvider.System, Second / 2);
        var stopwatch = Stopwatch.StartNew();
        cache.Fill();
        cache.WaitUntilItIsEmpty(sleeps);
        Expect(stopwatch.Elapsed >= Second / 2, "It was too short.");
    }

    public static void ALibraryChangesItsTimers()
    {
        var soon = TimeSpan.FromMilliseconds(20);
        using var isOver = new ManualResetEventSlim();
        using var alarm = new Alarm(TimeProvider.System, isOver.Set);
        alarm.Start(soon);
        isOver.Wait();
        isOver.Reset();

        using var timeout = Alarm.StartTimeout(TimeProvider.System, Second);
        using var stopped = Alarm.StartTimeout(TimeProvider.System, Second);
        alarm.Start(Second);
        alarm.Stop();
        Alarm.StopTimeout(stopped);
        timeout.Token.WaitHandle.WaitOne();
        Thread.Sleep(Second);
        Expect(!isOver.IsSet && !stopped.IsCancellationRequested, "It was not stopped.");
    }

    public static void TimersKnowWhenTheyHaveElapsed()
    {
        var start = DateTime.Now;
        var times = new List<DateTime>();
        using var isOver = new CountdownEvent(3);
        using var timer = new System.Timers.Timer(200);
        timer.Elapsed += (_, args) =>
        {
            lock (times)
            {
                if (times.Count < 3)
                {
                    times.Add(args.SignalTime);
                    Expect(args.SignalTime <= DateTime.Now, "It has elapsed in the future.");
                    isOver.Signal();
                }
            }
        };
        timer.Start();
        isOver.Wait();
        // A timer does not wait for its callbacks, so they can overtake each other.
        Expect(times.Min() > start.AddMilliseconds(100), "The timer has elapsed too early.");
        Expect(times.Max() > start.AddMilliseconds(500), "The timer has always elapsed at the same time.");
    }

#if NET9_0_OR_GREATER
    public static void GuidsGrowWithTheTime()
    {
        var first = Guid.CreateVersion7();
        Thread.Sleep(Second);
        var second = Guid.CreateVersion7();
        Expect(first.CompareTo(second) < 0, "The second one is not greater.");
        Expect(second.CompareTo(Guid.CreateVersion7(DateTimeOffset.UtcNow.AddSeconds(1))) < 0, "It comes from the future.");
    }
#endif

    // -----------------------------------------------------------------
    // Code that depends on how much time passes
    // -----------------------------------------------------------------

    public static void CachesForgetAfterSomeTime()
    {
        var times = new Dictionary<string, DateTime> { ["a"] = DateTime.UtcNow };
        bool Knows(string key) => DateTime.UtcNow - times[key] < Second;

        for (var i = 0; i < 50; i++)
        {
            Expect(Knows("a"), "It is already forgotten.");
        }
        Thread.Sleep(1_100);
        Expect(!Knows("a"), "It is still known.");
    }

    public static void AWaitWithADeadlineLastsLongEnough()
    {
        var gate = new object();
        var isDone = false;
        var deadline = DateTime.UtcNow + 10 * Second;
        var worker = new Thread(() =>
        {
            for (var i = 0; i < 3; i++)
            {
                Thread.Sleep(20);
                lock (gate)
                {
                    isDone = i == 2;
                    Monitor.PulseAll(gate);
                }
            }
        });
        worker.Start();
        lock (gate)
        {
            while (!isDone)
            {
                var remaining = deadline - DateTime.UtcNow;
                Expect(remaining > TimeSpan.Zero, "It took too long.");
                Monitor.Wait(gate, remaining);
            }
        }
        worker.Join();
    }

    public static void AWaitWithADeadlineEnds()
    {
        using var neverSet = new ManualResetEventSlim();
        var deadline = Environment.TickCount64 + 100;
        var waits = 0;
        while (deadline - Environment.TickCount64 is > 0 and var remaining)
        {
            Expect(!neverSet.Wait((int)remaining), "The event is set.");
            waits++;
        }
        Expect(waits > 0, "It did not wait.");
    }

    // -----------------------------------------------------------------
    // Loops that end after some time
    // -----------------------------------------------------------------

    public static void WorksForASecond()
    {
        var rounds = 0;
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Second)
        {
            rounds++;
        }
        Expect(rounds >= 20 && stopwatch.Elapsed >= Second, $"It has ended after {rounds} rounds.");
    }

    public static void WorksForAMinute()
    {
        var end = DateTime.UtcNow.AddMinutes(1);
        for (var rounds = 0; DateTime.UtcNow < end; rounds++)
        {
            Thread.Sleep(rounds == 0 ? 59_990 : 0);
        }
    }

    public static void TwoThreadsWorkForASecond()
    {
        var total = 0;
        var end = Environment.TickCount64 + 1_000;
        int Work()
        {
            var rounds = 0;
            while (Environment.TickCount64 < end)
            {
                Interlocked.Increment(ref total);
                rounds++;
            }
            return rounds;
        }

        var first = Task.Run(Work);
        var second = Task.Run(Work);
        Expect(first.Result + second.Result == total, "A round is missing.");
        Expect(first.Result > 5 && second.Result > 5, $"One of them did not get its turn: {first.Result} of {total}.");
    }

    public static void WorksAsynchronouslyForASecond()
    {
        static async Task<int> Work(StrongBox<int> total)
        {
            var rounds = 0;
            var start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < Second)
            {
                total.Value++;
                rounds++;
                await Task.Yield();
            }
            return rounds;
        }

        var total = new StrongBox<int>();
        var rounds = Work(total).Result;
        Expect(rounds >= 20 && rounds == total.Value, $"There were {rounds} rounds.");
    }

    /// <summary>It does nothing else, and every round has another thread.</summary>
    public static void WaitsAsynchronouslyForASecond()
    {
        static async Task Wait()
        {
            var start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < Second)
            {
                await Task.Yield();
            }
        }

        Wait().Wait();
    }

    public static void WorksNextToOneThatDoesNotStop()
    {
        var isOver = false;
        var worker = Task.Run(() =>
        {
            var rounds = 0;
            while (!Volatile.Read(ref isOver))
            {
                rounds++;
            }
            return rounds;
        });
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < 1_000)
        {
        }
        Volatile.Write(ref isOver, true);
        worker.Wait();
    }

    /// <summary>The condition has nothing to do with the time at first sight.</summary>
    public static void WorksUntilAMethodSaysThatItIsOver()
    {
        var end = DateTime.UtcNow + Second;
        Func<bool> isOver = () => DateTime.UtcNow > end;
        while (!isOver())
        {
        }
    }

    public static void WaitsForShortMoments()
    {
        for (var i = 0; i < 20; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < 5)
            {
            }
            Expect(stopwatch.ElapsedMilliseconds >= 5, "It was too short.");
        }
    }

    /// <summary>In the end, half a second passes with every round of the loop, but nobody is late because of that.</summary>
    public static void SleepsNextToALongLoop()
    {
        var worker = Task.Run(() =>
        {
            var end = DateTime.UtcNow + 60 * Second;
            while (DateTime.UtcNow < end)
            {
            }
        });
        Thread.Sleep(30_000);
        for (var i = 0; i < 20; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            Thread.Sleep(10);
            Expect(stopwatch.ElapsedMilliseconds is >= 10 and < 200, $"It took {stopwatch.ElapsedMilliseconds} ms.");
        }
        worker.Wait();
    }

    /// <summary>The time passes quickly as well if there is an exception in every round.</summary>
    public static void FailsForAMinute()
    {
        var stopwatch = Stopwatch.StartNew();
        var rounds = 0;
        while (true)
        {
            try
            {
                throw new InvalidOperationException();
            }
            catch (InvalidOperationException)
            {
                if (stopwatch.Elapsed > TimeSpan.FromMinutes(1))
                {
                    break;
                }
            }
            finally
            {
                rounds++;
            }
        }
        Expect(rounds < 1_000, $"There were {rounds} rounds.");
    }

    /// <summary>No matter how often the code gets to it, a loop can do a lot in a short time.</summary>
    public static void LoopsBeginAnew()
    {
        static void FailIf(bool condition)
        {
            if (condition)
            {
                throw new InvalidOperationException();
            }
        }

        static async Task<int[]> Work<T>(T item)
        {
            var all = new List<int>();
            for (var i = 0; i < 5; i++)
            {
                var rounds = 0;
                var stopwatch = Stopwatch.StartNew();
                while (stopwatch.ElapsedMilliseconds < 5)
                {
                    rounds++;
                    await Task.Yield();
                }
                all.Add(rounds);
            }
            return all.ToArray();
        }

        for (var i = 0; i < 10; i++)
        {
            var rounds = 0;
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < 5)
            {
                rounds++;
            }
            Expect(rounds >= 20, $"Loop {i} has ended after {rounds} rounds.");

            rounds = 0;
            stopwatch.Restart();
            do
            {
                rounds++;
            }
            while (stopwatch.ElapsedMilliseconds < 5);
            Expect(rounds >= 20, $"The other loop {i} has ended after {rounds} rounds.");

            rounds = 0;
            if (i % 3 > 0)
            {
                stopwatch = Stopwatch.StartNew();
            }
            else
            {
                stopwatch.Restart();
            }
            while (stopwatch.ElapsedMilliseconds < 5)
            {
                rounds++;
            }
            Expect(rounds >= 20, $"Loop {i} has ended after {rounds} rounds although it began in another way.");

            rounds = 0;
            stopwatch.Restart();
            try
            {
                while (stopwatch.ElapsedMilliseconds < 5)
                {
                    rounds++;
                    FailIf(i % 2 == 0 && rounds == 15);
                }
                Expect(rounds >= 20, $"Loop {i} has ended after {rounds} rounds, and an exception has ended the one before.");
            }
            catch (InvalidOperationException) when (i % 2 == 0)
            {
            }
        }
        foreach (var all in new[] { Work("").Result, Work((byte)0).Result })
        {
            Expect(Array.TrueForAll(all, rounds => rounds >= 20), $"There were {string.Join(", ", all)} rounds.");
        }

        // Others may need more time in the beginning, but not every time.
        for (var i = 0; i < 300; i++)
        {
            var rounds = 0;
            var stopwatch = Stopwatch.StartNew();
            while (rounds < 100)
            {
                rounds++;
                if (stopwatch.ElapsedMilliseconds >= 5)
                {
                    break;
                }
            }
            Expect(rounds >= 5, $"After waiting {i} times, there were only {rounds} rounds.");
        }
    }

    /// <summary>Gives up after ten seconds, but the other thread is faster in spite of all that it does.</summary>
    public static void DoesNotGiveUpTooEarly()
    {
        var isDone = false;
        var number = 0;
        var worker = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                Interlocked.Increment(ref number);
            }
            Thread.Sleep(100);
            for (var i = 0; i < 200; i++)
            {
                Interlocked.Increment(ref number);
            }
            Volatile.Write(ref isDone, true);
        });
        var stopwatch = Stopwatch.StartNew();
        while (!Volatile.Read(ref isDone))
        {
            Expect(stopwatch.Elapsed < 10 * Second, "It gave up.");
        }
        worker.Wait();
    }

    /// <summary>The second wait has to be as patient as the first one.</summary>
    public static void WaitsForOneThingAfterAnother()
    {
        var hasStarted = false;
        var isDone = false;
        var number = 0;
        var worker = Task.Run(() =>
        {
            Volatile.Write(ref hasStarted, true);
            for (var i = 0; i < 2_000; i++)
            {
                Interlocked.Increment(ref number);
            }
            Volatile.Write(ref isDone, true);
        });
        var stopwatch = Stopwatch.StartNew();
        while (!Volatile.Read(ref hasStarted) && stopwatch.Elapsed < Second)
        {
            Thread.Yield();
        }
        while (!Volatile.Read(ref isDone) && stopwatch.Elapsed < Second)
        {
            Thread.Yield();
        }
        Expect(Volatile.Read(ref isDone), "It gave up.");
        worker.Wait();
    }

    /// <summary>It goes on for as long as others give it something to do.</summary>
    public static void EndsWhenNothingHappensForSomeTime()
    {
        var queue = new ConcurrentQueue<int>();
        var number = 0;
        var producer = Task.Run(() =>
        {
            for (var i = 0; i < 1_500; i++)
            {
                Interlocked.Increment(ref number);
                if (i % 500 == 499)
                {
                    queue.Enqueue(i);
                }
            }
        });
        var count = 0;
        var idle = Stopwatch.StartNew();
        while (idle.Elapsed < Second / 2)
        {
            if (queue.TryDequeue(out _))
            {
                count++;
                idle.Restart();
            }
            Thread.Yield();
        }
        Expect(count == 3, $"It gave up after {count} of them.");
        producer.Wait();
    }

    /// <summary>The same, but the other one says itself that it has done something.</summary>
    public static void EndsWhenOthersHaveDoneNothingForSomeTime()
    {
        var latest = Environment.TickCount64;
        var isDone = false;
        var number = 0;
        var worker = Task.Run(() =>
        {
            for (var i = 0; i < 1_500; i++)
            {
                Interlocked.Increment(ref number);
                if (i % 500 == 499)
                {
                    Interlocked.Exchange(ref latest, Environment.TickCount64);
                }
            }
            Volatile.Write(ref isDone, true);
        });
        while (Environment.TickCount64 - Interlocked.Read(ref latest) < 500)
        {
            Thread.Yield();
        }
        Expect(Volatile.Read(ref isDone), "It gave up.");
        worker.Wait();
    }

    public static void GivesUpInTheEnd()
    {
        var isDone = false;
        var rounds = 0;
        var end = DateTime.UtcNow + Second;
        while (!Volatile.Read(ref isDone) && DateTime.UtcNow < end)
        {
            Thread.Yield();
            rounds++;
        }
        Expect(DateTime.UtcNow >= end && rounds >= 400, $"It gave up too early, after {rounds} rounds.");
    }

    // -----------------------------------------------------------------
    // Static constructors
    // -----------------------------------------------------------------

    private static class Startup
    {
        public static readonly DateTime Time;

        static Startup()
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < 5)
            {
            }
            Time = DateTime.UtcNow;
        }
    }

    public static void StaticConstructorsLookAtTheClock()
    {
        var start = DateTime.UtcNow;
        var time = LookAtStartup<int>.Time;
        Expect(time < DateTime.UtcNow && Startup.Time < DateTime.UtcNow, "It has started in the future.");
        Expect(_hasStarted || time > start, "It has started too early.");
        _hasStarted = true;
    }

    private static bool _hasStarted;

    /// <summary>For every type, there is another static constructor.</summary>
    private static class LookAtStartup<T>
    {
        public static readonly DateTime Time;

        static LookAtStartup() => Time = DateTime.UtcNow;
    }

    private static (DateTime UtcNow, long TickCount, long Timestamp) _latest;

    /// <summary>The last execution has seen that it is an hour later than in reality.</summary>
    public static void TheNextExecutionBeginsLater()
    {
        var (utcNow, tickCount, timestamp) = _latest;
        Expect(DateTime.UtcNow > utcNow && Environment.TickCount64 >= tickCount && Stopwatch.GetTimestamp() > timestamp,
            "A clock has been turned back.");
        Thread.Sleep(3_600_000);
        _latest = (DateTime.UtcNow, Environment.TickCount64, Stopwatch.GetTimestamp());
    }

    /// <summary>But not even a millisecond.</summary>
    public static void EveryLookTakesAMoment()
    {
        void Look()
        {
            var start = DateTime.UtcNow;
            var latest = start;
            for (var i = 0; i < 20; i++)
            {
                var now = DateTime.UtcNow;
                Expect(now > latest && now < start.AddMilliseconds(1), $"The look has taken {now - latest}.");
                latest = now;
            }
        }

        Look();
        Run(Look, Look);
    }

    /// <summary>The last one still waits, so that time passes again and again. But whoever is done works.</summary>
    public static void NoTimePassesAfterALoop()
    {
        var steps = 0;
        var isOver = false;
        void Work(Stopwatch stopwatch, TimeSpan start)
        {
            for (var i = 0; i < 5; i++)
            {
                Interlocked.Increment(ref steps);
                Expect((stopwatch.Elapsed - start).TotalMilliseconds < 1, $"{stopwatch.Elapsed - start} have passed.");
            }
        }

        void Wait(int milliseconds)
        {
            var stopwatch = Stopwatch.StartNew();
            TimeSpan latest;
            var rounds = 0;
            // As far as Fray knows, the loop can also end earlier. Otherwise, it would not wait for the work of others.
            while ((latest = stopwatch.Elapsed).TotalMilliseconds < milliseconds && Volatile.Read(ref steps) >= 0)
            {
                rounds++;
            }
            Expect(rounds < 300, $"The others did not get their turn for {rounds} rounds.");
            Work(stopwatch, latest);
        }

        Run(() =>
        {
            Wait(milliseconds: 10);
            Volatile.Write(ref isOver, true);
        }, () =>
        {
            SpinWait.SpinUntil(() => Volatile.Read(ref isOver));
            Work(Stopwatch.StartNew(), TimeSpan.Zero);
        }, () => Wait(milliseconds: 20));
    }

    /// <summary>In the last round, the method does not look at the clock. So the next look does not belong to the loop.</summary>
    public static void NoTimePassesAfterTheLastRound()
    {
        var steps = 0;
        var stopwatch = Stopwatch.StartNew();
        bool Waits() => Volatile.Read(ref steps) < 50 && stopwatch.Elapsed < 60 * Second;
        Run(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                Interlocked.Increment(ref steps);
            }
        }, () =>
        {
            while (Waits())
            {
            }
            var start = stopwatch.Elapsed;
            Interlocked.Increment(ref steps);
            var elapsed = stopwatch.Elapsed - start;
            Expect(elapsed.TotalMilliseconds < 1, $"{elapsed} have passed.");
        });
    }

    /// <summary>Half a second can pass at once in the first loop, but not in the second one.</summary>
    public static void WaitsForAMomentAfterAMinute()
    {
        var time = TimeProvider.System;
        var start = time.GetTimestamp();
        while (time.GetElapsedTime(start) < 60 * Second)
        {
        }
        start = time.GetTimestamp();
        while (time.GetElapsedTime(start).TotalMilliseconds < 5)
        {
        }
        var elapsed = time.GetElapsedTime(start);
        Expect(elapsed.TotalMilliseconds < 10, $"It has taken {elapsed}.");
    }

    /// <summary>The first loop only ends through a clock, but in the second one, time cannot help.</summary>
    public static void WaitsForWorkAfterALoop()
    {
        var steps = 0;
        var isDone = false;
        using var isOver = new ManualResetEventSlim();
        Run(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < 5)
            {
            }
            isOver.Set();
            while (!Volatile.Read(ref isDone))
            {
                Thread.Yield();
            }
        }, () =>
        {
            isOver.Wait();
            var stopwatch = Stopwatch.StartNew();
            for (var i = 0; i < 200; i++)
            {
                Interlocked.Increment(ref steps);
            }
            Expect(stopwatch.ElapsedMilliseconds < 1, $"{stopwatch.Elapsed} have passed.");
            Volatile.Write(ref isDone, true);
        });
    }

    public static void ALibraryWaitsForAMinute()
    {
        var cache = new Cache(TimeProvider.System, 60 * Second);
        cache.Fill();
        cache.WaitUntilItIsEmpty(sleeps: false);
    }

    private static bool _hasStartedLate;

    /// <summary>Nobody else looks at the clock in the first execution.</summary>
    public static void AnEarlierExecutionHasStartedIt()
    {
        if (Volatile.Read(ref _hasStartedLate))
        {
            Expect(LookAtStartup<long>.Time < DateTime.UtcNow, "It has started in the future.");
        }
        Thread.Sleep(3_600_000);
        RuntimeHelpers.RunClassConstructor(typeof(LookAtStartup<long>).TypeHandle);
        Volatile.Write(ref _hasStartedLate, true);
    }

    // -----------------------------------------------------------------
    // Loops that take too many steps
    // -----------------------------------------------------------------

    public static void SpinsForDays() => SpinWait.SpinUntil(() => false, 1_000_000 * Second);

    public static void WorksForDays()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < 1_000_000 * Second)
        {
        }
    }

    private static bool _isDone;

    public static void WaitsForDays()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!Volatile.Read(ref _isDone) && stopwatch.Elapsed < 1_000_000 * Second)
        {
            Thread.Yield();
        }
        Volatile.Write(ref _isDone, true);
    }

    /// <summary>A bug: another thread can look at the clock between the two steps.</summary>
    public static void LooksAtTheClockTooLate()
    {
        var isDone = false;
        var other = Task.Run(() => Volatile.Read(ref isDone) ? DateTime.UtcNow : DateTime.MaxValue);
        Volatile.Write(ref isDone, true);
        var end = DateTime.UtcNow;
        Expect(other.Result > end, "It was already done.");
    }

    /// <summary>A bug: the first loop ends after some time, but the second one never does.</summary>
    public static void WaitsForever()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!Volatile.Read(ref _isDone) && stopwatch.Elapsed < Second / 100)
        {
        }
        while (!Volatile.Read(ref _isDone))
        {
        }
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>Two threads can look at the clock at the same moment.</summary>
    public static void UsesTheTimeAsAUniqueNumber()
    {
        long first = 0, second = 0;
        Run(() => first = DateTime.UtcNow.Ticks, () => second = DateTime.UtcNow.Ticks);
        Expect(first != second, "Both have the same number.");
    }

    public static void LogsWithoutOrder()
    {
        var log = new List<DateTime>();
        void Log()
        {
            var now = DateTime.UtcNow;
            lock (log)
            {
                log.Add(now);
            }
        }

        Both(Log);
        Expect(log[0] <= log[1], "The second entry is older.");
    }

    /// <summary>The time is part of the message, so a replay can be compared.</summary>
    public static void FailsAtACertainTime()
    {
        // Only the first execution runs the static constructor.
        Expect(LookAtStartup<string>.Time < DateTime.UtcNow, "It has started in the future.");
        var random = new Random(Environment.TickCount);
        var times = new long[2];
        Run(() => times[0] = DateTime.UtcNow.Ticks, () => times[1] = Stopwatch.GetTimestamp());
        Thread.Sleep(10);
        Expect(false, $"{times[0]} {times[1]} {Environment.TickCount64} {DateTimeOffset.Now:O} {random.Next()}");
    }

    // -----------------------------------------------------------------
    // The real time
    // -----------------------------------------------------------------

    /// <summary>Fray does not control the thread that calls this.</summary>
    public static DateTime LooksAtTheClock() => DateTime.UtcNow;
}
