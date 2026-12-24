#if NET9_0_OR_GREATER
using System.Collections.Concurrent;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that uses <see cref="Task.WhenEach(Task[])"/>.</summary>
public class WhenEachTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public WhenEachTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.WhenEachTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private FrayResult Explore(string method) =>
        FrayTestRunner.Run(Target(method), new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("EveryWayToEnumerateTasks")]
    [InlineData("TheyComeInTheOrderOfTheirEnd")]
    [InlineData("EveryTaskIsThereOnlyOnce")]
    [InlineData("RejectsWhatDotNetRejects")]
    [InlineData("EnumeratingCanBeCanceled")]
#if NET10_0_OR_GREATER
    [InlineData("OthersCanEnumerateThem")]
#endif
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(method);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    /// <summary>Whoever is stopped within MoveNextAsync can still dispose the enumerator.</summary>
    [Theory]
    [InlineData("LoopsInTheBackground", 0)]
    [InlineData("LoopsItself", 100)]
    public void EndlessLoopsAreCutOff(string method, int aborted)
    {
        var errors = new ConcurrentQueue<Exception>();
        var target = Target<Action<Action<Exception>>>(method);
        var result = FrayTestRunner.Run(() => target(errors.Enqueue),
            new FrayConfiguration { Iterations = 100, Seed = 42, MaxScheduledSteps = 200 });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(aborted, result.AbortedIterations);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("AssumesTheOrderOfTheArguments", "The second one was faster.")]
    [InlineData("AssumesThatTheCauseComesFirst", "The effect came first.")]
    [InlineData("AssumesThatNoTaskIsLate", "It has looked too late.")]
    [InlineData("EnumeratesTwice", "The other one was faster: 0.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(method).BugFound?.Message);

    [Fact]
    public void ATaskThatNeverCompletesIsADeadlock() =>
        Assert.IsType<DeadlockException>(Explore("WaitsForATaskThatNeverCompletes").BugFound);
}
#endif
