using System.Text.Json;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using Fray.TargetLibrary;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>
/// Plain code that shows where a method goes on after an <c>await</c>. Often the thread that completes what
/// the method waits for runs the rest of the method, before it goes on itself.
/// </summary>
public static class ResumptionTargets
{
    private const TaskCreationOptions Asynchronously = TaskCreationOptions.RunContinuationsAsynchronously;

    // -----------------------------------------------------------------
    // The places where a method can go on
    // -----------------------------------------------------------------

    private const string Here = "within the completion";
    private const string Elsewhere = "on another thread";
    private const string Posted = "where its context wants it";
    private const string Queued = "where its scheduler wants it";

    [ThreadStatic]
    private static bool _isCompleting;

    [ThreadStatic]
    private static string? _sender;

    private static string Place => _isCompleting ? Here : _sender ?? Elsewhere;

    private static void Complete(Action complete)
    {
        _isCompleting = true;
        try
        {
            complete();
        }
        finally
        {
            _isCompleting = false;
        }
    }

    /// <summary>A method that goes on at some point.</summary>
    private sealed class Method
    {
        public string? Place { get; private set; }

        public void GoOn() => Place = ResumptionTargets.Place;

        public async Task After(Task task)
        {
            try
            {
                await task;
            }
            catch (Exception e) when (e is FormatException or OperationCanceledException)
            {
            }
            GoOn();
        }

        public async Task AfterConfigured(Task task)
        {
            await task.ConfigureAwait(false);
            GoOn();
        }

        public async Task After<T>(ValueTask<T> task)
        {
            try
            {
                await task;
            }
            catch (Exception e) when (e is OperationCanceledException or ChannelClosedException)
            {
            }
            GoOn();
        }

        public async Task AfterFirst<T>(IAsyncEnumerable<T> items)
        {
            await foreach (var _ in items)
            {
                Place ??= ResumptionTargets.Place;
            }
        }
    }

    /// <summary>Where code runs, as far as an <c>await</c> is concerned.</summary>
    private sealed record Surroundings(string Name, Action<Action> Run);

    private static readonly Surroundings OnThread = new("a thread", action =>
    {
        var thread = new Thread(() => action());
        thread.Start();
        thread.Join();
    });

    private static readonly Surroundings OnPool = new("the thread pool", action => Task.Run(action).Wait());

    private static Surroundings In(string name, SynchronizationContext context) => new(name, action => OnThread.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(context);
        action();
    }));

    private static Surroundings On(string name, TaskScheduler scheduler) => new(name, action =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.None, scheduler).Wait());

    /// <summary>Runs everything on threads of its own.</summary>
    private sealed class PostingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            Expect(Current is null or PostingContext, "Somebody has replaced the context.");
            new Thread(() =>
            {
                SetSynchronizationContext(this);
                _sender = Posted;
                d(state);
            }).Start();
        }
    }

    /// <summary>Runs its tasks on threads of its own, unless it agrees that others do that.</summary>
    private sealed class QueueingScheduler : TaskScheduler
    {
        private readonly bool _agrees;

        public QueueingScheduler(bool agrees) => _agrees = agrees;

        protected override void QueueTask(Task task) => new Thread(() =>
        {
            _sender = Queued;
            TryExecuteTask(task);
        }).Start();

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
            _agrees && TryExecuteTask(task);

        protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    }

    /// <param name="start">Lets a method wait. Returns its task, and what completes the thing that it waits for.</param>
    private static void ExpectPlace(string expected, string name, Func<Method, (Task End, Action Complete)> start,
        Surroundings? awaiting = null, Surroundings? completing = null)
    {
        var method = new Method();
        Task? end = null;
        Action? complete = null;
        (awaiting ?? OnThread).Run(() => (end, complete) = start(method));
        Expect(!end!.IsCompleted, $"{name}: The method did not have to wait.");
        (completing ?? OnThread).Run(() => Complete(complete!));
        end.Wait();
        Expect(method.Place == expected, $"{name}: The method goes on {method.Place}, not {expected}.");
    }

    private static void ExpectPlaces(Func<Method, (Task End, Action Complete)> start,
        params (Surroundings Awaiting, Surroundings Completing, string Expected)[] cases)
    {
        foreach (var (awaiting, completing, expected) in cases)
        {
            ExpectPlace(expected, $"{awaiting.Name}, completed by {completing.Name}", start, awaiting, completing);
        }
    }

    // -----------------------------------------------------------------
    // Tasks
    // -----------------------------------------------------------------

    private static Func<Method, (Task End, Action Complete)> AfterResult(TaskCreationOptions options = default) => method =>
    {
        var source = new TaskCompletionSource(options);
        return (method.After(source.Task), source.SetResult);
    };

    /// <summary>Something else completes because a task does.</summary>
    private static void ExpectPlaceAfter(string expected, string name, Func<Task, Task> follow) =>
        ExpectPlace(expected, name, method =>
        {
            var source = new TaskCompletionSource();
            return (method.After(follow(source.Task)), source.SetResult);
        });

    private static async Task Then(Task task) => await task;

    private static async ValueTask<int> OneAfter(Task task)
    {
        await task;
        return 1;
    }

    public static void WhoeverCompletesATaskRunsTheMethod()
    {
        var never = new TaskCompletionSource();
        using var cancellation = new CancellationTokenSource();

        ExpectPlace(Here, "SetResult", AfterResult());
        ExpectPlace(Here, "SetException", method =>
        {
            var source = new TaskCompletionSource();
            return (method.After(source.Task), () => source.SetException(new FormatException()));
        });
        ExpectPlace(Here, "SetCanceled", method =>
        {
            var source = new TaskCompletionSource<int>();
            return (method.After(source.Task), source.SetCanceled);
        });
        ExpectPlaceAfter(Here, "an async method", Then);
        ExpectPlaceAfter(Here, "two async methods", task => Then(Then(task)));
        ExpectPlace(Here, "a value task", method =>
        {
            var source = new TaskCompletionSource();
            return (method.After(OneAfter(source.Task)), source.SetResult);
        });
        ExpectPlaceAfter(Here, "WhenAll", task => Task.WhenAll(task, Task.CompletedTask));
        ExpectPlaceAfter(Here, "WhenAny", task => Task.WhenAny(task, never.Task));
        ExpectPlaceAfter(Here, "Unwrap", task => Task.FromResult(task).Unwrap());
        ExpectPlace(Here, "Unwrap of a task that has to wait itself", method =>
        {
            var source = new TaskCompletionSource<Task>();
            return (method.After(source.Task.Unwrap()), () => source.SetResult(Task.CompletedTask));
        });
        ExpectPlaceAfter(Here, "WaitAsync", task => task.WaitAsync(cancellation.Token));
        ExpectPlaceAfter(Here, "ContinueWith", task =>
            task.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously));
        ExpectPlace(Here, "the end of WaitAsync", method =>
        {
            var source = new CancellationTokenSource();
            return (method.After(never.Task.WaitAsync(source.Token)), source.Cancel);
        });
        ExpectPlace(Here, "a delay", method =>
        {
            var time = new ManualTime();
            return (method.After(Task.Delay(TimeSpan.FromSeconds(1), time)), time.Elapse);
        });
    }

    public static void SomeTasksDoNotRunTheMethod()
    {
        ExpectPlace(Elsewhere, "SetResult", AfterResult(Asynchronously));
        ExpectPlace(Elsewhere, "SetException", method =>
        {
            var source = new TaskCompletionSource<int>(Asynchronously);
            return (method.After(source.Task), () => source.SetException(new FormatException()));
        });
        ExpectPlaceAfter(Elsewhere, "ContinueWith", task => task.ContinueWith(_ => { }));
        ExpectPlace(Elsewhere, "the end of a delay", method =>
        {
            var source = new CancellationTokenSource();
            return (method.After(Task.Delay(100_000, source.Token)), source.Cancel);
        });
        ExpectPlace(Elsewhere, "Release", method =>
        {
            var semaphore = new SemaphoreSlim(0);
            return (method.After(semaphore.WaitAsync()), () => semaphore.Release());
        });
        ExpectPlace(Elsewhere, "WhenAll", method =>
        {
            var source = new TaskCompletionSource(Asynchronously);
            return (method.After(Task.WhenAll(source.Task, Task.CompletedTask)), source.SetResult);
        });
#if NET9_0_OR_GREATER
        ExpectPlace(Elsewhere, "WhenEach", method =>
        {
            var source = new TaskCompletionSource();
            return (method.AfterFirst(Task.WhenEach(source.Task)), source.SetResult);
        });
#endif
    }

    /// <summary>Whichever thread completes the combination runs what waits for it.</summary>
    public static void SomebodyElseCompletesACombination()
    {
        foreach (var combine in Combinations)
        {
            var source = new TaskCompletionSource(Asynchronously);
            var combination = combine(source.Task);
            if (combination == source.Task)
            {
                continue;
            }
            Thread? first = null, second = null;
            async Task Method()
            {
                await combination;
                first = Thread.CurrentThread;
            }
            var end = Method();
            var after = combination.ContinueWith(_ => second = Thread.CurrentThread, TaskContinuationOptions.ExecuteSynchronously);
            source.SetResult();
            Task.WaitAll(end, after);
            Expect(first == second, "There are two threads.");
            Expect(first != Thread.CurrentThread, "It is the thread that completes the task.");
        }
    }

    public static void OnlyTheFirstMethodRunsThere()
    {
        var source = new TaskCompletionSource();
        using var others = new CountdownEvent(2);
        var places = new string[3];
        async Task First()
        {
            await source.Task;
            // They do not have to wait until this one ends.
            others.Wait();
            places[0] = Place;
        }
        async Task Other(int i)
        {
            await source.Task;
            places[i] = Place;
            others.Signal();
        }

        var all = Task.WhenAll(First(), Other(1), Other(2));
        OnThread.Run(() => Complete(source.SetResult));
        all.Wait();
        Expect(places.SequenceEqual(new[] { Here, Elsewhere, Elsewhere }), string.Join(", ", places));
    }

    /// <summary>What runs there does so one after the other, in the order in which it began to wait.</summary>
    public static void TheOrderStaysTheSame()
    {
        var source = new TaskCompletionSource<Task>();
        var never = new TaskCompletionSource();
        var order = "";
        void Append(string name) => order += Place == Here ? name : "?";
        async Task Method()
        {
            await source.Task;
            Append("await ");
        }
        async Task After(Task task, string name)
        {
            await task;
            Append(name);
        }

        var all = new List<Task>
        {
            source.Task.ContinueWith(_ => Append("first "), TaskContinuationOptions.ExecuteSynchronously),
            Method(),
            After(Task.WhenAny(source.Task, never.Task), "WhenAny "),
            source.Task.ContinueWith(_ => Append("second "), TaskContinuationOptions.ExecuteSynchronously),
            After(source.Task.Unwrap(), "Unwrap "),
            After(Task.WhenAll(source.Task, Task.CompletedTask), "WhenAll "),
        };
        OnThread.Run(() =>
        {
            Complete(() => source.SetResult(Task.CompletedTask));
            Expect(order == "first await WhenAny second Unwrap WhenAll ", order);
        });
        Task.WaitAll(all.ToArray());
    }

    /// <summary>The main thread waits as well, but it has nothing to do with the method.</summary>
    public static void ADelayDoesNotInterruptOthers()
    {
        Thread? runs = null;
        async Task Method()
        {
            await Task.Delay(1);
            runs = Thread.CurrentThread;
        }
        var end = Method();
        Thread.Sleep(20);
        end.Wait();
        Expect(runs != null && runs != Thread.CurrentThread, "The main thread runs the method.");
    }

    /// <summary>Nobody has started the tasks.</summary>
    public static void ACanceledTaskDoesNotRunTheMethod()
    {
        foreach (var combine in Combinations.Append(task =>
        {
            var outer = new TaskCompletionSource<Task>();
            var inner = outer.Task.Unwrap();
            outer.SetResult(task);
            return inner;
        }))
        {
            ExpectPlace(Elsewhere, "canceled", method =>
            {
                var source = new CancellationTokenSource();
                var task = new Task(() => { }, source.Token, Asynchronously);
                return (method.After(combine(task)), source.Cancel);
            });
        }
    }

    public static void AWaitingThreadDoesNotDependOnTheMethod()
    {
        var source = new TaskCompletionSource();
        var waits = new Thread(() => source.Task.Wait());
        async Task JoinLater()
        {
            await source.Task;
            waits.Join();
        }

        var end = JoinLater();
        waits.Start();
        OnThread.Run(source.SetResult);
        end.Wait();
    }

    /// <summary>The method has looked at the task, but it does not wait for it yet.</summary>
    public static void ItIsTooLateToRunThere()
    {
        string? place = null;
        using var hasRun = new ManualResetEventSlim();
        void Note()
        {
            place = Place;
            hasRun.Set();
        }

        var source = new TaskCompletionSource();
        var awaiter = source.Task.GetAwaiter();
        OnThread.Run(() => Complete(() =>
        {
            source.SetResult();
            awaiter.OnCompleted(Note);
        }));
        hasRun.Wait();
        Expect(place == Elsewhere, $"The code runs {place}.");

        hasRun.Reset();
        async Task Yields()
        {
            await Task.Yield();
            Note();
        }
        OnThread.Run(() => Complete(() => _ = Yields()));
        hasRun.Wait();
        Expect(place == Elsewhere, $"After a yield, the code runs {place}.");

        foreach (var (surroundings, expected) in new[] { (OnThread, Elsewhere), (InContext, Posted), (OnScheduler, Queued) })
        {
            var method = new Method();
            Task? end = null;
            surroundings.Run(() => Complete(() =>
                end = method.After(new Source(isAsynchronous: false, isHasty: true).Result)));
            end!.Wait();
            Expect(method.Place == expected, $"The source is done, but the code runs {method.Place}, not {expected}.");
        }
    }

    /// <summary>Whoever completes a task has done the same for its combinations when it returns.</summary>
    public static void CombinationsAreNeverLate()
    {
        var source = new TaskCompletionSource<Task>();
        var isDone = false;
        var completes = new Thread(() =>
        {
            source.SetResult(Task.CompletedTask);
            Volatile.Write(ref isDone, true);
        });
        completes.Start();
        // The task can complete at any time in here.
        var never = new TaskCompletionSource();
        var any = Task.WhenAny(source.Task, never.Task);
        var isAnyLate = Volatile.Read(ref isDone) && !any.IsCompleted;
        var inner = source.Task.Unwrap();
        var isInnerLate = Volatile.Read(ref isDone) && !inner.IsCompleted;
        completes.Join();
        Expect(!isAnyLate && !isInnerLate, $"{(isAnyLate ? "WhenAny" : "Unwrap")} takes longer.");
        Expect(any.IsCompleted && inner.IsCompleted, "Not all of them have completed.");
    }

    /// <summary>It is a question of time who runs the method: whoever calls it, whoever completes the task or neither.</summary>
    /// <param name="awaited">What the method awaits instead of a task.</param>
    public static string WhoRunsTheMethod(string awaited)
    {
        var task = new TaskCompletionSource();
        var source = new Source(isAsynchronous: false);
        var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { AllowSynchronousContinuations = true });
        Thread? runs = null;
        async Task Method()
        {
            switch (awaited)
            {
                case "a source":
                    await source.Result;
                    break;
                case "a channel":
                    await channel.Reader.ReadAsync();
                    break;
                default:
                    await task.Task;
                    break;
            }
            runs = Thread.CurrentThread;
        }

        Task? end = null;
        var calls = new Thread(() => end = Method());
        var completes = new Thread(() =>
        {
            task.SetResult();
            source.Complete();
            channel.Writer.TryWrite(1);
        });
        calls.Start();
        completes.Start();
        calls.Join();
        end!.Wait();
        completes.Join();
        return runs == calls ? "the caller" : runs == completes ? "whoever completes the task" : "another thread";
    }

    /// <summary>Each of them completes the task of the next one. .NET does not let the stack overflow.</summary>
    /// <param name="bytes">How much of the stack each of them needs for itself.</param>
    /// <param name="stackSize">Of the thread that begins; 0 is what every thread has.</param>
    /// <returns>How many the first thread has run.</returns>
    public static int ManyMethodsRunWithinEachOther(int bytes, int stackSize)
    {
        const int count = 2000;
        var sources = Enumerable.Range(0, count).Select(_ => new TaskCompletionSource()).ToArray();
        var threads = new Thread[count];
        void CompleteNext(int i)
        {
            Span<byte> large = stackalloc byte[bytes];
            sources[i + 1].SetResult();
            large.Clear();
        }
        async Task PassOn(int i)
        {
            await sources[i].Task;
            threads[i] = Thread.CurrentThread;
            if (i + 1 < count)
            {
                CompleteNext(i);
            }
        }

        var all = Enumerable.Range(0, count).Select(PassOn).ToArray();
        var thread = stackSize == 0 ? new Thread(sources[0].SetResult) : new Thread(sources[0].SetResult, stackSize);
        thread.Start();
        thread.Join();
        Task.WaitAll(all);
        return threads.TakeWhile(thread => thread == threads[0]).Count();
    }

    public static void OneThreadRunsManyMethodsInARow()
    {
        var methods = Enumerable.Range(0, 2000).Select(_ => (Source: new TaskCompletionSource(), Method: new Method())).ToList();
        methods.ForEach(entry => _ = entry.Method.After(entry.Source.Task));
        methods.ForEach(entry => Complete(entry.Source.SetResult));
        Expect(methods.TrueForAll(entry => entry.Method.Place == Here), "Some of them go on elsewhere.");
    }

    // -----------------------------------------------------------------
    // Contexts and schedulers
    // -----------------------------------------------------------------

    private static readonly Surroundings InContext = In("a context", new PostingContext());
    private static readonly Surroundings InOtherContext = In("another context", new PostingContext());
    private static readonly Surroundings InPlainContext = In("a plain context", new SynchronizationContext());
    private static readonly Surroundings OnScheduler = On("a scheduler", new QueueingScheduler(agrees: true));
    private static readonly Surroundings OnBusyScheduler = On("a busy scheduler", new QueueingScheduler(agrees: false));

    public static void AContextOnlyRunsItsOwnMethods()
    {
        ExpectPlaces(AfterResult(),
            (OnThread, InPlainContext, Here), (InPlainContext, OnThread, Here), (OnThread, OnPool, Here),
            (OnThread, InContext, Elsewhere),
            (InContext, InContext, Here), (InContext, InOtherContext, Posted), (InContext, OnThread, Posted));
        ExpectPlaces(AfterResult(Asynchronously), (InContext, InContext, Posted));

        static (Task, Action) AfterConfiguredResult(Method method)
        {
            var source = new TaskCompletionSource();
            return (method.AfterConfigured(source.Task), source.SetResult);
        }
        ExpectPlaces(AfterConfiguredResult, (InContext, OnThread, Here), (InContext, InContext, Elsewhere));
    }

    public static void ASchedulerOnlyRunsItsOwnMethods()
    {
        ExpectPlaces(AfterResult(),
            (OnThread, OnScheduler, Elsewhere),
            (OnScheduler, OnScheduler, Here), (OnScheduler, OnPool, Here), (OnScheduler, OnThread, Queued),
            (OnScheduler, OnBusyScheduler, Queued), (OnScheduler, InContext, Queued),
            (OnBusyScheduler, OnBusyScheduler, Queued), (OnBusyScheduler, OnPool, Queued));
        ExpectPlaces(AfterResult(Asynchronously), (OnScheduler, OnScheduler, Queued));

        var source = new TaskCompletionSource();
        var scheduler = new QueueingScheduler(agrees: true);
        async Task Method()
        {
            await source.Task;
            Expect(TaskScheduler.Current == scheduler && Task.CurrentId != null, "It does not run on the scheduler.");
        }
        var end = Task.Factory.StartNew(Method, CancellationToken.None, TaskCreationOptions.None, scheduler).Unwrap();
        OnPool.Run(source.SetResult);
        end.Wait();
    }

    /// <summary>Whoever runs a method does not notice much of it, and the method does not notice who does.</summary>
    public static void TheMethodDoesNotBelongToItsCaller()
    {
        var local = new AsyncLocal<string>();
        var source = new TaskCompletionSource();
        async Task Method()
        {
            local.Value = "method";
            await source.Task;
            Expect(Place == Here, $"It runs {Place}.");
            Expect(Task.CurrentId == null, "It belongs to the task of its caller.");
            Expect(local.Value == "method", "It has the values of its caller.");
            local.Value = "changed";
            SynchronizationContext.SetSynchronizationContext(new PostingContext());
        }

        var end = Method();
        OnPool.Run(() =>
        {
            local.Value = "caller";
            var id = Task.CurrentId;
            Complete(source.SetResult);
            Expect(end.IsCompletedSuccessfully, "It has not ended yet.");
            Expect(id != null && Task.CurrentId == id, "The caller has left its task.");
            Expect(local.Value == "caller", "The caller has other values now.");
            Expect(SynchronizationContext.Current == null, "The caller has another context now.");
        });
        end.Wait();
    }

    // -----------------------------------------------------------------
    // Sources of value tasks
    // -----------------------------------------------------------------

    private sealed class Source : IValueTaskSource<int>
    {
        private readonly bool _isHasty;
        private ManualResetValueTaskSourceCore<int> _core;

        /// <param name="isHasty">Whether it completes as soon as somebody waits for it.</param>
        public Source(bool isAsynchronous, bool isHasty = false)
        {
            _isHasty = isHasty;
            _core.RunContinuationsAsynchronously = isAsynchronous;
        }

        public ValueTask<int> Result => new(this, _core.Version);

        public void Complete() => _core.SetResult(1);

        public int GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            if (_isHasty)
            {
                Complete();
            }
            _core.OnCompleted(continuation, state, token, flags);
        }
    }

    private static Func<Method, (Task End, Action Complete)> AfterSource(bool isAsynchronous) => method =>
    {
        var source = new Source(isAsynchronous);
        return (method.After(source.Result), source.Complete);
    };

    private static async IAsyncEnumerable<int> Items(Task task)
    {
        await task;
        yield return 1;
    }

    public static void ASourceDoesNotLookAtTheCaller()
    {
        ExpectPlaces(AfterSource(isAsynchronous: false),
            (OnThread, OnThread, Here), (OnThread, InContext, Here), (OnThread, OnScheduler, Here),
            (InContext, InContext, Posted), (InContext, OnThread, Posted),
            (OnScheduler, OnScheduler, Queued), (OnScheduler, OnPool, Queued));
        ExpectPlaces(AfterSource(isAsynchronous: true),
            (OnThread, OnThread, Elsewhere), (InContext, InContext, Posted), (OnScheduler, OnScheduler, Queued));

        ExpectPlace(Here, "an iterator", method =>
        {
            var source = new TaskCompletionSource();
            return (method.AfterFirst(Items(source.Task)), source.SetResult);
        });
        ExpectPlace(Posted, "an iterator in a context", method =>
        {
            var source = new TaskCompletionSource();
            return (method.AfterFirst(Items(source.Task)), source.SetResult);
        }, InContext, InContext);

        static (Task, Action) AfterTick(Method method)
        {
            var time = new ManualTime();
            return (method.After(new PeriodicTimer(TimeSpan.FromSeconds(1), time).WaitForNextTickAsync()), time.Elapse);
        }
        ExpectPlaces(AfterTick, (OnThread, OnThread, Here), (OnThread, InContext, Here), (InContext, InContext, Posted));

        static (Task, Action) AfterItem(Method method)
        {
            var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { AllowSynchronousContinuations = true });
            return (method.AfterFirst(channel.Reader.ReadAllAsync()), () => channel.Writer.Complete(channel.Writer.TryWrite(1) ? null : new FormatException()));
        }
        ExpectPlaces(AfterItem, (OnThread, OnThread, Here), (InContext, InContext, Posted));

        // This iterator is a part of .NET.
        static (Task, Action) AfterNumber(Method method)
        {
            var source = new TaskCompletionSource();
            var stream = new LibraryTaskTargets.SlowStream("[1]", () => source.Task);
            return (method.AfterFirst(JsonSerializer.DeserializeAsyncEnumerable<int>(stream)), source.SetResult);
        }
        ExpectPlaces(AfterNumber, (OnThread, OnThread, Here), (InContext, InContext, Posted));
        ExpectPlace(Here, "the end of a timer", method =>
        {
            var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), new ManualTime());
            return (method.After(timer.WaitForNextTickAsync()), timer.Dispose);
        });
    }

    // -----------------------------------------------------------------
    // Channels
    // -----------------------------------------------------------------

    private static readonly CancellationToken Token = new CancellationTokenSource().Token;

    private static Channel<int> Bounded(int capacity, bool isSynchronous = true) => Channel.CreateBounded<int>(
        new BoundedChannelOptions(capacity) { AllowSynchronousContinuations = isSynchronous });

    /// <summary>A method that waits for a channel.</summary>
    private static Func<Method, (Task End, Action Complete)> AfterChannel<T>(Func<Channel<int>> create,
        Func<Channel<int>, ValueTask<T>> wait, Action<Channel<int>> complete) => method =>
    {
        var channel = create();
        return (method.After(wait(channel)), () => complete(channel));
    };

    private static void ExpectPlacesOfReaders(string expected, string name, Func<Channel<int>> create)
    {
        ExpectPlace(expected, $"{name}, ReadAsync, TryWrite",
            AfterChannel(create, channel => channel.Reader.ReadAsync(), channel => channel.Writer.TryWrite(1)));
        ExpectPlace(expected, $"{name}, ReadAsync, Complete",
            AfterChannel(create, channel => channel.Reader.ReadAsync(), channel => channel.Writer.Complete()));
        ExpectPlace(expected, $"{name}, WaitToReadAsync, WriteAsync",
            AfterChannel(create, channel => channel.Reader.WaitToReadAsync(), channel => _ = channel.Writer.WriteAsync(1)));
        ExpectPlace(expected, $"{name}, WaitToReadAsync, Complete",
            AfterChannel(create, channel => channel.Reader.WaitToReadAsync(), channel => channel.Writer.Complete()));
    }

    private static void ExpectPlacesAfterCancellation(string expected, string name, Func<Channel<int>> create)
    {
        ExpectPlace(expected, $"{name}, ReadAsync, Cancel", method =>
        {
            var source = new CancellationTokenSource();
            return (method.After(create().Reader.ReadAsync(source.Token)), source.Cancel);
        });
        ExpectPlace(expected, $"{name}, ReadAsync with a token, TryWrite",
            AfterChannel(create, channel => channel.Reader.ReadAsync(Token), channel => channel.Writer.TryWrite(1)));
    }

    public static void AChannelOnlyRunsTheMethodIfItMay()
    {
        ExpectPlacesOfReaders(Elsewhere, "unbounded", () => Channel.CreateUnbounded<int>());
        ExpectPlacesOfReaders(Elsewhere, "bounded", () => Channel.CreateBounded<int>(1));
        ExpectPlacesAfterCancellation(Elsewhere, "unbounded", () => Channel.CreateUnbounded<int>());

        foreach (var hasSingleReader in new[] { false, true })
        {
            Channel<int> Unbounded() => Channel.CreateUnbounded<int>(new UnboundedChannelOptions
            {
                AllowSynchronousContinuations = true, SingleReader = hasSingleReader,
            });
            ExpectPlacesOfReaders(Here, $"synchronous, single: {hasSingleReader}", Unbounded);
            ExpectPlacesAfterCancellation(Here, $"synchronous, single: {hasSingleReader}", Unbounded);
        }
#if NET9_0_OR_GREATER
        ExpectPlacesOfReaders(Elsewhere, "prioritized", () => Channel.CreateUnboundedPrioritized<int>());
        ExpectPlacesOfReaders(Here, "synchronous, prioritized", () => Channel.CreateUnboundedPrioritized(
            new UnboundedPrioritizedChannelOptions<int> { AllowSynchronousContinuations = true }));
#endif
        ExpectPlacesOfReaders(Here, "synchronous, bounded", () => Bounded(1));
        // .NET 8 has a mistake there.
#if NET10_0_OR_GREATER
        ExpectPlacesAfterCancellation(Here, "synchronous, bounded", () => Bounded(1));
#else
        ExpectPlacesAfterCancellation(Elsewhere, "synchronous, bounded", () => Bounded(1));
#endif

        ExpectPlace(Elsewhere, "Completion", method =>
        {
            var channel = Channel.CreateUnbounded<int>();
            return (method.After(channel.Reader.Completion), () => channel.Writer.Complete());
        });
        ExpectPlace(Here, "synchronous, Completion", method =>
        {
            var channel = Bounded(1);
            return (method.After(channel.Reader.Completion), () => channel.Writer.Complete());
        });
    }

    /// <summary>A writer never goes on there, even if that is allowed.</summary>
    public static void AReaderDoesNotRunTheWriter()
    {
        static Channel<int> Full()
        {
            var channel = Bounded(1);
            channel.Writer.TryWrite(0);
            return channel;
        }
        static async ValueTask<int> Write(Channel<int> channel, CancellationToken token)
        {
            await channel.Writer.WriteAsync(1, token);
            return 1;
        }
        void Read(Channel<int> channel) => Expect(channel.Reader.TryRead(out _), "There is nothing to read.");

        foreach (var token in new[] { default, Token })
        {
            ExpectPlace(Elsewhere, "WriteAsync", AfterChannel(Full, channel => Write(channel, token), Read));
            ExpectPlace(Elsewhere, "WaitToWriteAsync",
                AfterChannel(Full, channel => channel.Writer.WaitToWriteAsync(token), Read));
        }
#if NET10_0_OR_GREATER
        // The exception: a channel without a capacity and a writer that can be canceled.
        ExpectPlacesOfReaders(Here, "synchronous, no capacity", () => Bounded(0));
        ExpectPlacesOfReaders(Elsewhere, "no capacity", () => Bounded(0, isSynchronous: false));
        ExpectPlace(Elsewhere, "WriteAsync", AfterChannel(() => Bounded(0), channel => Write(channel, default), Read));
        ExpectPlace(Here, "WriteAsync with a token", AfterChannel(() => Bounded(0), channel => Write(channel, Token), Read));
        ExpectPlace(Elsewhere, "WriteAsync with a token",
            AfterChannel(() => Bounded(0, isSynchronous: false), channel => Write(channel, Token), Read));
#endif
    }

    public static void AChannelOnlyLooksForTheContextOfTheMethod()
    {
        static Channel<int> Unbounded() => Channel.CreateUnbounded<int>(new UnboundedChannelOptions
        {
            AllowSynchronousContinuations = true,
        });
        ExpectPlaces(AfterChannel(Unbounded, channel => channel.Reader.ReadAsync(), channel => channel.Writer.TryWrite(1)),
            (OnThread, InContext, Here), (OnThread, OnScheduler, Here),
            (InContext, InContext, Here), (InContext, InOtherContext, Posted), (InContext, OnThread, Posted),
            (OnScheduler, OnScheduler, Here), (OnScheduler, OnThread, Queued), (OnScheduler, OnPool, Queued));
        ExpectPlaces(AfterChannel(() => Channel.CreateUnbounded<int>(), channel => channel.Reader.ReadAsync(),
                channel => channel.Writer.TryWrite(1)),
            (InContext, InContext, Posted), (OnScheduler, OnScheduler, Queued));
    }

    private static async Task<string> WaitForItems(Channel<int> channel, CancellationToken token, Action? goOn = null)
    {
        try
        {
            var canRead = await channel.Reader.WaitToReadAsync(token);
            goOn?.Invoke();
            return canRead ? "can read" : "closed";
        }
        catch (OperationCanceledException)
        {
            return "canceled";
        }
    }

    /// <summary>
    /// A method goes on within the last read. In some channels, .NET holds a lock of its own meanwhile, so that others
    /// who use the channel have to wait.
    /// </summary>
    public static void OthersUseAChannelAtItsEnd()
    {
        foreach (var channel in new[]
        {
            Channel.CreateUnbounded<int>(new UnboundedChannelOptions { AllowSynchronousContinuations = true }),
            Channel.CreateBounded<int>(new BoundedChannelOptions(1) { AllowSynchronousContinuations = true }),
#if NET9_0_OR_GREATER
            Channel.CreateUnboundedPrioritized<int>(new() { AllowSynchronousContinuations = true }),
#endif
        })
        {
            channel.Writer.TryWrite(1);
            channel.Writer.Complete();
            Thread? reads = null, runs = null;
            async Task Method()
            {
                await channel.Reader.Completion;
                Volatile.Write(ref runs, Thread.CurrentThread);
            }
            void Read()
            {
                if (channel.Reader.TryRead(out _))
                {
                    reads = Thread.CurrentThread;
                }
            }

            var end = Method();
            var threads = new[] { new Thread(Read), new Thread(Read) };
            Array.ForEach(threads, thread => thread.Start());
            Array.ForEach(threads, thread => thread.Join());
            end.Wait();
            Expect(reads != null && runs == reads, "Another thread runs the method.");
        }
    }

    /// <summary>The first of two methods goes on before the second one can.</summary>
    public static void AMethodCancelsTheNextOne()
    {
        static void ExpectSecond(string expected, Action<ChannelWriter<int>> complete)
        {
            var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { AllowSynchronousContinuations = true });
            using var cancellation = new CancellationTokenSource();
            var first = WaitForItems(channel, default, cancellation.Cancel);
            var second = WaitForItems(channel, cancellation.Token);
            complete(channel.Writer);
            Expect(first.Result != "canceled", "Nobody has canceled the first one.");
            Expect(second.Result == expected, $"The second one: {second.Result}, not {expected}.");
        }

        ExpectSecond("canceled", writer => writer.Complete());
#if NET10_0_OR_GREATER
        // Now it is too late for that.
        ExpectSecond("can read", writer => writer.TryWrite(1));
#else
        ExpectSecond("canceled", writer => writer.TryWrite(1));
#endif
    }

    /// <summary>
    /// Two methods wait for a channel. As soon as the first one can go on, another thread cancels the second one.
    /// </summary>
    /// <param name="first">What the first one waits for.</param>
    /// <param name="completes">Whether the channel is closed. Otherwise it gets an item.</param>
    /// <returns>What happens to the second one.</returns>
    public static string SomebodyCancelsTheSecondMethod(string first, bool completes)
    {
        var channel = Channel.CreateUnbounded<int>();
        using var cancellation = new CancellationTokenSource();
        var awaited = first switch
        {
            "the end" => channel.Reader.Completion,
            "an item" => channel.Reader.ReadAsync().AsTask(),
            _ => channel.Reader.WaitToReadAsync().AsTask(),
        };
        var second = WaitForItems(channel, cancellation.Token);
        var cancels = new Thread(() =>
        {
            Task.WaitAny(awaited);
            cancellation.Cancel();
        });
        cancels.Start();
        _ = completes ? channel.Writer.TryComplete() : channel.Writer.TryWrite(1);
        cancels.Join();
        return second.Result;
    }

    /// <summary>One item lets both of them go on, but not at the same moment.</summary>
    /// <returns>What the first one finds out about the second one.</returns>
    public static string TheFirstMethodLooksAtTheSecond()
    {
        var channel = Channel.CreateUnbounded<int>();
        ValueTask<bool> second = default;
        async Task<string> First()
        {
            await channel.Reader.WaitToReadAsync();
            return second.IsCompleted ? "can read" : "is still waiting";
        }
        var first = First();
        second = channel.Reader.WaitToReadAsync();
        channel.Writer.TryWrite(1);
        return first.Result;
    }

    public static void AClosedChannelRunsOneMethodAfterTheOther()
    {
        foreach (var channel in new[]
        {
            Channel.CreateUnbounded<int>(new UnboundedChannelOptions { AllowSynchronousContinuations = true }),
            Bounded(1),
        })
        {
            var order = "";
            async Task WaitForAnItem()
            {
                await channel.Reader.WaitToReadAsync();
                order += "waits ";
            }
            async Task Read()
            {
                try
                {
                    await channel.Reader.ReadAsync();
                }
                catch (ChannelClosedException)
                {
                    order += "reads ";
                }
            }
            async Task WaitForTheEnd()
            {
                await channel.Reader.Completion;
                order += "end ";
            }

            var all = Task.WhenAll(WaitForAnItem(), Read(), WaitForTheEnd());
            channel.Writer.Complete();
            Expect(order == "end reads waits ", order);
            all.Wait();
        }
    }

    // -----------------------------------------------------------------
    // Code of somebody else in between
    // -----------------------------------------------------------------

    /// <param name="follow">Returns a task that completes together with the other one.</param>
    public static void ALibraryIsInBetween(Func<Task, Task> follow) => ExpectPlaceAfter(Here, "a library", follow);

    /// <param name="follow">Returns a task with the option not to run anything on the thread that completes it.</param>
    public static void ALibraryIsMoreCareful(Func<Task, Task> follow) => ExpectPlaceAfter(Elsewhere, "a library", follow);

    /// <param name="follow">Returns a task that completes together with the value task.</param>
    public static void ALibraryAwaitsAValueTask(Func<ValueTask<int>, Task> follow)
    {
        foreach (var isSynchronous in new[] { false, true })
        {
            var expected = isSynchronous ? Here : Elsewhere;
            ExpectPlace(expected, $"a channel, {isSynchronous}", method =>
            {
                var channel = Channel.CreateUnbounded<int>(new() { AllowSynchronousContinuations = isSynchronous });
                return (method.After(follow(channel.Reader.ReadAsync())), () => channel.Writer.TryWrite(1));
            });
            ExpectPlace(expected, $"a source, {isSynchronous}", method =>
            {
                var source = new Source(isAsynchronous: !isSynchronous);
                return (method.After(follow(source.Result)), source.Complete);
            });
        }
    }

    /// <summary>Tasks that complete together with another one.</summary>
    private static readonly Func<Task, Task>[] Combinations =
    {
        task => task,
        task => Task.WhenAll(task, Task.CompletedTask),
        task => Task.WhenAny(task, new TaskCompletionSource().Task),
        task => task.WaitAsync(Token),
        task => Task.FromResult(task).Unwrap(),
        task => task.ContinueWith(_ => Task.CompletedTask, TaskContinuationOptions.ExecuteSynchronously).Unwrap(),
    };

    /// <summary>The library does not return to the context of its caller.</summary>
    /// <param name="wait">Calls the action once the task has completed.</param>
    public static void ALibraryWaitsForTheTest(Func<Task, Action, Task> wait)
    {
        foreach (var combine in Combinations)
        {
            Func<Method, (Task End, Action Complete)> AfterLibrary(TaskCreationOptions options = default) => method =>
            {
                var source = new TaskCompletionSource(options);
                return (wait(combine(source.Task), method.GoOn), source.SetResult);
            };
            ExpectPlaces(AfterLibrary(),
                (OnThread, OnThread, Here), (InContext, OnPool, Here), (OnThread, InContext, Elsewhere),
                (InContext, InContext, Elsewhere), (OnScheduler, OnScheduler, Elsewhere));
            ExpectPlaces(AfterLibrary(Asynchronously), (OnThread, OnThread, Elsewhere), (InContext, InContext, Elsewhere));
        }
    }

    /// <summary>A library waits for the same task as somebody else.</summary>
    /// <param name="wait">Calls the action once the task has completed.</param>
    public static void ALibraryIsNotTheOnlyOne(Func<Task, Action, Task> wait)
    {
        foreach (var combine in Combinations)
        {
            (Task End, Action Complete) After(Method method, Func<Task, Task> first, Func<Task, Task> second)
            {
                var source = new TaskCompletionSource();
                var awaited = combine(source.Task);
                return (Task.WhenAll(first(awaited), second(awaited)), source.SetResult);
            }
            Task Other(Task task) => wait(task, () => { });
            ExpectPlace(Here, "before a library", method => After(method, task => method.After(task), Other));
            ExpectPlace(Elsewhere, "after a library", method => After(method, Other, task => method.After(task)));
            ExpectPlace(Elsewhere, "a library after the test",
                method => After(method, task => new Method().After(task), task => wait(task, method.GoOn)));
            ExpectPlace(Elsewhere, "a library after another one",
                method => After(method, Other, task => wait(task, method.GoOn)));
        }
    }

    /// <summary>The library returns to the context of its caller.</summary>
    /// <param name="wait">Calls the action once the task has completed.</param>
    public static void ALibraryReturnsToTheTest(Func<Task, Action, Task> wait)
    {
        // With the last one, the scheduler already runs the continuation before.
        foreach (var combine in Combinations.SkipLast(1))
        {
            Func<Method, (Task End, Action Complete)> AfterLibrary(TaskCreationOptions options = default) => method =>
            {
                var source = new TaskCompletionSource(options);
                return (wait(combine(source.Task), method.GoOn), source.SetResult);
            };
            ExpectPlaces(AfterLibrary(),
                (InContext, InContext, Here), (InContext, OnThread, Posted), (InContext, InOtherContext, Posted),
                (OnScheduler, OnThread, Queued));
            ExpectPlaces(AfterLibrary(Asynchronously), (InContext, InContext, Posted));
        }
    }

    /// <summary>
    /// Only a thread of the thread pool completes the combination. It may ask the scheduler whether it can run the
    /// library, too.
    /// </summary>
    /// <param name="wait">Calls the action once the task has completed.</param>
    /// <param name="combines">Whether the library itself waits for such a combination.</param>
    public static void SomebodyElseRunsALibrary(Func<Task, Action, Task> wait, bool combines)
    {
        foreach (var combine in Combinations.SkipLast(1))
        {
            (Task, Action) AfterLibrary(Method method)
            {
                var source = new TaskCompletionSource(Asynchronously);
                return (wait(combine(source.Task), method.GoOn), source.SetResult);
            }
            var task = new TaskCompletionSource().Task;
            if (combines || combine(task) != task)
            {
                ExpectPlaces(AfterLibrary, (OnScheduler, OnThread, Elsewhere), (OnScheduler, OnScheduler, Elsewhere),
                    (OnBusyScheduler, OnThread, Queued));
            }
        }
    }

    /// <summary>The library and the method return to the same place, so whatever runs the end of the library also runs the method.</summary>
    /// <param name="wait">Calls the action once the task has completed.</param>
    public static void ALibraryTakesTheMethodAlong(Func<Task, Action, Task> wait)
    {
        foreach (var combine in Combinations)
        {
            foreach (var (awaiting, completing) in new[]
            {
                (OnThread, OnThread), (OnThread, InContext), (OnThread, OnPool),
                (InContext, InContext), (InContext, InOtherContext), (InContext, OnThread), (InContext, OnPool),
                (OnScheduler, OnScheduler), (OnScheduler, InContext), (OnScheduler, OnThread), (OnScheduler, OnPool),
            })
            {
                var source = new TaskCompletionSource();
                Thread? library = null, method = null;
                async Task Method(Task task)
                {
                    await task;
                    method = Thread.CurrentThread;
                }
                Task? end = null;
                awaiting.Run(() => end = Method(wait(combine(source.Task), () => library = Thread.CurrentThread)));
                completing.Run(source.SetResult);
                end!.Wait();
                Expect(library != null && method == library, $"{awaiting.Name}, completed by {completing.Name}: another thread runs the method.");
            }
        }
    }

    /// <summary>The library and the test wait for the same task.</summary>
    /// <param name="wait">Calls the action once the task has completed.</param>
    public static void ALibraryKeepsItsTurn(Func<Task, Action, Task> wait)
    {
        foreach (var place in new[] { OnThread, OnPool, InContext, OnScheduler })
        {
            foreach (var combine in Combinations.SkipLast(1))
            {
                var source = new TaskCompletionSource();
                var awaited = combine(source.Task);
                var order = "";
                Task Add(string name) => awaited.ContinueWith(_ => order += name, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                Task? end = null;
                place.Run(() => end = Task.WhenAll(Add("before "), wait(awaited, () => order += "library "), Add("after "),
                    wait(awaited, () => { })));
                place.Run(source.SetResult);
                end!.Wait();
                Expect(order == "before library after ", $"{place.Name}: {order}");
            }
        }
    }

    /// <summary>The library goes on with the values that it had before, and the test keeps its own.</summary>
    /// <param name="wait">Calls the action once the task has completed.</param>
    public static void ALibraryHasValuesOfItsOwn(Func<Task, Action, Task> wait)
    {
        var local = new AsyncLocal<string>();
        foreach (var place in new[] { OnThread, OnPool, InContext, OnScheduler })
        {
            var source = new TaskCompletionSource();
            Task? end = null;
            string? value = null;
            place.Run(() =>
            {
                local.Value = "library";
                end = wait(source.Task, () => value = local.Value);
            });
            place.Run(() =>
            {
                local.Value = "test";
                source.SetResult();
                Expect(local.Value == "test", $"{place.Name}: The test has other values now.");
            });
            end!.Wait();
            Expect(value == "library", $"{place.Name}: The library has other values now.");
        }
    }

    /// <summary>The library goes on while the method waits for that.</summary>
    /// <param name="follow">Returns a task that completes together with the other one.</param>
    public static void ALibraryAwaitsTheSameTask(Func<Task, Task> follow)
    {
        var both = new TaskCompletionSource();
        Task? library = null;
        async Task WaitForLibrary()
        {
            await both.Task;
            library!.Wait();
        }
        var end = WaitForLibrary();
        library = follow(both.Task);
        both.SetResult();
        end.Wait();
    }

    /// <summary>
    /// The library holds a lock while it completes the task. Nobody wants the method to go on there, because Fray
    /// does not know the lock.
    /// </summary>
    /// <param name="useLock">Waits for the lock for a moment.</param>
    public static void ALibraryHoldsALock(Task task, Action complete, Action useLock)
    {
        async Task Consume()
        {
            await task;
            OnThread.Run(useLock);
        }
        var end = Consume();
        complete();
        end.Wait();
    }

    /// <summary>A library goes on on one thread. Meanwhile, it holds its lock on another one, and completes a task.</summary>
    /// <param name="start">Calls the action after the task, and returns the other one.</param>
    /// <param name="useLock">Waits for the lock for a moment.</param>
    public static void ALibraryHoldsALockMeanwhile(Func<Task, Action, Task> start, Action complete, Action useLock)
    {
        var begin = new TaskCompletionSource();
        using var hasBegun = new ManualResetEventSlim();
        using var isOver = new ManualResetEventSlim();
        async Task Consume(Task task)
        {
            await task;
            OnThread.Run(useLock);
        }
        var end = Consume(start(begin.Task, () =>
        {
            hasBegun.Set();
            isOver.Wait();
        }));
        var goesOn = new Thread(begin.SetResult);
        goesOn.Start();
        hasBegun.Wait();
        complete();
        isOver.Set();
        goesOn.Join();
        end.Wait();
    }

    /// <param name="follow">Returns a task that completes together with the value task.</param>
    public static void TwoThreadsCallALibrary(Func<ValueTask<int>, Task> follow)
    {
        var channel = Channel.CreateUnbounded<int>(new() { AllowSynchronousContinuations = true });
        void Read() => follow(channel.Reader.ReadAsync()).Wait();
        var threads = new[] { new Thread(Read), new Thread(Read) };
        Array.ForEach(threads, thread => thread.Start());
        channel.Writer.TryWrite(1);
        channel.Writer.TryWrite(2);
        Array.ForEach(threads, thread => thread.Join());
    }

    /// <summary>The library calls the test once the task has completed. That takes ten seconds.</summary>
    /// <param name="wait">Calls the action once the task has completed.</param>
    public static void ALibraryNeedsTheTestForTenSeconds(Func<Task, Action, Task> wait)
    {
        var source = new TaskCompletionSource();
        var end = wait(source.Task, () => Thread.Sleep(10_000));
        InContext.Run(source.SetResult);
        end.Wait();
    }

    /// <summary>The test does not care when the library goes on.</summary>
    /// <param name="wait">Waits for the task.</param>
    public static void ALibraryIsNotImportant(Action<Task> wait)
    {
        var source = new TaskCompletionSource();
        wait(source.Task);
        source.SetResult();
    }

    /// <summary>The test may be over before the library has begun to wait.</summary>
    /// <param name="follow">Returns a task that completes together with the value task.</param>
    public static void ALibraryIsLate(Func<ValueTask<int>, Task> follow)
    {
        var channel = Channel.CreateUnbounded<int>();
        new Thread(() => follow(channel.Reader.ReadAsync())).Start();
        channel.Writer.TryWrite(1);
    }

    /// <summary>The test does not wait for the end of the method.</summary>
    /// <param name="context">Where the method goes on, if that is a special place.</param>
    /// <returns>Lets the method go on.</returns>
    public static Action AMethodIsLate(SynchronizationContext? context, Action goOn)
    {
        var source = new TaskCompletionSource();
        async Task Method()
        {
            await source.Task;
            goOn();
        }

        SynchronizationContext.SetSynchronizationContext(context);
        _ = Method();
        SynchronizationContext.SetSynchronizationContext(null);
        return source.SetResult;
    }

    /// <param name="follow">Returns something with a source that completes together with the task.</param>
    public static void ALibraryHasASource(Func<Task, ValueTask<int>> follow)
    {
        (Task, Action) AfterLibrary(Method method)
        {
            var source = new TaskCompletionSource();
            return (method.After(follow(source.Task)), source.SetResult);
        }
        ExpectPlaces(AfterLibrary, (OnThread, OnThread, Here), (InContext, InContext, Posted), (OnScheduler, OnScheduler, Queued));
    }

    /// <param name="follow">Returns items that are there once the task has completed.</param>
    public static void ALibraryHasItems(Func<Task, IAsyncEnumerable<int>> follow)
    {
        (Task, Action) AfterLibrary(Method method)
        {
            var source = new TaskCompletionSource();
            return (method.AfterFirst(follow(source.Task)), source.SetResult);
        }
        ExpectPlaces(AfterLibrary, (OnThread, OnThread, Here), (InContext, InContext, Posted), (OnScheduler, OnScheduler, Queued));
    }

    // -----------------------------------------------------------------
    // Bugs, and what only looks like one
    // -----------------------------------------------------------------

    private static void CompletesUnderItsLock(TaskCreationOptions options)
    {
        var gate = new object();
        var source = new TaskCompletionSource(options);
        async Task Consume()
        {
            await source.Task;
            OnThread.Run(() =>
            {
                lock (gate)
                {
                }
            });
        }

        var consumer = Consume();
        lock (gate)
        {
            source.SetResult();
        }
        consumer.Wait();
    }

    /// <summary>The consumer runs before the producer leaves its lock.</summary>
    public static void CompletesATaskUnderItsLock() => CompletesUnderItsLock(TaskCreationOptions.None);

    public static void LeavesItsLockFirst() => CompletesUnderItsLock(Asynchronously);

    /// <summary>The same with a channel.</summary>
    public static void WritesUnderItsLock()
    {
        var gate = new object();
        var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { AllowSynchronousContinuations = true });
        async Task Consume()
        {
            await channel.Reader.ReadAsync();
            OnThread.Run(() =>
            {
                lock (gate)
                {
                }
            });
        }

        var consumer = Consume();
        lock (gate)
        {
            channel.Writer.TryWrite(1);
        }
        consumer.Wait();
    }

    /// <summary>Those that go on change what the producer is still working with.</summary>
    public static void EnumeratesThoseThatWait()
    {
        var waiting = new List<TaskCompletionSource> { new(), new() };
        async Task WaitTwice(int i)
        {
            await waiting[i].Task;
            waiting.Add(new TaskCompletionSource());
        }

        var all = Task.WhenAll(WaitTwice(0), WaitTwice(1));
        foreach (var source in waiting)
        {
            source.SetResult();
        }
        all.Wait();
    }

    public static void CompletesATaskTooEarly()
    {
        var source = new TaskCompletionSource();
        string? answer = null;
        async Task Consume()
        {
            await source.Task;
            Expect(answer != null, "There is no answer yet.");
        }

        var consumer = Consume();
        source.SetResult();
        answer = "answer";
        consumer.GetAwaiter().GetResult();
    }

    /// <summary>Not nice, but it always works.</summary>
    public static void ReliesOnTheConsumer()
    {
        var source = new TaskCompletionSource();
        var isDone = false;
        async Task Consume()
        {
            await source.Task;
            isDone = true;
        }

        var consumer = Consume();
        source.SetResult();
        Expect(isDone, "The consumer has not gone on yet.");
        consumer.Wait();
    }

    private static void Fails(Surroundings awaiting)
    {
        var source = new TaskCompletionSource();
        awaiting.Run(() => source.Task.GetAwaiter().OnCompleted(() => throw new FormatException("Nobody can catch this.")));
        source.SetResult();
        // Everyone else goes first.
        Thread.Sleep(1);
    }

    // In .NET, both end the process.

    public static void FailsWithinTheCompletion() => Fails(OnThread);

    public static void FailsWhereItsSchedulerWantsIt() => Fails(OnScheduler);

    // -----------------------------------------------------------------
    // The end
    // -----------------------------------------------------------------

    /// <summary>Nothing goes on after that, but whatever has begun has to clean up.</summary>
    public static void GetsStuckWithinTheCompletion(Action<string> log)
    {
        var source = new TaskCompletionSource();
        async Task Consume()
        {
            await source.Task;
            try
            {
                new ManualResetEventSlim().Wait();
                log("consumer goes on");
            }
            finally
            {
                log("consumer");
            }
        }

        _ = Consume();
        var goesOn = false;
        try
        {
            source.SetResult();
            goesOn = true;
        }
        finally
        {
            log(goesOn ? "producer goes on" : "producer");
        }
    }

    public static void GetsStuckOnAnotherThread(Action<string> log) => OnThread.Run(() => GetsStuckWithinTheCompletion(log));

    /// <summary>The main thread runs what was posted to it.</summary>
    private sealed class QueueingContext : SynchronizationContext
    {
        private readonly Queue<Action> _posted = new();

        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue(() => d(state));

        public void Run()
        {
            while (_posted.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    /// <summary>At the end of the first method, the second one goes on.</summary>
    public static void GetsStuckInItsContext(Action<string> log)
    {
        var context = new QueueingContext();
        SynchronizationContext.SetSynchronizationContext(context);
        async Task Produce() => await Task.Yield();
        async Task Consume(Task producer)
        {
            await producer;
            new ManualResetEventSlim().Wait();
        }

        _ = Consume(Produce());
        context.Run();
        log("main goes on");
    }

    private sealed class LoggingContext : SynchronizationContext
    {
        private readonly Action<string> _log;

        public LoggingContext(Action<string> log) => _log = log;

        public override void Post(SendOrPostCallback d, object? state) => _log("post");
    }

    /// <summary>Everything that others wait for happens when it is too late.</summary>
    public static void CompletesEverythingInTheEnd(Action<string> log)
    {
        var source = new TaskCompletionSource();
        var promise = new Source(isAsynchronous: false);
        async Task AwaitTask()
        {
            await source.Task;
            log("task");
        }
        async Task AwaitPromise()
        {
            await promise.Result;
            log("promise");
        }

        Action? goOn = null;
        async Task AwaitSomethingElse()
        {
            await new Awaitable(continuation => goOn = continuation);
            log("something else");
        }

        _ = AwaitTask();
        _ = AwaitPromise();
        _ = AwaitSomethingElse();
        In("a context that logs", new LoggingContext(log)).Run(() => _ = AwaitTask());
        try
        {
            new ManualResetEventSlim().Wait();
        }
        finally
        {
            source.SetResult();
            promise.Complete();
            goOn!();
            log("end");
        }
    }

    /// <summary>Nobody waits for the method.</summary>
    /// <param name="delay">Forever if this is not positive.</param>
    public static void LeavesAMethodBehind(int delay, Action goOn)
    {
        async Task WaitForLater()
        {
            await (delay > 0 ? Task.Delay(delay) : new TaskCompletionSource().Task);
            goOn();
        }
        _ = WaitForLater();
    }

    private sealed class ForgetfulContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    /// <summary>The method can go on, but it never gets the chance to do so.</summary>
    public static void AContextForgetsAMethod()
    {
        var source = new TaskCompletionSource();
        async Task Wait() => await source.Task;
        In("a context that forgets everything", new ForgetfulContext()).Run(() => _ = Wait());
        source.SetResult();
    }

    /// <summary>The library can go on, but it never gets the chance to do so.</summary>
    /// <param name="awaited">What the library awaits.</param>
    /// <param name="follow">Returns a task that completes together with the value task.</param>
    public static void AContextForgetsALibrary(string awaited, Func<ValueTask<int>, Task> follow)
    {
        var channel = Channel.CreateUnbounded<int>();
        var source = new Source(isAsynchronous: false);
        Task? end = null;
        In("a context that forgets everything", new ForgetfulContext()).Run(() =>
            end = follow(awaited == "a source" ? source.Result : channel.Reader.ReadAsync()));
        channel.Writer.TryWrite(1);
        source.Complete();
        end!.Wait();
    }

    /// <summary>The test ends before the methods can go on.</summary>
    /// <returns>What lets them go on.</returns>
    public static Action LeavesTwoMethodsBehind(Action goOn)
    {
        var source = new TaskCompletionSource();
        var promise = new Source(isAsynchronous: false);
        async Task AwaitTask()
        {
            await source.Task;
            goOn();
        }
        async Task AwaitPromise()
        {
            await promise.Result;
            goOn();
        }

        _ = AwaitTask();
        _ = AwaitPromise();
        return () =>
        {
            source.SetResult();
            promise.Complete();
        };
    }

    /// <param name="run">Runs something on a thread of its own.</param>
    public static void SomebodyElseCompletesWhatItAwaits(Action<Action> run, Action goOn) =>
        run(LeavesTwoMethodsBehind(goOn));

    /// <param name="run">Runs something on a thread of its own.</param>
    /// <param name="goOn">Gets the place where each of two methods goes on.</param>
    public static void SomebodyElseLetsMethodsReturn(Action<Action> run, Action<string> goOn)
    {
        var source = new TaskCompletionSource();
        async Task Method()
        {
            await source.Task;
            goOn(Place);
        }

        InContext.Run(() => _ = Method());
        OnScheduler.Run(() => _ = Method());
        run(source.SetResult);
    }

    /// <summary>The source itself decides when the method can go on.</summary>
    public static void ASourceRunsAMethod()
    {
        var promise = new Source(isAsynchronous: false);
        async Task Wait() => await promise.Result;
        _ = Wait();
        promise.Complete();
    }

    /// <param name="source">Outlives the test.</param>
    public static void AwaitsASharedTask(TaskCompletionSource source, bool completes)
    {
        var method = new Method();
        _ = method.After(source.Task);
        if (completes)
        {
            Complete(source.SetResult);
            Expect(method.Place == Here, $"The method goes on {method.Place}.");
        }
    }

    /// <summary>Two methods wait for each other, and some more for both of them.</summary>
    public static void WaitsForEachOther(int more)
    {
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        async Task PassOn(TaskCompletionSource from, TaskCompletionSource to)
        {
            await from.Task;
            to.SetResult();
        }
        async Task WaitForBoth()
        {
            await first.Task;
            await second.Task;
        }

        var all = new List<Task> { PassOn(first, second), PassOn(second, first) };
        for (var i = 0; i < more; i++)
        {
            all.Add(WaitForBoth());
        }
        Task.WaitAll(all.ToArray());
    }

    public static void WaitsForASource()
    {
        var source = new Source(isAsynchronous: false);
        async Task Consume() => await source.Result;
        Consume().Wait();
    }

    /// <summary>Nobody writes to the channel.</summary>
    public static void WaitsForAChannel()
    {
        var channel = Channel.CreateUnbounded<int>();
        async Task Consume() => await channel.Reader.ReadAsync();
        Consume().Wait();
    }
}
