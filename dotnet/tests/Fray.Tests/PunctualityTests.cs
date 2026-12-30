using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>
/// Next to threads that do not stop working, time passes nevertheless. But first, everybody else gets to do what they
/// want to do at this time.
/// </summary>
public class PunctualityTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public PunctualityTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.PunctualityTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    [Theory]
    [InlineData("WaitsWithATimeout")]
    [InlineData("Sleeps")]
    [InlineData("AwaitsADelay")]
    [InlineData("AwaitsAPeriodicTimer")]
    [InlineData("IsCalledByATimer")]
    [InlineData("IsWokenByATimer")]
    [InlineData("IsPulsedByATimer")]
    [InlineData("AwaitsASignalOfATimer")]
    [InlineData("AsksAnotherThread")]
    [InlineData("NeedsALock")]
    [InlineData("NeedsALockForLong")]
    [InlineData("NeedsAWriterLock")]
    [InlineData("NeedsASemaphore")]
    [InlineData("NeedsAnAsynchronousLock")]
    public void IsHardlyEverLate(string method)
    {
        var target = Target<Func<TimeSpan, int>>(method);
        Check(() =>
        {
            var times = target(TimeSpan.FromSeconds(2));
            if (times < 16)
            {
                throw new InvalidOperationException($"This has only worked {times} times instead of 20 times.");
            }
        });

        WithoutFray.Run(patience => Assert.InRange(target(TimeSpan.FromMilliseconds(20 * patience)), 2, 40));
    }

    [Theory]
    [InlineData("NobodyStarves")]
    [InlineData("EverybodyIsAlive")]
    public void EverybodyGetsATurn(string method)
    {
        var target = Target<Action<TimeSpan>>(method);
        Check(() => target(TimeSpan.FromSeconds(5)));

        WithoutFray.Run(patience => target(TimeSpan.FromMilliseconds(50 * patience)));
    }

    private static void Check(Action target)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var result = FrayTestRunner.Run(target, new FrayConfiguration
            {
                // This one takes several times as long.
                Iterations = scheduler == SchedulerKind.Surw ? 3 : 10,
                Seed = 42,
                Scheduler = scheduler,
                MaxScheduledSteps = 40_000,
            });
            Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
            // Only the first one waits for so long before time passes that this may take too many steps.
            Assert.True(result.AbortedIterations <= 1, $"{scheduler}: {result.AbortedIterations} executions were cut off.");
        }
    }
}
