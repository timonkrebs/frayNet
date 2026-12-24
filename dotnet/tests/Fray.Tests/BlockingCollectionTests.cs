using System.Collections.Concurrent;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with a <see cref="BlockingCollection{T}"/>.</summary>
public class BlockingCollectionTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public BlockingCollectionTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => _fixture.Assembly.GetType("Fray.TargetCode.BlockingCollectionTargets")!
        .GetMethod(method)!.CreateDelegate<Action>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("EveryItemArrivesOnce")]
    [InlineData("EveryItemArrivesOnceThroughABottleneck")]
    [InlineData("EveryItemArrivesOnceThroughOwnCode")]
    [InlineData("KeepsTheOrder")]
    [InlineData("EveryKindOfWaitEnds")]
    [InlineData("AWaitingThreadHearsOfTheEnd")]
    [InlineData("TakesWhateverComesFirst")]
    [InlineData("CompletingWaitsForOwnCode")]
    [InlineData("RejectsWhatDotNetRejects")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Fact]
    public void FindsDeadlocks()
    {
        var result = Explore(Target("ChecksBeforeTaking"));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Contains("BlockingCollection", result.ErrorReport);
    }

    [Fact]
    public void FindsRaces() =>
        Assert.Contains("complete", Explore(Target("TheFirstProducerCompletes")).BugFound?.Message);
}
