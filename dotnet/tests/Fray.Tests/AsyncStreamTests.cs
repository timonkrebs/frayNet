using System.Reflection;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with async iterators and <c>await foreach</c>.</summary>
public class AsyncStreamTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public AsyncStreamTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(_fixture.Assembly, method);

    private static TDelegate Target<TDelegate>(Assembly assembly, string method) where TDelegate : Delegate =>
        assembly.GetType("Fray.TargetCode.AsyncStreamTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 200, Seed = 42 });

    [Theory]
    [InlineData("EveryItemArrivesInOrder")]
    [InlineData("RunsWhenSomebodyWantsAnItem")]
    [InlineData("StreamsContainStreams")]
    [InlineData("EveryLoopStartsAnew")]
    [InlineData("CleansUp")]
    [InlineData("PassesExceptionsOn")]
    [InlineData("CanBeCanceled")]
    [InlineData("EveryWayToWaitForAnItem")]
    [InlineData("OnlyAnAwaitWaits")]
    [InlineData("WaitsLikeAnyOtherCollection")]
#if NET10_0_OR_GREATER
    [InlineData("LinqGoesThroughAStream")]
#endif
    [InlineData("AParallelLoopGoesThroughAStream")]
    [InlineData("EachItemStartsWithTheLocalsOfTheCaller")]
    [InlineData("StaysOnItsScheduler")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Theory]
    [InlineData("LoopsShareAVariable", "Not every number is unique")]
    [InlineData("TwoReadTheSameItem", "The items are 2, 2.")]
    [InlineData("AssumesThatTheItemIsThere", "The item is not there yet.")]
    [InlineData("AssumesThatNothingIsMissing", "An item is missing.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    /// <summary>Even if Fray does not control accesses to memory.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void FindsBugsAtTheEnd(bool fails, bool controlsMemory)
    {
        var target = Target<Action<bool>>(controlsMemory ? _fixture.Assembly : _fixture.CallsOnlyAssembly,
            "AssumesThatTheStreamHasEnded");
        Assert.Contains("The stream has not ended yet.", Explore(() => target(fails)).BugFound?.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FindsLoopsThatShareAnIterator(bool leaveEarly)
    {
        var target = Target<Action<bool>>(_fixture.Assembly, "OneThreadStartsTwoLoops");
        Assert.NotNull(Explore(() => target(leaveEarly)).BugFound);
    }

    /// <summary>These need rare schedules, and usually there is an exception instead.</summary>
    [Theory]
    [InlineData("AssumesThatBothLoopsGetTheItem", "A loop has missed the item.")]
    [InlineData("AssumesThatBothLoopsEnd", "Deadlock")]
    public void FindsWhatGoesWrongWithoutAnException(string method, string message)
    {
        var result = FrayTestRunner.Run(Target(method), new FrayConfiguration
        {
            Iterations = 5000,
            Seed = 42,
            Scheduler = SchedulerKind.Pct,
            IgnoreUnhandledExceptions = true,
        });
        Assert.Contains(message, result.BugFound?.Message);
    }

    [Fact]
    public void FindsASecondCallerOfAnEnumerator() => Assert.NotNull(Explore(Target("TwoWantTheNextItem")).BugFound);

    [Fact]
    public void FindsDeadlocks() =>
        Assert.IsType<DeadlockException>(Explore(Target("WaitsForTheEndOfTheLoop")).BugFound);
}
