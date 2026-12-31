using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>
/// Next to threads that do not stop working, time passes nevertheless. But first, everybody else gets to do what they
/// want to do at this time.
/// </summary>
[CollectionDefinition(KeepsAllCoresBusy, DisableParallelization = true)]
[Collection(KeepsAllCoresBusy)]
public class PunctualityTests : IClassFixture<RewrittenAssemblyFixture>
{
    /// <summary>In reality. Other tests would be late then, so they run at another time.</summary>
    private const string KeepsAllCoresBusy = nameof(KeepsAllCoresBusy);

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
    [InlineData("WaitsForAPulse")]
    [InlineData("AsksAnotherThread")]
    [InlineData("AsksAnotherThreadForMuch")]
    [InlineData("AsksAnotherThreadInALoop")]
    [InlineData("AsksAThreadThatNeverWaits")]
    [InlineData("DoesMuchWithTheAnswer")]
    [InlineData("StartsAnotherThread")]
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
            if (times < 18)
            {
                throw new InvalidOperationException($"This has only worked {times} times instead of 20 times.");
            }
        });

        WithoutFray.Run(patience => Assert.InRange(target(TimeSpan.FromMilliseconds(20 * patience)), 2, 40));
    }

    [Theory]
    [InlineData("EverybodyWorks")]
    [InlineData("EverybodyGetsTheLock")]
    [InlineData("EverybodyGetsTheWriterLock")]
    [InlineData("EverybodyGetsTheSemaphore")]
    [InlineData("EverybodyIsReady")]
    [InlineData("EverybodyIsAlive")]
    [InlineData("EverybodyWakesUp")]
    public void NobodyIsLeftOut(string method)
    {
        var target = Target<Action<TimeSpan>>(method);
        Check(() => target(TimeSpan.FromSeconds(5)));

        WithoutFray.Run(patience => target(TimeSpan.FromMilliseconds(50 * patience)));
    }

    /// <summary>Others get more time if somebody waits for them, but not for what only comes with the time.</summary>
    [Fact]
    public void NobodyAnswersADelay()
    {
        int StepsOf(string method)
        {
            var target = Target<Func<TimeSpan, int>>(method);
            return Check(() => target(TimeSpan.FromSeconds(2)), SchedulerKind.Fifo).Last();
        }

        Assert.InRange(StepsOf("AwaitsADelay"), 1, 1.3 * StepsOf("Sleeps"));
    }

    /// <summary>It does not matter whose turn it would have been next.</summary>
    [Fact]
    public void ExecutionsCanBeCutOffAtAnyTime()
    {
        var target = Target<Action<TimeSpan>>("EverybodyWakesUp");
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            for (var steps = 100; steps <= 3_000; steps += 100)
            {
                var result = FrayTestRunner.Run(() => target(TimeSpan.FromSeconds(5)), new FrayConfiguration
                {
                    Iterations = 1,
                    Seed = steps,
                    Scheduler = scheduler,
                    MaxScheduledSteps = steps,
                });
                Assert.True(result.BugFound == null, $"{scheduler}, {steps} steps: {result.ErrorReport}");
                Assert.Equal(1, result.AbortedIterations);
            }
        }
    }

    private static void Check(Action target)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            Check(target, scheduler);
        }
    }

    /// <summary>Returns how many steps the executions have taken.</summary>
    private static List<int> Check(Action target, SchedulerKind scheduler)
    {
        var steps = new List<int>();
        var result = FrayTestRunner.Run(() =>
        {
            target();
            steps.Add(FrayRuntime.CurrentThreadContext!.RunContext.Step);
        }, new FrayConfiguration
        {
            // This one takes several times as long.
            Iterations = scheduler == SchedulerKind.Surw ? 3 : 6,
            Seed = 42,
            Scheduler = scheduler,
            MaxScheduledSteps = 40_000,
        });
        Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
        // Only the first one waits for so long before time passes that this may take too many steps.
        Assert.True(result.AbortedIterations <= 1, $"{scheduler}: {result.AbortedIterations} executions were cut off.");
        Assert.True(steps.Skip(3).All(count => count < 15_000), $"{scheduler}: They have taken {string.Join(", ", steps)} steps.");
        return steps;
    }
}
