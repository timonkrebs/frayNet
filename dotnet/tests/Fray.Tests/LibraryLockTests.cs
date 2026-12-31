using Fray.Core;
using Fray.TargetLibrary;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that a library calls while it holds a lock of its own. The library is not rewritten.</summary>
public class LibraryLockTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public LibraryLockTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.LibraryLockTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private Action Target(string method, string kind)
    {
        var target = Target<Action<string>>(method);
        return () => target(kind);
    }

    private static FrayResult Explore(Action target, SchedulerKind scheduler = SchedulerKind.Random, int iterations = 200,
        int timeoutMs = 60_000) => FrayTestRunner.Run(target, new FrayConfiguration
        {
            Iterations = iterations,
            Seed = 42,
            Scheduler = scheduler,
            IterationTimeoutMs = timeoutMs,
        });

    public static TheoryData<string> Kinds => new()
    {
        "Monitor", "SemaphoreSlim", "Semaphore", "Mutex", "ReaderWriterLockSlim", "AutoResetEvent", "SpinLock", "Task", "Sleep",
    };

    [Theory]
    [InlineData("TwoThreadsShareASingleton")]
    [InlineData("ObjectsNeedEachOther")]
    [InlineData("AMinuteUnderTheLock")]
    [InlineData("OthersHelpUnderTheLock")]
    [InlineData("ReadersGoOnTogether")]
    [InlineData("AStoreHandsOver")]
    [InlineData("SomebodyStillWaitsAtTheEnd")]
    [InlineData("AnExceptionReleasesTheLock")]
    [InlineData("ManyThreads")]
    [InlineData("AFactoryWaitsForAsyncCode")]
    [InlineData("LoopsAndTasksUseTheLibrary")]
    public void GoesOnWithoutThreadsThatWait(string method)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var result = Explore(Target(method), scheduler, iterations: method == "ManyThreads" ? 30 : 100);
            Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
            Assert.Equal(0, result.AbortedIterations);
        }
        if (method != "AMinuteUnderTheLock")
        {
            WithoutFray.Run(Target(method));
        }
    }

    /// <summary>Nobody waits for such a thread at the end, and it does not go on with the test later.</summary>
    [Theory]
    [InlineData("Monitor")]
    [InlineData("SpinLock")]
    public void ThreadsThatNeverGoOnDoNoHarm(string kind)
    {
        var target = Target<Action<Exclusive, Action<Thread>>>("OneThreadNeverGetsTheLock");
        var locks = new List<Exclusive>();
        var threads = new List<Thread>();
        var result = Explore(() =>
        {
            locks.Add(Exclusive.With(kind));
            target(locks[^1], threads.Add);
        }, iterations: 5);
        Assert.True(result.BugFound == null, result.ErrorReport);

        // Fray interrupts them at the end. If this does not help, they keep on waiting.
        Assert.Equal(5, threads.Count);
        if (kind == "SpinLock")
        {
            locks.ForEach(exclusive => exclusive.Exit());
        }
        Assert.All(threads, thread => Assert.True(thread.Join(10_000), "It goes on."));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ALibraryCanUseAnyLock(string kind)
    {
        foreach (var method in new[] { "OnlyOneAtATime", "OnlyOneAtATimeWithoutACallback" })
        {
            var result = Explore(Target(method, kind));
            Assert.True(result.BugFound == null, $"{method}: {result.ErrorReport}");
            Assert.Equal(0, result.AbortedIterations);
            WithoutFray.Run(Target(method, kind));
        }
    }

    [Theory]
    [InlineData("OnlyATokenEndsTheWait")]
    [InlineData("AJoinGivesUp")]
    public void TimePassesWithoutThreadsThatWait(string method)
    {
        // At first, Fray waits for a while in reality as well, because others may need their time.
        var result = Explore(Target(method), iterations: 100);
        Assert.True(result.BugFound == null, result.ErrorReport);
        WithoutFray.RunWithTimeouts(Target(method));
    }

    [Fact]
    public void ALibraryCanGiveUp()
    {
        foreach (var kind in new[] { "Monitor", "SemaphoreSlim" })
        {
            var result = Explore(Target("AnAttemptIsInTime", kind));
            Assert.True(result.BugFound == null, $"{kind}: {result.ErrorReport}");
            WithoutFray.RunWithTimeouts(Target("AnAttemptIsInTime", kind));
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnInterruptReachesALibrary(string kind)
    {
        var target = Target("OnlyAnInterruptEndsTheWait", kind);
        var result = Explore(target);
        Assert.True(result.BugFound == null, result.ErrorReport);
        WithoutFray.Run(target);
    }

    [Fact]
    public void AStaticConstructorCanKeepOthersOut()
    {
        Action TargetFor(Type type) => _fixture.Assembly.GetType("Fray.TargetCode.LibraryLockTargets")!
            .GetMethod("AStaticConstructorTakesSomeTime")!.MakeGenericMethod(type).CreateDelegate<Action>();
        // Only the first execution with each of the types matters.
        foreach (var type in new[] { typeof(sbyte), typeof(short), typeof(int), typeof(long) })
        {
            var result = Explore(TargetFor(type), iterations: 1);
            Assert.True(result.BugFound == null, result.ErrorReport);
            Assert.InRange(result.ElapsedMilliseconds, 0, 4_000);
        }
        WithoutFray.Run(TargetFor(typeof(string)));
    }

    // -----------------------------------------------------------------
    // Libraries that need some time
    // -----------------------------------------------------------------

    /// <summary>No timeout of the test elapses earlier than in reality, and no loop gives up.</summary>
    [Theory]
    [InlineData("Join")]
    [InlineData("Loop")]
    [InlineData("LoopWithYield")]
    [InlineData("LoopWithSleep")]
    [InlineData("LoopWithTimeout")]
    [InlineData("Timer")]
    public void SlowCallsAreInTime(string how)
    {
        var target = Target<Action<Action, string>>("SomebodyWaitsForASlowCall");
        foreach (var call in new Action[] { () => Thread.Sleep(300), () => SpinWait.SpinUntil(() => false, 300) })
        {
            var result = Explore(() => target(call, how), iterations: 5);
            Assert.True(result.BugFound == null, result.ErrorReport);
            Assert.Equal(0, result.AbortedIterations);
        }
        WithoutFray.RunWithTimeouts(() => target(() => Thread.Sleep(20), how));
    }

    /// <summary>The loop only takes more steps than it gets.</summary>
    [Fact]
    public void ALoopThatWaitsForALibraryIsNoLivelock()
    {
        var target = Target<Action<Action, string>>("SomebodyWaitsForASlowCall");
        var result = FrayTestRunner.Run(() => target(() => Thread.Sleep(500), "Loop"), new FrayConfiguration
        {
            Iterations = 1,
            Seed = 42,
            MaxScheduledSteps = 500,
            ReportLivelocks = true,
        });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(1, result.AbortedIterations);
    }

    /// <summary>In a replay, the same thread is away at the same time, even if the library is faster or slower now.</summary>
    [Theory]
    [InlineData(150, 0)]
    [InlineData(150, 20)]
    [InlineData(0, 150)]
    public void AReplayDoesNotDependOnTheSpeedOfALibrary(int milliseconds, int millisecondsOfReplay)
    {
        var target = Target<Action<Action>>("SomebodyLooksDuringACall");
        var time = milliseconds;
        FindsAndReplays(() => target(() => Thread.Sleep(time)), "Somebody was busy.", prepare: isReplay =>
            time = isReplay ? millisecondsOfReplay : milliseconds);
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    private static void FindsAndReplays(Action target, string message, SchedulerKind scheduler = SchedulerKind.Random,
        Action<bool>? prepare = null)
    {
        var reports = Directory.CreateTempSubdirectory("fray-");
        try
        {
            prepare?.Invoke(false);
            var exploration = FrayTestRunner.Run(target, new FrayConfiguration
            {
                Iterations = 500,
                Seed = 42,
                Scheduler = scheduler,
                ReportDirectory = reports.FullName,
            });
            Assert.True(exploration.BugFound?.Message == message, $"{scheduler}: {exploration.ErrorReport}");

            prepare?.Invoke(true);
            var replay = FrayTestRunner.Run(target, FrayConfiguration.Replay(exploration.ReportPath!));
            Assert.True(replay.ReplayDivergence == null, $"{scheduler}: {replay.ReplayDivergence}");
            Assert.Equal(message, replay.BugFound?.Message);
        }
        finally
        {
            reports.Delete(recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void FindsWhatHappensAfterALock(string kind)
    {
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos, SchedulerKind.Surw })
        {
            FindsAndReplays(Target("TwoLibrariesDoNotKnowEachOther", kind), "An update was lost.", scheduler);
            FindsAndReplays(Target("TheOtherOneIsFaster", kind), "The other one was faster.", scheduler);
            FindsAndReplays(Target("TheFirstOneGoesOn", kind), "The first one was faster.", scheduler);
        }
    }

    [Fact]
    public void FindsDeadlocksWithALibrary()
    {
        FindsDeadlock(Target("DeadlockInALog"), timeoutMs: 2_000);
        // .NET notices that somebody waits for a lock. So this does not take until the end of the time limit.
        var result = FindsDeadlock(Target("DeadlockWithALibrary", "Monitor"), timeoutMs: 60_000);
        Assert.InRange(result.ElapsedMilliseconds, 0, 40_000);
    }

    /// <summary>The threads could also just wait for a server. So Fray gives them as much time as it can.</summary>
    [Fact]
    public void FindsDeadlocksThatDoNotLookLikeOne()
    {
        var result = FindsDeadlock(Target("DeadlockWithALibrary", "SemaphoreSlim"), timeoutMs: 2_000);
        Assert.Contains("Not rewritten: ", result.ErrorReport);
        FindsDeadlock(Target("DeadlockWithALibrary", "SpinLock"), timeoutMs: 2_000);
        FindsDeadlock(Target("DeadlockOfTwoLibraries"), timeoutMs: 2_000);
    }

    /// <summary>As the first request of all, for example.</summary>
    [Fact]
    public void AVerySlowCallIsNoDeadlock()
    {
        var target = Target<Action<Action, string>>("SomebodyWaitsForASlowCall");
        var exclusive = Exclusive.With("SemaphoreSlim");
        var result = Explore(() => exclusive.Run(() => target(() => Thread.Sleep(7_000), "")), iterations: 1);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    private static FrayResult FindsDeadlock(Action target, int timeoutMs)
    {
        var result = Explore(target, iterations: 500, timeoutMs: timeoutMs);
        Assert.True(result.BugFound is DeadlockException, $"{result.BugFound}");
        Assert.Contains(", in code that Fray does not control", result.ErrorReport);
        Assert.Contains("Libraries can hold locks while they call the test.", result.ErrorReport);
        return result;
    }
}
