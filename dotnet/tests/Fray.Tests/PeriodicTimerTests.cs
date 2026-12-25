using System.Collections.Concurrent;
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
            WithoutFray.Run(() => Assert.True(Target<Func<PeriodicTimer, bool>>("WaitsFor")(timer)));
            var result = Explore(() => use(timer), iterations: 1);
            Assert.True(result.BugFound == null, result.ErrorReport);
        }
    }

    [Fact]
    public void AnOlderTimerCanStillBeAboutToTick()
    {
        for (var seed = 0; seed < 20; seed++)
        {
            using var isAboutToTick = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            using var hasTicked = new ManualResetEventSlim();
            var ticks = 0;
            var timer = Target<Func<Action<Action>, PeriodicTimer>>("CreateWithSlowTicks")(deliver =>
            {
                var isFirst = Interlocked.Increment(ref ticks) == 1;
                if (isFirst)
                {
                    isAboutToTick.Set();
                    goOn.Wait();
                }
                deliver();
                if (isFirst)
                {
                    hasTicked.Set();
                }
            });
            isAboutToTick.Wait();
            var result = FrayTestRunner.Run(() => Target<Action<PeriodicTimer, Action>>("WaitsWhile")(timer, () =>
            {
                goOn.Set();
                hasTicked.Wait();
            }), new FrayConfiguration { Iterations = 1, Seed = seed, AllowUncontrolledThreads = true });
            Assert.True(result.BugFound == null, result.ErrorReport);
        }
    }

    /// <summary>Whoever waits for a real tick goes on within it, so it only ends after the test.</summary>
    [Fact]
    public void AnOlderTimerCanStartTheTest()
    {
        var timer = Target<Func<PeriodicTimer>>("Create")();
        var results = new BlockingCollection<FrayResult>();
        Target<Action<PeriodicTimer, Action>>("OnTheNextTick")(timer, () =>
            results.Add(Explore(() => Target<Action<PeriodicTimer, Action>>("WaitsWhile")(timer, () => { }))));

        var result = results.Take();
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.InRange(result.ElapsedMilliseconds, 0, 20_000);

        // After the test, it is a real one again.
        WithoutFray.Run(() => Assert.True(Target<Func<PeriodicTimer, bool>>("TicksAgain")(timer)));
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

    /// <summary>This assembly is not rewritten, just like a library. Its timers tick in real time.</summary>
    [Fact]
    public void WaitsForTimersOfLibraries()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1));
        var result = Explore(() => Assert.True(Target<Func<PeriodicTimer, bool>>("WaitsFor")(timer)));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }
}
