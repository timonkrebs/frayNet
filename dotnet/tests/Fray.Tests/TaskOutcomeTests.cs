using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that starts tasks with <c>Task.Run</c> and waits for them in different ways.</summary>
public class TaskOutcomeTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public TaskOutcomeTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string type, string method) =>
        _fixture.Assembly.GetType($"Fray.TargetCode.{type}")!.GetMethod(method)!.CreateDelegate<Action>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("TaskRunTargets", "AsyncDelegatesRunToTheirEnd")]
    [InlineData("TaskRunTargets", "AsyncLockedUpdate")]
    [InlineData("TaskRunTargets", "EndsLikeItsDelegate")]
    [InlineData("TaskRunTargets", "CanBeCanceledWithAToken")]
    [InlineData("TaskRunTargets", "EitherRunsOrIsCanceled")]
    [InlineData("TaskRunTargets", "RejectsMissingDelegates")]
    [InlineData("TaskRunTargets", "TasksKnowTheirContext")]
    [InlineData("TaskRunTargets", "WaitingForSeveralTasksKeepsTheirExceptions")]
    [InlineData("TaskRunTargets", "WhenAllCollectsExceptionsAsTheyOccur")]
    [InlineData("TaskRunTargets", "ContinuationsRunWhateverHappened")]
    [InlineData("AwaiterTargets", "WaitsForEveryKindOfTask")]
    [InlineData("AwaiterTargets", "ThrowsTheOriginalException")]
    [InlineData("AwaiterTargets", "ForcedYield")]
    [InlineData("AwaiterTargets", "AnInterruptEndsTheWait")]
    public void BehavesLikeInDotNet(string type, string method)
    {
        var result = Explore(Target(type, method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        // The same code without Fray.
        Target(type, method)();
    }

    [Theory]
    [InlineData("AsyncLostUpdate", "Lost update")]
    [InlineData("AssumesThatACanceledTaskHasRun", "It has not run.")]
    [InlineData("AssumesThatACanceledTaskHasNotRun", "It has run.")]
    public void FindsRacesOfTasks(string method, string message) =>
        Assert.Contains(message, Explore(Target("TaskRunTargets", method)).BugFound?.Message);

    [Theory]
    [InlineData("BlocksForever")]
    [InlineData("WaitsForItself")]
    public void FindsDeadlocks(string method) =>
        Assert.IsType<DeadlockException>(Explore(Target("AwaiterTargets", method)).BugFound);
}
