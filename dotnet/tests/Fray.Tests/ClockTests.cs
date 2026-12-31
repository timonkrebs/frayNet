using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>When timeouts elapse, and what else can happen before.</summary>
public class ClockTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public ClockTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) =>
        _fixture.Assembly.GetType("Fray.TargetCode.ClockTargets")!.GetMethod(method)!.CreateDelegate<Action>();

    private static FrayResult Explore(Action target, SchedulerKind scheduler = SchedulerKind.Random) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42, Scheduler = scheduler });

    [Theory]
    [InlineData("LongEventWait")]
    [InlineData("LongHandleWait")]
    [InlineData("LongSemaphoreWait")]
    [InlineData("LongMonitorWait")]
    [InlineData("LongLockWait")]
    [InlineData("LongWaitDuringForgottenDelays")]
    [InlineData("LongJoin")]
    [InlineData("LongTaskWait")]
    [InlineData("ZeroTimeoutsDoNotWait")]
    public void BehavesLikeInDotNet(string method)
    {
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos })
        {
            var result = Explore(Target(method), scheduler);
            Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
            Assert.Equal(0, result.AbortedIterations);
        }

        WithoutFray.Run(Target(method));
    }

    [Theory]
    [InlineData("PollsADelay")]
    [InlineData("PollsAnEvent")]
    [InlineData("PollsAnEventByWaiting")]
    [InlineData("PollsASemaphore")]
    [InlineData("PollsASemaphoreAsynchronously")]
    [InlineData("PollsALazyValue")]
    [InlineData("PollsALock")]
    [InlineData("PollsAThread")]
    [InlineData("PollsAFieldAndYields")]
    [InlineData("PollsAnArrayAndSleepsForNoTime")]
    public void PollingLetsTimePass(string method)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var steps = Steps.CountEach(Target(method),
                new FrayConfiguration { Iterations = 300, Seed = 42, Scheduler = scheduler });
            // There are only ten milliseconds to wait for.
            Assert.True(steps.Max() <= 100, $"{scheduler}: An execution has taken {steps.Max()} steps.");
        }

        WithoutFray.Run(Target(method));
    }

    [Fact]
    public void AFailureEndsWhoeverWaitsForATimeout()
    {
        var result = FrayTestRunner.Run(Target("FailsWhileOthersPoll"), new FrayConfiguration
        {
            Iterations = 300,
            Seed = 42,
            ExploreMode = true,
        });

        Assert.Equal("Always fails.", result.BugFound?.Message);
        Assert.Equal(300, result.Iterations);
    }

    [Fact]
    public void ALoopWithATimeoutAheadIsNotAFinding()
    {
        var result = FrayTestRunner.Run(Target("SpinsUntilATimeoutElapses"), new FrayConfiguration
        {
            Iterations = 3,
            Seed = 42,
            MaxScheduledSteps = 1_000,
            ReportLivelocks = true,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(3, result.AbortedIterations);
    }

    [Theory]
    [InlineData("SleepsInsteadOfWaiting", "The other thread was not fast enough.")]
    [InlineData("ExpectsATimeout", "Got the pulse.")]
    [InlineData("ExpectsAPulse", "Missed the pulse.")]
    [InlineData("ExpectsTheTaskToBeCompleted", "The task is still running.")]
    [InlineData("ExpectsTheThreadToHaveEnded", "The thread is still running.")]
    [InlineData("ExpectsTheDelayToBeOver", "The delay is not over yet.")]
    [InlineData("ExpectsTheDelayNotToBeOver", "The delay is already over.")]
    [InlineData("ExpectsDelaysToEndInOrder", "The longer delay was faster.")]
    public void FindsRaces(string method, string message)
    {
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos })
        {
            Assert.Contains(message, Explore(Target(method), scheduler).BugFound?.Message);
        }
    }

    [Theory]
    [InlineData("SleepsInsteadOfWaiting")]
    [InlineData("ExpectsTheDelayToBeOver")]
    [InlineData("ExpectsTheDelayNotToBeOver")]
    [InlineData("ExpectsDelaysToEndInOrder")]
    public void VirtualClockKeepsTimeoutsInOrder(string method)
    {
        var result = FrayTestRunner.Run(Target(method), new FrayConfiguration
        {
            Iterations = 300,
            Seed = 42,
            IgnoreTimedBlock = false,
            VirtualClock = true,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }
}
