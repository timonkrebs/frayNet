using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code with cancellation tokens.</summary>
public static class CancellationTargets
{
    // -----------------------------------------------------------------
    // Callbacks
    // -----------------------------------------------------------------

    public static void CallbacksRunWhereTheSourceIsCanceled()
    {
        using var source = new CancellationTokenSource();
        var calls = new List<string>();
        Thread? thread = null;
        source.Token.Register(() =>
        {
            calls.Add("first");
            thread = Thread.CurrentThread;
        });
        source.Token.Register(() => calls.Add("second"));
        Expect(source.Token.Register(() => calls.Add("removed")).Unregister(), "The callback was not removed.");

        var canceler = new Thread(source.Cancel);
        canceler.Start();
        canceler.Join();
        Expect(string.Join(" ", calls) == "second first", $"Called: {string.Join(" ", calls)}.");
        Expect(thread == canceler, "Called on another thread.");

        source.Cancel();
        source.Token.Register(() => calls.Add("late"));
        Expect(string.Join(" ", calls) == "second first late", $"Called: {string.Join(" ", calls)}.");
    }

    public static void EveryWayToRegisterACallback()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var calls = new List<object?>();
        token.Register(() => calls.Add(1));
        token.Register(() => calls.Add(2), useSynchronizationContext: true);
        token.Register(calls.Add, 3);
        token.Register(calls.Add, 4, useSynchronizationContext: true);
        token.Register((state, canceled) => calls.Add(canceled == token ? state : null), 5);
        token.UnsafeRegister(calls.Add, 6);
        token.UnsafeRegister((state, canceled) => calls.Add(canceled == token ? state : null), 7);

        source.Cancel();
        Expect(string.Concat(calls) == "7654321", $"Called: {string.Concat(calls)}.");
    }

    public static void CallbacksMayFail()
    {
        var calls = "";
        CancellationTokenSource CreateSource()
        {
            var source = new CancellationTokenSource();
            source.Token.Register(() =>
            {
                calls += "1";
                throw new ArgumentException("1");
            });
            source.Token.Register(() =>
            {
                calls += "2";
                throw new InvalidOperationException("2");
            });
            return source;
        }

        var failures = Throws<AggregateException>(CreateSource().Cancel).InnerExceptions;
        Expect(calls == "21", $"Called: {calls}.");
        Expect(string.Concat(failures.Select(e => e.Message)) == "21", "Other exceptions.");

        calls = "";
        Throws<InvalidOperationException>(() => CreateSource().Cancel(throwOnFirstException: true));
        Expect(calls == "2", $"Called: {calls}.");

        Throws<ArgumentException>(() => new CancellationToken(true).Register(() => throw new ArgumentException()));
    }

    public static void ContextOfCallbacks()
    {
        var context = new AsyncLocal<string>();
        using var source = new CancellationTokenSource(10);
        using var isCanceled = new ManualResetEventSlim();
        string? registered = null;
        string? unsafelyRegistered = "";
        source.Token.Register(isCanceled.Set);
        context.Value = "own";
        source.Token.Register(() => registered = context.Value);
        source.Token.UnsafeRegister(_ => unsafelyRegistered = context.Value, null);
        isCanceled.Wait();
        Expect(registered == "own" && unsafelyRegistered == null, $"Saw {registered} and {unsafelyRegistered}.");
    }

    // -----------------------------------------------------------------
    // The end of a registration
    // -----------------------------------------------------------------

    public static void DisposingARegistrationWaitsForItsCallback()
    {
        // The compiler calls the method of a struct directly if it knows that it is one.
        static void Dispose(IDisposable registration) => registration.Dispose();
        static void DisposeAsync(IAsyncDisposable registration) => registration.DisposeAsync().AsTask().Wait();
        foreach (var end in new Action<CancellationTokenRegistration>[]
        {
            registration => registration.Dispose(), registration => Dispose(registration),
            registration => registration.DisposeAsync().AsTask().Wait(), registration => DisposeAsync(registration),
        })
        {
            using var source = new CancellationTokenSource();
            var steps = 0;
            var registration = source.Token.Register(() =>
            {
                steps++;
                Thread.Yield();
                steps++;
            });
            var canceler = new Thread(source.Cancel);
            canceler.Start();
            Thread.Yield();
            end(registration);
            Expect(steps is 0 or 2, "The callback is still running.");
            canceler.Join();
        }
    }

    public static void TheEndOfABlockWaitsForTheCallback()
    {
        using var source = new CancellationTokenSource();
        var steps = 0;
        var canceler = new Thread(source.Cancel);
        using (source.Token.Register(() =>
        {
            steps++;
            Thread.Yield();
            steps++;
        }))
        {
            canceler.Start();
        }
        Expect(steps is 0 or 2, "The callback is still running.");
        canceler.Join();
    }

    public static void AwaitsTheEndOfACallback()
    {
        static async Task Run()
        {
            using var source = new CancellationTokenSource();
            var steps = 0;
            var canceler = new Thread(source.Cancel);
            await using (source.Token.UnsafeRegister(_ =>
            {
                steps++;
                Thread.Yield();
                steps++;
            }, null))
            {
                canceler.Start();
            }
            Expect(steps is 0 or 2, "The callback is still running.");
            canceler.Join();
        }

        Run().Wait();
    }

    public static void DisposingALinkedSourceWaitsForItsCallbacks()
    {
        using var parent = new CancellationTokenSource();
        var steps = 0;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(parent.Token);
        linked.Token.Register(() =>
        {
            steps++;
            Thread.Yield();
            steps++;
        });
        var canceler = new Thread(parent.Cancel);
        canceler.Start();
        // The callback may be running afterwards.
        Thread.Yield();
        linked.Dispose();
        Expect(steps is 0 or 2, "The callback is still running.");
        canceler.Join();
    }

    /// <param name="start">Runs it on a thread of its own, and returns as soon as it has got to the work.</param>
    /// <param name="work">Takes some time in reality.</param>
    public static void DisposingARegistrationWaitsForThreadsOfOthers(bool isAsynchronous, Action<Action> start, Action work)
    {
        using var source = new CancellationTokenSource();
        var steps = 0;
        var registration = source.Token.Register(() =>
        {
            steps++;
            work();
            steps++;
        });
        start(source.Cancel);
        if (isAsynchronous)
        {
            registration.DisposeAsync().AsTask().Wait();
        }
        else
        {
            registration.Dispose();
        }
        Expect(steps == 2, "The callback is still running.");
    }

    public static void UnregisteringDoesNotWait()
    {
        using var source = new CancellationTokenSource();
        using var isRunning = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var registration = source.Token.Register(() =>
        {
            isRunning.Set();
            goOn.Wait();
        });
        var canceler = new Thread(source.Cancel);
        canceler.Start();
        isRunning.Wait();
        Expect(!registration.Unregister(), "The callback was removed.");
        goOn.Set();
        canceler.Join();
        registration.Dispose();
    }

    public static void CallbacksMayDisposeEverything()
    {
        var source = new CancellationTokenSource();
        var calls = 0;
        source.Token.Register(() => calls++);
        CancellationTokenRegistration own = default;
        own = source.Token.Register(() =>
        {
            own.Dispose();
            source.Dispose();
            calls++;
        });
        source.Cancel();
        Expect(calls == 2, $"{calls} calls.");
    }

    /// <summary>A bug: the callback may be waiting for the lock.</summary>
    public static void DisposesARegistrationWithinTheLockOfItsCallback()
    {
        var gate = new object();
        using var source = new CancellationTokenSource();
        var registration = source.Token.Register(() =>
        {
            lock (gate)
            {
            }
        });
        var canceler = new Thread(source.Cancel);
        canceler.Start();
        lock (gate)
        {
            registration.Dispose();
        }
        canceler.Join();
    }

    // -----------------------------------------------------------------
    // Sources
    // -----------------------------------------------------------------

    public static void LinkedSources()
    {
        using var other = new CancellationTokenSource();
        foreach (var link in new Func<CancellationToken, CancellationTokenSource>[]
        {
            token => CancellationTokenSource.CreateLinkedTokenSource(token),
            token => CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None, token),
            token => CancellationTokenSource.CreateLinkedTokenSource(other.Token, token, CancellationToken.None),
            token => CancellationTokenSource.CreateLinkedTokenSource(new[] { token }),
        })
        {
            using var parent = new CancellationTokenSource();
            using var child = link(parent.Token);
            using var grandchild = link(child.Token);
            var calls = 0;
            grandchild.Token.Register(() => calls++);
            var disposed = link(parent.Token);
            disposed.Token.Register(() => calls++);
            disposed.Dispose();
            using var canceledBefore = link(parent.Token);
            canceledBefore.Cancel();
            Expect(!parent.IsCancellationRequested && !child.IsCancellationRequested, "Canceled too much.");

            parent.Cancel();
            Expect(child.IsCancellationRequested && grandchild.IsCancellationRequested, "The others go on.");
            Expect(calls == 1, $"{calls} calls.");
            using var late = link(parent.Token);
            Expect(late.IsCancellationRequested, "The late one goes on.");
        }
        Expect(!other.IsCancellationRequested, "Canceled too much.");
        using var alone = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        alone.Cancel();
        Expect(alone.IsCancellationRequested, "Cannot be canceled.");
    }

    public static void SourcesCancelThemselves()
    {
        static CancellationTokenSource After(Action<CancellationTokenSource> cancel, CancellationTokenSource source)
        {
            cancel(source);
            return source;
        }

        foreach (var create in new[]
        {
            () => new CancellationTokenSource(0),
            () => new CancellationTokenSource(10),
            () => new CancellationTokenSource(TimeSpan.Zero),
            () => new CancellationTokenSource(TimeSpan.FromMilliseconds(10)),
            () => new CancellationTokenSource(TimeSpan.FromMilliseconds(0.4), TimeProvider.System),
            () => After(source => source.CancelAfter(0), new CancellationTokenSource()),
            () => After(source => source.CancelAfter(10), new CancellationTokenSource(60_000)),
            () => After(source => source.CancelAfter(TimeSpan.FromMilliseconds(10)), new CancellationTokenSource(-1)),
        })
        {
            using var source = create();
            using var isCanceled = new ManualResetEventSlim();
            source.Token.Register(isCanceled.Set);
            isCanceled.Wait();
            Expect(source.IsCancellationRequested, "The callback runs without a cancellation.");
            Expect(!source.TryReset(), "The cancellation was undone.");
            source.CancelAfter(10);
        }
    }

    public static void SourcesKeepGoing()
    {
        using var stopped = new CancellationTokenSource(1_000);
        stopped.CancelAfter(Timeout.Infinite);
        using var postponed = new CancellationTokenSource(1_000);
        postponed.CancelAfter(TimeSpan.FromMinutes(1));
        using var reused = new CancellationTokenSource(1_000);
        reused.Token.Register(() => throw new InvalidOperationException("The callback was not removed."));
        Expect(reused.TryReset(), "Cannot be used again.");
        var disposed = new CancellationTokenSource(1_000);
        disposed.Token.Register(() => throw new InvalidOperationException("The source is disposed."));
        disposed.Dispose();

        Thread.Sleep(1_300);
        Expect(!stopped.IsCancellationRequested && !postponed.IsCancellationRequested &&
            !reused.IsCancellationRequested, "The time is not up.");
        reused.Cancel();
        Expect(reused.IsCancellationRequested, "Not canceled.");
    }

    /// <summary>Even if this happens just when its time is up.</summary>
    /// <summary>It would take a lot of time to look at all of them again and again.</summary>
    public static void DisposedSourcesHaveNoTimer()
    {
        var before = Timer.ActiveCount;
        for (var i = 0; i < 500; i++)
        {
            using var source = new CancellationTokenSource(10_000);
            using IDisposable other = new CancellationTokenSource(10_000);
        }
        // Other tests can have some as well.
        Expect(Timer.ActiveCount < before + 250, "The timers are still active.");
    }

    public static void AResetSourceIsNotCanceled()
    {
        using var source = new CancellationTokenSource(10);
        Thread.Sleep(10);
        if (source.TryReset())
        {
            Thread.Sleep(10);
            Expect(!source.IsCancellationRequested, "It has been reset.");
        }
    }

    public static void CallbacksRunElsewhere()
    {
        static async Task Run()
        {
            using var source = new CancellationTokenSource();
            using var goOn = new ManualResetEventSlim();
            var caller = Thread.CurrentThread;
            var calls = 0;
            source.Token.Register(() =>
            {
                Expect(Thread.CurrentThread != caller, "Runs on the thread of the caller.");
                goOn.Wait();
                calls++;
            });
            var cancellation = source.CancelAsync();
            Expect(source.IsCancellationRequested, "Not canceled yet.");
            Expect(!cancellation.IsCompleted, "The callback is not done.");
            goOn.Set();
            await cancellation;
            Expect(calls == 1, $"{calls} calls.");
            await source.CancelAsync();
            source.Dispose();
            Expect(await FailureOf(source.CancelAsync()) is ObjectDisposedException, "The source is disposed.");

            using var failing = new CancellationTokenSource();
            failing.Token.Register(() => throw new ArgumentException());
            Expect(await FailureOf(failing.CancelAsync()) is AggregateException { InnerException: ArgumentException },
                "The exception of the callback is lost.");
        }

        Run().Wait();
    }

    public static void RejectsWhatDotNetRejects()
    {
        Throws<ArgumentOutOfRangeException>(() => _ = new CancellationTokenSource(-2));
        Throws<ArgumentOutOfRangeException>(() => _ = new CancellationTokenSource(TimeSpan.FromDays(50)));
        Throws<ArgumentNullException>(() => _ = new CancellationTokenSource(TimeSpan.FromDays(1), null!));
        Throws<ArgumentException>(() => CancellationTokenSource.CreateLinkedTokenSource(new CancellationToken[0]));
        Throws<ArgumentNullException>(() => CancellationTokenSource.CreateLinkedTokenSource(null!));

        var source = new CancellationTokenSource();
        Throws<ArgumentNullException>(() => source.Token.Register(null!));
        Throws<ArgumentNullException>(() => source.Token.UnsafeRegister((Action<object?>)null!, null));
        Throws<ArgumentOutOfRangeException>(() => source.CancelAfter(-2));
        Throws<ArgumentOutOfRangeException>(() => source.CancelAfter(TimeSpan.FromDays(50)));
        source.Dispose();
        Throws<ObjectDisposedException>(source.Cancel);
        Throws<ObjectDisposedException>(() => source.CancelAfter(10));
        Throws<ObjectDisposedException>(() => source.TryReset());
        Throws<ObjectDisposedException>(() => _ = source.Token);
        Expect(!source.IsCancellationRequested, "A disposed source was canceled.");

        var task = new TaskCompletionSource().Task;
        var handle = new ManualResetEventSlim(true);
        Throws<ArgumentOutOfRangeException>(() => task.Wait(-2, CancellationToken.None));
        Throws<ArgumentOutOfRangeException>(() => task.Wait(TimeSpan.FromDays(50), CancellationToken.None));
        Throws<ArgumentOutOfRangeException>(() => Task.WaitAll(new[] { task }, -2));
        Throws<ArgumentOutOfRangeException>(() => Task.WaitAll(new[] { task }, TimeSpan.FromDays(50)));
        Throws<ArgumentOutOfRangeException>(() => handle.Wait(-2, CancellationToken.None));
        Throws<ArgumentOutOfRangeException>(() => handle.Wait(TimeSpan.FromDays(50)));
        Throws<ArgumentOutOfRangeException>(() => _ = Task.Delay(-2, new CancellationToken(true)));
        Throws<ArgumentOutOfRangeException>(() => _ = Task.Delay(TimeSpan.FromDays(50), new CancellationToken(true)));
        Throws<ArgumentNullException>(() => _ = Task.Delay(TimeSpan.Zero, null!));
        Throws<ArgumentOutOfRangeException>(() => _ = task.WaitAsync(TimeSpan.FromDays(50)));
        Throws<ArgumentNullException>(() => _ = task.WaitAsync(TimeSpan.Zero, null!));
        foreach (var wait in new Action[]
        {
            () => Task.WaitAll((Task[])null!), () => _ = Task.WhenAll((Task[])null!),
            () => _ = Task.WhenAll((IEnumerable<Task>)null!),
#if NET9_0_OR_GREATER
            () => Task.WaitAll((IEnumerable<Task>)null!, CancellationToken.None),
#endif
        })
        {
            Expect(Throws<ArgumentNullException>(wait).ParamName == "tasks", "Another argument.");
        }
        handle.Dispose();
        Throws<ObjectDisposedException>(() => handle.Wait(0));
        Throws<ObjectDisposedException>(handle.Reset);
    }

    // -----------------------------------------------------------------
    // Loops
    // -----------------------------------------------------------------

    public static void LoopsEndOnceCanceled()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var task = Task.Run(() =>
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
            }
        }, token);
        var threads = new[]
        {
            new Thread(() =>
            {
                while (!token.IsCancellationRequested)
                {
                }
            }),
            new Thread(() =>
            {
                while (!source.IsCancellationRequested)
                {
                }
            }),
        };
        foreach (var thread in threads)
        {
            thread.Start();
        }
        source.Cancel();
        foreach (var thread in threads)
        {
            thread.Join();
        }
        Throws<AggregateException>(task.Wait);
        Expect(task.IsCanceled, "The task is not canceled.");
    }

    public static void LoopsEndInTime()
    {
        using var source = new CancellationTokenSource(20);
        while (!source.IsCancellationRequested)
        {
        }
        using var other = new CancellationTokenSource(20);
        var token = other.Token;
        while (!token.IsCancellationRequested)
        {
        }
        var delay = Task.Delay(20);
        while (!delay.IsCompleted)
        {
            // Also a token that is never canceled has to let the time pass.
            CancellationToken.None.ThrowIfCancellationRequested();
        }
    }

    // -----------------------------------------------------------------
    // Waiting
    // -----------------------------------------------------------------

    /// <param name="beforeCancel">Gets the thread that waits.</param>
    public static void WaitsEndOnceCanceled(Action<Thread> beforeCancel)
    {
        var waiting = Thread.CurrentThread;
        var task = new TaskCompletionSource().Task;
        using var handle = new ManualResetEventSlim();
        foreach (var wait in new Action<CancellationToken>[]
        {
            task.Wait,
            token => task.Wait(60_000, token),
            token => task.Wait(TimeSpan.FromMinutes(1), token),
            token => Task.WaitAll(new[] { Task.CompletedTask, task }, token),
            token => Task.WaitAll(new[] { task, Task.CompletedTask }, 60_000, token),
            token => Task.WaitAny(new[] { task, task }, token),
            token => Task.WaitAny(new[] { task }, 60_000, token),
            handle.Wait,
            token => handle.Wait(60_000, token),
            token => handle.Wait(TimeSpan.FromMinutes(1), token),
        })
        {
            using var source = new CancellationTokenSource();
            var token = source.Token;
            var canceler = Task.Run(() =>
            {
                beforeCancel(waiting);
                source.Cancel();
            });
            var e = Throws<OperationCanceledException>(() => wait(token));
            Expect(e.CancellationToken == token, "The exception has another token.");
            canceler.Wait();
            Expect(Throws<OperationCanceledException>(() => wait(token)).CancellationToken == token, "Again.");
        }
    }

    public static void WaitsWithATokenCanSucceed()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        foreach (var timeout in new[] { Timeout.Infinite, 60_000 })
        {
            var promise = new TaskCompletionSource();
            using var handle = new ManualResetEventSlim();
            var signaler = Task.Run(() =>
            {
                handle.Set();
                promise.SetResult();
            });
            Expect(handle.Wait(timeout, token), "The event has timed out.");
            Expect(promise.Task.Wait(timeout, token), "The task has timed out.");
            Expect(Task.WaitAny(new[] { promise.Task }, timeout, token) == 0, "The only task has timed out.");
            Expect(Task.WaitAll(new[] { promise.Task, signaler }, timeout, token), "The tasks have timed out.");
        }
    }

    public static void WaitsWithATokenCanTimeOut()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        using var handle = new ManualResetEventSlim();
        var task = new TaskCompletionSource().Task;
        Expect(!handle.Wait(10, token) && !handle.Wait(TimeSpan.FromMilliseconds(10), token) &&
            !handle.Wait(TimeSpan.FromMilliseconds(10)), "The event is not set.");
        Expect(!task.Wait(10, token) && !task.Wait(TimeSpan.FromMilliseconds(10), token) &&
            !task.Wait(TimeSpan.FromMilliseconds(10)), "The task has not completed.");
        Expect(!Task.WaitAll(new[] { task }, 10, token) && !Task.WaitAll(new[] { task }, 10) &&
            !Task.WaitAll(new[] { task }, TimeSpan.FromMilliseconds(10)), "The tasks have not completed.");
        Expect(Task.WaitAny(new[] { task }, 10, token) == -1, "None of the tasks has completed.");
    }

    /// <summary>What decides if the wait is over for several reasons.</summary>
    public static void WaitsWithACanceledToken()
    {
        var canceled = new CancellationToken(true);
        var pending = new TaskCompletionSource().Task;
        var failed = Task.FromException(new ArgumentException());
        Task.CompletedTask.Wait(canceled);
        Throws<AggregateException>(() => failed.Wait(canceled));
        Throws<OperationCanceledException>(() => pending.Wait(canceled));
        Expect(!pending.Wait(0, canceled), "The task has not completed.");
        Throws<OperationCanceledException>(() => Task.WaitAll(new[] { Task.CompletedTask }, canceled));
        Throws<OperationCanceledException>(() => Task.WaitAny(new[] { Task.CompletedTask, null! }, canceled));
        Throws<OperationCanceledException>(() => Task.WaitAny(new[] { pending }, 0, canceled));
        using var handle = new ManualResetEventSlim(true);
        Throws<OperationCanceledException>(() => handle.Wait(canceled));
        Throws<OperationCanceledException>(() => handle.Wait(-2, canceled));
        Expect(Task.Delay(0, canceled).IsCanceled && Task.Delay(-1, canceled).IsCanceled, "The delay is not canceled.");
        Expect(Task.CompletedTask.WaitAsync(canceled).IsCompletedSuccessfully, "The task has completed.");
        Expect(pending.WaitAsync(canceled).IsCanceled, "The wait is not canceled.");
    }

    public static void DelaysEndOnceCanceled()
    {
        static async Task Run()
        {
            using var source = new CancellationTokenSource();
            var token = source.Token;
            var delays = new List<Task>
            {
                Task.Delay(Timeout.Infinite, token),
                Task.Delay(TimeSpan.FromMinutes(1), token),
                Task.Delay(TimeSpan.FromMinutes(1), TimeProvider.System, token),
            };
            var done = Task.Delay(10, token);
            await done;
            var canceler = new Thread(source.Cancel);
            canceler.Start();
            foreach (var delay in delays)
            {
                Expect(await FailureOf(delay) is TaskCanceledException e && e.CancellationToken == token && delay.IsCanceled,
                    "The delay is not canceled.");
            }
            canceler.Join();
            Expect(done.IsCompletedSuccessfully, "The delay was over before.");
        }

        Run().Wait();
    }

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

    public static void WaitsAsynchronously()
    {
        static async Task Run()
        {
            using var source = new CancellationTokenSource();
            var token = source.Token;
            var promise = new TaskCompletionSource<int>();
            var never = new TaskCompletionSource().Task;
            var results = new[]
            {
                promise.Task.WaitAsync(token), promise.Task.WaitAsync(TimeSpan.FromMinutes(1)),
                promise.Task.WaitAsync(TimeSpan.FromMinutes(1), token),
                promise.Task.WaitAsync(TimeSpan.FromMinutes(1), TimeProvider.System),
            };
            var ends = new[] { ((Task)promise.Task).WaitAsync(token), ((Task)promise.Task).WaitAsync(TimeSpan.FromMinutes(1)) };
            Expect(results.All(result => !result.IsCompleted), "There is no result yet.");
            Expect(await FailureOf(never.WaitAsync(TimeSpan.FromMilliseconds(10))) is TimeoutException, "No timeout.");
            Expect(await FailureOf(promise.Task.WaitAsync(TimeSpan.Zero, token)) is TimeoutException, "No timeout.");
            Expect(await FailureOf(promise.Task.WaitAsync(TimeSpan.FromMilliseconds(10), token)) is TimeoutException,
                "No timeout.");
            Expect(promise.Task.WaitAsync(Timeout.InfiniteTimeSpan) == promise.Task, "Another task without a reason.");

            var signaler = Task.Run(() => promise.SetResult(1));
            foreach (var result in results)
            {
                Expect(await result == 1, "Another result.");
            }
            await Task.WhenAll(ends);
            await signaler;

            var canceled = never.WaitAsync(TimeSpan.FromMinutes(1), token);
            var canceler = Task.Run(source.Cancel);
            Expect(await FailureOf(canceled) is TaskCanceledException e && e.CancellationToken == token, "Not canceled.");
            await canceler;

            var failing = new TaskCompletionSource<int>();
            var failure = failing.Task.WaitAsync(TimeSpan.FromMinutes(1));
            failing.SetException(new ArgumentException());
            Expect(await FailureOf(failure) is ArgumentException, "The failure is lost.");
        }

        Run().Wait();
    }

    public static void HandlesOfTokens()
    {
        using var source = new CancellationTokenSource();
        using var other = new AutoResetEvent(false);
        var token = source.Token;
        Expect(!token.WaitHandle.WaitOne(0), "Not canceled yet.");
        var isSetInCallback = false;
        token.Register(() => isSetInCallback = token.WaitHandle.WaitOne(0));
        var canceler = Task.Run(source.Cancel);
        Expect(WaitHandle.WaitAny(new[] { other, token.WaitHandle }) == 1, "The other one was not set.");
        canceler.Wait();
        Expect(isSetInCallback, "It was not set before the callbacks were called.");

        Expect(new CancellationToken(true).WaitHandle.WaitOne(), "Canceled from the beginning.");
        Expect(!CancellationToken.None.WaitHandle.WaitOne(10), "Never canceled.");
        using var delayed = new CancellationTokenSource(10);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(delayed.Token);
        linked.Token.WaitHandle.WaitOne();

        // Like code that is not rewritten.
        using var canceledElsewhere = new CancellationTokenSource();
        var handle = canceledElsewhere.Token.WaitHandle;
        Expect(!handle.WaitOne(0), "Not canceled yet.");
        typeof(CancellationTokenSource).GetMethod("Cancel", Type.EmptyTypes)!.Invoke(canceledElsewhere, null);
        Expect(handle.WaitOne(0), "It is canceled.");

        source.Dispose();
        Throws<ObjectDisposedException>(() => _ = token.WaitHandle);
    }

    // -----------------------------------------------------------------
    // Own time
    // -----------------------------------------------------------------

    public static void TestsCanHaveTheirOwnTime()
    {
        var time = new ManualTime();
        var delay = Task.Delay(TimeSpan.FromHours(1), time);
        var never = new TaskCompletionSource<int>().Task;
        var wait = never.WaitAsync(TimeSpan.FromHours(1), time);
        using var source = new CancellationTokenSource(TimeSpan.FromHours(1), time);
        var calls = 0;
        source.Token.Register(() => calls++);
        using var timer = time.CreateTimer(_ => calls++, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
        Expect(timer.Change(TimeSpan.Zero, TimeSpan.Zero), "The test does not call its own timer.");
        var worker = Task.Run(async () =>
        {
            await delay;
            Expect(await FailureOf(wait) is TimeoutException, "No timeout.");
        });
        Thread.Sleep(1);
        Expect(!delay.IsCompleted && !source.IsCancellationRequested, "It is too early.");
        time.Elapse();
        worker.Wait();
        Expect(calls == 2, $"{calls} calls.");
    }

    // -----------------------------------------------------------------
    // Promises
    // -----------------------------------------------------------------

    public static void PromisesEndInEveryWay()
    {
        var token = new CancellationToken(true);
        var exceptions = new Exception[] { new ArgumentException(), new InvalidOperationException() };
        foreach (var (complete, status) in new (Action<TaskCompletionSource, TaskCompletionSource<int>>, TaskStatus)[]
        {
            ((a, b) => { a.SetCanceled(); b.SetCanceled(); }, TaskStatus.Canceled),
            ((a, b) => { a.SetCanceled(token); b.SetCanceled(token); }, TaskStatus.Canceled),
            ((a, b) => Expect(a.TrySetCanceled() && b.TrySetCanceled(), "Already completed."), TaskStatus.Canceled),
            ((a, b) => Expect(a.TrySetCanceled(token) && b.TrySetCanceled(token), "Already completed."),
                TaskStatus.Canceled),
            ((a, b) => { a.SetException(exceptions); b.SetException(exceptions); }, TaskStatus.Faulted),
            ((a, b) => Expect(a.TrySetException(exceptions) && b.TrySetException(exceptions), "Already completed."),
                TaskStatus.Faulted),
#if NET9_0_OR_GREATER
            ((a, b) => { a.SetFromTask(Task.CompletedTask); b.SetFromTask(Task.FromResult(1)); },
                TaskStatus.RanToCompletion),
            ((a, b) => Expect(a.TrySetFromTask(Task.CompletedTask) && b.TrySetFromTask(Task.FromResult(1)),
                "Already completed."), TaskStatus.RanToCompletion),
#endif
        })
        {
            var a = new TaskCompletionSource();
            var b = new TaskCompletionSource<int>();
            var completer = Task.Run(() => complete(a, b));
            foreach (var task in new[] { a.Task, b.Task })
            {
                try
                {
                    task.Wait();
                }
                catch (AggregateException e)
                {
                    Expect(e.InnerExceptions.Count == (status == TaskStatus.Faulted ? 2 : 1), "Other exceptions.");
                }
                Expect(task.Status == status, $"The task is {task.Status}.");
            }
            completer.Wait();
            Throws<InvalidOperationException>(a.SetCanceled);
            Expect(!b.TrySetCanceled(token), "Completed twice.");
        }
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    public static void AssumesThatItIsAlreadyCanceled()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var worker = new Thread(() => Expect(token.IsCancellationRequested, "Not canceled yet."));
        worker.Start();
        source.Cancel();
        worker.Join();
    }

    /// <summary>The callback has done everything, but its thread still has to leave it.</summary>
    public static void AssumesThatTheCallbackHasEnded()
    {
        using var source = new CancellationTokenSource();
        var isDone = false;
        var registration = source.Token.Register(() => isDone = true);
        var canceler = new Thread(source.Cancel);
        canceler.Start();
        if (isDone)
        {
            Expect(registration.DisposeAsync().AsTask().IsCompleted, "The callback has not ended yet.");
        }
        canceler.Join();
    }

    public static void AssumesThatTheCallbackHasRun()
    {
        using var source = new CancellationTokenSource();
        var hasRun = false;
        source.Token.Register(() => hasRun = true);
        var canceler = new Thread(source.Cancel);
        canceler.Start();
        while (!source.IsCancellationRequested)
        {
        }
        Expect(hasRun, "The callback has not run yet.");
        canceler.Join();
    }

    public static void AssumesThatCancelAsyncWaits()
    {
        using var source = new CancellationTokenSource();
        var hasRun = false;
        source.Token.Register(() => hasRun = true);
        var cancellation = source.CancelAsync();
        Expect(hasRun, "The callback has not run yet.");
        cancellation.Wait();
    }

    public static void AssumesThatUnregisteringWaits()
    {
        using var source = new CancellationTokenSource();
        var isRunning = false;
        var registration = source.Token.Register(() =>
        {
            isRunning = true;
            isRunning = false;
        });
        var canceler = new Thread(source.Cancel);
        canceler.Start();
        registration.Unregister();
        Expect(!isRunning, "The callback is still running.");
        canceler.Join();
    }

    public static void AssumesThatNobodyCancelsInBetween()
    {
        using var source = new CancellationTokenSource();
        var canceler = new Thread(source.Cancel);
        canceler.Start();
        if (!source.IsCancellationRequested)
        {
            Expect(!source.Token.IsCancellationRequested, "Canceled in between.");
        }
        canceler.Join();
    }

    public static void AssumesThatTheDelayEndsWithTheCancellation()
    {
        using var source = new CancellationTokenSource();
        var delay = Task.Delay(Timeout.Infinite, source.Token);
        var canceler = new Thread(source.Cancel);
        canceler.Start();
        while (!source.IsCancellationRequested)
        {
        }
        Expect(delay.IsCompleted, "The delay is not over yet.");
        canceler.Join();
    }

    public static void AssumesThatTheWorkIsFasterThanItsTimeout()
    {
        using var source = new CancellationTokenSource(100);
        var work = Task.Delay(90);
        try
        {
            work.Wait(source.Token);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("The timeout was faster.");
        }
    }

    public static void DisposesASourceThatIsStillUsed()
    {
        var source = new CancellationTokenSource();
        var worker = new Thread(() => source.Token.ThrowIfCancellationRequested());
        worker.Start();
        source.Dispose();
        worker.Join();
    }

    public static void FailsOnATimer()
    {
        var source = new CancellationTokenSource(10);
        source.Token.Register(() => throw new ArgumentException("Failed on a timer."));
        Thread.Sleep(1_000);
    }

    public static void NobodyCancels()
    {
        using var source = new CancellationTokenSource();
        source.Token.WaitHandle.WaitOne();
    }

    public static void NobodyCancelsTheDelay()
    {
        using var source = new CancellationTokenSource();
        Task.Delay(Timeout.Infinite, source.Token).Wait();
    }
}
