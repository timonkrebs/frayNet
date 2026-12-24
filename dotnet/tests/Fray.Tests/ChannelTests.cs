using System.Collections.Concurrent;
using System.Threading.Channels;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with a <see cref="Channel{T}"/>.</summary>
public class ChannelTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public ChannelTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.ChannelTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 150, Seed = 42 });

    [Theory]
    [InlineData("EveryItemArrivesOnce")]
    [InlineData("EveryItemArrivesOnceThroughABottleneck")]
    [InlineData("EveryItemArrivesOnceWithSynchronousContinuations")]
#if NET9_0_OR_GREATER
    [InlineData("EveryItemArrivesOnceByPriority")]
#endif
#if NET10_0_OR_GREATER
    [InlineData("EveryItemArrivesOnceWithoutABuffer")]
#endif
    [InlineData("KeepsTheOrder")]
    [InlineData("OutlivesTheIteration")]
    [InlineData("EveryKindOfWaitEnds")]
    [InlineData("TheNextItemMovesUp")]
    [InlineData("PassesFailuresOn")]
    [InlineData("DropsItems")]
    [InlineData("EachChannelHasASingleReader")]
    [InlineData("ResultsCanBeUsedOnce")]
    [InlineData("TheSecondReadCancelsTheFirst")]
    [InlineData("RejectsWhatDotNetRejects")]
    [InlineData("AnItemIsNotLostIfTheReadIsCanceled")]
    [InlineData("WorksWithTimeouts")]
    [InlineData("EnumeratorsEnd")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Fact]
    public void OldReadsDoNotGoOn()
    {
        var result = Explore(Target("CancelsAReadOfAnotherIteration"));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>Whoever closes a channel knows why. In .NET, nobody else has to look at it either.</summary>
    [Fact]
    public void FailuresDoNotHaveToBeObserved()
    {
        const string message = "Nobody has to look at this.";
        var fails = Target<Action<Exception>>("NobodyLooksAtTheFailure");
        void Fail() => fails(new FormatException(message));
        var unobserved = new ConcurrentQueue<string>();
        void Note(object? sender, UnobservedTaskExceptionEventArgs args) => unobserved.Enqueue(args.Exception.ToString());
        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            var result = Explore(Fail);
            Assert.True(result.BugFound == null, result.ErrorReport);
            WithoutFray.Run(Fail);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }
        Assert.DoesNotContain(unobserved, failure => failure.Contains(message));
    }

    [Fact]
    public void FindsDeadlocks()
    {
        var result = Explore(Target("NobodyClosesTheChannel"));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Contains("Channel", result.ErrorReport);
    }

    [Theory]
    [InlineData("IgnoresThatTheChannelIsFull", "lost")]
    [InlineData("WaitsBeforeReading", "closed")]
    [InlineData("RereadsAfterTheCancellation", "The canceled read has got the item.")]
    [InlineData("AwaitsAReadTwice", "Another continuation")]
    public void FindsRaces(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Fact]
    public void FindsASecondReader()
    {
        var bug = Assert.IsType<CollectionRaceException>(Explore(Target("PromisesASingleReader")).BugFound);
        Assert.StartsWith("Two threads read from the same channel at the same time, although it was created with " +
            "SingleReader = true: one calls ChannelReader<int>.TryRead, and the other one calls ChannelReader<int>.TryRead.",
            bug.Message);
    }
}
