using System.Collections.Concurrent;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with a <see cref="BlockingCollection{T}"/>.</summary>
public class BlockingCollectionTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public BlockingCollectionTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private T Target<T>(string method) where T : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.BlockingCollectionTargets")!.GetMethod(method)!.CreateDelegate<T>();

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

    /// <summary>.NET looks for room or for an item first and only then uses it. A lot can happen in between.</summary>
    [Theory]
    [InlineData("SomebodyCompletesTheCollection", "ArgumentException", "InvalidOperationException", "added to 0")]
    [InlineData("SomebodyCompletesACollectionWithoutALimit", "ArgumentException", "InvalidOperationException", "added to 0")]
    [InlineData("SomebodyUsesOneAndCompletesTheOther", "ArgumentException", "InvalidOperationException", "added to 0", "added to 1")]
    [InlineData("SomebodyDisposesOfOneAndMakesRoomInTheOther", "ObjectDisposedException", "added to 1")]
    [InlineData("SomebodyDisposesOfOneAndCompletesTheOther", "ArgumentException", "ObjectDisposedException")]
    [InlineData("SomebodyDisposesOfTheCollection",
        "System.Collections.Concurrent.BlockingCollection", "System.Threading.SemaphoreSlim", "added", "collections")]
    [InlineData("SomebodyAddsAnItemAndCancels", "canceled", "took 1")]
    [InlineData("SomebodyUsesOneAfterTheOther", "took 1", "took 2")]
    [InlineData("SomebodyDisposesOfOneAndUsesTheOther", "ObjectDisposedException", "took 1")]
    public void FindsEveryResult(string method, params string[] expected)
    {
        var target = Target<Func<string>>(method);
        var results = new SortedSet<string>(StringComparer.Ordinal);
        var result = Explore(() => results.Add(target()));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(expected, results);

        WithoutFray.Run(() => Assert.Contains(target(), results));
    }

    [Fact]
    public void ACancellationComesFirst()
    {
        var target = Target<Action<int>>("ACancellationComesFirst");
        // This is longer than what may overtake a running thread.
        var result = Explore(() => target(1_000));
        Assert.True(result.BugFound == null, result.ErrorReport);

        WithoutFray.Run(target);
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
