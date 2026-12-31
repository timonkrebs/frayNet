using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten methods that .NET calls to compare, hash or print something.</summary>
[Collection(UnsafeObjectTests.UsesTheConsole)]
public class CallbackTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public CallbackTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.CallbackTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("own code")]
    [InlineData("interpolated string")]
    [InlineData("Array.Sort")]
    [InlineData("HashSet")]
    [InlineData("LINQ")]
    public void FindsLostUpdatesInWhatDotNetCalls(string caller)
    {
        var result = Explore(() => Target<Action<string>>("CountsCallsOf")(caller));
        Assert.Contains("Lost update", result.BugFound?.Message);
    }

    [Theory]
    [InlineData("KeysOfAConcurrentDictionary")]
    [InlineData("ComparerOfAConcurrentDictionary")]
    [InlineData("PrintsObjects")]
    [InlineData("PrintsWhilePrinting")]
    [InlineData("WaitsInAComparison")]
    [InlineData("WaitsForAClockInAComparison")]
    [InlineData("LocksInAComparison")]
    [InlineData("WaitsWithAContext")]
    public void DoesNotHang(string method)
    {
        var target = Target<Action>(method);
        var result = Explore(target);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    /// <summary>What .NET calls while a thread is parked belongs to no step of the test.</summary>
    [Fact]
    public void ReplaysWhereAContextTakesPartInWaiting()
    {
        var target = Target<Action>("CountsWithAContext");
        var reports = Directory.CreateTempSubdirectory("fray-");
        try
        {
            for (var seed = 0; seed < 10; seed++)
            {
                var exploration = FrayTestRunner.Run(target,
                    new FrayConfiguration { Seed = seed, ReportDirectory = reports.FullName });
                Assert.Equal("Lost update: 1", exploration.BugFound?.Message);
                var replay = FrayTestRunner.Run(target, FrayConfiguration.Replay(exploration.ReportPath!));
                Assert.Equal(exploration.BugFound!.Message, replay.BugFound?.Message);
                Assert.True(replay.ReplayDivergence == null, replay.ReplayDivergence);
            }
        }
        finally
        {
            reports.Delete(recursive: true);
        }
    }

    [Fact]
    public void LooksForLocksOnlyNowAndThen() =>
        // Two for each comparison would be about 20,000.
        Assert.InRange(Steps.Count(Target<Action>("ComparesALot")), 10, 100);

    /// <summary>Otherwise, a failure of the first run could not be replayed.</summary>
    [Fact]
    public void WhetherAStaticConstructorRunsMakesNoDifference()
    {
        int Count() => Steps.Count(Target<Action>("ComparesThree"), Target<Action>("ComparesALotOnlyOnce"));
        var first = Count();
        Assert.InRange(first, 1, 20);
        Assert.Equal(first, Count());
    }
}
