using System.Runtime.CompilerServices;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with a <see cref="SemaphoreSlim"/>.</summary>
public class SemaphoreTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public SemaphoreTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) =>
        _fixture.Assembly.GetType("Fray.TargetCode.SemaphoreTargets")!.GetMethod(method)!.CreateDelegate<Action>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("ProtectsAsyncCode")]
    [InlineData("ProtectsThreadsAndAsyncCode")]
    [InlineData("LimitsTheNumberOfWorkers")]
    [InlineData("WaitsAreServedInTheirOrder")]
    [InlineData("EveryKindOfWaitGetsAPermit")]
    [InlineData("EveryKindOfWaitTimesOut")]
    [InlineData("AThreadWaitsBehindTheOthers")]
    [InlineData("AReleaseDoesNotRunContinuations")]
    [InlineData("WaitsEndOnceCanceled")]
    [InlineData("ACanceledTokenTakesNoPermit")]
    [InlineData("APermitIsNeverLost")]
    [InlineData("AWaitThatHasGivenUpCannotBeCanceled")]
    [InlineData("RejectsWhatDotNetRejects")]
    [InlineData("TheLongestTimeSpanIsTooLong")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Fact]
    public void AThreadThatIsAlreadyBlockedComesFirst()
    {
        var target = _fixture.Assembly.GetType("Fray.TargetCode.SemaphoreTargets")!
            .GetMethod(nameof(AThreadThatIsAlreadyBlockedComesFirst))!
            .CreateDelegate<Action<Predicate<SemaphoreSlim>>>();

        // Sleeping is enough: no time passes while the other thread can run.
        var result = Explore(() => target(_ => true));
        Assert.True(result.BugFound == null, result.ErrorReport);

        // The state of the thread is not: .NET spins and yields before it blocks.
        WithoutFray.Run(() => target(semaphore => NumberOfBlockedThreads(semaphore) > 0));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_waitCount")]
    private static extern ref int NumberOfBlockedThreads(SemaphoreSlim semaphore);

    [Theory]
    [InlineData("LetsInTwo", "Lost update")]
    [InlineData("AssumesThatACanceledWaitGetsNothing", "The permit is gone.")]
    [InlineData("AssumesThatACanceledWaitIsOverAtOnce", "The wait is not over yet.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Theory]
    [InlineData("AFailureKeepsThePermit")]
    [InlineData("TakesTwoInAnyOrder")]
    [InlineData("TakesItsOwnPermitAgain")]
    public void FindsDeadlocks(string method) =>
        Assert.IsType<DeadlockException>(Explore(Target(method)).BugFound);
}
