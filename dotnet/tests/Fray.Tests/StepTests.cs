using Xunit;

namespace Fray.Tests;

/// <summary>Fray can switch threads right before every operation that others can notice.</summary>
public class StepTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public StepTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData("OfEventsAndSemaphores")]
    [InlineData("OfCountdowns")]
    [InlineData("OfBarriers")]
    [InlineData("OfReaderWriterLocks")]
    [InlineData("OfBlockingCollections")]
    [InlineData("OfChannels")]
    [InlineData("OfTasks")]
    [InlineData("OfTimers")]
    [InlineData("OfStreams")]
    [InlineData("OfLoops")]
    public void OthersCanRunBeforeEachOperation(string method)
    {
        foreach (var (name, changeComesLater, changeIsFaster, loopWaitsForChange) in
                 Programs<(string, Action, Action, Action?)>(method))
        {
            AssertFinds(name, changeComesLater, "The change comes later.");
            AssertFinds(name, changeIsFaster, "The change was faster.");
            if (loopWaitsForChange != null)
            {
                var result = FrayTestRunner.Run(loopWaitsForChange,
                    new FrayConfiguration { Iterations = 20, Seed = 42, MaxScheduledSteps = 2000 });
                Assert.True(result.BugFound == null, $"{name}: {result.ErrorReport}");
                Assert.True(result.AbortedIterations == 0, $"{name}: The loop does not end.");
            }
        }
    }

    [Fact]
    public void OthersCanRunBetweenIterations()
    {
        foreach (var (name, program, failure) in Programs<(string, Action, string)>("OfIterations"))
        {
            AssertFinds(name, program, failure);
        }
    }

    private IEnumerable<T> Programs<T>(string method) => _fixture.Assembly.GetType("Fray.TargetCode.StepTargets")!
        .GetMethod(method)!.CreateDelegate<Func<IEnumerable<T>>>()();

    /// <summary>It is enough to switch threads once, at the right place.</summary>
    private static void AssertFinds(string name, Action program, string failure)
    {
        var result = FrayTestRunner.Run(program, new FrayConfiguration
        {
            Iterations = 3000, Seed = 42, Scheduler = SchedulerKind.Pct, AllowCollectionRaces = true,
        });
        Assert.True(result.BugFound?.Message.Contains(failure) == true, $"{name}: {failure}\n{result.ErrorReport}");
    }
}
