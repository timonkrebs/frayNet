using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Infinite and invalid timeouts mean the same as in the BCL.</summary>
public class TimeoutTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public TimeoutTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string methodName) =>
        _fixture.Assembly.GetType("Fray.TargetCode.TimeoutTargets")!
            .GetMethod(methodName)!.CreateDelegate<Action>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InfiniteSleepNeverReturns(bool sleepAsYield)
    {
        var result = FrayTestRunner.Run(() =>
        {
            FrayThread.Sleep(Timeout.Infinite);
            throw new InvalidOperationException("Returned from an infinite sleep.");
        }, new FrayConfiguration { Iterations = 1, Seed = 1, SleepAsYield = sleepAsYield });

        Assert.IsType<DeadlockException>(result.BugFound);
    }

    [Theory]
    [InlineData("InfiniteSleep")]
    [InlineData("InfiniteDelay")]
    [InlineData("AwaitedInfiniteDelay")]
    public void WaitingForeverInPlainCodeIsADeadlock(string target)
    {
        var result = FrayTestRunner.Run(Target(target), new FrayConfiguration { Iterations = 1, Seed = 1 });

        Assert.IsType<DeadlockException>(result.BugFound);
    }

    [Fact]
    public void InfiniteSleepCanBeInterrupted()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var interrupted = false;
            var sleeper = FrayThread.StartNew(() =>
            {
                try
                {
                    FrayThread.Sleep(Timeout.Infinite);
                }
                catch (ThreadInterruptedException)
                {
                    interrupted = true;
                }
            });
            sleeper.Interrupt();
            sleeper.Join();
            Assert.True(interrupted);
        }, new FrayConfiguration { Iterations = 100, Seed = 1 });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void TryLockWithInfiniteTimeoutWaitsForTheLock()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var mutex = new FrayLock();
            var holder = FrayThread.StartNew(() => mutex.WithLock(FrayThread.Yield));

            Assert.True(mutex.TryLock(Timeout.Infinite), "Gave up on the lock.");
            mutex.Unlock();
            holder.Join();
        }, new FrayConfiguration { Iterations = 100, Seed = 1 });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlainTimeoutsBehaveLikeInDotNet(bool ignoreTimedBlock)
    {
        foreach (var target in new[]
        {
            "InfiniteTryEnterWaitsForTheLock", "ThreadsAndLocksUnderstandTimeSpans", "WaitingForADelayRespectsBothTimes",
        })
        {
            var result = FrayTestRunner.Run(Target(target), new FrayConfiguration
            {
                Iterations = 100,
                Seed = 1,
                IgnoreTimedBlock = ignoreTimedBlock,
                VirtualClock = !ignoreTimedBlock,
            });

            Assert.True(result.BugFound == null, $"{target}: {result.ErrorReport}");
        }
    }

    [Fact]
    public void TooLongTimeoutsAreRejectedLikeInDotNet()
    {
        var target = Target("TooLongTimeoutsAreRejected");
        var result = FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 1 });
        Assert.True(result.BugFound == null, result.ErrorReport);

        WithoutFray.Run(target);
    }

    [Fact]
    public void InvalidTimeoutIsRejected()
    {
        var result = FrayTestRunner.Run(() => FrayThread.Sleep(-2), new FrayConfiguration { Iterations = 1 });

        Assert.IsType<ArgumentOutOfRangeException>(result.BugFound);
    }

    [Fact]
    public void CountdownEventWithInfiniteTimeoutWaitsWithoutFray()
    {
        var latch = new FrayCountdownEvent(1);
        var signaler = new Thread(() =>
        {
            Thread.Sleep(20);
            latch.Signal();
        });
        signaler.Start();

        Assert.True(latch.Wait(Timeout.Infinite));
        signaler.Join();
    }
}
