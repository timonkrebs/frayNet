using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Threads that wait in a loop until another one has done something. Every scheduler lets this one do it.</summary>
public class SpinWaitTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public SpinWaitTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) =>
        _fixture.Assembly.GetType("Fray.TargetCode.SpinWaitTargets")!.GetMethod(method)!.CreateDelegate<Action>();

    [Theory]
    [InlineData("CountsItsSpins")]
    [InlineData("RejectsWrongArguments")]
    [InlineData("SaysWhetherTheConditionIsTrue")]
    [InlineData("SpinsOnce")]
    [InlineData("SpinsWithoutASleep")]
    [InlineData("SpinsUntil")]
    [InlineData("SpinsWithATimeout")]
    [InlineData("SpinsForSomeIterations")]
    [InlineData("InterruptsEndIt")]
    [InlineData("AnotherThreadInterruptsIt")]
    [InlineData("GivesUpUnderALockOfNet")]
    [InlineData("TakesTurnsWithEmptyLoops")]
    [InlineData("TakesTurnsAndYields")]
    [InlineData("TakesTurnsAndSleepsForNoTime")]
    [InlineData("TakesTurnsAndSpins")]
    [InlineData("GetsTwoLocksInAnyOrder")]
    [InlineData("ALockThatSpinsExcludesOthers")]
    [InlineData("AStackWithoutLocksLosesNothing")]
    public void BehavesLikeInDotNet(string method)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var result = FrayTestRunner.Run(Target(method),
                new FrayConfiguration { Iterations = 30, Seed = 42, Scheduler = scheduler });
            Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
            Assert.True(result.AbortedIterations == 0, $"{scheduler}: {result.AbortedIterations} executions were cut off.");
        }

        WithoutFray.RunWithTimeouts(Target(method));
    }

    /// <summary>In reality, it depends on the machine.</summary>
    [Theory]
    [InlineData("OnlyLongWaitsTakeTime")]
    [InlineData("GivesUpBeforeItAsksAgain")]
    public void TakesAsLongAsItShould(string method)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var result = FrayTestRunner.Run(Target(method),
                new FrayConfiguration { Iterations = 5, Seed = 42, Scheduler = scheduler });
            Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
            Assert.True(result.AbortedIterations == 0, $"{scheduler}: {result.AbortedIterations} executions were cut off.");
        }
    }

    /// <summary>The others need 200 steps. It should not take many more, no matter how long a round of the loop is.</summary>
    [Theory]
    [InlineData("AsksWithoutWaiting", 1_000)]
    [InlineData("WorksInTheMeantime", 6_000)]
    [InlineData("WorksALotInTheMeantime", 15_000)]
    [InlineData("ManyWaitTogether", 1_600)]
    public void OthersGetTheirShare(string method, int maxSteps)
    {
        var target = Target(method);
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var steps = Steps.CountEach(target, new FrayConfiguration { Iterations = 30, Seed = 42, Scheduler = scheduler });
            Assert.True(steps.Max() <= maxSteps, $"{scheduler}: An execution has taken {steps.Max()} steps.");
        }

        WithoutFray.RunWithTimeouts(target);
    }

    /// <summary><c>[FrayFact]</c> relies on this when it reports an endless loop with one of these schedulers.</summary>
    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pos)]
    public void WhoeverWorksGetsALargeShare(SchedulerKind scheduler)
    {
        // An equal one would be a quarter.
        var result = FrayTestRunner.Run(Target("WaitForAFieldDuringALotOfWork"), new FrayConfiguration
        {
            Iterations = 30, Seed = 42, Scheduler = scheduler, MaxScheduledSteps = 2_000 * 6, ReportLivelocks = true,
        });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);
    }

    /// <summary>This scheduler explores nothing, but prefers the thread that waits.</summary>
    [Theory]
    [InlineData("ReactsInTheMeantime", "It has reacted.")]
    [InlineData("SeesEveryState", "It has seen all of them.")]
    public void WaitersLookAgainAfterEveryStepOfOthers(string method, string message)
    {
        var result = FrayTestRunner.Run(Target(method),
            new FrayConfiguration { Iterations = 1, Scheduler = SchedulerKind.Fifo });
        Assert.Equal(message, result.BugFound?.GetBaseException().Message);
    }

    [Theory]
    [InlineData("LeavesTheLockTooEarly", "An increment is missing.")]
    [InlineData("GivesUpAfterAFewRounds", "It gave up.")]
    public void FindsRaces(string method, string message)
    {
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos })
        {
            var result = FrayTestRunner.Run(Target(method),
                new FrayConfiguration { Iterations = 1_000, Seed = 42, Scheduler = scheduler });
            Assert.Equal(message, result.BugFound?.Message);
        }
    }
}
