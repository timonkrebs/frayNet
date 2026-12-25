using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that interrupts threads while they wait.</summary>
public class InterruptTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public InterruptTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.InterruptTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    /// <summary>A thread must not wake up without a reason: there would be nothing left to interrupt.</summary>
    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 200, Seed = 42, AllowSpuriousWakeups = false });

    private static void AssertBehavesLikeInDotNet(Action<Action<Thread>> target)
    {
        var result = Explore(() => target(_ => { }));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("Monitor.TryEnter")]
    [InlineData("Monitor.Wait")]
    [InlineData("Mutex")]
    [InlineData("AutoResetEvent")]
    [InlineData("ManualResetEvent")]
    [InlineData("Semaphore")]
    [InlineData("WaitAny")]
    [InlineData("WaitAll")]
    [InlineData("ManualResetEventSlim")]
    [InlineData("SemaphoreSlim")]
    [InlineData("CountdownEvent")]
    [InlineData("Barrier")]
    [InlineData("Task.Wait")]
    [InlineData("Task.Result")]
    [InlineData("Task.GetAwaiter().GetResult()")]
    [InlineData("BlockingCollection")]
    [InlineData("ReaderWriterLockSlim, reader")]
    [InlineData("ReaderWriterLockSlim, writer")]
    public void TheFirstEventCounts(string kind)
    {
        var target = Target<Action<string, bool, Action<Thread>>>("TheFirstEventCounts");
        AssertBehavesLikeInDotNet(pause => target(kind, false, pause));
        AssertBehavesLikeInDotNet(pause => target(kind, true, pause));
        AssertBehavesLikeInDotNet(_ => Target<Action<string>>("TheInterruptCanBeEarly")(kind));
    }

    [Theory]
    [InlineData("AnInterruptEndsOnlyOneWait")]
    [InlineData("TheTimeoutCanComeFirst")]
    [InlineData("AnInterruptMayEndAJoin")]
    public void BehavesLikeInDotNet(string method) => AssertBehavesLikeInDotNet(Target<Action<Action<Thread>>>(method));

    /// <summary>Not compared with .NET, because that would take luck. And .NET 11.0.1 can lose the lock.</summary>
    [Theory]
    [InlineData("IsInterruptedAlthoughItGotBothSignals")]
    [InlineData("IsInterruptedWhileItWaitsForTheLock")]
    public void BothCanHappen(string method)
    {
        var target = Target<Func<bool>>(method);
        var results = new HashSet<bool>();

        var result = Explore(() => results.Add(target()));

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(2, results.Count);
    }
}
