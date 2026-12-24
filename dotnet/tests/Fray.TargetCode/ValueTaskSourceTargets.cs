using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that decides itself when a <see cref="ValueTask"/> completes, or what an <c>await</c> does.</summary>
public static class ValueTaskSourceTargets
{
    // -----------------------------------------------------------------
    // Sources
    // -----------------------------------------------------------------

    /// <summary>What the documentation of .NET shows. It can be used again and again.</summary>
    internal sealed class Promise : IValueTaskSource<int>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<int> _core;

        public Promise(bool isAsynchronous) => IsAsynchronous = isAsynchronous;

        public bool IsAsynchronous
        {
            get => _core.RunContinuationsAsynchronously;
            set => _core.RunContinuationsAsynchronously = value;
        }

        public ValueTask<int> Result => new(this, _core.Version);

        public ValueTask End => new(this, _core.Version);

        public void Complete(int result) => _core.SetResult(result);

        public void Fail(Exception exception) => _core.SetException(exception);

        public void Reset() => _core.Reset();

        /// <summary>As an <c>await</c> does it.</summary>
        public void WhenDone(Action continuation, ValueTaskSourceOnCompletedFlags flags) =>
            OnCompleted(_ => continuation(), null, _core.Version, flags);

        public int GetResult(short token) => _core.GetResult(token);

        void IValueTaskSource.GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }

    public static void EveryWayToWaitForASource()
    {
        foreach (var isAsynchronous in new[] { false, true })
        {
            foreach (var wait in new Func<Promise, Task<int>>[]
            {
                async promise => await promise.Result,
                async promise => await promise.Result.ConfigureAwait(false),
                async promise =>
                {
                    await promise.End;
                    return 1;
                },
                async promise =>
                {
                    await promise.End.ConfigureAwait(false);
                    return 1;
                },
                async promise => await promise.Result + 0 * await new ValueTask<int>(Task.Run(() => 2)),
                promise => promise.Result.AsTask(),
                promise => promise.Result.Preserve().AsTask(),
                async promise =>
                {
                    await promise.End.AsTask();
                    return 1;
                },
                promise =>
                {
                    var source = new TaskCompletionSource<int>();
                    var awaiter = promise.Result.GetAwaiter();
                    awaiter.OnCompleted(() => source.SetResult(awaiter.GetResult()));
                    return source.Task;
                },
                promise =>
                {
                    var source = new TaskCompletionSource<int>();
                    var awaiter = promise.End.ConfigureAwait(false).GetAwaiter();
                    awaiter.UnsafeOnCompleted(() => source.SetResult(1));
                    return source.Task;
                },
            })
            {
                var promise = new Promise(isAsynchronous);
                var waiting = wait(promise);
                promise.Complete(1);
                Expect(waiting.Result == 1, "Too early.");

                // Now, it can happen at the same time.
                promise = new Promise(isAsynchronous);
                var completing = Task.Run(() => promise.Complete(1));
                Expect(wait(promise).Result == 1, "Wrong result.");
                completing.Wait();
            }
        }
    }

    public static void ASourceDecidesHowItEnds()
    {
        static async Task<int> Wait(Promise promise) => await promise.Result;
        foreach (var isAsynchronous in new[] { false, true })
        {
            var promise = new Promise(isAsynchronous);
            var failed = Wait(promise);
            promise.Fail(new TimeoutException());
            Throws<TimeoutException>(() => failed.GetAwaiter().GetResult());
            Expect(Throws<AggregateException>(() => promise.Result.AsTask().Wait()).InnerException is TimeoutException,
                "It fails in another way.");

            promise.Reset();
            var canceled = Wait(promise);
            promise.Fail(new OperationCanceledException());
            Throws<AggregateException>(() => canceled.Wait());
            Expect(canceled.IsCanceled && promise.Result.IsCanceled && promise.Result.AsTask().IsCanceled,
                "It is not canceled.");
            Throws<InvalidOperationException>(() => promise.Complete(1));
        }
    }

    /// <summary>What counts is the setting when the source completes.</summary>
    public static void ASourceDecidesWhereTheCodeGoesOn()
    {
        var local = new AsyncLocal<int>();
        foreach (var flags in new[]
        {
            ValueTaskSourceOnCompletedFlags.None, ValueTaskSourceOnCompletedFlags.FlowExecutionContext,
            ValueTaskSourceOnCompletedFlags.UseSchedulingContext,
            ValueTaskSourceOnCompletedFlags.UseSchedulingContext | ValueTaskSourceOnCompletedFlags.FlowExecutionContext,
        })
        {
            foreach (var (before, after, isLate) in new[]
            {
                (false, false, false), (false, true, false), (true, false, false), (true, true, false),
                (false, false, true), (true, true, true),
            })
            {
                var promise = new Promise(before);
                var thread = 0;
                var seen = 0;
                using var done = new ManualResetEventSlim();
                void Register()
                {
                    local.Value = 1;
                    promise.WhenDone(() =>
                    {
                        thread = Environment.CurrentManagedThreadId;
                        seen = local.Value;
                        done.Set();
                    }, flags);
                    local.Value = 2;
                }

                if (!isLate)
                {
                    Register();
                }
                promise.IsAsynchronous = after;
                promise.Complete(1);
                Expect(promise.IsAsynchronous == after, "It has changed its mind.");
                if (isLate)
                {
                    Register();
                }
                done.Wait();
                var isElsewhere = thread != Environment.CurrentManagedThreadId;
                Expect(isElsewhere == (after || isLate), $"It went on in the wrong place: {before} {after} {isLate}.");
                var expected = flags.HasFlag(ValueTaskSourceOnCompletedFlags.FlowExecutionContext) ? 1 : isElsewhere ? 0 : 2;
                Expect(seen == expected, $"It has seen {seen} instead of {expected}.");
            }
        }
        Throws<ArgumentNullException>(() => new Promise(true).OnCompleted(null!, null, 0, default));
        var twice = new Promise(true);
        twice.OnCompleted(_ => { }, 1, 0, default);
        Throws<InvalidOperationException>(() => twice.OnCompleted(_ => { }, 1, 0, default));
        Throws<InvalidOperationException>(() => twice.OnCompleted(_ => { }, 1, 7, default));
    }

    /// <summary>Runs everything right away.</summary>
    private sealed class HereContext : SynchronizationContext
    {
        public int Calls { get; private set; }

        public override void Post(SendOrPostCallback d, object? state)
        {
            Calls++;
            d(state);
        }
    }

    /// <inheritdoc cref="HereContext"/>
    private sealed class HereScheduler : TaskScheduler
    {
        public int Calls { get; private set; }

        protected override void QueueTask(Task task)
        {
            Calls++;
            TryExecuteTask(task);
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => Enumerable.Empty<Task>();
    }

    /// <summary>Then it does not matter what the source wants.</summary>
    public static void TheCodeCanStayInItsContext()
    {
        foreach (var isAsynchronous in new[] { false, true })
        {
            foreach (var isLate in new[] { false, true })
            {
                foreach (var hasScheduler in new[] { false, true })
                {
                    var promise = new Promise(isAsynchronous);
                    var context = new HereContext();
                    var scheduler = new HereScheduler();
                    var threads = new List<int>();
                    void GoOn()
                    {
                        threads.Add(Environment.CurrentManagedThreadId);
                        // In turn, this does not need a context or another thread.
                        var next = new Promise(isAsynchronous: false);
                        next.WhenDone(() => threads.Add(Environment.CurrentManagedThreadId), default);
                        next.Complete(2);
                        Expect(threads.Count == 2, "The next one is on its way to another thread.");
                    }

                    void Register() => promise.WhenDone(GoOn, ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
                    void RegisterInContext()
                    {
                        if (hasScheduler)
                        {
                            Task.Factory.StartNew(Register, CancellationToken.None, TaskCreationOptions.None, scheduler).Wait();
                            return;
                        }
                        var before = SynchronizationContext.Current;
                        SynchronizationContext.SetSynchronizationContext(context);
                        Register();
                        Expect(SynchronizationContext.Current == context, "It has left the context.");
                        SynchronizationContext.SetSynchronizationContext(before);
                    }

                    if (!isLate)
                    {
                        RegisterInContext();
                    }
                    promise.Complete(1);
                    if (isLate)
                    {
                        RegisterInContext();
                    }
                    Expect(threads.Count == 2 && threads.All(thread => thread == Environment.CurrentManagedThreadId),
                        $"It has left its context: {isAsynchronous} {isLate} {hasScheduler}.");
                    Expect((context.Calls, scheduler.Calls) == (hasScheduler ? (0, 2) : (1, 0)), "Something else has run it.");
                    Expect(promise.IsAsynchronous == isAsynchronous, "It has changed its mind.");
                }
            }
        }
    }

    public static void ASourceIsUsedOverAndOver()
    {
        var promise = new Promise(isAsynchronous: false);
        var free = new SemaphoreSlim(1);
        var sum = 0;
        async Task Use(int number)
        {
            await free.WaitAsync();
            promise.Reset();
            var result = promise.Result;
            var completing = Task.Run(() => promise.Complete(number));
            sum += await result;
            Expect(result.IsCompleted, "It is the same one until it is reset.");
            await completing;
            free.Release();
        }

        Task.WaitAll(Use(1), Use(2), Use(3));
        Expect(sum == 6, $"The sum is {sum}.");
        var old = promise.Result;
        promise.Reset();
        Throws<InvalidOperationException>(() => _ = old.IsCompleted);
        Throws<InvalidOperationException>(() => old.GetAwaiter().GetResult());
        Throws<InvalidOperationException>(() => _ = promise.Result.Result);
    }

    /// <summary>Who completes the source runs the code that waits for it, unless the source wants another thread.</summary>
    public static void AWaitingLibraryGoesOnUnderControl()
    {
        foreach (var isAsynchronous in new[] { false, true })
        {
            var promise = new Promise(isAsynchronous);
            // Fray does not know how LINQ waits.
            var all = Task.WhenAll(Enumerable.Range(0, 1).Select(_ => promise.Result.AsTask()));
            var local = new AsyncLocal<int> { Value = 1 };
            using var end = new ManualResetEventSlim();
            var seen = 0;
            all.ContinueWith(task =>
            {
                seen = local.Value + task.Result[0];
                end.Set();
            });
            local.Value = 2;
            Task.Run(() => promise.Complete(5));
            end.Wait();
            Expect(seen == 6, $"It has seen {seen}.");
        }
    }

    /// <summary>Without any help of .NET: the first source passes on what the second one does.</summary>
    private sealed class Handmade : IValueTaskSource<string>
    {
        private readonly object _gate = new();
        private Action<object?>? _continuation;
        private object? _state;
        private string? _result;

        public void Complete(string result)
        {
            Action<object?>? continuation;
            lock (_gate)
            {
                _result = result;
                continuation = _continuation;
            }
            if (continuation != null)
            {
                ThreadPool.QueueUserWorkItem(_ => continuation(_state));
            }
        }

        public string GetResult(short token) => _result ?? throw new InvalidOperationException("Not yet.");

        public ValueTaskSourceStatus GetStatus(short token)
        {
            lock (_gate)
            {
                return _result == null ? ValueTaskSourceStatus.Pending : ValueTaskSourceStatus.Succeeded;
            }
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            lock (_gate)
            {
                if (_result == null)
                {
                    _continuation = continuation;
                    _state = state;
                    return;
                }
            }
            continuation(state);
        }
    }

    private sealed class Forwarding : IValueTaskSource<string>
    {
        private readonly IValueTaskSource<string> _source;

        public Forwarding(IValueTaskSource<string> source) => _source = source;

        public string GetResult(short token) => $"[{_source.GetResult(token)}]";

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _source.OnCompleted(continuation, state, token, flags);
    }

    public static void ASourceNeedsNoHelpOfDotNet()
    {
        var source = new Handmade();
        async Task<string> Wait() => await new ValueTask<string>(new Forwarding(source), 0) +
            await new ValueTask<string>(source, 0);
        var waiting = Task.Run(Wait);
        source.Complete("a");
        Expect(waiting.Result == "[a]a", $"The result is {waiting.Result}.");
    }

    /// <summary>A bug: a value task may only be awaited once. This one could belong to somebody else by then.</summary>
    public static void AwaitsAPromiseTwice()
    {
        var promise = new Promise(isAsynchronous: false);
        async Task<int> Wait() => await promise.Result;
        var both = Task.WhenAll(Wait(), Wait());
        promise.Complete(1);
        both.Wait();
    }

    /// <summary>A bug: the first result can get lost.</summary>
    public static void ResetsAPromiseTooEarly()
    {
        var promise = new Promise(isAsynchronous: true);
        async Task<int> Wait() => await promise.Result;
        var waiting = Wait();
        promise.Complete(1);
        promise.Reset();
        waiting.Wait();
    }

    /// <summary>No bug: whoever waits for the first result gets it before the thread that provides it goes on.</summary>
    public static void ResetsAPromiseAfterItsUse()
    {
        var promise = new Promise(isAsynchronous: false);
        async Task<int> Wait() => await promise.Result;
        for (var i = 0; i < 3; i++)
        {
            var waiting = Wait();
            promise.Complete(i);
            promise.Reset();
            Expect(waiting is { IsCompletedSuccessfully: true, Result: var result } && result == i, "It is not over.");
        }
    }

    public static void NobodyKeepsThePromise()
    {
        var promise = new Promise(isAsynchronous: false);
        async Task<int> Wait() => await promise.Result;
        Wait().Wait();
    }

    /// <summary>Whoever has created the value task decides when it completes.</summary>
    public static int Waits(ValueTask<int> valueTask, string how)
    {
        async Task<int> Await() => await valueTask;
        async Task<int> AwaitConfigured() => await valueTask.ConfigureAwait(false);
        return how switch
        {
            "await" => Await().Result,
            "ConfigureAwait" => AwaitConfigured().Result,
            "AsTask" => valueTask.AsTask().Result,
            _ => valueTask.Result,
        };
    }

    // -----------------------------------------------------------------
    // Awaiters
    // -----------------------------------------------------------------

    private sealed class Awaitable
    {
        private readonly Action<Action> _continue;

        public Awaitable(Action<Action> continueWith) => _continue = continueWith;

        public Awaiter GetAwaiter() => new(_continue);
    }

    private readonly struct Awaiter : INotifyCompletion
    {
        private readonly Action<Action> _continue;

        public Awaiter(Action<Action> continueWith) => _continue = continueWith;

        public bool IsCompleted => false;

        public int GetResult() => 1;

        public void OnCompleted(Action continuation) => _continue(continuation);
    }

    private sealed class CriticalAwaitable : ICriticalNotifyCompletion
    {
        private readonly Task _task;

        public CriticalAwaitable(Task task) => _task = task;

        public CriticalAwaitable GetAwaiter() => this;

        public bool IsCompleted => _task.IsCompleted;

        public void GetResult() => _task.GetAwaiter().GetResult();

        public void OnCompleted(Action continuation) => throw new NotSupportedException();

        public void UnsafeOnCompleted(Action continuation) => _task.GetAwaiter().UnsafeOnCompleted(continuation);
    }

    public static void AnAwaiterDecidesWhereTheCodeGoesOn()
    {
        var local = new AsyncLocal<int>();
        var here = Environment.CurrentManagedThreadId;
        Thread? thread = null;
        async Task<int> Use()
        {
            local.Value = 5;
            var sum = await new Awaitable(continuation => continuation());
            Expect(Environment.CurrentManagedThreadId == here, "It has left the thread.");
            sum += await new Awaitable(continuation =>
            {
                thread = new Thread(() => continuation());
                thread.Start();
            });
            Expect(Thread.CurrentThread == thread, "It is not the new thread.");
            sum += await new Awaitable(continuation => ThreadPool.UnsafeQueueUserWorkItem(_ => continuation(), null));
            Expect(Thread.CurrentThread.IsThreadPoolThread, "It is not in the thread pool.");
            Expect(local.Value == 5, "It has lost its locals.");
            await new CriticalAwaitable(Task.Run(() => { }));
            await new CriticalAwaitable(Task.Delay(1));
            await new CriticalAwaitable(Task.CompletedTask);
            return sum;
        }

        async ValueTask<int> UseElsewhere()
        {
            var result = await new Awaitable(continuation => Task.Run(continuation));
            here = Environment.CurrentManagedThreadId;
            return result + await Use();
        }

        async void UseVoid(TaskCompletionSource<int> end) =>
            end.SetResult(await new Awaitable(continuation => Task.Run(continuation)));

        async IAsyncEnumerable<int> UseInStream()
        {
            yield return await new Awaitable(continuation => Task.Run(continuation));
        }

        Expect(Use().Result == 3, "Wrong in a method that returns a task.");
        Expect(UseElsewhere().AsTask().Result == 4, "Wrong in a method that returns a value task.");
        var end = new TaskCompletionSource<int>();
        UseVoid(end);
        Expect(end.Task.Result == 1, "Wrong in a method that returns nothing.");
        Expect(UseInStream().ToBlockingEnumerable().Sum() == 1, "Wrong in an iterator.");
    }

    /// <summary>What an <c>await</c> consists of.</summary>
    public static void EveryAwaiterCanBeUsedByHand()
    {
        var local = new AsyncLocal<string>();
        void Check(Action<Action> onCompleted, bool flows)
        {
            using var end = new ManualResetEventSlim();
            var seen = "";
            local.Value = "local";
            onCompleted(() =>
            {
                seen = local.Value;
                end.Set();
            });
            local.Value = "later";
            end.Wait();
            // Without a promise, .NET may use a thread that has them by accident.
            Expect(!flows || seen == "local", $"It sees {seen}.");
        }

        Task Later() => Task.Run(() => { });
        Task<int> Get() => Task.Run(() => 1);
        ValueTask ValueLater() => new(Later());
        ValueTask<int> GetValue() => new(Get());
        Check(continuation => Later().GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => Get().GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => Later().ConfigureAwait(false).GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => Get().ConfigureAwait(false).GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => ValueLater().GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => GetValue().GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => ValueLater().ConfigureAwait(false).GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => GetValue().ConfigureAwait(false).GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => Task.Yield().GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => Later().GetAwaiter().UnsafeOnCompleted(continuation), false);
        Check(continuation => Get().GetAwaiter().UnsafeOnCompleted(continuation), false);
        Check(continuation => Later().ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation), false);
        Check(continuation => Get().ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation), false);
        Check(continuation => ValueLater().GetAwaiter().UnsafeOnCompleted(continuation), false);
        Check(continuation => GetValue().GetAwaiter().UnsafeOnCompleted(continuation), false);
        Check(continuation => ValueLater().ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation), false);
        Check(continuation => GetValue().ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation), false);
        Check(continuation => Task.Yield().GetAwaiter().UnsafeOnCompleted(continuation), false);
        // It has already completed.
        Check(continuation => Task.CompletedTask.GetAwaiter().OnCompleted(continuation), true);
        Check(continuation => default(ValueTask<int>).GetAwaiter().OnCompleted(continuation), true);
        Throws<ArgumentNullException>(() => Later().GetAwaiter().OnCompleted(null!));
    }

    /// <summary>A bug: nobody waits for what the awaiter does, so its exception ends the process.</summary>
    public static void FailsInAnAwaiter()
    {
        static async Task Use() => await new Awaitable(_ => throw new TimeoutException("The awaiter fails."));
        try
        {
            Use().Wait();
        }
        catch (AggregateException)
        {
        }
    }

    /// <summary>A bug: it assumes that the code goes on right after the task has ended.</summary>
    public static void AssumesThatAContinuationIsFaster()
    {
        var hasRun = false;
        var task = Task.Run(() => { });
        task.GetAwaiter().OnCompleted(() => hasRun = true);
        task.Wait();
        Expect(hasRun, "The continuation has not run yet.");
    }
}
