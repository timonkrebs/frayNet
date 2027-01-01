using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that cancels, and that waits until something is canceled.</summary>
public class CancellationTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public CancellationTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.CancellationTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("CallbacksRunWhereTheSourceIsCanceled")]
    [InlineData("EveryWayToRegisterACallback")]
    [InlineData("CallbacksMayFail")]
    [InlineData("ContextOfCallbacks")]
    [InlineData("DisposingARegistrationWaitsForItsCallback")]
    [InlineData("TheEndOfABlockWaitsForTheCallback")]
    [InlineData("AwaitsTheEndOfACallback")]
    [InlineData("DisposingALinkedSourceWaitsForItsCallbacks")]
    [InlineData("UnregisteringDoesNotWait")]
    [InlineData("CallbacksMayDisposeEverything")]
    [InlineData("LinkedSources")]
    [InlineData("SourcesCancelThemselves")]
    [InlineData("SourcesKeepGoing")]
    [InlineData("DisposedSourcesHaveNoTimer")]
    [InlineData("AResetSourceIsNotCanceled")]
    [InlineData("CallbacksRunElsewhere")]
    [InlineData("RejectsWhatDotNetRejects")]
    [InlineData("LoopsEndOnceCanceled")]
    [InlineData("LoopsEndInTime")]
    [InlineData("WaitsWithATokenCanSucceed")]
    [InlineData("WaitsWithATokenCanTimeOut")]
    [InlineData("WaitsWithACanceledToken")]
    [InlineData("DelaysEndOnceCanceled")]
    [InlineData("WaitsAsynchronously")]
    [InlineData("HandlesOfTokens")]
    [InlineData("TestsCanHaveTheirOwnTime")]
    [InlineData("PromisesEndInEveryWay")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Fact]
    public void WaitsEndOnceCanceled()
    {
        var target = Target<Action<Action<Thread>>>("WaitsEndOnceCanceled");
        var result = Explore(() => target(_ => { }));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    /// <summary>Fray does not know the thread that runs the callback.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisposingARegistrationWaitsForThreadsOfOthers(bool isAsynchronous)
    {
        using var hasStarted = new SemaphoreSlim(0);
        void Start(Action cancel)
        {
            new Thread(() => cancel()).Start();
            hasStarted.Wait();
        }
        void Work()
        {
            hasStarted.Release();
            Thread.Sleep(20);
        }
        var target = Target<Action<bool, Action<Action>, Action>>("DisposingARegistrationWaitsForThreadsOfOthers");
        var result = FrayTestRunner.Run(() => target(isAsynchronous, Start, Work),
            new FrayConfiguration { Iterations = 5, Seed = 42, AllowUncontrolledThreads = true });
        Assert.True(result.BugFound == null, result.ErrorReport);

        WithoutFray.Run(() => target(isAsynchronous, Start, Work));
    }

    [Theory]
    [InlineData("AssumesThatItIsAlreadyCanceled", "Not canceled yet.")]
    [InlineData("AssumesThatTheCallbackHasEnded", "The callback has not ended yet.")]
    [InlineData("AssumesThatTheCallbackHasRun", "The callback has not run yet.")]
    [InlineData("AssumesThatCancelAsyncWaits", "The callback has not run yet.")]
    [InlineData("AssumesThatUnregisteringWaits", "The callback is still running.")]
    [InlineData("AssumesThatNobodyCancelsInBetween", "Canceled in between.")]
    [InlineData("AssumesThatTheDelayEndsWithTheCancellation", "The delay is not over yet.")]
    [InlineData("AssumesThatTheWorkIsFasterThanItsTimeout", "The timeout was faster.")]
    [InlineData("DisposesASourceThatIsStillUsed", "The CancellationTokenSource has been disposed.")]
    [InlineData("FailsOnATimer", "Failed on a timer.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Theory]
    [InlineData("DisposesARegistrationWithinTheLockOfItsCallback")]
    [InlineData("NobodyCancels")]
    [InlineData("NobodyCancelsTheDelay")]
    public void FindsDeadlocks(string method) =>
        Assert.IsType<DeadlockException>(Explore(Target(method)).BugFound);
}
