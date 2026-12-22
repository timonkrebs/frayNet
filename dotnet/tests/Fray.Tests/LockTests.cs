#if NET9_0_OR_GREATER
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that locks with <see cref="Lock"/>.</summary>
public class LockTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public LockTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string methodName) =>
        _fixture.Assembly.GetType("Fray.TargetCode.LockTargets")!.GetMethod(methodName)!.CreateDelegate<Action>();

    [Theory]
    [InlineData("LockedUpdates")]
    [InlineData("CanBeEnteredRepeatedly")]
    [InlineData("MistakesAreRejected")]
    [InlineData("OtherThreadsCannotEnter")]
    public void BehavesLikeInDotNet(string target)
    {
        var result = FrayTestRunner.Run(Target(target), new FrayConfiguration { Iterations = 500, Seed = 42 });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        // The same code without Fray.
        Target(target)();
    }

    [Fact]
    public void FindsLockInversion()
    {
        var result = FrayTestRunner.Run(Target("DeadlockProne"),
            new FrayConfiguration { Iterations = 500, Seed = 42 });
        Assert.IsType<DeadlockException>(result.BugFound);
    }

    /// <summary>When an iteration times out, its threads may leave their locks long after the run.</summary>
    [Fact]
    public void LeavingALockAfterTheRunDoesNoHarm()
    {
        var holdTheLockDuring = _fixture.Assembly.GetType("Fray.TargetCode.LockTargets")!
            .GetMethod("HoldTheLockDuring")!.CreateDelegate<Action<Action>>();
        using var release = new ManualResetEventSlim();
        Thread? thread = null;
        var result = FrayTestRunner.Run(() => holdTheLockDuring(() =>
        {
            thread = Thread.CurrentThread;
            release.Wait(); // Blocks for real: this assembly is not rewritten.
        }), new FrayConfiguration { Iterations = 1, IterationTimeoutMs = 200 });
        Assert.IsType<FrayInternalException>(result.BugFound);
        release.Set();
        thread!.Join();

        var next = new Thread(() => holdTheLockDuring(() => { })) { IsBackground = true };
        next.Start();
        Assert.True(next.Join(5_000), "The lock can no longer be entered.");
    }

    [Fact]
    public void FindsMixUpWithMonitor()
    {
        var result = FrayTestRunner.Run(Target("MixedUpWithMonitor"),
            new FrayConfiguration { Iterations = 500, Seed = 42 });
        Assert.Contains("Lost update", result.BugFound?.Message);
    }
}
#endif
