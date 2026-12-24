using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that uses <see cref="PeriodicTimer"/>.</summary>
public class PeriodicTimerTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public PeriodicTimerTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.PeriodicTimerTargets")!.GetMethod(method)!
            .CreateDelegate<TDelegate>();

    private Action Target(string method) => Target<Action>(method);

    private static FrayResult Explore(Action target, int iterations = 200) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = iterations, Seed = 42 });

    [Theory]
    [InlineData("TicksUntilItIsDisposed")]
    [InlineData("EveryWayToWaitForATick")]
    [InlineData("AStreamOfTicks")]
    [InlineData("TestsCanHaveTheirOwnTime")]
    [InlineData("AWaitCanBeCanceled")]
    [InlineData("OnlyOneCanWait")]
    [InlineData("RejectsWhatDotNetRejects")]
    [InlineData("WhoeverWaitsLearnsAboutTheEnd")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    /// <summary>These programs would take too long without Fray.</summary>
    [Theory]
    [InlineData("TicksInTime")]
    [InlineData("RemembersASingleTick")]
    public void TicksComeInTime(string method)
    {
        var result = Explore(Target(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Theory]
    [InlineData("CountsWithoutALock", "Lost update")]
    [InlineData("AssumesThatDisposeWaits", "It is already closed.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target(method)).BugFound?.Message);

    [Fact]
    public void FindsASecondLoop()
    {
        var bug = Assert.IsType<AggregateException>(Explore(Target("TwoLoopsShareATimer")).BugFound);
        Assert.IsType<InvalidOperationException>(bug.InnerException);
    }

    [Fact]
    public void ATimerDoesNotHideADeadlock()
    {
        var result = Explore(Target("NobodyEndsTheLoop"));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Contains("Blocked thread: fray-main", result.ErrorReport);
        Assert.Contains("If one of them waits for a later tick, this is a false alarm.", result.ErrorReport);
    }

    [Fact]
    public void ATimerCanTickForALongTime()
    {
        var result = Explore(Target("EveryTickMatters"), iterations: 3);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);
    }

    /// <summary>Fray takes over once the test uses the timer. Until then it is a real one.</summary>
    [Fact]
    public void ATimerCanBeOlderThanTheTest()
    {
        var create = Target<Func<PeriodicTimer>>("Create");
        var use = Target<Action<PeriodicTimer>>("StartedLongAgo");
        for (var i = 0; i < 20; i++)
        {
            var timer = create();
            Assert.True(Target<Func<PeriodicTimer, bool>>("WaitsFor")(timer));
            var result = Explore(() => use(timer), iterations: 1);
            Assert.True(result.BugFound == null, result.ErrorReport);
        }
    }

    /// <summary>In .NET, it stops the timer sooner or later. A replay could then take another course.</summary>
    [Fact]
    public void TheGarbageCollectorDoesNotMatter()
    {
        var reports = Directory.CreateTempSubdirectory("fray-");
        try
        {
            var target = Target<Action<bool>>("AbandonsATimer");
            var result = FrayTestRunner.Run(() => target(false), new FrayConfiguration { Seed = 42, ReportDirectory = reports.FullName });
            Assert.Equal("This is the end.", result.BugFound?.Message);
            foreach (var collects in new[] { false, true })
            {
                var again = FrayTestRunner.Run(() => target(collects),
                    FrayConfiguration.Replay(reports.GetDirectories().Single().FullName));
                Assert.Equal("This is the end.", again.BugFound?.Message);
                Assert.Null(again.ReplayDivergence);
            }
        }
        finally
        {
            reports.Delete(recursive: true);
        }
    }

    /// <summary>This assembly is not rewritten, just like a library.</summary>
    [Fact]
    public void RejectsTimersOfLibraries()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        var bug = Explore(() => Target<Func<PeriodicTimer, bool>>("WaitsFor")(timer)).BugFound;
        Assert.Contains("cannot wait for a System.Threading.PeriodicTimer+State",
            Assert.IsType<NotSupportedException>(bug).Message);
    }
}
