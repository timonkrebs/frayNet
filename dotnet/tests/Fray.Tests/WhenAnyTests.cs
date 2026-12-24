using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that waits for the first of several tasks, or for all of their results.</summary>
public class WhenAnyTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public WhenAnyTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.WhenAnyTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("EveryWayToFindTheFirst")]
    [InlineData("TheFirstInTheListHasPriority")]
    [InlineData("TheFirstCanFail")]
    [InlineData("HandlesOneAfterTheOther")]
    [InlineData("GivesUpInTime")]
    [InlineData("EnumeratesTheTasksOnce")]
    [InlineData("TheArrayCanChange")]
    [InlineData("TheArrayCanChangeMeanwhile")]
    [InlineData("TheEndOfATaskIsNoticedAtOnce")]
    [InlineData("ResultsKeepTheirOrder")]
    [InlineData("OneWithoutAResultIsEnough")]
    [InlineData("RejectsWhatDotNetRejects")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target<Action>(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target<Action>(method));
    }

    [Theory]
    [InlineData("AssumesThatAllHaveCompleted", "One of them is still running.")]
    [InlineData("TheOthersKeepRunning", "Lost update")]
    [InlineData("AssumesThatTheFirstOneIsFaster", "The second one was faster.")]
    [InlineData("AssumesThatTheOrderDecides", "The second one has won.")]
    [InlineData("TheTimeoutIsTooShort", "The work has timed out.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target<Action>(method)).BugFound?.Message);

    [Theory]
    [InlineData("NoneOfThemEverCompletes")]
    [InlineData("WaitsForNoneOfThem")]
    [InlineData("OneResultIsMissing")]
    public void FindsDeadlocks(string method) =>
        Assert.IsType<DeadlockException>(Explore(Target<Action>(method)).BugFound);

    /// <summary>This assembly is not rewritten, just like a library.</summary>
    [Fact]
    public void WaitsForTasksOfLibraries()
    {
        var pending = new TaskCompletionSource<int>().Task;
        foreach (var target in new Action[]
        {
            () => Target<Action<Task>>("FindsTheFirstOf")(pending),
            () => Target<Action<Task>>("WaitsForAnyOf")(pending),
            () => Target<Action<Task<int>>>("GetsAllResultsOf")(ThreadPoolTask()),
        })
        {
            var result = Explore(target);
            Assert.True(result.BugFound == null, result.ErrorReport);
        }

        static Task<int> ThreadPoolTask()
        {
            var source = new TaskCompletionSource<int>();
            ThreadPool.UnsafeQueueUserWorkItem(_ => source.SetResult(1), null);
            return source.Task;
        }
    }
}
