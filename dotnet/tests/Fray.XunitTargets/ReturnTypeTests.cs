using System.Threading.Channels;
using Fray.Xunit;
using Xunit;

namespace Fray.XunitTargets;

/// <summary>Whatever a test returns, nothing that it does gets lost.</summary>
public class ReturnTypeTests
{
    [FrayFact(Iterations = 3)]
    public Task ReturnsTheTaskOfSomebodyElse() => FailLater();

    [FrayFact(Iterations = 3)]
    public async Task<string> ReturnsATaskWithAResult()
    {
        await FailLater();
        return "";
    }

    [FrayFact(Iterations = 3)]
    public Task ReturnsATaskWithSeveralFailures() => Task.WhenAll(Task.Delay(1), FailLater(), FailLater());

    [FrayFact(Iterations = 3)]
    public async Task ReturnsACanceledTask()
    {
        using var source = new CancellationTokenSource(1000);
        await Task.Delay(Timeout.Infinite, source.Token);
    }

    [FrayFact(Iterations = 3)]
    public Task ReturnsATaskThatNobodyStarts() => new(() => { });

    [FrayFact(Iterations = 3)]
    public Task ReturnsNothing() => null!;

    [FrayFact(Iterations = 3)]
    public Task FailsBeforeItReturns() => throw new InvalidOperationException(CleanUpTests.Failure);

    [FrayTheory(Iterations = 3), InlineData(1), InlineData(2)]
    public async Task HasParameters(int number)
    {
        await Task.Yield();
        Journal.Add($"{number}");
    }

    internal static async Task FailLater()
    {
        await Task.Delay(1000);
        throw new InvalidOperationException(CleanUpTests.Failure);
    }
}

/// <summary>xUnit 2 does not wait for these.</summary>
public class ValueTaskTests
{
    [FrayFact]
    public async ValueTask ReturnsAValueTask() => await ReturnTypeTests.FailLater();

    [FrayFact]
    public async ValueTask<int> ReturnsAValueTaskWithAResult()
    {
        await ReturnTypeTests.FailLater();
        return 1;
    }

    /// <summary>It can only be awaited once.</summary>
    [FrayFact]
    public ValueTask<bool> ReturnsTheValueTaskOfAnObject()
    {
        var channel = Channel.CreateUnbounded<int>();
        Task.Run(() => channel.Writer.Complete(new InvalidOperationException(CleanUpTests.Failure)));
        return channel.Reader.WaitToReadAsync();
    }
}
