using System.Diagnostics;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>What the clocks of .NET show to a test, and when loops end that look at them.</summary>
public class TimeTests : IClassFixture<RewrittenAssemblyFixture>
{
    private static readonly SchedulerKind[] Schedulers = Enum.GetValues<SchedulerKind>();

    private readonly RewrittenAssemblyFixture _fixture;

    public TimeTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.TimeTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target, SchedulerKind scheduler = SchedulerKind.Pos, int iterations = 100) =>
        FrayTestRunner.Run(target, new FrayConfiguration
        {
            // This one takes several times as long.
            Iterations = scheduler == SchedulerKind.Surw ? Math.Max(2, iterations / 5) : iterations,
            Seed = 42,
            Scheduler = scheduler,
            IterationTimeoutMs = 20_000,
        });

    private static void AssertPasses(FrayResult result, SchedulerKind scheduler)
    {
        Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
        Assert.True(result.AbortedIterations == 0, $"{scheduler}: {result.AbortedIterations} executions were cut off.");
    }

    public static TheoryData<string> Clocks => new()
    {
        "DateTimeUtcNow", "DateTimeNow", "DateTimeOffsetUtcNow", "DateTimeOffsetNow", "TickCount", "TickCount64",
        "Timestamp", "Timestamps", "Elapsed", "ElapsedMilliseconds", "ElapsedTicks", "ElapsedWithoutPauses",
        "SystemUtcNow", "SystemLocalNow", "SystemTimestamp", "SystemTimestamps", "OwnUtcNow", "OwnLocalNow", "OwnTimestamp",
        "InheritedUtcNow", "InheritedLocalNow", "InheritedTimestamp", "ThroughADelegate", "OnAnotherThread", "InAnAsyncMethod",
    };

    [Theory]
    [MemberData(nameof(Clocks))]
    [InlineData("SinceAnEarlierIteration")]
    public void ASleepTakesAsLongAsItShould(string clock)
    {
        var measure = Target<Func<Action, TimeSpan>>(clock);
        foreach (var (ignoresOrder, scheduler) in new[]
                 { (true, SchedulerKind.Random), (true, SchedulerKind.Pct), (false, SchedulerKind.Random) })
        {
            var result = FrayTestRunner.Run(
                // Work takes no time, but every look at a clock takes a moment.
                () => Assert.InRange(measure(() => FrayThread.Sleep(300)).TotalMilliseconds, 300, 301),
                new FrayConfiguration
                {
                    Iterations = 50,
                    Seed = 42,
                    Scheduler = scheduler,
                    IgnoreTimedBlock = ignoresOrder,
                    VirtualClock = !ignoresOrder,
                });
            AssertPasses(result, scheduler);
        }
    }

    [Theory]
    [MemberData(nameof(Clocks))]
    public void ClocksCanBeReal(string clock)
    {
        var measure = Target<Func<Action, TimeSpan>>(clock);
        // Some of them only move every 16 milliseconds.
        WithoutFray.Run(() => Assert.True(measure(() => Thread.Sleep(50)).TotalMilliseconds > 30));

        // The same goes for a test that wants to wait.
        var result = FrayTestRunner.Run(() =>
        {
            var start = Stopwatch.GetTimestamp();
            Assert.True(measure(() => FrayThread.Sleep(50)).TotalMilliseconds > 30);
            Assert.True(Stopwatch.GetElapsedTime(start).TotalMilliseconds > 30);
        }, new FrayConfiguration { Iterations = 2, Seed = 42, IgnoreTimedBlock = false });
        AssertPasses(result, SchedulerKind.Random);

        // Whoever does not want to wait can still have them.
        result = FrayTestRunner.Run(
            () => Assert.InRange(measure(() => FrayThread.Sleep(3_600_000)).TotalMinutes, 0, 10),
            new FrayConfiguration { Iterations = 2, Seed = 42, RealClocks = true });
        AssertPasses(result, SchedulerKind.Random);
    }

    [Theory]
    [InlineData("TheClocksAgree")]
    [InlineData("StopwatchesKnowTheirState")]
    [InlineData("TimeNeverGoesBackwards")]
    [InlineData("ALibraryHasTheSameTime")]
    [InlineData("ALibraryLooksAtTheClockUnderItsLock")]
    [InlineData("ALibraryCreatesObjectsUnderItsLock")]
    [InlineData("ALibraryCallsTheTestUnderItsLock")]
    [InlineData("ALibraryChangesItsTimers")]
    [InlineData("TimersKnowWhenTheyHaveElapsed")]
#if NET9_0_OR_GREATER
    [InlineData("GuidsGrowWithTheTime")]
#endif
    [InlineData("CachesForgetAfterSomeTime")]
    [InlineData("AWaitWithADeadlineLastsLongEnough")]
    [InlineData("AWaitWithADeadlineEnds")]
    public void BehavesLikeInDotNet(string method)
    {
        var target = Target<Action>(method);
        foreach (var scheduler in Schedulers)
        {
            AssertPasses(Explore(target, scheduler), scheduler);
        }

        WithoutFray.RunWithTimeouts(target);
    }

    [Theory]
    [InlineData("WorksForASecond")]
    [InlineData("TwoThreadsWorkForASecond")]
    [InlineData("WorksAsynchronouslyForASecond")]
    [InlineData("WaitsAsynchronouslyForASecond")]
    [InlineData("WorksNextToOneThatDoesNotStop")]
    [InlineData("WorksUntilAMethodSaysThatItIsOver")]
    [InlineData("WaitsForShortMoments")]
    [InlineData("DoesNotGiveUpTooEarly")]
    [InlineData("ALibraryCallsCodeThatWaits")]
    [InlineData("WaitsForOneThingAfterAnother")]
    [InlineData("EndsWhenNothingHappensForSomeTime")]
    [InlineData("EndsWhenOthersHaveDoneNothingForSomeTime")]
    [InlineData("GivesUpInTheEnd")]
    public void LoopsEndAfterSomeTime(string method)
    {
        var target = Target<Action>(method);
        foreach (var scheduler in Schedulers)
        {
            AssertPasses(Explore(target, scheduler, iterations: 30), scheduler);
        }

        WithoutFray.RunWithTimeouts(target);
    }

    /// <summary>Fray cannot do anything about the time that this takes.</summary>
    [Theory]
    [InlineData("ALibraryWaitsInALoop")]
    [InlineData("ALibrarySleepsInALoop")]
    public void LoopsOfALibraryEnd(string method)
    {
        var target = Target<Action>(method);
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct })
        {
            AssertPasses(Explore(target, scheduler, iterations: 2), scheduler);
        }

        WithoutFray.Run(target);
    }

    [Theory]
    [InlineData("WorksForAMinute")]
    [InlineData("SleepsNextToALongLoop")]
    [InlineData("FailsForAMinute")]
    [InlineData("StaticConstructorsLookAtTheClock")]
    [InlineData("AnEarlierExecutionHasStartedIt")]
    [InlineData("TheNextExecutionBeginsLater")]
    [InlineData("EveryLookTakesAMoment")]
    [InlineData("NoTimePassesAfterALoop")]
    [InlineData("NoTimePassesAfterTheLastRound")]
    [InlineData("WaitsForAMomentAfterAMinute")]
    [InlineData("WaitsForWorkAfterALoop")]
    [InlineData("ALibraryWaitsForAMinute")]
    public void AlsoPasses(string method)
    {
        // Without Fray, they take long, or the time in a static field could still be to come. Or it depends on the machine.
        var target = Target<Action>(method);
        foreach (var scheduler in Schedulers)
        {
            AssertPasses(Explore(target, scheduler), scheduler);
        }
    }

    /// <summary>They would end some time, so that this is no bug.</summary>
    [Theory]
    [InlineData("SpinsForDays")]
    [InlineData("WorksForDays")]
    [InlineData("WaitsForDays")]
    public void LongLoopsAreNoLivelocks(string method)
    {
        var result = FrayTestRunner.Run(Target<Action>(method),
            new FrayConfiguration { Iterations = 1, MaxScheduledSteps = 2_000, ReportLivelocks = true });
        Assert.Null(result.ErrorReport);
        Assert.Equal(1, result.AbortedIterations);
    }

    [Fact]
    public void FindsLivelocksAfterATimedLoop()
    {
        var result = FrayTestRunner.Run(Target<Action>("WaitsForever"),
            new FrayConfiguration { Iterations = 1, MaxScheduledSteps = 2_000, ReportLivelocks = true });
        Assert.IsType<LivenessException>(result.BugFound);
    }

    /// <summary>
    /// Fray finds a library in the stack trace. As soon as .NET optimizes the code, methods can be missing there. That takes
    /// some time, so every way is tried often.
    /// </summary>
    [Fact]
    public void NobodyElseRunsWhileALibraryHoldsItsLock()
    {
#if DEBUG
        const int iterations = 40; // Nothing gets optimized.
#else
        const int iterations = 400;
#endif
        var target = Target<Action<Action<string, bool, Type?>>>("LooksAtTheClockInManyWays");
        var looks = new List<(string Way, bool HasSwitched, string? Caller)>();
        var result = Explore(() => target((way, hasSwitched, caller) => looks.Add((way, hasSwitched, caller?.Name))),
            SchedulerKind.Random, iterations);
        AssertPasses(result, SchedulerKind.Random);

        var ways = looks.GroupBy(look => look.Way).ToList();
        Assert.Equal(37, ways.Count);
        Assert.All(ways, way => Assert.Equal(iterations, way.Count()));
        Assert.All(ways, way => Assert.InRange(way.Count(look => look.HasSwitched),
            way.Key.StartsWith("own ") ? iterations / 4 : 0, way.Key.StartsWith("own ") ? iterations : 0));
        // Whatever Fray calls itself cannot vanish.
        Assert.All(looks.Where(look => !look.Way.StartsWith("own ") && !look.Way.Contains(".NET")),
            look => Assert.Equal((look.Way, "LibraryCode"), (look.Way, look.Caller)));
    }

    [Theory]
    [InlineData(false, 200)]
    [InlineData(true, 0)]
    public void ManyLooksAreTreatedLikeAFew(bool isUnderALock, int minSwitches)
    {
        var target = Target<Action<bool, Action<bool>>>("LooksAtTheClockVeryOften");
        var switches = 0;
        var result = Explore(() => target(isUnderALock, hasSwitched => switches += hasSwitched ? 1 : 0),
            SchedulerKind.Random, iterations: 1);
        AssertPasses(result, SchedulerKind.Random);
        Assert.InRange(switches, minSwitches, isUnderALock ? 0 : 500);
    }

    /// <summary>A test must not depend on the speed of the machine.</summary>
    [Fact]
    public void NoTimePassesWhileALibraryWorks() =>
        AssertPasses(Explore(Target<Action>("ALibraryTakesALotOfTime"), SchedulerKind.Random, iterations: 2), SchedulerKind.Random);

    /// <summary>A loop looks at them a lot more often than there are steps.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LoopsEndWithRealClocks(bool sleepsForReal)
    {
        var result = FrayTestRunner.Run(Target<Action>("WaitsForShortMoments"), new FrayConfiguration
        {
            Iterations = 2,
            MaxScheduledSteps = 100,
            ReportLivelocks = true,
            RealClocks = !sleepsForReal,
            IgnoreTimedBlock = !sleepsForReal,
        });
        AssertPasses(result, SchedulerKind.Random);
    }

    [Fact]
    public void LoopsBeginAnew() =>
        AssertPasses(Explore(Target<Action>("LoopsBeginAnew"), SchedulerKind.Random, iterations: 5), SchedulerKind.Random);

    [Theory]
    [InlineData("UsesTheTimeAsAUniqueNumber", "Both have the same number.")]
    [InlineData("LogsWithoutOrder", "The second entry is older.")]
    [InlineData("LooksAtTheClockTooLate", "It was already done.")]
    public void FindsRaces(string method, string message)
    {
        var target = Target<Action>(method);
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos })
        {
            // It does not matter that this assembly is not rewritten.
            Assert.Contains(message, Explore(() => target(), scheduler, iterations: 1_000).BugFound?.Message);
        }
    }

    [Fact]
    public void AReplayHappensAtTheSameTime()
    {
        var target = Target<Action>("FailsAtACertainTime");
        var directory = Directory.CreateTempSubdirectory("fray-time-");
        try
        {
            foreach (var scheduler in Schedulers)
            {
                var failure = FrayTestRunner.Run(target, new FrayConfiguration
                {
                    Seed = 42,
                    Scheduler = scheduler,
                    ReportDirectory = Path.Combine(directory.FullName, scheduler.ToString()),
                });
                Assert.NotNull(failure.ReportPath);
                for (var i = 0; i < 2; i++)
                {
                    var replay = FrayTestRunner.Run(target, FrayConfiguration.Replay(failure.ReportPath));
                    Assert.Null(replay.ReplayDivergence);
                    Assert.Equal(failure.BugFound!.Message, replay.BugFound?.Message);
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>It begins at an earlier time, but whatever follows must not.</summary>
    [Fact]
    public void AReplayDoesNotTurnBackTheClock()
    {
        var look = Target<Func<DateTime>>("LooksAtTheClock");
        var latest = DateTime.MinValue;
        void Fail() => throw new InvalidOperationException($"{look():O}");
        void Sleep()
        {
            Assert.True(look() > latest, "The clock has been turned back.");
            FrayThread.Sleep(3_600_000);
            latest = look();
        }

        var directory = Directory.CreateTempSubdirectory("fray-time-");
        try
        {
            var failure = FrayTestRunner.Run(Fail, new FrayConfiguration { ReportDirectory = directory.FullName });
            AssertPasses(Explore(Sleep), SchedulerKind.Pos);
            var replay = FrayTestRunner.Run(Fail, FrayConfiguration.Replay(failure.ReportPath!));
            Assert.Equal(failure.BugFound!.Message, replay.BugFound?.Message);
            AssertPasses(Explore(Sleep), SchedulerKind.Pos);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void TimePassesFromOneIterationToTheNext()
    {
        var look = Target<Func<DateTime>>("LooksAtTheClock");
        var latest = DateTime.UtcNow;
        var result = Explore(() =>
        {
            var start = look();
            Assert.True(start > latest);
            FrayThread.Sleep(1_000);
            latest = look();
            Assert.InRange((latest - start).TotalMilliseconds, 1_000, 1_001);
        });

        AssertPasses(result, SchedulerKind.Pos);
    }

    [Fact]
    public void OtherThreadsSeeTheRealTime()
    {
        var look = Target<Func<DateTime>>("LooksAtTheClock");
        var result = FrayTestRunner.Run(() =>
        {
            FrayThread.Sleep(3_600_000);
            var others = DateTime.MinValue;
            // This assembly is not rewritten.
            var thread = new Thread(() => others = look());
            thread.Start();
            thread.Join();
            Assert.InRange(others, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
            Assert.True(look() > others.AddMinutes(59));
        }, new FrayConfiguration { Iterations = 3, AllowUncontrolledThreads = true });

        AssertPasses(result, SchedulerKind.Random);
        Assert.InRange(look(), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
    }
}
