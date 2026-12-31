using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that uses <see cref="Timer"/>.</summary>
public class TimerTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public TimerTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.TimerTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private Action Target(string method) => Target<Action>(method);

    private static FrayResult Explore(Action target, int iterations = 200) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = iterations, Seed = 42 });

    [Theory]
    [InlineData("EveryWayToStartATimer")]
    [InlineData("TicksAgainAndAgain")]
    [InlineData("DoesNotTick")]
    [InlineData("StopsFromWithin")]
    [InlineData("ACallbackKnowsWhereItsTimerComesFrom")]
    [InlineData("OthersWaitForTheTimer")]
    [InlineData("TheClockOfATimeoutCanBeAnother")]
    [InlineData("ActiveTimersAreCounted")]
    [InlineData("RejectsWhatDotNetRejects")]
    [InlineData("NoCallbackAfterTheEnd")]
    [InlineData("ATimerEndsOnce")]
    [InlineData("EverybodyCanWaitForTheLastCallback")]
    [InlineData("OnlyTheFirstCanChooseHowToWait")]
    [InlineData("TheEndOfABlockCanLeaveTheScheduler")]
    [InlineData("AnybodyCanDisposeATimer")]
    [InlineData("EveryTimerHasItsOwnTime")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Theory]
    [InlineData("CountsWithoutALock", "Lost update")]
    [InlineData("TicksOverlap", "Two callbacks run at the same time.")]
    [InlineData("SlowCallbacksOverlap", "Two callbacks run at the same time.")]
    [InlineData("AssumesThatChangeIsFaster", "It has already ticked.")]
    [InlineData("AssumesThatDisposeIsFaster", "It has already ticked.")]
    [InlineData("AssumesThatAnEmptyBlockIsFaster", "It has already ticked.")]
    [InlineData("AssumesThatTheCallbackIsOver", "The callback has not ended yet.")]
    [InlineData("AssumesThatDisposeWaits", "disposed")]
    [InlineData("AssumesThatChangeWaits", "It ticks although it is stopped.")]
    [InlineData("AssumesThatTimersArePunctual", "The order is 21.")]
    [InlineData("FailsInACallback", "Failed in a callback.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Fact]
    public void FindsACallbackThatNeedsTheLockOfWhoeverWaitsForIt() =>
        Assert.IsType<DeadlockException>(Explore(Target("EndsWithinTheLockOfTheCallback")).BugFound);

    /// <summary>
    /// Otherwise, every test with a timer could run into callbacks that overlap.
    /// These programs would take too long without Fray.
    /// </summary>
    [Theory]
    [InlineData("RareTicksDoNotOverlap")]
    [InlineData("TheOldTimeIsForgotten")]
    public void TicksComeInTime(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>A timer never stops, so something always happens.</summary>
    [Theory]
    [InlineData("WaitsNextToAHeartbeat")]
    [InlineData("WaitsNextToABusyHeartbeat")]
    [InlineData("WaitsWithinTheLockOfAHeartbeat")]
    public void ATimerDoesNotHideADeadlock(string method)
    {
        var result = Explore(Target(method));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Contains("Blocked thread: fray-main", result.ErrorReport);
        Assert.Contains("If one of them waits for a later tick, this is a false alarm.", result.ErrorReport);
        Assert.InRange(result.ErrorReport!.Split('\n').Length, 1, 40);
        Assert.Equal(method == "WaitsWithinTheLockOfAHeartbeat", result.ErrorReport.Contains("more threads are blocked."));
    }

    [Fact]
    public void ATimerThatWasDisposedElsewhereDoesNotTick()
    {
        var result = Explore(Target("WaitsAfterTheLastBeat"));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.DoesNotContain("A timer kept ticking", result.ErrorReport);
    }

    /// <summary>The timer ticks more often than next to a deadlock.</summary>
    [Theory]
    [InlineData("GivesUpNextToAHeartbeat")]
    [InlineData("EveryTickMatters")]
    [InlineData("AMethodWaitsForEveryTick")]
    [InlineData("HelpsTheTimer")]
    public void ATimerCanTickForALongTime(string method)
    {
        var result = Explore(Target(method), iterations: 3);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);
    }

    /// <summary>Fray takes over once the test uses the timer. Until then it is a real one.</summary>
    [Fact]
    public void ATimerCanBeOlderThanTheTest()
    {
        using var ticked = new ManualResetEventSlim();
        var create = Target<Func<ManualResetEventSlim, Timer>>("CreateFor");
        var use = Target<Action<Timer, ManualResetEventSlim>>("StartAndWait");
        for (var i = 0; i < 20; i++)
        {
            ticked.Reset();
            var timer = create(ticked);
            Assert.True(ticked.Wait(TimeSpan.FromSeconds(30)));
            var result = Explore(() => use(timer, ticked), iterations: 1);
            Assert.True(result.BugFound == null, result.ErrorReport);
        }
    }

    /// <summary>This assembly is not rewritten, just like a library.</summary>
    [Fact]
    public void TimersOfLibrariesStayReal()
    {
        using var ticked = new ManualResetEventSlim();
        using var timer = new Timer(_ => ticked.Set());
        var start = Target<Action<Timer>>("StartOnce");
        var result = Explore(() => start(timer), iterations: 1);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.True(ticked.Wait(TimeSpan.FromSeconds(30)));
    }
}
