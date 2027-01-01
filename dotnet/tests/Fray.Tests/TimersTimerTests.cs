using Fray.Core;
using Fray.Interception;
using Xunit;
using Timer = System.Timers.Timer;

namespace Fray.Tests;

/// <summary>Rewritten code that uses <see cref="Timer"/>, whose ticks are events.</summary>
public class TimersTimerTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public TimersTimerTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.TimersTimerTargets")!.GetMethod(method)!
            .CreateDelegate<TDelegate>();

    private Action Target(string method) => Target<Action>(method);

    private static FrayResult Explore(Action target, int iterations = 200) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = iterations, Seed = 42 });

    [Theory]
    [InlineData("EveryWayToStartATimer")]
    [InlineData("TicksAgainAndAgain")]
    [InlineData("DoesNotTick")]
    [InlineData("AHandlerKnowsWhoHasStartedTheTimer")]
    [InlineData("SettingsMatterAtOnce")]
    [InlineData("HandlersCanRunElsewhere")]
    [InlineData("AFailingHandlerDoesNotStopTheTimer")]
    [InlineData("RejectsWhatDotNetRejects")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    /// <summary>This program would take too long without Fray.</summary>
    [Fact]
    public void TicksComeInTime()
    {
        var result = Explore(Target("TicksInTime"));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Theory]
    [InlineData("CountsWithoutALock", "Lost update")]
    [InlineData("HandlersOverlap", "Two handlers run at the same time.")]
    [InlineData("AssumesThatStopWaits", "It was used although it is closed.")]
    [InlineData("AssumesThatTheHandlerIsOver", "The handler has not ended yet.")]
    [InlineData("FailsInAnAsyncHandler", "Failed in a handler.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Fact]
    public void ATimerDoesNotHideADeadlock()
    {
        var result = Explore(Target("WaitsNextToAHeartbeat"));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Contains("If one of them waits for a later tick, this is a false alarm.", result.ErrorReport);
    }

    /// <summary>.NET swallows whatever a handler throws, even if it is Fray that complains.</summary>
    [Fact]
    public void TheReportNamesWhatFrayHasRejected()
    {
        static async Task WaitForever() => await new TaskCompletionSource().Task;
        var uncontrolled = WaitForever();
        var use = Target<Action<Task>>("WaitsInAHandler");
        var result = Explore(() => use(uncontrolled));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.StartsWith("This may be a false alarm. This exception was thrown, but somebody has caught it: " +
            "Fray: cannot wait for TimersTimerTests.TheReportNamesWhatFrayHasRejected, because", result.ErrorReport);

        // Otherwise, the report names it anyway.
        result = Explore(() => ControlledTask.Wait(uncontrolled));
        Assert.StartsWith("Fray cannot check this test. Error: NotSupportedException: Fray: cannot wait for TimersTimerTests.",
            result.ErrorReport);
        // Nothing has gone wrong, for example because the test has a plan for that.
        Assert.Null(Explore(() => Assert.Throws<NotSupportedException>(() => ControlledTask.Wait(uncontrolled))).BugFound);
    }

    /// <summary>Fray takes over once the test uses the timer. Until then it is a real one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATimerCanBeOlderThanTheTest(bool isRewritten)
    {
        var use = Target<Action<Timer>>("StartedLongAgo");
        for (var i = 0; i < 20; i++)
        {
            using var ticked = new ManualResetEventSlim();
            var timer = isRewritten ? Target<Func<ManualResetEventSlim, Timer>>("CreateFor")(ticked) : CreateFor(ticked);
            Assert.True(ticked.Wait(TimeSpan.FromSeconds(30)));
            var result = Explore(() => use(timer), iterations: 1);
            Assert.True(result.BugFound == null, result.ErrorReport);
        }
    }

    private static Timer CreateFor(ManualResetEventSlim ticked)
    {
        var timer = new Timer(1);
        timer.Elapsed += (_, _) => ticked.Set();
        timer.Start();
        return timer;
    }
}
