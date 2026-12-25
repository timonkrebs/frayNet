using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with a <see cref="ReaderWriterLockSlim"/>.</summary>
public class ReaderWriterLockTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public ReaderWriterLockTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.ReaderWriterLockTargets")!
            .GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("ReadersSeeWholeUpdates")]
    [InlineData("ReadersShareTheLock")]
    [InlineData("EveryKindOfWaitTimesOut")]
    [InlineData("NewReadersWaitBehindAWriter")]
    [InlineData("AWriterThatGivesUpLetsReadersIn")]
    [InlineData("CountsWaitingWriters")]
    [InlineData("NobodyMayUseADisposedLock")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Fact]
    public void FollowsTheSameRulesForRecursion()
    {
        var target = Target<Action<List<string>>>("DescribeRecursion");
        List<string> modeled = new(), real = new();
        var result = FrayTestRunner.Run(() => target(modeled), new FrayConfiguration { Iterations = 1 });
        Assert.True(result.BugFound == null, result.ErrorReport);

        WithoutFray.Run(() => target(real));
        Assert.Equal(real, modeled);
    }

    [Fact]
    public void EveryIterationStartsAnew()
    {
        var result = Explore(Target("AStaticLockIsFreeAtTheBeginning"));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Theory]
    [InlineData("AddsWhatWasMissingBefore", typeof(InvalidOperationException))]
    [InlineData("DisposesTheLockTooEarly", typeof(InvalidOperationException))]
    [InlineData("AReaderWaitsForAnotherOne", typeof(DeadlockException))]
    [InlineData("UpgradesAReadLock", typeof(LockRecursionException))]
    public void FindsBugs(string method, Type type) => Assert.IsType(type, Explore(Target(method)).BugFound);
}
