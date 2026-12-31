using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that uses a mutex, events or a semaphore of the operating system.</summary>
public class WaitHandleTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public WaitHandleTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private T Target<T>(string method) where T : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.WaitHandleTargets")!.GetMethod(method)!.CreateDelegate<T>();

    private static FrayResult Explore(Action target, SchedulerKind scheduler = SchedulerKind.Random) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42, Scheduler = scheduler });

    /// <summary>Others may have to wait for as long as a thread has the mutex, but no longer.</summary>
    [Fact]
    public void FrayKnowsWhoHasTheMutex()
    {
        var target = Target<Action<Action<bool>>>("TakesAndReleasesAMutex");
        var result = Explore(() => target(hasMutex =>
            Assert.Equal(hasMutex ? 1 : 0, FrayRuntime.CurrentThreadContext!.AcquiredResources.Count)));
        Assert.True(result.BugFound == null, result.ErrorReport);

        WithoutFray.Run(() => target(_ => { }));
    }

    [Theory]
    [InlineData("MutexExcludesOthers")]
    [InlineData("MutexBelongsToItsThread")]
    [InlineData("AbandonedMutexIsReportedOnce")]
    [InlineData("WaitingThreadGetsAbandonedMutex")]
    [InlineData("MutexesAreAbandonedOneAfterTheOther")]
    [InlineData("ClosedHandlesAreRejected")]
    [InlineData("NamedMutexesAreShared")]
    [InlineData("NamedMutexExcludesOthers")]
#if NET10_0_OR_GREATER
    [InlineData("NamedMutexesHaveAScope")]
    [InlineData("APrefixDecidesAboutTheSession")]
#endif
    [InlineData("NotEveryNameIsValid")]
    [InlineData("AHeldMutexMayOutliveItsInstances")]
    [InlineData("WhoeverReleasesAnAbandonedMutexDoesNotOwnIt")]
    [InlineData("NamedMutexesMayHaveToBeAlone")]
    [InlineData("EverybodyGetsANamedMutex")]
    [InlineData("AnInterruptMayHaveToWait")]
    [InlineData("WhoeverWaitsForAllMayHaveToWaitLonger")]
    [InlineData("ApartmentsLimitTheWaits")]
    [InlineData("AutoResetEventsPassTheTurn")]
    [InlineData("EventsKeepTheirState")]
    [InlineData("ManualResetEventLetsEverybodyPass")]
    [InlineData("WaitsAndSignalsAsDelegates")]
    [InlineData("SemaphoreCounts")]
    [InlineData("SemaphoreLimitsTheThreads")]
    [InlineData("WaitAnyTakesTheFirstOne")]
    [InlineData("WaitAllTakesEverythingOrNothing")]
    [InlineData("WaitAllAvoidsLockInversion")]
    [InlineData("SignalAndWaitSignalsEveryHandle")]
    [InlineData("InvalidArgumentsAreRejected")]
    [InlineData("AnInterruptEndsTheWait")]
    [InlineData("AnInterruptDoesNotLoseTheSignal")]
    [InlineData("WaitThroughAReference")]
    [InlineData("HandleOfSomethingElse")]
    [InlineData("OverriddenWait")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    /// <summary>Nobody can say in which order Windows does this.</summary>
    [Fact]
    public void MutexesOfOneWaitAreAbandonedOneAfterTheOther() => FindsEveryResult("TwoMutexesAreAbandoned",
        OperatingSystem.IsWindows() ? new[] { "0", "1" } : new[] { Environment.Version.Major >= 11 ? "1" : "0" });

    /// <summary>Only on Windows, others can already have the first one while the thread still owns the second one.</summary>
    [Fact]
    public void MutexesAreAbandonedTogether() => FindsEveryResult("SomebodyLooksAtTwoMutexes", OperatingSystem.IsWindows()
        ? new[] { "False, False", "False, True", "True, False", "True, True" }
        : new[] { "False, False", "False, True", "True, True" });

    private void FindsEveryResult(string method, params string[] expected)
    {
        var target = Target<Func<string>>(method);
        var results = new SortedSet<string>(StringComparer.Ordinal);
        var result = Explore(() => results.Add(target()));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(expected, results);

        WithoutFray.Run(() => Assert.Contains(target(), results));
    }

    [Theory]
    [InlineData("MutexInversion", false)]
    [InlineData("ForgottenReleaseInATask", false)]
    [InlineData("WaitsForAMutexAndASignal", true)]
    [InlineData("CountsOnEverySignal", true)]
    [InlineData("ResetLosesASignal", true)]
    public void FindsDeadlocks(string method, bool waitsForSignal)
    {
        var result = Explore(Target(method));
        Assert.IsType<DeadlockException>(result.BugFound);
        // A mutex can only come from another thread of the test, a signal from anywhere.
        Assert.Equal(waitsForSignal, result.ErrorReport!.Contains("false alarm"));
    }

    [Fact]
    public void FindsThatADeadThreadMayOwnAMutex() =>
        Assert.Contains("It has not been abandoned yet.", Explore(Target("AssumesThatADeadThreadOwnsNothing")).BugFound?.Message);

    [Fact]
    public void JoinMayWaitForTheMutexes()
    {
        var target = Target("AssumesThatJoinWaitsForTheMutex");
        var message = Explore(target, SchedulerKind.Pct).BugFound?.Message;
        if (Environment.Version.Major >= 11 && !OperatingSystem.IsWindows())
        {
            Assert.Null(message);
            WithoutFray.Run(target);
        }
        else
        {
            Assert.Contains("It has not been abandoned yet.", message);
        }
    }

    [Fact]
    public void OnlyWindowsHandsNamedMutexesOver()
    {
        var result = Explore(Target("AssumesThatNamedMutexesAreFair"));
        Assert.Equal(OperatingSystem.IsWindows() ? null : "The other one still waits.", result.BugFound?.Message);
    }

    [Theory]
    [InlineData("AssumesThatAPollSucceeds", "Somebody else has it.")]
    [InlineData("AssumesThatTheOwnerHasEnded", "The owner still has it.")]
    [InlineData("AssumesThatTheOwnerIsDead", "The owner is still alive.")]
    [InlineData("SemaphoreOfTwoAsMutex", "Lost update")]
    [InlineData("SignalComesLate", "There was a signal, but no item.")]
    public void FindsRaces(string method, string message) =>
        Assert.Contains(message, Explore(Target(method), SchedulerKind.Pct).BugFound?.Message);

    [Fact]
    public void FindsForgottenRelease() =>
        Assert.IsType<AbandonedMutexException>(Explore(Target("ForgottenRelease")).BugFound);

    /// <summary>The method continues on another thread than the one that owns the mutex.</summary>
    [Fact]
    public void FindsMutexThatIsHeldAcrossAnAwait() =>
        Assert.IsType<ApplicationException>(Explore(Target("MutexAcrossAnAwait")).BugFound);

    [Theory]
    [InlineData("WaitingThreadsDoNotMissAPulse")]
    [InlineData("WaitingThreadsTakeTurns")]
    public void SignalsReachWaitingThreads(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>Every iteration starts with the state that the event had before the run, and leaves it as it was.</summary>
    [Fact]
    public void IterationsDoNotShareTheStateOfAnEvent()
    {
        var set = Target<Action<bool>>("SetSharedEvent");
        var target = Target("SharedEventStartsAnew");
        var result = Explore(target);
        Assert.True(result.BugFound == null, result.ErrorReport);

        set(true);
        Assert.Contains("It is still signaled.", Explore(target).BugFound?.Message);
        set(false);
        Assert.Null(Explore(target).BugFound);
    }

    [Theory]
    [InlineData("MutexInversion")]
    [InlineData("MutexAcrossAnAwait")]
    [InlineData("ForgottenRelease")]
    [InlineData("SemaphoreOfTwoAsMutex")]
    public void BugsCanBeReplayed(string method)
    {
        var reports = Directory.CreateTempSubdirectory("fray-report-").FullName;
        try
        {
            var target = Target(method);
            // Takes the additional steps for initializing static fields.
            Explore(target);
            var exploration = FrayTestRunner.Run(target,
                new FrayConfiguration { Iterations = 300, Seed = 42, ReportDirectory = reports });

            var replay = FrayTestRunner.Run(target, FrayConfiguration.Replay(exploration.ReportPath!));

            Assert.Equal(exploration.BugFound!.Message, replay.BugFound?.Message);
            Assert.True(replay.ReplayDivergence == null, replay.ReplayDivergence);
        }
        finally
        {
            Directory.Delete(reports, recursive: true);
        }
    }

    [Fact]
    public void RefusesToWaitForAHandleItDoesNotModel()
    {
        var bug = Assert.IsType<NotSupportedException>(Explore(Target("WaitsForASlimSemaphoreToo")).BugFound);
        Assert.Contains("SemaphoreSlim.AvailableWaitHandle", bug.Message);
    }
}
