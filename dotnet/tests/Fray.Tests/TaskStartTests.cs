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

    private static FrayResult Explore(Action target, SchedulerKind scheduler = SchedulerKind.Pos) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42, Scheduler = scheduler });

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
    [InlineData("AYieldKeepsItsPlaceInTheLoop")]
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
    [InlineData("AssumesThatNobodyElseStartsTheTask", "Start may not be called")]
    [InlineData("CountsOnTheThreadPool", "Lost update")]
    [InlineData("FailsOnTheThreadPool", "Nobody handles this.")]
    [InlineData("RunsTwoTasksAtATime", "Lost update")]
    [InlineData("WritersRunTogether", "They ran together.")]
    [InlineData("AsyncCodeLeavesItsScheduler", "Lost update")]
    [InlineData("TwoContinuationsCount", "Lost update")]
    [InlineData("AssumesThatItRunsElsewhere", "It ran here.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void EverySchedulerLetsTasksWait(SchedulerKind scheduler) =>
        Assert.Contains("It was canceled.", Explore(Target("AssumesThatTheTaskHasStarted"), scheduler).BugFound?.Message);

    [Theory]
    [InlineData("WaitsForAnEventOfTheSameScheduler")]
    [InlineData("CompletesATaskWithinALock")]
    public void FindsDeadlocks(string method) =>
        Assert.IsType<DeadlockException>(Explore(Target(method)).BugFound);

    /// <summary>Like that of a library which runs its tasks a moment later, on threads that Fray does not know.</summary>
    private sealed class LibraryScheduler : TaskScheduler
    {
        protected override void QueueTask(Task task) => new Thread(() => TryExecuteTask(task)).UnsafeStart();

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    }

    private Action<T> Target<T>(string method) =>
        _fixture.Assembly.GetType("Fray.TargetCode.TaskStartTargets")!.GetMethod(method)!
            .CreateDelegate<Action<T>>();

    // This assembly is not rewritten, just like a library.

    /// <summary>But their threads run code of the test.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WaitsForSchedulersOfLibraries(bool allowsUncontrolledThreads)
    {
        var target = Target<TaskScheduler>("WaitsForATaskOn");
        var result = FrayTestRunner.Run(() => target(new LibraryScheduler()), new FrayConfiguration
        {
            Iterations = 20,
            Seed = 42,
            AllowUncontrolledThreads = allowsUncontrolledThreads,
        });
        Assert.Equal(allowsUncontrolledThreads ? null : typeof(UncontrolledThreadException), result.BugFound?.GetType());
    }

    [Fact]
    public void WaitsForContinuationsOfTheirTasks()
    {
        var target = Target<Task>("WaitsForAContinuationOf");
        var result = Explore(() => target(Task.Delay(1)));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>Otherwise, a library would start its own tasks on Fray's scheduler.</summary>
    [Fact]
    public void LibrariesFindTheDefaultScheduler()
    {
        var target = Target<Action>("RunsInEveryKindOfTask");
        var result = Explore(() => target(() => Assert.Same(TaskScheduler.Default, TaskScheduler.Current)));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }
}
