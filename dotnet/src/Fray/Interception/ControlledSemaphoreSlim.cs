using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="SemaphoreSlim"/>, used by the IL
/// rewriter. The model starts with the real count when an execution uses the
/// semaphore for the first time.
/// </summary>
[Replaces(typeof(SemaphoreSlim))]
public static class ControlledSemaphoreSlim
{
    private sealed class Model
    {
        public int Count;

        /// <summary>How many threads are blocked, or have been woken but do not have their permit yet.</summary>
        public int BlockedThreads;

        /// <summary>In the order in which they get a permit.</summary>
        public readonly List<AsyncWait> AsyncWaits = new();

        public bool TryTake()
        {
            if (Count == 0)
            {
                return false;
            }
            Count--;
            return true;
        }
    }

    /// <summary>A <c>WaitAsync</c> that could not succeed at once.</summary>
    private sealed class AsyncWait
    {
        // Unlike a TaskCompletionSource, it keeps the type of a cancellation exception.
        private AsyncTaskMethodBuilder<bool> _builder = AsyncTaskMethodBuilder<bool>.Create();

        public ModelTimer? Timer;
        public CancellationTokenRegistration Cancellation;

        public Task<bool> Task => _builder.Task;

        public void End(RunContext runContext, bool result, OperationCanceledException? exception = null)
        {
            Timer?.Stop();
            Cancellation.Unregister();
            if (exception == null)
            {
                _builder.SetResult(result);
            }
            else
            {
                _builder.SetException(exception);
            }
            ControlledTask.HasCompleted(runContext, Task);
        }
    }

    private static readonly CancellationToken Canceled = new(canceled: true);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_maxCount")]
    private static extern ref int MaxCount(SemaphoreSlim semaphore);

    private static Model GetModel(RunContext runContext, SemaphoreSlim semaphore) =>
        runContext.StateOf(semaphore, () => new Model { Count = semaphore.CurrentCount });

    // -----------------------------------------------------------------
    // Wait
    // -----------------------------------------------------------------

    public static void Wait(SemaphoreSlim semaphore) => Wait(semaphore, Timeout.Infinite, CancellationToken.None);

    public static void Wait(SemaphoreSlim semaphore, CancellationToken cancellationToken) =>
        Wait(semaphore, Timeout.Infinite, cancellationToken);

    public static bool Wait(SemaphoreSlim semaphore, int millisecondsTimeout) =>
        Wait(semaphore, millisecondsTimeout, CancellationToken.None);

    public static bool Wait(SemaphoreSlim semaphore, int millisecondsTimeout, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return semaphore.Wait(millisecondsTimeout, cancellationToken);
        }
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryWrite);
        // Throws if the semaphore is disposed or the timeout invalid, but does not take anything.
        _ = semaphore.WaitAsync(millisecondsTimeout, Canceled);
        return Wait(runContext, semaphore, millisecondsTimeout, cancellationToken);
    }

    public static bool Wait(SemaphoreSlim semaphore, TimeSpan timeout) =>
        Wait(semaphore, timeout, CancellationToken.None);

    public static bool Wait(SemaphoreSlim semaphore, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return semaphore.Wait(timeout, cancellationToken);
        }
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryWrite);
        _ = semaphore.WaitAsync(timeout, Canceled);
        return Wait(runContext, semaphore, (long)timeout.TotalMilliseconds, cancellationToken);
    }

    private static bool Wait(RunContext runContext, SemaphoreSlim semaphore, long milliseconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var model = GetModel(runContext, semaphore);
        if (model.AsyncWaits.Count > 0)
        {
            // Queues up behind them.
            var wait = WaitAsync(runContext, semaphore, milliseconds, cancellationToken);
            runContext.WaitUntil(wait, ResourceType.Semaphore, () => wait.IsCompleted);
            return wait.GetAwaiter().GetResult();
        }
        model.BlockedThreads++;
        try
        {
            return runContext.WaitUntil(semaphore, ResourceType.Semaphore, model.TryTake,
                runContext.DeadlineFor(milliseconds), cancellationToken);
        }
        finally
        {
            model.BlockedThreads--;
        }
    }

    // -----------------------------------------------------------------
    // WaitAsync
    // -----------------------------------------------------------------

    public static Task WaitAsync(SemaphoreSlim semaphore) =>
        WaitAsync(semaphore, Timeout.Infinite, CancellationToken.None);

    public static Task WaitAsync(SemaphoreSlim semaphore, CancellationToken cancellationToken) =>
        WaitAsync(semaphore, Timeout.Infinite, cancellationToken);

    public static Task<bool> WaitAsync(SemaphoreSlim semaphore, int millisecondsTimeout) =>
        WaitAsync(semaphore, millisecondsTimeout, CancellationToken.None);

    public static Task<bool> WaitAsync(SemaphoreSlim semaphore, int millisecondsTimeout,
        CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return semaphore.WaitAsync(millisecondsTimeout, cancellationToken);
        }
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryWrite);
        _ = semaphore.WaitAsync(millisecondsTimeout, Canceled);
        return WaitAsync(runContext, semaphore, millisecondsTimeout, cancellationToken);
    }

    public static Task<bool> WaitAsync(SemaphoreSlim semaphore, TimeSpan timeout) =>
        WaitAsync(semaphore, timeout, CancellationToken.None);

    public static Task<bool> WaitAsync(SemaphoreSlim semaphore, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return semaphore.WaitAsync(timeout, cancellationToken);
        }
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryWrite);
        _ = semaphore.WaitAsync(timeout, Canceled);
        return WaitAsync(runContext, semaphore, (long)timeout.TotalMilliseconds, cancellationToken);
    }

    private static Task<bool> WaitAsync(RunContext runContext, SemaphoreSlim semaphore, long milliseconds,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }
        var model = GetModel(runContext, semaphore);
        if (milliseconds == 0 || model.Count > 0)
        {
            return Task.FromResult(runContext.Polled(model.TryTake()));
        }
        var wait = new AsyncWait();
        model.AsyncWaits.Add(wait);
        ControlledTask.EnsurePromiseEntry(wait.Task);
        if (milliseconds != Timeout.Infinite)
        {
            wait.Timer = runContext.StartTimer(runContext.DeadlineFor(milliseconds), () =>
            {
                if (!cancellationToken.IsCancellationRequested && model.AsyncWaits.Remove(wait))
                {
                    wait.End(runContext, result: false);
                }
            });
        }
        wait.Cancellation = cancellationToken.UnsafeRegister(_ =>
        {
            if (FrayRuntime.ControlledContext() == runContext)
            {
                // Takes effect a moment later. Until then, it can still get a permit.
                ControlledCarrier.Start(runContext, () =>
                {
                    runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryWrite);
                    if (model.AsyncWaits.Remove(wait))
                    {
                        wait.End(runContext, result: false, new OperationCanceledException(cancellationToken));
                    }
                }, "semaphore-cancellation");
            }
        }, null);
        return wait.Task;
    }

    // -----------------------------------------------------------------
    // Release
    // -----------------------------------------------------------------

    public static int Release(SemaphoreSlim semaphore) => Release(semaphore, 1);

    public static int Release(SemaphoreSlim semaphore, int releaseCount)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return UncontrolledCode.Signal(() => semaphore.Release(releaseCount));
        }
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryWrite);
        if (releaseCount < 1)
        {
            // Throws.
            return semaphore.Release(releaseCount);
        }
        // Throws if the semaphore is disposed.
        _ = semaphore.WaitAsync(0, Canceled);
        var model = GetModel(runContext, semaphore);
        var previousCount = model.Count;
        if (MaxCount(semaphore) - previousCount < releaseCount)
        {
            throw new SemaphoreFullException();
        }
        model.Count += releaseCount;
        runContext.Wake(semaphore);
        // The threads that are blocked come first.
        while (model.Count > model.BlockedThreads && model.AsyncWaits.Count > 0)
        {
            var wait = model.AsyncWaits[0];
            model.AsyncWaits.RemoveAt(0);
            model.Count--;
            wait.End(runContext, result: true);
        }
        return previousCount;
    }

    public static int GetCurrentCount(SemaphoreSlim semaphore)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return semaphore.CurrentCount;
        }
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryRead);
        var count = GetModel(runContext, semaphore).Count;
        runContext.Polled(count > 0);
        return count;
    }
}
