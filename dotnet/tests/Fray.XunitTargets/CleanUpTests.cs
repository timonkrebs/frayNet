using Fray.Core.Scheduling;
using Fray.TargetLibrary;
using Fray.Xunit;
using Xunit;

namespace Fray.XunitTargets;

/// <summary>Whatever goes wrong in a test, it cleans up with the help of other threads, and needs what they have locked.</summary>
public class CleanUpTests : IAsyncLifetime, IDisposable
{
    public const string Failure = "The test has failed.";

    private readonly object _gate = new();
    private readonly SemaphoreSlim _stop = new(0);
    private readonly Thread _worker;

    public CleanUpTests()
    {
        _worker = new Thread(() =>
        {
            _stop.Wait();
            Journal.Add("The worker has stopped.");
        });
        _worker.Start();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    [FrayFact]
    public void Fails()
    {
        lock (_gate)
        {
            throw new InvalidOperationException(Failure);
        }
    }

    [FrayFact]
    public async Task FailsInAnotherTask() => await Task.Run(async () =>
    {
        await Task.Yield();
        throw new InvalidOperationException(Failure);
    });

    [FrayFact]
    public void AnotherThreadFails()
    {
        new Thread(() =>
        {
            lock (_gate)
            {
                throw new InvalidOperationException(Failure);
            }
        }).Start();
        Thread.Sleep(1000);
        lock (_gate)
        {
        }
    }

    [FrayFact]
    public void WaitsForever() => new ManualResetEventSlim().Wait();

    [FrayFact]
    public async Task WaitsForeverAsynchronously() => await new TaskCompletionSource().Task;

    [FrayFact]
    public void OthersWaitForever()
    {
        Task.WaitAll(
            Task.Run(() =>
            {
                lock (_gate)
                {
                    new ManualResetEventSlim().Wait();
                }
            }),
            Task.Run(() =>
            {
                lock (_gate)
                {
                }
            }));
    }

    /// <summary>In .NET, nobody would ever get the lock again.</summary>
    [FrayFact]
    public void AnotherThreadKeepsTheLock()
    {
        var thread = new Thread(() =>
        {
            Monitor.Enter(_gate);
            new ManualResetEventSlim().Wait();
            Monitor.Exit(_gate);
        });
        thread.Start();
        thread.Join();
    }

    [FrayFact(MaxScheduledSteps = 500)]
    public void Loops()
    {
        lock (_gate)
        {
            while (true)
            {
                Thread.Yield();
            }
        }
    }

    [FrayFact(MaxScheduledSteps = 500)]
    public void AnotherThreadLoops()
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                Interlocked.Increment(ref _count);
            }
        });
        thread.Start();
        thread.Join();
    }

    /// <summary>Nobody can say whether it would end at some point.</summary>
    [FrayFact(MaxScheduledSteps = 500, Scheduler = SchedulerKind.Pct, Iterations = 1)]
    public void AnotherThreadLoopsWithPct() => AnotherThreadLoops();

    private int _count;

    public async Task DisposeAsync()
    {
        // Time goes on, and new threads can be started.
        var start = DateTime.UtcNow;
        await Task.Delay(1000);
        await Task.Run(() => Journal.Add($"One second later: {(DateTime.UtcNow - start).TotalSeconds >= 1}"));
        Journal.Add("DisposeAsync");
    }

    public void Dispose()
    {
        if (!Monitor.TryEnter(_gate))
        {
            Journal.Add("Somebody still has the lock.");
        }
        _stop.Release();
        _worker.Join();
        Journal.Add("Dispose");
    }
}

/// <summary>A test can be cut off anywhere, even in the last thing that it does.</summary>
public class CutOffTests : IDisposable
{
    public const int StepLimit = 20;

    public static IEnumerable<object[]> Steps => Enumerable.Range(0, StepLimit).Select(steps => new object[] { steps });

    [FrayTheory(Iterations = 1, MaxScheduledSteps = StepLimit, Scheduler = SchedulerKind.Fifo), MemberData(nameof(Steps))]
    public void ALibraryCompletesATask(int steps)
    {
        var promise = new Promise();
        _ = WaitForAsync(promise);
        _ = promise.Task.ContinueWith(_ => Thread.Yield(), TaskContinuationOptions.ExecuteSynchronously);
        for (var i = 0; i < steps; i++)
        {
            Thread.Yield();
        }
        promise.Keep();
    }

    private static async Task WaitForAsync(Promise promise)
    {
        await promise.Task;
        Thread.Yield();
    }

    public void Dispose()
    {
        Thread.Yield();
        Journal.Add("Dispose");
    }
}

/// <summary>Nobody has told the thread to stop.</summary>
public class CleanUpWaitsForAThreadTests : IDisposable
{
    private readonly Thread _worker = new(() => new ManualResetEventSlim().Wait());

    [FrayFact]
    public void StartsAThread() => _worker.Start();

    public void Dispose()
    {
        _worker.Join();
        Journal.Add("Dispose");
    }
}

/// <summary>There is no instance then that somebody could dispose of.</summary>
public class ConstructorFailsTests : IAsyncLifetime, IDisposable
{
    private static int _instances;

    public ConstructorFailsTests()
    {
        Journal.Add("constructor");
        if (++_instances % 2 == 0)
        {
            throw new InvalidOperationException(CleanUpTests.Failure);
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    [FrayFact(Iterations = 3)]
    public void OnlyWorksOnce() => Journal.Add("test");

    public Task DisposeAsync()
    {
        Journal.Add("DisposeAsync");
        return Task.CompletedTask;
    }

    public void Dispose() => Journal.Add("Dispose");
}

/// <summary>In .NET, the clean-up would never end either.</summary>
public class CleanUpWaitsForeverTests : IAsyncLifetime, IDisposable
{
    private readonly SemaphoreSlim _mutex = new(1);

    public Task InitializeAsync() => Task.CompletedTask;

    [FrayFact]
    public async Task OthersWaitForever() => await Task.Run(async () =>
    {
        await _mutex.WaitAsync();
        try
        {
            await new TaskCompletionSource().Task;
        }
        finally
        {
            _mutex.Release();
        }
    });

    public async Task DisposeAsync()
    {
        Journal.Add("DisposeAsync begins");
        await _mutex.WaitAsync();
        Journal.Add("DisposeAsync ends");
    }

    public void Dispose() => Journal.Add("Dispose");
}

/// <summary>The clean-up is a part of the test.</summary>
public class CleanUpFailsTests : IAsyncLifetime, IDisposable
{
    private readonly SemaphoreSlim _never = new(0);
    private bool _isDisposed;
    private bool _waits;

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Only sometimes.</summary>
    [FrayFact(Iterations = 1000)]
    public void UsesAfterDisposal() => new Thread(() =>
    {
        if (Volatile.Read(ref _isDisposed))
        {
            throw new InvalidOperationException(CleanUpTests.Failure);
        }
    }).Start();

    [FrayFact]
    public void WaitsForeverAtTheEnd() => _waits = true;

    public async Task DisposeAsync()
    {
        if (_waits)
        {
            await _never.WaitAsync();
        }
    }

    public void Dispose()
    {
        Volatile.Write(ref _isDisposed, true);
        Journal.Add("Dispose");
    }
}
