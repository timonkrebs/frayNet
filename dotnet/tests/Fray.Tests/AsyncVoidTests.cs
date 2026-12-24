using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with <c>async void</c> methods and a <see cref="SynchronizationContext"/>.</summary>
public class AsyncVoidTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public AsyncVoidTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => _fixture.Assembly.GetType("Fray.TargetCode.AsyncVoidTargets")!
        .GetMethod(method)!.CreateDelegate<Action>();

    private static FrayResult Explore(Action target, bool ignoreExceptions = false) => FrayTestRunner.Run(target,
        new FrayConfiguration { Iterations = 300, Seed = 42, IgnoreUnhandledExceptions = ignoreExceptions });

    [Theory]
    [InlineData("GoesOnAfterEveryAwait")]
    [InlineData("RunsLikeAnyOtherMethodUntilItWaits")]
    [InlineData("EveryHandlerRuns")]
    [InlineData("HandlesTheTicksOfATimer")]
    [InlineData("MayStillWaitAtTheEnd")]
    [InlineData("AContextKnowsWhenAllHaveEnded")]
    [InlineData("StaysInItsLoop")]
    [InlineData("ALoopGetsTheExceptions")]
    [InlineData("EveryWayToPost")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        if (method != "MayStillWaitAtTheEnd")
        {
            WithoutFray.Run(Target(method));
        }
    }

    [Theory]
    [InlineData("AssumesThatTheHandlersHaveEnded", "A handler has not ended yet.")]
    [InlineData("HandlersOverlap", "Lost update")]
    [InlineData("TriesToCatchTheException", "Nobody catches this.")]
    [InlineData("TriesToCatchAnEarlyException", "Nobody catches this.")]
    [InlineData("FailsWithinAContext", "Nobody catches this.")]
    [InlineData("EndsWithinABrokenContext", "It cannot end.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Fact]
    public void ReportsAllThatFailsAtTheSameTime()
    {
        var bug = Assert.IsType<AggregateException>(Explore(Target("FailsWithinABrokenContext")).BugFound);
        Assert.Equal(new[] { "Nobody catches this.", "Nothing can be posted." },
            bug.InnerExceptions.Select(inner => inner.Message));
    }

    [Fact]
    public void FindsDeadlocks() =>
        Assert.IsType<DeadlockException>(Explore(Target("WaitsWithinItsLoop")).BugFound);

    /// <summary>Like those of any other thread.</summary>
    [Theory]
    [InlineData("TriesToCatchTheException")]
    [InlineData("TriesToCatchAnEarlyException")]
    [InlineData("FailsWithinAContext")]
    [InlineData("FailsWithinABrokenContext")]
    public void UnhandledExceptionsCanBeIgnored(string method)
    {
        var result = Explore(Target(method), ignoreExceptions: true);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(300, result.Iterations);
    }
}
