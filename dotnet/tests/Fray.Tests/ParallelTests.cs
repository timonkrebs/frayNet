using System.Collections.Concurrent;
using Fray.Core;
using Fray.Interception;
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
    [InlineData("AThreadTakesMoreAndMoreItems")]
    [InlineData("PartitionersCloseTheirSource")]
    [InlineData("OneThreadKeepsTheOrder")]
    [InlineData("ThreadsAreLimited")]
    [InlineData("SeveralThreadsMeet")]
    [InlineData("ThreadsBeginAtDifferentIterations")]
    [InlineData("LocalValuesAddUp")]
    [InlineData("BreakRunsWhatComesBefore")]
    [InlineData("StopEndsTheLoop")]
    [InlineData("LoopsCloseTheirSource")]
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
    [InlineData("AsyncLoopsTakeNothingAfterTheEnd")]
    [InlineData("LoopsRunOnTheirScheduler")]
    [InlineData("LoopsStartTasksUntilTheEnd")]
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

    /// <summary>The second thread begins in the middle, or earlier if there are more than two.</summary>
    [Fact]
    public void ThereAreTwoToFourProcessors()
    {
        var first = new HashSet<int>();
        var result = FrayTestRunner.Run(() => ControlledParallel.For(0, 120, () => true, (i, _, isFirst) =>
        {
            if (isFirst)
            {
                first.Add(i);
            }
            return false;
        }, _ => { }), new FrayConfiguration { Iterations = 50, Seed = 42 });
        Assert.Null(result.BugFound);
        Assert.Superset(new HashSet<int> { 0, 60, 40, 30 }, first);
        Assert.DoesNotContain(24, first);
    }

    /// <summary>Otherwise, a failure could not be replayed on another machine.</summary>
    [Fact]
    public void SchedulersDoNotAskTheMachineEither()
    {
        var levels = new HashSet<int>();
        var result = FrayTestRunner.Run(
            () => levels.Add(ControlledConcurrentExclusiveSchedulerPair.Create().ConcurrentScheduler
                .MaximumConcurrencyLevel),
            new FrayConfiguration { Iterations = 50, Seed = 42 });
        Assert.Null(result.BugFound);
        Assert.Equal(new HashSet<int> { 2, 3, 4 }, levels);
    }

    /// <summary>This assembly is not rewritten, just like a library.</summary>
    [Fact]
    public void AsyncLoopsWaitForTasksOfLibraries()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var tasks = new ConcurrentBag<Task>();
            ControlledTask.Wait(ControlledParallel.ForAsync(0, 5, (_, _) =>
            {
                var task = Task.Delay(1);
                tasks.Add(task);
                return new ValueTask(task);
            }));
            Assert.Equal(5, tasks.Count(task => task.IsCompleted));
        }, new FrayConfiguration { Iterations = 20, Seed = 42 });
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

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
    [InlineData("ChangesASetItGoesThrough", "HashSet<int>.Add", "HashSet<int>.Enumerator.MoveNext")]
    public void FindsUnsafeCollections(string method, string first, string second)
    {
        var bug = Assert.IsType<CollectionRaceException>(Explore(Target(method)).BugFound);
        Assert.Contains(first, bug.Message);
        Assert.Contains(second, bug.Message);
    }

    [Fact]
    public void FindsDeadlocks() => Assert.IsType<DeadlockException>(Explore(Target("HoldsTheLockOfTheBody")).BugFound);
}
