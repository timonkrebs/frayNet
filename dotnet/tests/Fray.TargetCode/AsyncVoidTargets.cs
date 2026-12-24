using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code with <c>async void</c> methods, which nobody can wait for.</summary>
public static class AsyncVoidTargets
{
    private static event Action<int>? Happened;

    private static void Raise(int number, params Action<int>[] handlers)
    {
        foreach (var handler in handlers)
        {
            Happened += handler;
        }
        try
        {
            Happened?.Invoke(number);
        }
        finally
        {
            Happened = null;
        }
    }

    // -----------------------------------------------------------------
    // Without a context
    // -----------------------------------------------------------------

    public static void GoesOnAfterEveryAwait()
    {
        using var end = new ManualResetEventSlim();
        var promise = new TaskCompletionSource<int>();
        var steps = "";
        async void Work()
        {
            steps += "a";
            await Task.Yield();
            steps += "b";
            await Task.Delay(1);
            steps += "c";
            steps += await promise.Task;
            steps += await new ValueTask<int>(Task.Run(() => 2)).ConfigureAwait(false);
            await Task.CompletedTask;
            end.Set();
        }

        Work();
        promise.SetResult(1);
        end.Wait();
        Expect(steps == "abc12", $"The steps are {steps}.");
    }

    public static void RunsLikeAnyOtherMethodUntilItWaits()
    {
        var steps = "";
        var gate = new TaskCompletionSource();
        async void Work()
        {
            steps += "1";
            await gate.Task;
            steps += "3";
        }

        Work();
        steps += "2";
        Expect(steps == "12", $"The steps are {steps}.");
    }

    public static void EveryHandlerRuns()
    {
        var sum = 0;
        using var missing = new CountdownEvent(3);
        async void Add(int number)
        {
            await Task.Yield();
            Interlocked.Add(ref sum, number);
            missing.Signal();
        }

        Raise(5, Add, Add, async number =>
        {
            await Task.Run(() => Interlocked.Add(ref sum, 2 * number));
            missing.Signal();
        });
        missing.Wait();
        Expect(sum == 20, $"The sum is {sum}.");
    }

    public static void HandlesTheTicksOfATimer()
    {
        // Nobody knows when the last handler has ended, so this must not be disposed.
        var ticks = new SemaphoreSlim(0);
        using var timer = new Timer(async _ =>
        {
            await Task.Delay(1);
            ticks.Release();
        }, null, 1, 1);
        for (var i = 0; i < 3; i++)
        {
            ticks.Wait();
        }
    }

    public static void MayStillWaitAtTheEnd()
    {
        async void WaitForever() => await new TaskCompletionSource().Task;
        async void WaitLong()
        {
            await Task.Delay(60_000);
            throw new TimeoutException();
        }

        WaitForever();
        WaitLong();
    }

    // -----------------------------------------------------------------
    // Contexts
    // -----------------------------------------------------------------

    /// <summary>Knows how many async void methods are running that were called within it.</summary>
    private class CountingContext : SynchronizationContext
    {
        private readonly object _gate = new();
        private int _running;

        public int Posts;

        public override void OperationStarted()
        {
            lock (_gate)
            {
                _running++;
            }
        }

        public override void OperationCompleted()
        {
            lock (_gate)
            {
                _running--;
                Monitor.PulseAll(_gate);
            }
        }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            Interlocked.Increment(ref Posts);
            base.Post(callback, state);
        }

        /// <summary>Returns once everything that the action has started is over.</summary>
        public void Run(Action action)
        {
            var before = Current;
            SetSynchronizationContext(this);
            try
            {
                action();
            }
            finally
            {
                SetSynchronizationContext(before);
            }
            lock (_gate)
            {
                while (_running > 0)
                {
                    Monitor.Wait(_gate);
                }
            }
        }
    }

    public static void AContextKnowsWhenAllHaveEnded()
    {
        var count = 0;
        async void Work(int waits)
        {
            for (var i = 0; i < waits; i++)
            {
                await Task.Yield();
                Interlocked.Increment(ref count);
            }
        }

        var context = new CountingContext();
        context.Run(() =>
        {
            Work(0);
            Work(1);
            Work(1);
        });
        // It is not the current context anymore after the first await.
        Expect(count == 2 && context.Posts == 2, $"{count} steps and {context.Posts} posts.");
    }

    /// <summary>Runs whatever it gets on a single thread, like the message loop of a user interface.</summary>
    private sealed class LoopContext : SynchronizationContext
    {
        private readonly Queue<Action> _messages = new();
        private int _running;

        public override void OperationStarted() => _running++;

        public override void OperationCompleted() => _running--;

        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (_messages)
            {
                _messages.Enqueue(() => callback(state));
                Monitor.Pulse(_messages);
            }
        }

        public void Run(Action action)
        {
            var before = Current;
            SetSynchronizationContext(this);
            try
            {
                action();
                while (_running > 0 || _messages.Count > 0)
                {
                    Next()();
                }
            }
            finally
            {
                SetSynchronizationContext(before);
            }
        }

        private Action Next()
        {
            lock (_messages)
            {
                while (_messages.Count == 0)
                {
                    Monitor.Wait(_messages);
                }
                return _messages.Dequeue();
            }
        }
    }

    public static void StaysInItsLoop()
    {
        var thread = Environment.CurrentManagedThreadId;
        var count = 0;
        async void Work()
        {
            for (var i = 0; i < 2; i++)
            {
                await Task.Yield();
                count++;
                await Task.Run(() => { });
                count++;
                Expect(Environment.CurrentManagedThreadId == thread, "It continues on another thread.");
            }
        }

        new LoopContext().Run(() =>
        {
            Work();
            Work();
        });
        Expect(count == 8, $"Lost update: {count} instead of 8.");
    }

    public static void ALoopGetsTheExceptions()
    {
        async void Fail(bool waits)
        {
            if (waits)
            {
                await Task.Yield();
            }
            throw new TimeoutException();
        }

        foreach (var waits in new[] { false, true })
        {
            var hasReturned = false;
            Throws<TimeoutException>(() => new LoopContext().Run(() =>
            {
                Fail(waits);
                hasReturned = true;
            }));
            Expect(hasReturned, "The caller has got the exception.");
        }
    }

    // -----------------------------------------------------------------
    // Post
    // -----------------------------------------------------------------

    /// <summary>Without a Post of its own.</summary>
    private sealed class SendingContext : SynchronizationContext
    {
        public override void Send(SendOrPostCallback callback, object? state) => throw new NotSupportedException();
    }

    public static void EveryWayToPost()
    {
        foreach (var context in new[] { new SynchronizationContext(), new SendingContext(), new CountingContext() })
        {
            var local = new AsyncLocal<string> { Value = "local" };
            var seen = new List<string>();
            using var missing = new CountdownEvent(2);
            void See(object? state)
            {
                lock (seen)
                {
                    seen.Add($"{state} {local.Value} {Thread.CurrentThread.IsThreadPoolThread}");
                }
                missing.Signal();
            }

            context.Post(See, "one");
            Action<SendOrPostCallback, object?> post = context.Post;
            post(See, "two");
            missing.Wait();
            Expect(string.Join(", ", seen.Order()) == "one local True, two local True", string.Join(", ", seen));
        }

        var isSent = false;
        new SynchronizationContext().Send(state => isSent = state is "state", "state");
        Expect(isSent, "It should run at once.");
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>A bug: the handlers have only started when this goes on.</summary>
    public static void AssumesThatTheHandlersHaveEnded()
    {
        var sum = 0;
        async void Add(int number)
        {
            await Task.Yield();
            Interlocked.Add(ref sum, number);
        }

        Raise(1, Add, Add);
        Expect(sum == 2, "A handler has not ended yet.");
    }

    /// <summary>A bug: after the await, two handlers run at the same time.</summary>
    public static void HandlersOverlap()
    {
        var count = 0;
        using var missing = new CountdownEvent(2);
        async void Count(int _)
        {
            await Task.Yield();
            count++;
            missing.Signal();
        }

        Raise(1, Count, Count);
        missing.Wait();
        Expect(count == 2, "Lost update");
    }

    /// <summary>A bug: nobody can catch the exception, which ends the process.</summary>
    public static void TriesToCatchTheException()
    {
        async void Fail()
        {
            await Task.Yield();
            throw new InvalidOperationException("Nobody catches this.");
        }

        try
        {
            Fail();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        Thread.Sleep(1);
    }

    /// <summary>The same if it does not wait at all.</summary>
    public static void TriesToCatchAnEarlyException()
    {
#pragma warning disable CS1998 // It is about a method that does not wait.
        async void Fail() => throw new InvalidOperationException("Nobody catches this.");
#pragma warning restore CS1998

        try
        {
            Fail();
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>This context leaves the exception to the thread pool.</summary>
    public static void FailsWithinAContext() => new CountingContext().Run(() => TriesToCatchTheException());

    private sealed class BrokenContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) =>
            throw new InvalidOperationException("Nothing can be posted.");

        public override void OperationCompleted() => throw new InvalidOperationException("It cannot end.");
    }

    public static void FailsWithinABrokenContext()
    {
        SynchronizationContext.SetSynchronizationContext(new BrokenContext());
        TriesToCatchAnEarlyException();
    }

    public static void EndsWithinABrokenContext()
    {
#pragma warning disable CS1998 // It is about a method that does not wait.
        async void DoNothing()
        {
        }
#pragma warning restore CS1998

        SynchronizationContext.SetSynchronizationContext(new BrokenContext());
        DoNothing();
    }

    /// <summary>A deadlock: the only thread of the loop waits for what it would have to run itself.</summary>
    public static void WaitsWithinItsLoop() => new LoopContext().Run(() =>
    {
        using var end = new ManualResetEventSlim();
        async void Work()
        {
            await Task.Yield();
            end.Set();
        }

        Work();
        end.Wait();
    });
}
