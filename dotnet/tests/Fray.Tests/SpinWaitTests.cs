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
    [InlineData("TakesTurnsWithEmptyLoops")]
    [InlineData("TakesTurnsAndYields")]
    [InlineData("TakesTurnsAndSleepsForNoTime")]
    [InlineData("TakesTurnsAndSpins")]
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

        WithoutFray.Run(Target(method));
    }

    [Fact]
    public void FindsRaces()
    {
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos })
        {
            var result = FrayTestRunner.Run(Target("LeavesTheLockTooEarly"),
                new FrayConfiguration { Iterations = 1_000, Seed = 42, Scheduler = scheduler });
            Assert.Equal("An increment is missing.", result.BugFound?.Message);
        }
    }
}
