using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that asks what a thread is doing, or whether it holds a lock.</summary>
public class ThreadStateTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public ThreadStateTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.ThreadStateTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 200, Seed = 42 });

    [Theory]
    [InlineData("AThreadGoesThroughItsStates")]
    [InlineData("EveryWayToWait")]
    [InlineData("ALoopWaitsForTheEnd")]
    [InlineData("OtherThreadsHaveStatesAsWell")]
    [InlineData("OnlyTheOwnerHasEntered")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Fact]
    public void WhoeverCanGoOnIsNotWaiting()
    {
        // The code of this class is not rewritten, so this is real time.
        void Test() => Target<Action<Action>>("WhoeverCanGoOnIsNotWaiting")(() => Thread.Sleep(50));

        var result = FrayTestRunner.Run(Test, new FrayConfiguration { Iterations = 3, Seed = 42 });
        Assert.True(result.BugFound == null, result.ErrorReport);

        WithoutFray.Run(Test);
    }

    [Fact]
    public void KnowsTheLocksOfOtherLibraries()
    {
        var hasEntered = Target<Func<object, bool>>("HasEntered");

        var result = Explore(() =>
        {
            var gate = new object();
            Assert.False(hasEntered(gate));
            // The code of this class is not rewritten, so this is the real lock.
            lock (gate)
            {
                Assert.True(hasEntered(gate));
            }
            Assert.False(hasEntered(gate));
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Theory]
    [InlineData("AssumesThatItIsStillAlive", typeof(InvalidOperationException))]
    [InlineData("StartsAThreadTwice", typeof(ThreadStateException))]
    public void FindsBugs(string method, Type exception) =>
        Assert.Equal(exception, Explore(Target(method)).BugFound?.GetType());
}
