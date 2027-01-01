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
        /// <summary>Completes with the permit. The thread that releases it does not run what waits for this.</summary>
        public readonly TaskCompletionSource<bool> Permit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>To be called after <see cref="Permit"/> has completed, if that is not all there is to do.</summary>
        public Action? End;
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
        using var call = RunContext.BeginCall();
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
        using var call = RunContext.BeginCall();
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
            ControlledTask.Await(runContext, wait, ResourceType.Semaphore);
            return wait.GetAwaiter().GetResult();
        }
        using var limit = runContext.LimitWait(milliseconds);
        model.BlockedThreads++;
        try
        {
            return runContext.WaitUntil(semaphore, ResourceType.Semaphore, model.TryTake, limit.Deadline,
                cancellationToken);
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
        using var call = RunContext.BeginCall();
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
        using var call = RunContext.BeginCall();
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
        if (milliseconds >= uint.MaxValue)
        {
            // Like .NET 10, which only notices it now. Older versions have already rejected it.
            return Task.FromException<bool>(new ArgumentOutOfRangeException("timeout"));
        }
        var wait = new AsyncWait();
        model.AsyncWaits.Add(wait);
        if (milliseconds == Timeout.Infinite && !cancellationToken.CanBeCanceled)
        {
            return ControlledTask.Track(wait.Permit.Task);
        }
        // Unlike a TaskCompletionSource, it keeps the type of a cancellation exception.
        var builder = AsyncTaskMethodBuilder<bool>.Create();
        var task = ControlledTask.Track(builder.Task);
        ModelTimer? timer = null;
        CancellationTokenRegistration cancellation = default;
        // As in .NET, this happens elsewhere and a moment later.
        var startEnd = ControlledCarrier.StartLater(runContext, () =>
        {
            bool isInVain;
            bool isCanceled;
            using (RunContext.BeginCall())
            {
                runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryWrite);
                // Until now, it could still get a permit, and the reason could still change.
                isInVain = model.AsyncWaits.Remove(wait);
                isCanceled = isInVain && cancellationToken.IsCancellationRequested;
                ControlledTask.BeforeCompletion(task);
            }
            if (isCanceled)
            {
                builder.SetException(new OperationCanceledException(cancellationToken));
            }
            else
            {
                builder.SetResult(!isInVain);
            }
        }, "semaphore-wait");
        wait.End = () =>
        {
            using var call = RunContext.BeginCall();
            timer?.Stop();
            cancellation.Unregister();
            startEnd();
            wait.End = null;
        };
        if (milliseconds != Timeout.Infinite)
        {
            timer = runContext.StartTimer(runContext.DeadlineFor(milliseconds), () => wait.End?.Invoke());
        }
        cancellation = CancellationCallbacks.React(runContext, cancellationToken, () => wait.End?.Invoke());
        return task;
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
        using var call = RunContext.BeginCall();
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
            ControlledTask.Complete(wait.Permit.Task, () => wait.Permit.TrySetResult(true));
            wait.End?.Invoke();
        }
        return previousCount;
    }

    public static int GetCurrentCount(SemaphoreSlim semaphore)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return semaphore.CurrentCount;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(semaphore, MemoryOpType.MemoryRead);
        // A loop may wait for any value.
        runContext.Polled(false);
        return GetModel(runContext, semaphore).Count;
    }
}
