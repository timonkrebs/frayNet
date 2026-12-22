using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Fray.TargetCode;

/// <summary>
/// Plain code with concurrency APIs that Fray does not control. It is never
/// run: the tests check that the rewriter reports it.
/// </summary>
public static class UncontrolledTargets
{
    private static readonly Lazy<int> Lazy = new(() => 1);
    private static int _number;
    private static string? _text;

    // The compiler makes events thread-safe with Interlocked: not worth a report.
    public static event Action? Changed;

    public static void BlocksForReal(Mutex mutex, SemaphoreSlim semaphore, object monitor)
    {
        mutex.WaitOne();
        mutex.ReleaseMutex();
        semaphore.Wait(TimeSpan.FromSeconds(1));
        semaphore.Wait(); // Controlled, unlike the overload above.
        Monitor.Wait(monitor, 1, exitContext: false);
        _number += Lazy.Value;
        Changed?.Invoke();
    }

    public static void RunsElsewhere()
    {
        Task.Run(async () => await Task.Yield());
        ThreadPool.QueueUserWorkItem(_ => { });
        using var timer = new Timer(_ => { });
        using var delayed = new CancellationTokenSource(1000);
        using var harmless = new CancellationTokenSource();
    }

    public static int WaitsForAnAwaiter() => Task.Run(() => 1).GetAwaiter().GetResult();

    public static async Task<int> WaitsForAnAwaiterWithinAsync()
    {
        await Task.Yield();
        return Task.Run(() => 1).ConfigureAwait(false).GetAwaiter().GetResult();
    }

    public static async IAsyncEnumerable<int> Iterator()
    {
        await Task.Yield();
        yield return 1;
    }

    public static async Task AwaitsSomethingElse() => await new CustomAwaitable();

#if NET11_0_OR_GREATER
    /// <summary>The runtime suspends such a method by itself, without a state machine.</summary>
    [RuntimeAsyncMethodGeneration(true)]
    public static async Task AwaitsWithinTheRuntime() => await Task.Run(() => { });
#endif

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void LocksTheType() => _number++;

    public static int GivesNobodyATurn(ConcurrentDictionary<int, int> dictionary, CancellationToken token)
    {
        dictionary.TryAdd(1, 1);
        token.ThrowIfCancellationRequested();
        Interlocked.CompareExchange(ref _text, "", null);
        Interlocked.Increment(ref _number); // Controlled.
        return Volatile.Read(ref _number);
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
