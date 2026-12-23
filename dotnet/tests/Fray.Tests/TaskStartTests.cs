using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that starts and continues tasks in all possible ways, also on its own schedulers.</summary>
public class TaskStartTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public TaskStartTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) =>
        (_fixture.Assembly.GetType("Fray.TargetCode.TaskStartTargets")!.GetMethod(method) ??
            _fixture.Assembly.GetType("Fray.TargetCode.ContinuationTargets")!.GetMethod(method)!)
        .CreateDelegate<Action>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("EveryWayToStartANewTask")]
    [InlineData("EveryWayToCreateATask")]
    [InlineData("AFactoryHasDefaults")]
    [InlineData("ATaskEndsLikeInDotNet")]
    [InlineData("ATaskIsStartedOnce")]
    [InlineData("RunsRightHere")]
    [InlineData("OnlyLongRunningTasksHaveTheirOwnThread")]
    [InlineData("StartRejectsWhatDotNetRejects")]
    [InlineData("AParentWaitsForItsChildren")]
    [InlineData("AParentFailsWithItsChildren")]
    [InlineData("UnwrapsAsyncCode")]
    [InlineData("EveryWayToUseTheThreadPool")]
    [InlineData("RunsOneTaskAtATime")]
    [InlineData("WritersRunAlone")]
    [InlineData("WaitsForATaskOfTheSameScheduler")]
    [InlineData("WaitsForAllTasksOfTheSameScheduler")]
    [InlineData("ADelayIsContinuedOnAnotherScheduler")]
    [InlineData("ADelayIsCanceledOnAnotherScheduler")]
    [InlineData("AsyncCodeStaysOnItsScheduler")]
    [InlineData("AsyncCodeStaysInItsLoop")]
    [InlineData("EveryWayToContinueATask")]
    [InlineData("EveryWayToContinueATaskWithAResult")]
    [InlineData("RunsOnlyForSomeOutcomes")]
    [InlineData("ACancellationReplacesTheContinuation")]
    [InlineData("AContinuationRunsWhereItIsToldTo")]
    [InlineData("AWaitingThreadDoesNotWaitForContinuations")]
    [InlineData("AParentWaitsForAContinuation")]
    [InlineData("ContinueWithRejectsWhatDotNetRejects")]
    [InlineData("UnwrapEndsLikeTheInnerTask")]
    [InlineData("AChainKeepsItsOrder")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Theory]
    [InlineData("WaitsForAnUnattachedChild", "The child is still running.")]
    [InlineData("ForgetsToUnwrap", "It has not ended yet.")]
    [InlineData("CountsOnTheThreadPool", "Lost update")]
    [InlineData("FailsOnTheThreadPool", "Nobody handles this.")]
    [InlineData("RunsTwoTasksAtATime", "Lost update")]
    [InlineData("WritersRunTogether", "Torn read")]
    [InlineData("AsyncCodeLeavesItsScheduler", "Lost update")]
    [InlineData("TwoContinuationsCount", "Lost update")]
    [InlineData("AssumesThatItRunsElsewhere", "It ran here.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Theory]
    [InlineData("WaitsForAnEventOfTheSameScheduler")]
    [InlineData("CompletesATaskWithinALock")]
    public void FindsDeadlocks(string method) =>
        Assert.IsType<DeadlockException>(Explore(Target(method)).BugFound);

    /// <summary>Like that of a library which runs its tasks a moment later, on threads that Fray does not know.</summary>
    private sealed class LibraryScheduler : TaskScheduler
    {
        protected override void QueueTask(Task task)
        {
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    }

    /// <summary>The scheduler is in this assembly, which is not rewritten.</summary>
    [Fact]
    public void DoesNotWaitForSchedulersOfLibraries()
    {
        var target = _fixture.Assembly.GetType("Fray.TargetCode.TaskStartTargets")!.GetMethod("WaitsForATaskOn")!
            .CreateDelegate<Action<TaskScheduler>>();
        var result = Explore(() => target(new LibraryScheduler()));
        Assert.IsType<NotSupportedException>(result.BugFound);
    }
}
