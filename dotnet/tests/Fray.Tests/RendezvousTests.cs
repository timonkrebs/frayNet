using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with a <see cref="CountdownEvent"/> or a <see cref="Barrier"/>.</summary>
public class RendezvousTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public RendezvousTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private T Target<T>(string method) where T : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.RendezvousTargets")!.GetMethod(method)!.CreateDelegate<T>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("WaitsForEverySignal")]
    [InlineData("EveryWaitForACountdownEnds")]
    [InlineData("CountsLikeInDotNet")]
    [InlineData("TheHandleFollowsTheCountdown")]
    [InlineData("NobodyIsAheadByMoreThanAPhase")]
    [InlineData("EverybodyHearsOfAFailure")]
    [InlineData("WhoeverGivesUpHasNotArrived")]
    [InlineData("AnInterruptedThreadHasArrived")]
    [InlineData("ParticipantsComeAndGo")]
    [InlineData("OthersWaitForTheEndOfTheAction")]
    [InlineData("ItIsTooLateToGiveUpDuringTheAction")]
    [InlineData("ABarrierRejectsWhatDotNetRejects")]
    [InlineData("NobodyWaitsForADisposedBarrier")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Fact]
    public void TheWaitForACountdownEndsOnceCanceled()
    {
        var target = Target<Action<Action<Thread>>>("TheWaitForACountdownEndsOnceCanceled");
        var result = Explore(() => target(_ => { }));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    [Theory]
    [InlineData("CountsTheOthersTooLate", "of 2 threads are done")]
    [InlineData("ASignalDuringTheResetEndsTheNextWait", "3 signals are missing.")]
    [InlineData("TwoResetsAtTheSameTime", ", and then with ")]
    [InlineData("AResetBringsBackTheOldCount", "It was reset once more.")]
    [InlineData("AResetForgetsASignal", "The signal has been forgotten.")]
    [InlineData("ReadsBothCountsDuringAReset", "The next reset would bring back the old count.")]
    [InlineData("WaitsDuringAReset", "It did not wait for the signals.")]
    [InlineData("WaitsDuringTheLastSignal", "It is over, and yet others have to wait.")]
    [InlineData("DisposesTheCountdownDuringAReset", "It has failed, and yet it has changed the count.")]
    [InlineData("OneThreadTooMany", "exceeded the total number of registered participants")]
    [InlineData("CountsSomebodyWhoGivesUp", "Somebody has arrived.")]
    public void FindsRaces(string method, string failure) =>
        Assert.Contains(failure, Explore(Target(method)).BugFound?.Message);

    [Fact]
    public void AnyThreadCanSendTheLastSignal()
    {
        var target = Target<Action<Action<CountdownEvent>>>("SomebodyElseSendsTheLastSignal");
        var result = FrayTestRunner.Run(() => target(countdown =>
        {
            var thread = new Thread(() => countdown.Signal());
            thread.Start();
            thread.Join();
        }), new FrayConfiguration { Iterations = 10, AllowUncontrolledThreads = true });
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void FindsAnActionThatNeverEnds()
    {
        var result = FrayTestRunner.Run(Target("TheActionNeverEnds"),
            new FrayConfiguration { Iterations = 1, MaxScheduledSteps = 1000, ReportLivelocks = true });
        Assert.IsType<LivenessException>(result.BugFound);
    }

    [Theory]
    [InlineData("StartsAgainTooEarly", true)]
    [InlineData("ASignalDuringTheResetIsLost", true)]
    [InlineData("OneThreadLeavesEarly", false)]
    public void FindsDeadlocks(string method, bool waitsForSignal)
    {
        var result = Explore(Target(method));
        Assert.IsType<DeadlockException>(result.BugFound);
        // A participant can only be another thread of the test, a signal can come from anywhere.
        Assert.Equal(waitsForSignal, result.ErrorReport!.Contains("false alarm"));
    }
}
