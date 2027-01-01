using Fray.Xunit;
using Xunit;

namespace Fray.Tests;

/// <summary>
/// Exercises the <c>[FrayFact]</c> xUnit integration: each test body is
/// explored across many schedules; a found bug would fail the test with
/// <see cref="FrayBugFoundException"/>. Every iteration has its own instance.
/// </summary>
public class FrayFactTests
{
    private readonly FrayShared<int> _counter = new(0);
    private readonly FrayLock _mutex = new();

    [FrayFact(Iterations = 100, Seed = 7)]
    public void LockedCounterIsAlwaysConsistent()
    {
        void Increment() => _mutex.WithLock(() => _counter.Value = _counter.Value + 1);

        var t1 = FrayThread.StartNew(Increment);
        var t2 = FrayThread.StartNew(Increment);
        t1.Join();
        t2.Join();
        Assert.Equal(2, _counter.Value);
    }

    [FrayTheory(Iterations = 50, Seed = 3), InlineData(1), InlineData(3)]
    public void EveryRowIsExplored(int threadCount)
    {
        var threads = Enumerable.Range(0, threadCount)
            .Select(_ => FrayThread.StartNew(() => _mutex.WithLock(() => _counter.Value = _counter.Value + 1))).ToList();
        threads.ForEach(thread => thread.Join());
        Assert.Equal(threadCount, _counter.Value);
    }

    [FrayFact(Iterations = 75, Seed = 11, Scheduler = SchedulerKind.Pos)]
    public void ConditionHandoffDeliversValue()
    {
        var mutex = new FrayLock();
        var ready = mutex.NewCondition();
        var slot = new FrayShared<int>(0);
        var hasValue = new FrayShared<bool>(false);

        var consumer = FrayThread.StartNew(() =>
        {
            mutex.Lock();
            try
            {
                while (!hasValue.Value)
                {
                    ready.Await();
                }
                Assert.Equal(42, slot.Value);
            }
            finally
            {
                mutex.Unlock();
            }
        });

        mutex.Lock();
        try
        {
            slot.Value = 42;
            hasValue.Value = true;
            ready.SignalAll();
        }
        finally
        {
            mutex.Unlock();
        }
        consumer.Join();
    }

    [FrayFact]
    public void DefaultConfigurationRunsThreads()
    {
        var done = new FrayShared<bool>(false);
        var worker = FrayThread.StartNew(() => done.Value = true);
        worker.Join();
        Assert.True(done.Value);
    }
}
