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
        var bug = Explore(() => waits(new ValueTask<int>(new ForeignSource(), 0), how)).BugFound;
        Assert.Contains("cannot wait for a Fray.Tests.ValueTaskSourceTests+ForeignSource",
            Assert.IsType<NotSupportedException>(bug).Message);
        Assert.Contains("the assembly Fray.Tests was not rewritten", bug.Message);
        Assert.Contains("ValueTaskSourceTargets.cs", bug.StackTrace);
    }

    [Theory]
    [InlineData("await")]
    [InlineData("ConfigureAwait")]
    [InlineData("Result")]
    public void RejectsTasksOfMethodsThatWereNotRewritten(string how)
    {
        static async Task<int> WaitForever() => await new TaskCompletionSource<int>().Task;
        var waits = _fixture.Assembly.GetType("Fray.TargetCode.ValueTaskSourceTargets")!.GetMethod("Waits")!
            .CreateDelegate<Func<ValueTask<int>, string, int>>();
        var message = Assert.IsType<NotSupportedException>(
            Explore(() => waits(new ValueTask<int>(WaitForever()), how)).BugFound).Message;
        Assert.Contains("cannot wait for a Task that was not created through a controlled API", message);
        Assert.Contains("it may help to rewrite that library as well", message);
    }

    [Fact]
    public void RejectsAwaitersThatWereNotRewritten()
    {
        var target = _fixture.Assembly.GetType("Fray.TargetCode.UncontrolledTargets")!.GetMethod("AwaitsSomethingElse")!
            .CreateDelegate<Action>();
        var bug = Assert.IsType<NotSupportedException>(Explore(target).BugFound);
        Assert.Contains("cannot wait for a Fray.TargetLibrary.Awaitable", bug.Message);
        Assert.Contains("UncontrolledTargets.cs", bug.StackTrace);
        WithoutFray.Run(target);
    }

    [Fact]
    public void FindsDeadlocks() =>
        Assert.IsType<DeadlockException>(Explore(Target("NobodyKeepsThePromise")).BugFound);
}
