using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with the loops of <see cref="Parallel"/>.</summary>
public class ParallelTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public ParallelTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => _fixture.Assembly.GetType("Fray.TargetCode.ParallelTargets")!
        .GetMethod(method)!.CreateDelegate<Action>();

    private static FrayResult Explore(Action target, int iterations = 200) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = iterations, Seed = 42 });

    [Theory]
    [InlineData("ForCallsTheBodyOnceEach")]
    [InlineData("ForEachCallsTheBodyOnceEach")]
    [InlineData("PartitionersCallTheBodyOnceEach")]
    [InlineData("PartitionsShareTheirSource")]
    [InlineData("OneThreadKeepsTheOrder")]
    [InlineData("ThreadsAreLimited")]
    [InlineData("SeveralThreadsMeet")]
    [InlineData("LocalValuesAddUp")]
    [InlineData("BreakRunsWhatComesBefore")]
    [InlineData("StopEndsTheLoop")]
    [InlineData("StopAndBreakExcludeEachOther")]
    [InlineData("CollectsExceptions")]
    [InlineData("LoopsCanBeCanceled")]
    [InlineData("BodiesCanNoticeTheCancellation")]
    [InlineData("InvokeCallsEachActionOnce")]
    [InlineData("InvokeCollectsExceptions")]
    [InlineData("AsyncLoopsCallTheBodyOnceEach")]
    [InlineData("AsyncLoopsReadChannels")]
    [InlineData("AsyncLoopsCollectExceptions")]
    [InlineData("AsyncLoopsCanBeCanceled")]
    [InlineData("LoopsRunOnTheirScheduler")]
    [InlineData("LoopsKeepTheContext")]
    [InlineData("LoopsCanBeNested")]
    [InlineData("RejectsWhatDotNetRejects")]
    public void BehavesLikeInDotNet(string method)
    {
        AssertPasses(method);
        WithoutFray.Run(Target(method));
    }

    private void AssertPasses(string method)
    {
        var result = Explore(Target(method), iterations: 50);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);
    }

    [Fact]
    public void MoreThreadsJoinIfAllOthersWait() => AssertPasses("AllIterationsMeet");

    [Theory]
    [InlineData("SumsUpWithoutALock", "lost")]
    [InlineData("SumsUpAsyncWithoutALock", "lost")]
    [InlineData("ChecksBeforeActing", "twice")]
    [InlineData("ReliesOnTheOrder", "Another one")]
    public void FindsRaces(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Theory]
    [InlineData("CollectsInAList", "List<int>.Add", "List<int>.Add")]
    [InlineData("ChangesWhatItGoesThrough", "List<int>.Add", "Parallel.ForEach")]
    public void FindsUnsafeCollections(string method, string first, string second)
    {
        var bug = Assert.IsType<CollectionRaceException>(Explore(Target(method)).BugFound);
        Assert.Contains(first, bug.Message);
        Assert.Contains(second, bug.Message);
    }

    [Fact]
    public void FindsDeadlocks() => Assert.IsType<DeadlockException>(Explore(Target("HoldsTheLockOfTheBody")).BugFound);
}
