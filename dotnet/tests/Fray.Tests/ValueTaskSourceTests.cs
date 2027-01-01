using System.Threading.Tasks.Sources;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with its own sources of value tasks and its own awaiters.</summary>
public class ValueTaskSourceTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public ValueTaskSourceTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => _fixture.Assembly.GetType("Fray.TargetCode.ValueTaskSourceTargets")!
        .GetMethod(method)!.CreateDelegate<Action>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 200, Seed = 42 });

    [Theory]
    [InlineData("EveryWayToWaitForASource")]
    [InlineData("ASourceDecidesHowItEnds")]
    [InlineData("ASourceDecidesWhereTheCodeGoesOn")]
    [InlineData("TheCodeCanStayInItsContext")]
    [InlineData("ASourceIsUsedOverAndOver")]
    [InlineData("ResetsAPromiseAfterItsUse")]
    [InlineData("AWaitingLibraryGoesOnUnderControl")]
    [InlineData("ASourceNeedsNoHelpOfDotNet")]
    [InlineData("AnAwaiterDecidesWhereTheCodeGoesOn")]
    [InlineData("EveryAwaiterCanBeUsedByHand")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Theory]
    [InlineData("FailsInAnAwaiter", "The awaiter fails.")]
    [InlineData("AssumesThatAContinuationIsFaster", "The continuation has not run yet.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Fact]
    public void FindsASecondAwait() =>
        Assert.IsType<InvalidOperationException>(Explore(Target("AwaitsAPromiseTwice")).BugFound);

    [Fact]
    public void FindsAnEarlyReset()
    {
        var bug = Explore(Target("ResetsAPromiseTooEarly")).BugFound;
        Assert.IsType<InvalidOperationException>(Assert.IsType<AggregateException>(bug).InnerException);
    }

    private sealed class ForeignSource : IValueTaskSource<int>
    {
        public int GetResult(short token) => 1;

        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Pending;

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => throw new NotSupportedException("Fray must not do that.");
    }

    [Theory]
    [InlineData("await")]
    [InlineData("ConfigureAwait")]
    [InlineData("Result")]
    public void RejectsSourcesThatWereNotRewritten(string how)
    {
        var waits = _fixture.Assembly.GetType("Fray.TargetCode.ValueTaskSourceTargets")!.GetMethod("Waits")!
            .CreateDelegate<Func<ValueTask<int>, string, int>>();
        var result = Explore(() => waits(new ValueTask<int>(new ForeignSource(), 0), how));
        Assert.Equal("Fray: cannot wait for a Fray.Tests.ValueTaskSourceTests+ForeignSource, because the assembly " +
            "Fray.Tests was not rewritten with fray-rewrite. If it is not part of what you want to test, set " +
            "AllowUncontrolledThreads to true.",
            Rejection(result).Message);
        Assert.Contains("ValueTaskSourceTargets.cs", result.ErrorReport);
    }

    private static Exception Rejection(FrayResult result) => Assert.IsType<NotSupportedException>(
        result.BugFound is AggregateException { InnerException: { } inner } ? inner : result.BugFound);

    [Theory]
    [InlineData("await")]
    [InlineData("ConfigureAwait")]
    [InlineData("Result")]
    public void RejectsTasksOfMethodsThatWereNotRewritten(string how)
    {
        static async Task<int> WaitForever() => await new TaskCompletionSource<int>().Task;
        var waits = _fixture.Assembly.GetType("Fray.TargetCode.ValueTaskSourceTargets")!.GetMethod("Waits")!
            .CreateDelegate<Func<ValueTask<int>, string, int>>();
        Assert.StartsWith("Fray: cannot wait for ValueTaskSourceTests.RejectsTasksOfMethodsThatWereNotRewritten, " +
            "because the assembly Fray.Tests was not rewritten with fray-rewrite.",
            Rejection(Explore(() => waits(new ValueTask<int>(WaitForever()), how))).Message);
    }

    [Fact]
    public void RejectsAwaitersThatWereNotRewritten()
    {
        var target = _fixture.Assembly.GetType("Fray.TargetCode.UncontrolledTargets")!.GetMethod("AwaitsSomethingElse")!
            .CreateDelegate<Action>();
        var result = Explore(target);
        Assert.StartsWith("Fray: cannot wait for a Fray.TargetLibrary.Awaitable, because the assembly " +
            "Fray.TargetLibrary was not rewritten with fray-rewrite.", Rejection(result).Message);
        Assert.Contains("UncontrolledTargets.cs", result.ErrorReport);
        WithoutFray.Run(target);
    }

    [Fact]
    public void FindsDeadlocks() =>
        Assert.IsType<DeadlockException>(Explore(Target("NobodyKeepsThePromise")).BugFound);
}
