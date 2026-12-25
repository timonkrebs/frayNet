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

    /// <param name="target">Gets the time in milliseconds after which a thread is sure to wait.</param>
    private static void AssertBehavesLikeInDotNet(Action<int> target)
    {
        var result = Explore(() => target(1_000));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    private static IEnumerable<T> Results<T>(Func<T> target)
    {
        var results = new SortedSet<T>();
        var result = Explore(() => results.Add(target()));
        Assert.True(result.BugFound == null, result.ErrorReport);
        return results;
    }

    /// <param name="canTellForSure">Whether it only depends on luck at the start of the wait whether the thread
    /// notices the signal or the interrupt. Whatever .NET builds on <see cref="Monitor.Wait(object)"/> also needs a
    /// lock at the end, which the sender of the signal has held.</param>
    [Theory]
    [InlineData("lock", true)]
    [InlineData("Monitor.TryEnter", true)]
    [InlineData("Monitor.Wait", false)]
    [InlineData("Mutex", true)]
    [InlineData("AutoResetEvent", true)]
    [InlineData("ManualResetEvent", true)]
    [InlineData("Semaphore", true)]
    [InlineData("WaitAny", true)]
    [InlineData("WaitAll", true)]
    [InlineData("ManualResetEventSlim", false)]
    [InlineData("SemaphoreSlim", false)]
    [InlineData("CountdownEvent", false)]
    [InlineData("Barrier", false)]
    [InlineData("Task.Wait", false)]
    [InlineData("Task.Result", false)]
    [InlineData("Task.GetAwaiter().GetResult()", false)]
    [InlineData("BlockingCollection", false)]
    [InlineData("ReaderWriterLockSlim, reader", true)]
    [InlineData("ReaderWriterLockSlim, writer", true)]
    public void TheFirstEventCounts(string kind, bool canTellForSure)
    {
        var isInterrupted = Target<Func<string, bool, int, bool>>("IsInterrupted");
        // On Windows, the thread has to look itself whether it can have all of the handles.
        canTellForSure &= kind != "WaitAll" || !OperatingSystem.IsWindows();

        Assert.Equal(new[] { true }, Results(() => isInterrupted(kind, true, 1_000)));
        Assert.Equal(canTellForSure ? new[] { false } : new[] { false, true },
            Results(() => isInterrupted(kind, false, 1_000)));
        Assert.Equal(new[] { false, true }, Results(() => isInterrupted(kind, false, 0)));

        WithoutFray.Run(patience => Assert.True(isInterrupted(kind, true, patience)));
        if (canTellForSure)
        {
            WithoutFray.Run(patience => Assert.False(isInterrupted(kind, false, patience)));
        }
        AssertBehavesLikeInDotNet(_ => Target<Action<string>>("TheInterruptCanBeEarly")(kind));
    }

    [Theory]
    [InlineData("AnInterruptEndsOnlyOneWait")]
    [InlineData("TheTimeoutCanComeFirst")]
    [InlineData("AnInterruptMayEndAJoin")]
    public void BehavesLikeInDotNet(string method) => AssertBehavesLikeInDotNet(Target<Action<int>>(method));

    [Theory]
    [InlineData("Monitor.TryEnter")]
    [InlineData("Monitor.Wait")]
    [InlineData("WaitOne")]
    [InlineData("WaitAny")]
    [InlineData("WaitAll")]
    [InlineData("ManualResetEventSlim")]
    [InlineData("SemaphoreSlim")]
    [InlineData("Task.Wait")]
    [InlineData("ReaderWriterLockSlim, reader")]
    [InlineData("ReaderWriterLockSlim, writer")]
    [InlineData("Thread.Sleep")]
    public void NoThreadIsPunctual(string kind)
    {
        var isInterruptedAfter = Target<Func<int, string, bool>>("IsInterruptedAfter");
        Assert.Equal(new[] { true }, Results(() => isInterruptedAfter(400, kind)));
        Assert.Equal(new[] { false, true }, Results(() => isInterruptedAfter(900, kind)));
        Assert.Equal(new[] { false, true }, Results(() => isInterruptedAfter(1_000, kind)));
        Assert.Equal(new[] { false, true }, Results(() => isInterruptedAfter(1_100, kind)));
        Assert.Equal(new[] { false }, Results(() => isInterruptedAfter(1_600, kind)));
    }

    /// <summary>Not compared with .NET, because that would take luck, and the same goes for the next one.</summary>
    [Fact]
    public void AnInterruptEndsTheNextWaitEvenIfItsSignalIsThere() =>
        Assert.Equal(new[] { false, true }, Results(Target<Func<bool>>("IsInterruptedAlthoughItGotBothSignals")));

    /// <summary>.NET 11.0.1 can lose the lock then.</summary>
    [Fact]
    public void AnInterruptCanEndAWaitThatOnlyNeedsTheLock()
    {
        var isInterrupted = Target<Func<bool, bool?>>("IsInterruptedWhileItWaitsForTheLock");
        Assert.Equal(new bool?[] { false, true }, Results(() => isInterrupted(false)));
        Assert.Equal(new bool?[] { null, false, true }, Results(() => isInterrupted(true)));
    }

    [Fact]
    public void AnInterruptedWaitForAllDoesNotTakeTheSignal() =>
        Assert.Equal(OperatingSystem.IsWindows() ? new[] { false, true } : new[] { false },
            Results(Target<Func<bool>>("IsInterruptedAfterTheLastOfAllSignals")));
}
