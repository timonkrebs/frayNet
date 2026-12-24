using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Fray.TargetCode;

/// <summary>
/// Plain code with concurrency APIs that Fray does not control. It is never
/// run: the tests check that the rewriter reports it.
/// </summary>
public static class UncontrolledTargets
{
    private static readonly ReaderWriterLock Writing = new();
    private static int _number;

    public static void BlocksForReal(IAsyncResult operation, SemaphoreSlim semaphore, object monitor)
    {
        // It is not the waiting that Fray does not control, but where the handles come from.
        WaitHandle.WaitAny(new[] { semaphore.AvailableWaitHandle, operation.AsyncWaitHandle });
        Monitor.Wait(monitor, 1, exitContext: false);
        Monitor.Wait(monitor); // Controlled, unlike the overload above.
        Writing.AcquireWriterLock(1);
    }

    public static void BelongsToOthers()
    {
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, "name");
        using var semaphore = new Semaphore(0, 1, "name");
        using var process = new ManualResetEvent(false) { SafeWaitHandle = signal.SafeWaitHandle };
    }

    public static void RunsElsewhere(WaitHandle handle, Task[] tasks)
    {
        Task.Factory.StartNew(() => { }); // Controlled, unlike the other methods of the factory.
        Task.Factory.ContinueWhenAll(tasks, _ => { });
        ThreadPool.QueueUserWorkItem(_ => { }); // Controlled.
        ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => { }, null, 1, executeOnlyOnce: true);
        ThreadPool.UnsafeRegisterWaitForSingleObject(handle, (_, _) => { }, null, 1, executeOnlyOnce: true);
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        timer.WaitForNextTickAsync();
    }

    /// <summary>Its own timers are those of the system in the end.</summary>
    public sealed class SlowTime : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, 2 * dueTime, 2 * period);
    }

    public static Func<int> ReadsAnAwaiterLater() => Task.Run(() => 1).GetAwaiter().GetResult;

    public static void DoesNotWait() => Task.Yield().GetAwaiter().GetResult();

    public static async IAsyncEnumerable<int> Iterator()
    {
        await Task.Yield();
        yield return 1;
    }

    public static async Task GoesThroughAStream()
    {
        await foreach (var _ in Iterator())
        {
        }
        await foreach (var _ in Iterator().ConfigureAwait(false))
        {
        }
    }

    /// <summary>Controlled, unlike other streams.</summary>
    public static async Task GoesThroughAChannel(ChannelReader<int> reader)
    {
        await foreach (var _ in reader.ReadAllAsync())
        {
        }
        await foreach (var _ in reader.ReadAllAsync().ConfigureAwait(false))
        {
        }
    }

    public static async Task AwaitsSomethingElse() => await new CustomAwaitable();

#if NET10_0_OR_GREATER
    /// <summary>Only the last call awaits something, the others describe what.</summary>
    public static ValueTask<int> LeavesTheAwaitingToLinq(IEnumerable<int> numbers) =>
        numbers.ToAsyncEnumerable().Where(number => number > 0).CountAsync();
#endif

#if NET11_0_OR_GREATER
    /// <summary>The runtime suspends such a method by itself, without a state machine.</summary>
    [RuntimeAsyncMethodGeneration(true)]
    public static async Task AwaitsWithinTheRuntime() => await Task.Run(() => { });

    public static int CombinesFlagsOfAnyType() => Interlocked.Or<int>(ref _number, 1);
#endif

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void LocksTheType() => _number++;

    public static int GivesNobodyATurn(ConcurrentDictionary<int, int> dictionary, CancellationToken token)
    {
        dictionary.TryAdd(1, 1);
        token.ThrowIfCancellationRequested(); // Controlled, unlike a delegate that calls it.
        Action check = token.ThrowIfCancellationRequested;
        check();
        Thread.SpinWait(1);
        Interlocked.Increment(ref _number); // Controlled.
        return Volatile.Read(ref _number); // Controlled.
    }

#if NET9_0_OR_GREATER
    public static bool GivesNobodyATurn(ConcurrentDictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup) =>
        lookup.TryAdd("1", 1);
#endif

    public sealed class CustomAwaitable : INotifyCompletion
    {
        public bool IsCompleted => false;
        public CustomAwaitable GetAwaiter() => this;
        public void OnCompleted(Action continuation) => continuation();
        public void GetResult() { }
    }
}
