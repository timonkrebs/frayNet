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

    private const int ManySteps = 40_000;

    /// <summary>For examples in which there is a new thread in almost every step, because that takes longer.</summary>
    private const int FewSteps = 10_000;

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
    [InlineData("AsksAnotherThreadAfterASignalOfATimer")]
    [InlineData("AsksWithATimeout")]
    [InlineData("DoesMuchWithTheAnswer")]
    [InlineData("LetsAThreadAskAnotherOne")]
    [InlineData("StartsAnotherThread")]
    [InlineData("NeedsALock")]
    [InlineData("NeedsALockForLong")]
    [InlineData("NeedsALockOfASlowThread")]
    [InlineData("NeedsAWriterLock")]
    [InlineData("NeedsTheLockOfASlowReader")]
    [InlineData("NeedsASemaphore")]
    [InlineData("NeedsAnAsynchronousLock", FewSteps)]
    [InlineData("NextToCodeThatYields", 2 * FewSteps)]
    [InlineData("NextToASleeperWithALock")]
    [InlineData("NextToASleeperWithAWriterLock")]
    [InlineData("NextToASleeperWithAMutex")]
    public void IsHardlyEverLate(string method, int maxSteps = ManySteps)
    {
        var target = Target<Func<TimeSpan, int>>(method);
        Check(() => ExpectToBeOnTime(target), maxSteps);

        WithoutFray.Run(patience => Assert.InRange(target(TimeSpan.FromMilliseconds(20 * patience)), 2, 40));
    }

    /// <summary>What the clock does does not depend on the scheduler, and this one takes several times as long.</summary>
    [Theory]
    [InlineData("AsksAnotherThread")]
    [InlineData("NeedsALock")]
    public void SurwIsNotLateEither(string method)
    {
        var target = Target<Func<TimeSpan, int>>(method);
        Check(() => ExpectToBeOnTime(target), ManySteps, SchedulerKind.Surw);
    }

    private static void ExpectToBeOnTime(Func<TimeSpan, int> target)
    {
        var times = target(TimeSpan.FromSeconds(2));
        if (times < 18)
        {
            throw new InvalidOperationException($"This has only worked {times} times instead of 20 times.");
        }
    }

    [Theory]
    [InlineData("EverybodyWorks")]
    [InlineData("EverybodyGetsTheLock")]
    [InlineData("EverybodyGetsTheWriterLock")]
    [InlineData("EverybodyGetsTheSemaphore")]
    [InlineData("EverybodyGetsTheirLocks")]
    [InlineData("EverybodyGetsTheLockAfterASleep")]
    [InlineData("EverybodyStartsTheNextTask", FewSteps)]
    [InlineData("EverybodyIsReady")]
    [InlineData("EverybodyIsAlive")]
    [InlineData("EverybodyWakesUp")]
    [InlineData("EverybodyWorksDuringADelay")]
    [InlineData("SomebodyWakesUpWithALock")]
    public void NobodyIsLeftOut(string method, int maxSteps = ManySteps)
    {
        var target = Target<Action<TimeSpan>>(method);
        Check(() => target(TimeSpan.FromSeconds(5)), maxSteps);

        WithoutFray.Run(patience => target(TimeSpan.FromMilliseconds(50 * patience)));
    }

    /// <summary>Even if others are always faster to take what it needs, or if the scheduler prefers them.</summary>
    [Theory]
    [InlineData("OneOfThemGetsTheLock")]
    [InlineData("OneOfThemGetsTheWriterLock")]
    [InlineData("OneOfThemGetsTheSemaphore")]
    [InlineData("OneOfThemWorksAfterASleep")]
    public void NobodyWaitsForeverForATurn(string method)
    {
        var target = Target<Action>(method);
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var result = FrayTestRunner.Run(target, new FrayConfiguration
            {
                Iterations = 20,
                Seed = 42,
                Scheduler = scheduler,
                MaxScheduledSteps = 10_000,
            });
            Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
            Assert.True(result.AbortedIterations == 0, $"{scheduler}: {result.AbortedIterations} executions were cut off.");
        }

        WithoutFray.Run(target);
    }

    /// <summary>The scheduler prefers the other one, and can do so for as long as usual.</summary>
    [Fact]
    public void WhoeverHasWaitedForASignalIsNotUrgent()
    {
        var target = Target<Func<bool>>("TheOtherOneIsFaster");
        var results = new List<bool>();
        FrayTestRunner.Run(() => results.Add(target()), new FrayConfiguration { Iterations = 1, Scheduler = SchedulerKind.Fifo });
        Assert.Equal(new[] { false }, results);
    }

    /// <summary>It is their turn, but nobody knows whose first.</summary>
    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    public void ThreadsThatWakeUpTogetherRunInAnyOrder(SchedulerKind scheduler)
    {
        var target = Target<Func<TimeSpan, int>>("SomebodyIsFaster");
        var seen = new HashSet<int>();
        FrayTestRunner.Run(() => { seen.Add(target(TimeSpan.FromSeconds(1))); },
            new FrayConfiguration { Iterations = 20, Seed = 42, Scheduler = scheduler });
        Assert.Equal(new[] { 1, 2 }, seen.Order());
    }

    /// <summary>It does not matter whose turn it would have been next.</summary>
    [Fact]
    public void ExecutionsCanBeCutOffAtAnyTime()
    {
        var target = Target<Action<TimeSpan>>("EverybodyWakesUp");
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            for (var steps = 200; steps <= 3_000; steps += 200)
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

    private static void Check(Action target, int maxSteps)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>().Where(scheduler => scheduler != SchedulerKind.Surw))
        {
            Check(target, maxSteps, scheduler);
        }
    }

    private static void Check(Action target, int maxSteps, SchedulerKind scheduler)
    {
        var steps = new List<int>();
        var result = FrayTestRunner.Run(() =>
        {
            target();
            steps.Add(FrayRuntime.CurrentThreadContext!.RunContext.Step);
        }, new FrayConfiguration
        {
            Iterations = 6,
            // With this one, every rule of the clock makes a difference somewhere.
            Seed = 2,
            Scheduler = scheduler,
            MaxScheduledSteps = maxSteps,
        });
        Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
        // Only the first one waits for so long before time passes that this may take too many steps.
        Assert.True(result.AbortedIterations <= 1, $"{scheduler}: {result.AbortedIterations} executions were cut off.");
        Assert.True(steps.Skip(3).All(count => count < 20_000), $"{scheduler}: They have taken {string.Join(", ", steps)} steps.");
    }
}
