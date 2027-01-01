using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that waits for a <see cref="SemaphoreSlim"/>, mostly without blocking a thread.</summary>
public static class SemaphoreTargets
{
    private static async Task<Exception?> FailureOf(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    // -----------------------------------------------------------------
    // Mutual exclusion
    // -----------------------------------------------------------------

    public static void ProtectsAsyncCode() => CountWithin(new SemaphoreSlim(1), workers: 3);

    /// <summary>A bug: two of the workers get in at the same time.</summary>
    public static void LetsInTwo() => CountWithin(new SemaphoreSlim(2), workers: 3);

    private static void CountWithin(SemaphoreSlim semaphore, int workers)
    {
        var count = 0;
        async Task Work()
        {
            await semaphore.WaitAsync();
            try
            {
                var before = count;
                await Task.Yield();
                count = before + 1;
            }
            finally
            {
                semaphore.Release();
            }
        }

        Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Work())).Wait();
        Expect(count == workers, $"Lost update: {count} instead of {workers}.");
    }

    public static void ProtectsThreadsAndAsyncCode()
    {
        using var semaphore = new SemaphoreSlim(1, 1);
        var count = 0;
        var thread = new Thread(() =>
        {
            semaphore.Wait();
            count++;
            semaphore.Release();
        });
        async Task Work()
        {
            Expect(await semaphore.WaitAsync(60_000), "Gave up.");
            count++;
            Expect(semaphore.Release() == 0, "Somebody else was in there.");
        }

        thread.Start();
        Task.WhenAll(Work(), Work()).Wait();
        thread.Join();
        Expect(count == 3, $"Lost update: {count} instead of 3.");
        Expect(semaphore.CurrentCount == 1, $"{semaphore.CurrentCount} permits.");
    }

    public static void LimitsTheNumberOfWorkers()
    {
        using var semaphore = new SemaphoreSlim(2);
        var inside = 0;
        async Task Work()
        {
            await semaphore.WaitAsync().ConfigureAwait(false);
            Expect(Interlocked.Increment(ref inside) <= 2, "Too many workers.");
            await Task.Yield();
            Interlocked.Decrement(ref inside);
            semaphore.Release();
        }

        Task.WhenAll(Work(), Work(), Work(), Work()).Wait();
    }

    // -----------------------------------------------------------------
    // Who gets a permit
    // -----------------------------------------------------------------

    public static void WaitsAreServedInTheirOrder()
    {
        using var semaphore = new SemaphoreSlim(0);
        var waits = new[] { semaphore.WaitAsync(), semaphore.WaitAsync(60_000), semaphore.WaitAsync(-1) };
        Expect(waits.All(wait => !wait.IsCompleted), "There are no permits.");
        Expect(semaphore.Release(2) == 0, "There were permits.");
        Expect(semaphore.CurrentCount == 0, "The permits are still there.");
        waits[0].Wait();
        waits[1].Wait();
        Expect(!waits[2].IsCompleted, "The third one got a permit.");
        Expect(semaphore.Release(3) == 0, "There were permits.");
        waits[2].Wait();
        Expect(semaphore.CurrentCount == 2, "The remaining permits are lost.");
        Expect(semaphore.WaitAsync().IsCompletedSuccessfully, "There is a permit.");
        Expect(semaphore.WaitAsync(0) is { IsCompleted: true, Result: true }, "There is another permit.");
        Expect(semaphore.WaitAsync(0) is { IsCompleted: true, Result: false }, "There is no permit left.");
    }

    public static void EveryKindOfWaitGetsAPermit()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var minute = TimeSpan.FromMinutes(1);
        foreach (var wait in new Func<SemaphoreSlim, Task>[]
        {
            s => s.WaitAsync(), s => s.WaitAsync(token), s => s.WaitAsync(60_000), s => s.WaitAsync(minute),
            s => s.WaitAsync(60_000, token), s => s.WaitAsync(minute, token),
            s => Task.Run(s.Wait), s => Task.Run(() => s.Wait(token)), s => Task.Run(() => s.Wait(60_000)),
            s => Task.Run(() => s.Wait(minute)), s => Task.Run(() => s.Wait(60_000, token)),
            s => Task.Run(() => s.Wait(minute, token)),
        })
        {
            using var semaphore = new SemaphoreSlim(0);
            var waiting = wait(semaphore);
            var releaser = Task.Run(semaphore.Release);
            waiting.Wait();
            Expect(waiting is not Task<bool> { Result: false }, "Timed out.");
            Expect(releaser.Result == 0 && semaphore.CurrentCount == 0, "Nobody took the permit.");
        }
        source.Cancel();
    }

    public static void EveryKindOfWaitTimesOut()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var moment = TimeSpan.FromMilliseconds(10);
        using var semaphore = new SemaphoreSlim(0);
        foreach (var wait in new Func<Task<bool>>[]
        {
            () => semaphore.WaitAsync(0), () => semaphore.WaitAsync(10), () => semaphore.WaitAsync(moment),
            () => semaphore.WaitAsync(10, token), () => semaphore.WaitAsync(moment, token),
            () => Task.FromResult(semaphore.Wait(0)), () => Task.FromResult(semaphore.Wait(10)),
            () => Task.FromResult(semaphore.Wait(moment)), () => Task.FromResult(semaphore.Wait(10, token)),
            () => Task.FromResult(semaphore.Wait(moment, token)),
        })
        {
            Expect(!wait().Result, "Got a permit.");
        }

        // Nothing is left of the waits that have timed out.
        Expect(semaphore.Release() == 0 && semaphore.CurrentCount == 1, "The permit is lost.");
    }

    /// <summary>A thread gets in line behind those that do not block.</summary>
    public static void AThreadWaitsBehindTheOthers()
    {
        using var semaphore = new SemaphoreSlim(0);
        using var source = new CancellationTokenSource();
        var first = semaphore.WaitAsync();
        Expect(!semaphore.Wait(0) && !semaphore.Wait(10), "Got a permit.");
        var blocked = new Thread(semaphore.Wait);
        blocked.Start();
        Thread.Sleep(10);
        semaphore.Release();
        Expect(first.Wait(60_000), "The first one was passed over.");
        semaphore.Release();
        blocked.Join();

        var second = semaphore.WaitAsync();
        source.CancelAfter(10);
        OperationCanceledException? canceled = null;
        try
        {
            semaphore.Wait(source.Token);
        }
        catch (OperationCanceledException e)
        {
            // It has another type if this happens while the thread gets in line.
            canceled = e;
        }
        Expect(canceled?.CancellationToken == source.Token, "Not canceled, or by somebody else.");
        semaphore.Release();
        second.Wait();
    }

    public static void AThreadThatIsAlreadyBlockedComesFirst(Predicate<SemaphoreSlim> blocksAThread)
    {
        using var semaphore = new SemaphoreSlim(0);
        var blocked = new Thread(semaphore.Wait);
        blocked.Start();
        do
        {
            Thread.Sleep(10);
        }
        while (!blocksAThread(semaphore));
        var second = semaphore.WaitAsync();
        semaphore.Release();
        Expect(blocked.Join(60_000) && !second.IsCompleted, "The first one was passed over.");
        semaphore.Release();
        second.Wait();
    }

    public static void AReleaseDoesNotRunContinuations()
    {
        using var semaphore = new SemaphoreSlim(0);
        using var isReleased = new ManualResetEventSlim();
        var continuation = semaphore.WaitAsync()
            .ContinueWith(_ => isReleased.Wait(), TaskContinuationOptions.ExecuteSynchronously);
        semaphore.Release();
        isReleased.Set();
        continuation.Wait();
    }

    // -----------------------------------------------------------------
    // Cancellation
    // -----------------------------------------------------------------

    public static void WaitsEndOnceCanceled()
    {
        static async Task Run()
        {
            using var semaphore = new SemaphoreSlim(0);
            var minute = TimeSpan.FromMinutes(1);
            foreach (var wait in new Func<CancellationToken, Task>[]
            {
                semaphore.WaitAsync, token => semaphore.WaitAsync(60_000, token),
                token => semaphore.WaitAsync(minute, token),
                token => Task.Run(() => semaphore.Wait(token)), token => Task.Run(() => semaphore.Wait(60_000, token)),
                token => Task.Run(() => semaphore.Wait(minute, token)),
            })
            {
                using var source = new CancellationTokenSource();
                var token = source.Token;
                var waiting = wait(token);
                var canceler = Task.Run(source.Cancel);
                var e = await FailureOf(waiting) as OperationCanceledException;
                Expect(e?.GetType() == typeof(OperationCanceledException), "Another exception.");
                Expect(e?.CancellationToken == token, "Canceled by somebody else.");
                await canceler;
            }
            semaphore.Release();
            Expect(semaphore.CurrentCount == 1, "The permit is lost.");
        }

        Run().Wait();
    }

    public static void ACanceledTokenTakesNoPermit()
    {
        var canceled = new CancellationToken(true);
        using var semaphore = new SemaphoreSlim(1);
        Throws<OperationCanceledException>(() => semaphore.Wait(canceled));
        Throws<OperationCanceledException>(() => semaphore.Wait(0, canceled));
        Throws<OperationCanceledException>(() => semaphore.Wait(TimeSpan.Zero, canceled));
        Expect(semaphore.WaitAsync(canceled).IsCanceled && semaphore.WaitAsync(0, canceled).IsCanceled &&
            semaphore.WaitAsync(TimeSpan.Zero, canceled).IsCanceled, "Not canceled.");
        Expect(FailureOf(semaphore.WaitAsync(canceled)).Result is TaskCanceledException, "Another exception.");
        Expect(semaphore.CurrentCount == 1, "The permit is gone.");
    }

    /// <summary>Whether the wait succeeds or is canceled, the permit is not lost.</summary>
    public static void APermitIsNeverLost()
    {
        static async Task Run()
        {
            using var semaphore = new SemaphoreSlim(0);
            using var source = new CancellationTokenSource();
            var waiting = semaphore.WaitAsync(source.Token);
            var canceler = Task.Run(source.Cancel);
            semaphore.Release();
            if (await FailureOf(waiting) == null)
            {
                Expect(semaphore.CurrentCount == 0, "Another permit.");
                semaphore.Release();
            }
            Expect(await semaphore.WaitAsync(0), "The permit is lost.");
            await canceler;
        }

        Run().Wait();
    }

    public static void AWaitThatHasGivenUpCannotBeCanceled()
    {
        using var semaphore = new SemaphoreSlim(0);
        using var source = new CancellationTokenSource();
        var waiting = semaphore.WaitAsync(10, source.Token);
        Thread.Sleep(10);
        semaphore.Release();
        var hasGivenUp = semaphore.CurrentCount == 1;
        source.Cancel();
        var failure = FailureOf(waiting).Result;
        Expect(!hasGivenUp || (failure == null && !waiting.Result), $"It has ended with {failure?.GetType().Name ?? "a permit"}.");
    }

    /// <summary>A bug: the wait may still get the permit, as a cancellation only takes effect a moment later.</summary>
    public static void AssumesThatACanceledWaitGetsNothing()
    {
        using var semaphore = new SemaphoreSlim(0);
        using var source = new CancellationTokenSource();
        var waiting = semaphore.WaitAsync(source.Token);
        source.Cancel();
        semaphore.Release();
        Expect(semaphore.CurrentCount == 1, "The permit is gone.");
    }

    /// <summary>A bug: until the cancellation takes effect, the wait is still there.</summary>
    public static void AssumesThatACanceledWaitIsOverAtOnce()
    {
        using var semaphore = new SemaphoreSlim(0);
        using var source = new CancellationTokenSource();
        var waiting = semaphore.WaitAsync(source.Token);
        source.Cancel();
        Expect(waiting.IsCompleted, "The wait is not over yet.");
    }

    // -----------------------------------------------------------------
    // Misuse
    // -----------------------------------------------------------------

    public static void RejectsWhatDotNetRejects()
    {
        using var semaphore = new SemaphoreSlim(0, 2);
#if !NET10_0
        // Only .NET 10 does not check the timeout in these two.
        Throws<ArgumentOutOfRangeException>(() => semaphore.Wait(-2));
        Throws<ArgumentOutOfRangeException>(() => _ = semaphore.WaitAsync(-2));
#endif
        Throws<ArgumentOutOfRangeException>(() => semaphore.Wait(-2, new CancellationToken(true)));
        Throws<ArgumentOutOfRangeException>(() => semaphore.Wait(TimeSpan.FromMilliseconds(-2)));
        Throws<ArgumentOutOfRangeException>(() => _ = semaphore.WaitAsync(TimeSpan.FromMilliseconds(-2)));
        Throws<ArgumentOutOfRangeException>(() => semaphore.Release(0));
        Throws<ArgumentOutOfRangeException>(() => semaphore.Release(-1));
        Throws<SemaphoreFullException>(() => semaphore.Release(3));
        var waiting = semaphore.WaitAsync();
        Throws<SemaphoreFullException>(() => semaphore.Release(3));
        Expect(!waiting.IsCompleted, "Got a permit nevertheless.");
        semaphore.Release();
        waiting.Wait();
        semaphore.Release(2);
        Throws<SemaphoreFullException>(() => semaphore.Release());
        Expect(semaphore.CurrentCount == 2, $"{semaphore.CurrentCount} permits.");

        semaphore.Dispose();
        Throws<ObjectDisposedException>(semaphore.Wait);
        Throws<ObjectDisposedException>(() => semaphore.Wait(0));
        Throws<ObjectDisposedException>(() => _ = semaphore.WaitAsync());
        Throws<ObjectDisposedException>(() => _ = semaphore.WaitAsync(TimeSpan.Zero));
        Throws<ObjectDisposedException>(() => semaphore.Release());
        Expect(semaphore.CurrentCount == 2, $"{semaphore.CurrentCount} permits.");
    }

    /// <summary>Not an infinite timeout: .NET 8 always rejects it, newer versions once an asynchronous wait is necessary.</summary>
    public static void TheLongestTimeSpanIsTooLong()
    {
        using var semaphore = new SemaphoreSlim(2);
        async Task<bool> WaitAsync() => await semaphore.WaitAsync(TimeSpan.MaxValue);
#if NET10_0_OR_GREATER
        Expect(semaphore.Wait(TimeSpan.MaxValue) && WaitAsync().Result, "There was a permit.");
#else
        Throws<ArgumentOutOfRangeException>(() => semaphore.Wait(TimeSpan.MaxValue));
        semaphore.Wait();
        semaphore.Wait();
#endif
        Expect(FailureOf(WaitAsync()).Result is ArgumentOutOfRangeException { ParamName: "timeout" }, "It waits.");
        Expect(semaphore.Release() == 0, "There was a permit left.");
    }

    /// <summary>A bug: the first worker fails and keeps its permit.</summary>
    public static void AFailureKeepsThePermit()
    {
        var semaphore = new SemaphoreSlim(1);
        async Task Work(bool fail)
        {
            await semaphore.WaitAsync();
            if (fail)
            {
                throw new ArgumentException();
            }
            semaphore.Release();
        }

        var failure = FailureOf(Work(fail: true));
        Work(fail: false).Wait();
        failure.Wait();
    }

    /// <summary>A bug: one worker has the first permit and waits for the second, the other one vice versa.</summary>
    public static void TakesTwoInAnyOrder()
    {
        var a = new SemaphoreSlim(1);
        var b = new SemaphoreSlim(1);
        static async Task Work(SemaphoreSlim first, SemaphoreSlim second)
        {
            await first.WaitAsync();
            await second.WaitAsync();
            second.Release();
            first.Release();
        }

        Task.WhenAll(Task.Run(() => Work(a, b)), Task.Run(() => Work(b, a))).Wait();
    }

    /// <summary>A bug: unlike a lock, a semaphore does not know who has the permit.</summary>
    public static void TakesItsOwnPermitAgain()
    {
        var semaphore = new SemaphoreSlim(1);
        async Task Outer()
        {
            await semaphore.WaitAsync();
            await Inner();
            semaphore.Release();
        }
        async Task Inner()
        {
            await semaphore.WaitAsync();
            semaphore.Release();
        }

        Outer().Wait();
    }
}
