using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>
/// Threads that only stop once somebody tells them to do so after some time, although time does not pass while threads
/// work. A timeout for work that takes many steps does not elapse in spite of that.
/// </summary>
public class StressTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public StressTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.StressTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static void AssertPasses(FrayResult result, string context)
    {
        Assert.True(result.BugFound == null, $"{context}: {result.ErrorReport}");
        Assert.True(result.AbortedIterations == 0, $"{context}: {result.AbortedIterations} executions were cut off.");
    }

    /// <param name="method">The example.</param>
    /// <param name="maxSteps">
    /// Whoever looks at a clock gives the others more time, and so does somebody who has to wait very often.
    /// </param>
    [Theory]
    [InlineData("UntilASleepIsOver")]
    [InlineData("UntilADelayIsOver")]
    [InlineData("UntilAnAwaitedDelayIsOver")]
    [InlineData("UntilTheOnlyDelayIsOver")]
    [InlineData("UntilManySleepsAreOver")]
    [InlineData("UntilASleepIsOverAfterAWait")]
    [InlineData("UntilASleepIsOverAfterAWaitInALoop")]
    [InlineData("UntilASleepIsOverNextToALoopAfterAWait", 60_000)]
    [InlineData("UntilASleepIsOverNextToAConsumer")]
    [InlineData("UntilASleepIsOverNextToASlowConsumer")]
    [InlineData("UntilASleepIsOverNextToAWaitInVain")]
    [InlineData("UntilASleepIsOverNextToAnIdleTimer", 60_000)]
    [InlineData("UntilASleepIsOverNextToATimerThatIsRestarted", 60_000)]
    [InlineData("UntilASleepIsOverNextToADebouncedTask", 60_000)]
    [InlineData("UntilASleepIsOverNextToAWatchdog", 60_000)]
    [InlineData("UntilASleepIsOverNextToTimeouts", 60_000)]
    [InlineData("UntilASleepIsOverUnderALock")]
    [InlineData("UntilACancelableSleepIsOver")]
    [InlineData("UntilATimerTicks")]
    [InlineData("UntilATimerTicksThatWasPutOff")]
    [InlineData("UntilATimerHasTickedOften", 60_000)]
    [InlineData("UntilATimersTimerElapses")]
    [InlineData("UntilATokenIsCanceled")]
    [InlineData("UntilALinkedTokenIsCanceled")]
    [InlineData("UntilATokenThrows")]
    [InlineData("UntilATokenIsCanceledAfterASleep")]
    [InlineData("UntilAStopwatchSaysSo", 100_000)]
    [InlineData("UntilTheirOwnStopwatchSaysSo", 100_000)]
    [InlineData("UntilAllOfThemWork")]
    public void ThreadsStop(string method, int maxSteps = 30_000)
    {
        var target = Target<Func<TimeSpan, int>>(method);
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var steps = Steps.CountEach(() => { target(TimeSpan.FromSeconds(5)); }, new FrayConfiguration
            {
                // This one takes several times as long.
                Iterations = scheduler == SchedulerKind.Surw ? 2 : 4,
                Seed = 42,
                Scheduler = scheduler,
                MaxScheduledSteps = maxSteps,
            });
            // Only the first ones wait for a long time until they are sure that the threads do not stop on their own.
            Assert.True(steps.Count == 2 || steps[^1] < maxSteps / 2,
                $"{scheduler}: They have taken {string.Join(", ", steps)} steps.");
        }

        WithoutFray.Run(patience => { target(TimeSpan.FromMilliseconds(2 * patience)); });
    }

    /// <summary>
    /// Time passes after half of the steps. Neither the timeout of a wait that is over nor another sleep, which has only
    /// just begun, is in its way.
    /// </summary>
    [Theory]
    [InlineData("UntilASleepIsOverAfterAWait")]
    [InlineData("UntilASleepIsOverThatBeginsLater")]
    public void TimePassesAfterHalfOfTheSteps(string method)
    {
        var target = Target<Func<TimeSpan, int>>(method);
        var steps = Steps.CountEach(() => { target(TimeSpan.FromSeconds(5)); },
            new FrayConfiguration { Iterations = 1, Seed = 42, MaxScheduledSteps = 30_000 });
        Assert.InRange(steps[0], 15_000, 16_000);
    }

    /// <summary>Time only passes with the rounds of the loop, so that it does not give up too early.</summary>
    [Fact]
    public void ThreadsStopNextToALoopThatWaits()
    {
        var target = Target<Func<TimeSpan, int>>("UntilASleepIsOverUnlessAStopwatchIsFaster");
        foreach (var scheduler in new[] { SchedulerKind.Fifo, SchedulerKind.Random, SchedulerKind.Pct })
        {
            AssertPasses(FrayTestRunner.Run(() => { target(TimeSpan.FromSeconds(5)); },
                new FrayConfiguration { Iterations = 4, Seed = 42, Scheduler = scheduler }), scheduler.ToString());
        }

        WithoutFray.Run(patience => { target(TimeSpan.FromMilliseconds(2 * patience)); });
    }

    [Theory]
    [InlineData("LongWorkIsFasterThanATimeout")]
    [InlineData("LongWorkIsFasterThanADelay")]
    [InlineData("LongWorkIsFasterThanACancellation")]
    [InlineData("LongWorkIsFasterThanAWaitingLoop")]
    [InlineData("LongWorkIsFasterThanAWaitingLoopNextToASleep")]
    [InlineData("LongWorkIsFasterThanASleepingLoopNextToASleep")]
    public void NoTimeoutElapses(string method)
    {
        var target = Target<Action>(method);
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var result = FrayTestRunner.Run(target, new FrayConfiguration
            {
                Iterations = 5,
                Seed = 42,
                Scheduler = scheduler,
                // Whoever sleeps would wake up after half of them. A loop that waits needs some for itself.
                MaxScheduledSteps = method.Contains("Loop") ? 20_000 : 8_000,
            });
            AssertPasses(result, scheduler.ToString());
        }

        WithoutFray.RunWithTimeouts(target);
    }

    /// <summary>
    /// A thread that sleeps would wake up after half of the steps, but the timeout comes first, and that has more time.
    /// </summary>
    [Theory]
    [InlineData("WaitsForATask")]
    [InlineData("WaitsForTasks")]
    [InlineData("WaitsForAThread")]
    [InlineData("WaitsForAHandle")]
    [InlineData("WaitsForAnEvent")]
    [InlineData("WaitsForASemaphore")]
    [InlineData("WaitsForACountdown")]
    [InlineData("WaitsForABarrier")]
    [InlineData("WaitsForAnItem")]
    [InlineData("WaitsForRoom")]
    [InlineData("WaitsForACondition")]
    [InlineData("WaitsForAPulse")]
    [InlineData("WaitsForALock")]
    [InlineData("WaitsForAReader")]
    [InlineData("WaitsForWorkWithAPause")]
    public void NoTimeoutElapsesBeforeTheEndOfASleep(string method)
    {
        var target = Target<Action>(method);
        // The work takes a bit more than half of the steps. The thread that looks again and again needs some as well.
        var maxSteps = method == "WaitsForACondition" ? 56_000 : 11_000;
        foreach (var scheduler in new[] { SchedulerKind.Fifo, SchedulerKind.Pct })
        {
            AssertPasses(FrayTestRunner.Run(target,
                new FrayConfiguration { Iterations = 20, Seed = 42, Scheduler = scheduler, MaxScheduledSteps = maxSteps }),
                scheduler.ToString());
        }

        WithoutFray.RunWithTimeouts(target);
    }

    /// <summary>After even more steps, nobody can tell whether the work ever ends.</summary>
    [Fact]
    public void ATimeoutDoesNotHoldUpTimeForever()
    {
        var result = FrayTestRunner.Run(Target<Action>("WaitsForTasks"),
            new FrayConfiguration { Iterations = 1, Seed = 42, MaxScheduledSteps = 8_000 });
        Assert.Equal("Gave up.", result.BugFound?.Message);
    }

    [Theory]
    [InlineData("LongWorkIsFasterThanItsOwnToken")]
    [InlineData("LongWorkWithManyMeasurementsIsFasterThanATimeout")]
    [InlineData("LongWorkIsFasterThanASleep")]
    [InlineData("WaitsForWorkAfterAPauseNextToALoop")]
    public void OthersCanDoALotBeforeTimePasses(string method)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            AssertPasses(FrayTestRunner.Run(Target<Action>(method),
                new FrayConfiguration { Iterations = 5, Seed = 42, Scheduler = scheduler }), scheduler.ToString());
        }
    }

    /// <summary>The timeout has waited for too long, too, but it keeps its time if something else ends.</summary>
    [Fact]
    public void ALatePauseDoesNotShortenATimeout() =>
        AssertPasses(FrayTestRunner.Run(Target<Action>("WaitsForWorkAfterALatePauseNextToALoop"),
            new FrayConfiguration { Iterations = 1, Seed = 42 }), "Random");

    [Theory]
    [InlineData("LongWorkIsFasterThanALateSleep")]
    [InlineData("LongWorkWithPausesIsFasterThanASleep")]
    [InlineData("LongWorkBetweenTheEndsOfSleepsIsFastEnough", 100_000)]
    [InlineData("WorkWithMeasurementsIsFasterThanATimeoutAfterAPause")]
    public void TimePassesAfterManyStepsWithoutAPause(string method, int maxSteps = 40_000)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            // Half of the steps are many. The later executions would not be that patient.
            var result = FrayTestRunner.Run(Target<Action>(method),
                new FrayConfiguration { Iterations = 1, Seed = 42, Scheduler = scheduler, MaxScheduledSteps = maxSteps });
            AssertPasses(result, scheduler.ToString());
        }
    }

    [Fact]
    public void OthersCanDoALotWithoutALimitAsWell() => AssertPasses(FrayTestRunner.Run(Target<Action>("LongWorkIsFasterThanASleep"),
        new FrayConfiguration { Iterations = 5, Seed = 42, MaxScheduledSteps = 0 }), "Without a limit");

    [Fact]
    public void FindsABugInAStressTest()
    {
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos })
        {
            var result = FrayTestRunner.Run(Target<Action>("IncrementsWithoutALock"),
                new FrayConfiguration { Iterations = 50, Seed = 42, Scheduler = scheduler });
            Assert.Equal("An increment is missing.", result.BugFound?.Message);
        }
    }

    /// <summary>It is not a thread's turn only because it has waited for something else than that for a long time.</summary>
    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    public void FindsABugAfterALongWait(SchedulerKind scheduler)
    {
        var result = FrayTestRunner.Run(Target<Action>("ExpectsTheOtherOneToGetTheLock"),
            new FrayConfiguration { Iterations = 50, Seed = 42, Scheduler = scheduler, MaxScheduledSteps = 5_000 });
        Assert.Equal("It was too slow.", result.BugFound?.Message);
    }

    /// <summary>It runs again in the same process, where the static constructor does not.</summary>
    [Theory]
    [InlineData("UntilASleepIsOverAfterASetup", SchedulerKind.Random)]
    [InlineData("UntilASleepIsOverAfterTheSetupOfTheLastThread", SchedulerKind.Fifo)]
    public void AReplayDoesNotNeedTheStaticConstructor(string method, SchedulerKind scheduler)
    {
        var target = Target<Func<TimeSpan, int>>(method);
        AssertRepeatable(() => target(TimeSpan.FromHours(1)), scheduler);
    }

    /// <summary>The scheduler always prefers the thread that waits.</summary>
    [Fact]
    public void AReplayWithAnotherLimitWaitsForTheSameTurn() =>
        AssertRepeatable(Target<Func<int>>("UntilItIsTheTurnOfAnotherThread"), SchedulerKind.Fifo, maxSteps: 20_000);

    private static void AssertRepeatable(Func<int> target, SchedulerKind scheduler, int maxSteps = 100_000)
    {
        void Test() => throw new InvalidOperationException($"They have done {target()}.");
        var directory = Directory.CreateTempSubdirectory("fray-stress-");
        try
        {
            var failure = FrayTestRunner.Run(Test, new FrayConfiguration
            {
                Iterations = 1,
                Seed = 42,
                Scheduler = scheduler,
                ReportDirectory = directory.FullName,
            });
            var configuration = FrayConfiguration.Replay(failure.ReportPath!);
            configuration.MaxScheduledSteps = maxSteps;
            var replay = FrayTestRunner.Run(Test, configuration);
            Assert.Null(replay.ReplayDivergence);
            Assert.Equal(failure.BugFound!.Message, replay.BugFound?.Message);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("UntilASleepIsOver")]
    [InlineData("UntilManySleepsAreOver")]
    [InlineData("UntilATokenIsCanceled")]
    public void LaterExecutionsAreLessPatient(string method)
    {
        var target = Target<Func<TimeSpan, int>>(method);
        var totals = new List<int>();
        var directory = Directory.CreateTempSubdirectory("fray-stress-");
        try
        {
            void Test()
            {
                totals.Add(target(TimeSpan.FromHours(1)));
                if (totals.Count >= 10)
                {
                    throw new InvalidOperationException($"They have done {totals[^1]}.");
                }
            }

            var failure = FrayTestRunner.Run(Test,
                new FrayConfiguration { Iterations = 20, Seed = 42, ReportDirectory = directory.FullName });
            Assert.Equal(10, failure.Iterations);
            Assert.True(totals[0] > 4_000, $"The first ones had to stop after {totals[0]}.");
            Assert.InRange(totals[1], totals[0] / 8, totals[0] / 2);
            Assert.InRange(totals[^1], 100, 1_000);

            // It has not learned that by itself.
            var replay = FrayTestRunner.Run(Test, FrayConfiguration.Replay(failure.ReportPath!));
            Assert.Null(replay.ReplayDivergence);
            Assert.Equal(failure.BugFound!.Message, replay.BugFound?.Message);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
