using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that runs something on the thread pool, or on a scheduler of its own.</summary>
public static class TaskStartTargets
{
    private const TaskCreationOptions None = TaskCreationOptions.None;
    private const TaskCreationOptions Attached = TaskCreationOptions.AttachedToParent;

    private static readonly CancellationToken Canceled = new(canceled: true);

    // -----------------------------------------------------------------
    // The code that the tasks below run
    // -----------------------------------------------------------------

    /// <summary>Counts how often it runs.</summary>
    private sealed class Code
    {
        private int _runs;

        public void Run()
        {
            Expect(TaskScheduler.Current == TaskScheduler.Default, "It runs on another scheduler.");
            Interlocked.Increment(ref _runs);
        }

        public void RunWith(object? state)
        {
            Expect(state is "state", "It is called with something else.");
            Run();
        }

        public int One()
        {
            Run();
            return 1;
        }

        public int OneFor(object? state)
        {
            RunWith(state);
            return 1;
        }

        public void ExpectAllToRun(Task[] tasks, Task[] tasksWithState)
        {
            var all = tasks.Concat(tasksWithState).ToArray();
            Expect(Task.WaitAll(all, 60_000), "It did not end.");
            Expect(_runs == all.Length, $"{_runs} instead of {all.Length} have run.");
            Expect(all.OfType<Task<int>>().All(task => task.Result == 1), "Another result.");
            Expect(all.All(task => task.CreationOptions == None), "Other options.");
            Expect(tasks.All(task => task.AsyncState == null), "There is a state.");
            Expect(tasksWithState.All(task => task.AsyncState is "state"), "There is no state.");
        }
    }

    // -----------------------------------------------------------------
    // Starting tasks
    // -----------------------------------------------------------------

    public static void EveryWayToStartANewTask()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var scheduler = TaskScheduler.Default;
        var code = new Code();
        var factory = Task.Factory;
        var numbers = Task<int>.Factory;
        code.ExpectAllToRun(new[]
        {
            factory.StartNew(code.Run), factory.StartNew(code.Run, token), factory.StartNew(code.Run, None),
            factory.StartNew(code.Run, token, None, scheduler),
            factory.StartNew(code.One), factory.StartNew(code.One, token), factory.StartNew(code.One, None),
            factory.StartNew(code.One, token, None, scheduler),
            numbers.StartNew(code.One), numbers.StartNew(code.One, token), numbers.StartNew(code.One, None),
            numbers.StartNew(code.One, token, None, scheduler),
        }, new[]
        {
            factory.StartNew(code.RunWith, "state"), factory.StartNew(code.RunWith, "state", token),
            factory.StartNew(code.RunWith, "state", None),
            factory.StartNew(code.RunWith, "state", token, None, scheduler),
            factory.StartNew(code.OneFor, "state"), factory.StartNew(code.OneFor, "state", token),
            factory.StartNew(code.OneFor, "state", None),
            factory.StartNew(code.OneFor, "state", token, None, scheduler),
            numbers.StartNew(code.OneFor, "state"), numbers.StartNew(code.OneFor, "state", token),
            numbers.StartNew(code.OneFor, "state", None),
            numbers.StartNew(code.OneFor, "state", token, None, scheduler),
        });
    }

    public static void EveryWayToCreateATask()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var code = new Code();
        var tasks = new[]
        {
            new Task(code.Run), new Task(code.Run, token), new Task(code.Run, None), new Task(code.Run, token, None),
            new Task<int>(code.One), new Task<int>(code.One, token), new Task<int>(code.One, None),
            new Task<int>(code.One, token, None),
        };
        var tasksWithState = new[]
        {
            new Task(code.RunWith, "state"), new Task(code.RunWith, "state", token),
            new Task(code.RunWith, "state", None), new Task(code.RunWith, "state", token, None),
            new Task<int>(code.OneFor, "state"), new Task<int>(code.OneFor, "state", token),
            new Task<int>(code.OneFor, "state", None), new Task<int>(code.OneFor, "state", token, None),
        };
        var all = tasks.Concat(tasksWithState).ToArray();
        Expect(!all[0].Wait(10) && all.All(task => task.Status == TaskStatus.Created), "It has been started.");
        for (var i = 0; i < all.Length; i++)
        {
            switch (i % 4)
            {
                case 0: all[i].Start(); break;
                case 1: all[i].Start(TaskScheduler.Default); break;
                case 2: all[i].RunSynchronously(); break;
                case 3: all[i].RunSynchronously(TaskScheduler.Default); break;
            }
        }
        code.ExpectAllToRun(tasks, tasksWithState);
    }

    public static void AFactoryHasDefaults()
    {
        const TaskCreationOptions options = TaskCreationOptions.LongRunning;
        using var source = new CancellationTokenSource();
        var factory = new TaskFactory(source.Token, options, TaskContinuationOptions.None, TaskScheduler.Default);
        var numbers = new TaskFactory<int>(source.Token, options, TaskContinuationOptions.None, null);
        var tasks = new[] { factory.StartNew(() => { }), factory.StartNew(() => 1), numbers.StartNew(() => 1) };
        Expect(tasks.All(task => task.CreationOptions == options), "Other options.");
        Expect(factory.StartNew(() => { }, None).CreationOptions == None, "The defaults apply nevertheless.");
        Task.WaitAll(tasks);
        source.Cancel();
        Throws<AggregateException>(factory.StartNew(() => { }).Wait);
        Throws<AggregateException>(numbers.StartNew(() => 1).Wait);
        factory.StartNew(() => { }, default(CancellationToken)).Wait();
    }

    public static void ATaskEndsLikeInDotNet()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        void Never() => Expect(false, "It has run.");

        var neverRuns = Task.Factory.StartNew(Never, Canceled);
        Expect(Throws<AggregateException>(neverRuns.Wait).InnerException is TaskCanceledException, "Not canceled.");
        Expect(new Task(Never, Canceled).IsCanceled, "Not canceled.");
        Expect(Task.Run(() => Task.Run(Never), Canceled).IsCanceled, "Not canceled.");
        var unstarted = new Task(Never, token);
        var canceled = Task.Factory.StartNew(() =>
        {
            source.Cancel();
            token.ThrowIfCancellationRequested();
        }, token);
        Expect(Throws<AggregateException>(canceled.Wait).InnerException is TaskCanceledException e &&
            e.Task == canceled, "It ended in another way.");
        Expect(canceled.IsCanceled && unstarted.IsCanceled, "Not canceled.");
        Throws<InvalidOperationException>(unstarted.Start);

        var failed = Task.Factory.StartNew(() => Canceled.ThrowIfCancellationRequested(), CancellationToken.None);
        Expect(Throws<AggregateException>(failed.Wait).InnerException is OperationCanceledException, "Another one.");
        Expect(failed.IsFaulted, "Canceled by a token that it does not know.");
        var synchronous = new Task(() => throw new ArgumentException());
        synchronous.RunSynchronously();
        Expect(synchronous.Exception?.InnerException is ArgumentException, "The exception is lost.");
    }

    /// <summary>A bug: it can also be canceled before it has started.</summary>
    public static void AssumesThatTheTaskHasStarted()
    {
        using var source = new CancellationTokenSource();
        var hasRun = false;
        var task = Task.Run(() => hasRun = true, source.Token);
        source.Cancel();
        Task.WhenAny(task).Wait();
        Expect(hasRun, "It was canceled.");
    }

    /// <summary>One of the threads starts the task, the other one fails.</summary>
    public static void ATaskIsStartedOnce()
    {
        var runs = 0;
        var failures = 0;
        var task = new Task(() => Interlocked.Increment(ref runs));
        void Start(Action start)
        {
            try
            {
                start();
            }
            catch (InvalidOperationException)
            {
                Interlocked.Increment(ref failures);
            }
        }
        var first = new Thread(() => Start(task.Start));
        var second = new Thread(() => Start(task.RunSynchronously));
        first.Start();
        second.Start();
        first.Join();
        second.Join();
        task.Wait();
        Expect(runs == 1 && failures == 1, $"{runs} runs, {failures} failures.");
        Throws<InvalidOperationException>(task.Start);
        Throws<InvalidOperationException>(task.RunSynchronously);
        Throws<InvalidOperationException>(new TaskCompletionSource().Task.Start);
    }

    public static void RunsRightHere()
    {
        var here = Environment.CurrentManagedThreadId;
        var thread = 0;
        var task = new Task(() => thread = Environment.CurrentManagedThreadId);
        task.RunSynchronously();
        Expect(thread == here, "It ran elsewhere.");

        // It may still have to wait.
        var childHasEnded = false;
        var parent = new Task(() => Task.Factory.StartNew(() => childHasEnded = true, Attached));
        parent.RunSynchronously();
        Expect(parent.IsCompletedSuccessfully && childHasEnded, "It did not wait for the child.");
    }

    public static void OnlyLongRunningTasksHaveTheirOwnThread()
    {
        Task<bool> IsOnPool(TaskCreationOptions options) =>
            Task.Factory.StartNew(() => Thread.CurrentThread.IsThreadPoolThread, options);

        Expect(IsOnPool(None).Result, "It has its own thread.");
        Expect(!IsOnPool(TaskCreationOptions.LongRunning).Result, "It runs on the thread pool.");
    }

    public static void StartRejectsWhatDotNetRejects()
    {
        var invalid = (TaskCreationOptions)1024;
        Action? action = null;
        Func<int>? function = null;
        Throws<ArgumentNullException>(() => Task.Factory.StartNew(action!, Canceled));
        Throws<ArgumentNullException>(() => Task.Factory.StartNew(function!));
        Throws<ArgumentNullException>(() => Task.Factory.StartNew(() => { }, default, None, null!));
        Throws<ArgumentOutOfRangeException>(() => Task.Factory.StartNew(() => { }, invalid));
        Throws<ArgumentNullException>(() => new Task(action!));
        Throws<ArgumentNullException>(() => new Task<int>(function!));
        Throws<ArgumentOutOfRangeException>(() => new Task(() => { }, invalid));
        Throws<ArgumentNullException>(() => new Task(() => { }).Start(null!));
        Throws<ArgumentNullException>(() => new Task(() => { }).RunSynchronously(null!));
    }

    // -----------------------------------------------------------------
    // Children
    // -----------------------------------------------------------------

    public static void AParentWaitsForItsChildren()
    {
        var ended = 0;
        var parent = Task.Factory.StartNew(() =>
        {
            for (var i = 0; i < 2; i++)
            {
                Task.Factory.StartNew(() =>
                {
                    Task.Factory.StartNew(() => Interlocked.Increment(ref ended), Attached);
                    Interlocked.Increment(ref ended);
                }, Attached);
            }
        });
        parent.Wait();
        Expect(ended == 4, $"{ended} of 4 have ended.");
    }

    public static void AParentFailsWithItsChildren()
    {
        var parent = Task.Factory.StartNew(() =>
        {
            Task.Factory.StartNew(() => throw new ArgumentException(), Attached);
            Task.Factory.StartNew(() => { }, Canceled, Attached, TaskScheduler.Default);
            throw new FormatException();
        });
        var failures = Throws<AggregateException>(parent.Wait).InnerExceptions;
        Expect(failures.Count == 2 && failures[0] is FormatException &&
            failures[1] is AggregateException { InnerException: ArgumentException }, "Other exceptions.");
    }

    /// <summary>A bug: Task.Run does not let anybody attach to its task.</summary>
    public static void WaitsForAnUnattachedChild()
    {
        var ended = false;
        Task.Run(() => { Task.Factory.StartNew(() => ended = true, Attached); }).Wait();
        Expect(ended, "The child is still running.");
    }

    // -----------------------------------------------------------------
    // Async code
    // -----------------------------------------------------------------

    public static void UnwrapsAsyncCode()
    {
        async Task<int> Work()
        {
            await Task.Yield();
            return 1;
        }

        Expect(Task.Factory.StartNew(Work).Unwrap().Result == 1, "Another result.");
        Expect(Task.Factory.StartNew(() => (Task)Work()).Unwrap().Wait(60_000), "It did not end.");
        Expect(Task.Factory.StartNew(Work, TaskCreationOptions.RunContinuationsAsynchronously).Unwrap().Result == 1,
            "Another result.");
    }

    /// <summary>A bug: this only waits for the first part of the delegate.</summary>
    public static void ForgetsToUnwrap()
    {
        var hasEnded = false;
        Task.Factory.StartNew(async () =>
        {
            await Task.Yield();
            hasEnded = true;
        }).Wait();
        Expect(hasEnded, "It has not ended yet.");
    }

    // -----------------------------------------------------------------
    // Thread pool
    // -----------------------------------------------------------------

    private sealed class WorkItem : IThreadPoolWorkItem
    {
        private readonly Action _action;

        public WorkItem(Action action) => _action = action;

        public void Execute() => _action();
    }

    public static void EveryWayToUseTheThreadPool()
    {
        var local = new AsyncLocal<string> { Value = "caller" };
        using var all = new Semaphore(0, 6);
        var failures = 0;
        void Work(object? state, bool inherits)
        {
            if (state is not "state" || (local.Value == "caller") != inherits)
            {
                Interlocked.Increment(ref failures);
            }
            all.Release();
        }

        Expect(ThreadPool.QueueUserWorkItem(_ => Work("state", inherits: true)), "Not queued.");
        Expect(ThreadPool.QueueUserWorkItem(state => Work(state, inherits: true), "state"), "Not queued.");
        Expect(ThreadPool.QueueUserWorkItem(state => Work(state, inherits: true), "state", preferLocal: true),
            "Not queued.");
        Expect(ThreadPool.UnsafeQueueUserWorkItem(state => Work(state, inherits: false), "state"), "Not queued.");
        Expect(ThreadPool.UnsafeQueueUserWorkItem(state => Work(state, inherits: false), "state", preferLocal: false),
            "Not queued.");
        Expect(ThreadPool.UnsafeQueueUserWorkItem(new WorkItem(() => Work("state", inherits: false)),
            preferLocal: true), "Not queued.");
        for (var i = 0; i < 6; i++)
        {
            all.WaitOne();
        }
        Expect(failures == 0, $"{failures} failures.");

        Throws<ArgumentNullException>(() => ThreadPool.QueueUserWorkItem(null!));
        Throws<ArgumentNullException>(() => ThreadPool.UnsafeQueueUserWorkItem(null!, "state"));
        Throws<ArgumentNullException>(() => ThreadPool.UnsafeQueueUserWorkItem(null!, preferLocal: true));
    }

    /// <summary>A bug: the items count without a lock.</summary>
    public static void CountsOnTheThreadPool()
    {
        using var one = new ManualResetEventSlim();
        using var two = new ManualResetEventSlim();
        var count = 0;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            count++;
            one.Set();
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            count++;
            two.Set();
        });
        one.Wait();
        two.Wait();
        Expect(count == 2, $"Lost update: {count} instead of 2.");
    }

    /// <summary>A bug: nobody handles the exception. Without Fray, it ends the process.</summary>
    public static void FailsOnTheThreadPool()
    {
        using var ended = new ManualResetEventSlim();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            ended.Set();
            throw new FormatException("Nobody handles this.");
        });
        ended.Wait();
    }

    // -----------------------------------------------------------------
    // Schedulers
    // -----------------------------------------------------------------

    /// <summary>Runs its tasks on the thread pool, but only a few of them at the same time.</summary>
    internal sealed class LimitedScheduler : TaskScheduler
    {
        [ThreadStatic] private static bool _isWorker;

        private readonly LinkedList<Task> _tasks = new();
        private readonly int _limit;
        private int _workers;

        public LimitedScheduler(int limit) => _limit = limit;

        protected override void QueueTask(Task task)
        {
            lock (_tasks)
            {
                _tasks.AddLast(task);
                if (_workers < _limit)
                {
                    _workers++;
                    ThreadPool.UnsafeQueueUserWorkItem(_ => Work(), null);
                }
            }
        }

        private void Work()
        {
            _isWorker = true;
            while (true)
            {
                Task task;
                lock (_tasks)
                {
                    if (_tasks.Count == 0)
                    {
                        _workers--;
                        break;
                    }
                    task = _tasks.First!.Value;
                    _tasks.RemoveFirst();
                }
                TryExecuteTask(task);
            }
            _isWorker = false;
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
            _isWorker && (!taskWasPreviouslyQueued || TryDequeue(task)) && TryExecuteTask(task);

        protected override bool TryDequeue(Task task)
        {
            lock (_tasks)
            {
                return _tasks.Remove(task);
            }
        }

        protected override IEnumerable<Task> GetScheduledTasks()
        {
            lock (_tasks)
            {
                return _tasks.ToArray();
            }
        }
    }

    public static void RunsOneTaskAtATime() => CountOn(new LimitedScheduler(1));

    /// <summary>A bug: two of the tasks can run at the same time.</summary>
    public static void RunsTwoTasksAtATime() => CountOn(new LimitedScheduler(2));

    private static void CountOn(TaskScheduler scheduler)
    {
        var count = 0;
        void Work()
        {
            Expect(TaskScheduler.Current == scheduler, "It runs on another scheduler.");
            count++;
        }

        var factory = new TaskFactory(scheduler);
        var created = new Task(Work);
        created.Start(scheduler);
        Task.WaitAll(factory.StartNew(Work), created, Task.CompletedTask.ContinueWith(_ => Work(), scheduler),
            factory.StartNew(() => Task.Factory.StartNew(Work)).Unwrap());
        Expect(count == 4, $"Lost update: {count} instead of 4.");
    }

    /// <summary>This is only possible because the scheduler runs the second task within the first one.</summary>
    public static void WaitsForATaskOfTheSameScheduler()
    {
        var factory = new TaskFactory(new LimitedScheduler(1));
        var result = factory.StartNew(() =>
        {
            var inner = factory.StartNew(() => 1);
            var synchronous = new Task<int>(() => 1);
            synchronous.RunSynchronously();
            return inner.Result + synchronous.Result + factory.StartNew(() => 1).GetAwaiter().GetResult();
        }).Result;
        Expect(result == 3, "Another result.");
    }

    /// <summary>Writers run alone, but readers can run together.</summary>
    public static void WritersRunAlone()
    {
        var pair = new ConcurrentExclusiveSchedulerPair();
        ReadAndWrite(new TaskFactory(pair.ConcurrentScheduler), new TaskFactory(pair.ExclusiveScheduler));
    }

    /// <summary>A bug: the writers run together with everybody else.</summary>
    public static void WritersRunTogether()
    {
        var factory = new TaskFactory(new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, 2)
            .ConcurrentScheduler);
        ReadAndWrite(factory, factory);
    }

    private static void ReadAndWrite(TaskFactory readers, TaskFactory writers)
    {
        var (first, second) = (0, 0);
        void Write()
        {
            first++;
            second++;
        }
        void Read() => Expect(first == second, "They ran together.");
        Task.WaitAll(readers.StartNew(Read), writers.StartNew(Write), readers.StartNew(Read), writers.StartNew(Write));
        Expect(first == 2 && second == 2, "They ran together.");
    }

    public static void WaitsForATaskOn(TaskScheduler scheduler) =>
        Task.Factory.StartNew(() => { }, default, None, scheduler).Wait();

    public static void WaitsForAContinuationOf(Task antecedent) => antecedent.ContinueWith(_ => { }).Wait();

    public static void RunsInEveryKindOfTask(Action code)
    {
        Task.Run(code).Wait();
        Task.Factory.StartNew(code).Wait();
        Task.CompletedTask.ContinueWith(_ => code()).Wait();
        var task = new Task(code);
        task.Start();
        task.Wait();
    }

    /// <summary>A bug: another thread can start it in between.</summary>
    public static void AssumesThatNobodyElseStartsTheTask()
    {
        static void StartOnce(object? state)
        {
            var task = (Task)state!;
            if (task.Status == TaskStatus.Created)
            {
                task.Start();
            }
        }

        var task = new Task(() => { });
        var thread = new Thread(StartOnce);
        thread.Start(task);
        StartOnce(task);
        thread.Join();
        task.Wait();
    }

    /// <summary>The first task needs the second one, which can only run if both are waited for.</summary>
    public static void WaitsForAllTasksOfTheSameScheduler()
    {
        var factory = new TaskFactory(new LimitedScheduler(1));
        factory.StartNew(() =>
        {
            var signal = new TaskCompletionSource();
            async Task First() => await signal.Task.ConfigureAwait(false);
            Task.WaitAll(First(), factory.StartNew(signal.SetResult));
        }).Wait();
    }

    public static void ADelayIsContinuedOnAnotherScheduler()
    {
        var scheduler = new LimitedScheduler(1);
        var first = Task.Delay(10).ContinueWith(_ => TaskScheduler.Current, scheduler);
        var second = Task.Delay(10).ContinueWith(_ => TaskScheduler.Current, scheduler);
        Expect(first.Result == scheduler && second.Result == scheduler, "It runs on another scheduler.");
    }

    /// <summary>It is canceled just before or just after it has elapsed.</summary>
    public static void ADelayIsCanceledOnAnotherScheduler()
    {
        var scheduler = new LimitedScheduler(1);
        using var source = new CancellationTokenSource();
        var delay = Task.Delay(10, source.Token);
        var continuation = delay.ContinueWith(completed => completed.IsCanceled, scheduler);
        Thread.Sleep(10);
        source.Cancel();
        Expect(continuation.Result == delay.IsCanceled, "It ended twice.");
    }

    /// <summary>Async code stays on the scheduler that it was started on, so it does not need a lock.</summary>
    public static void AsyncCodeStaysOnItsScheduler() => CountAsyncOn(new LimitedScheduler(1), stays: true);

    /// <summary>A bug: ConfigureAwait(false) lets the code continue anywhere.</summary>
    public static void AsyncCodeLeavesItsScheduler() => CountAsyncOn(new LimitedScheduler(1), stays: false);

    private static void CountAsyncOn(TaskScheduler scheduler, bool stays)
    {
        var count = 0;
        async Task Work()
        {
            await Task.Yield();
            count++;
            await Task.Delay(1).ConfigureAwait(stays);
            count++;
            await ValueOf(Task.Delay(1)).ConfigureAwait(stays);
            count++;
            Expect(TaskScheduler.Current == scheduler == stays, "It continues on another scheduler.");
        }

        async ValueTask ValueOf(Task task) => await task.ConfigureAwait(false);

        var factory = new TaskFactory(scheduler);
        Task.WaitAll(factory.StartNew(Work).Unwrap(), factory.StartNew(Work).Unwrap());
        Expect(count == 6, $"Lost update: {count} instead of 6.");
    }

    /// <summary>Runs async code on a single thread, like the message loop of a user interface.</summary>
    private sealed class Loop : SynchronizationContext
    {
        private readonly Queue<Action> _messages = new();
        private bool _isDone;

        public override void Post(SendOrPostCallback callback, object? state) => Add(() => callback(state));

        public void Add(Action message)
        {
            lock (_messages)
            {
                _messages.Enqueue(message);
                Monitor.Pulse(_messages);
            }
        }

        public void Run(Func<Task> code)
        {
            var before = Current;
            SetSynchronizationContext(this);
            try
            {
                var task = code();
                task.ContinueWith(_ => Add(() => _isDone = true), TaskScheduler.Default);
                while (!_isDone)
                {
                    Next()();
                }
                task.GetAwaiter().GetResult();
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

    public static void AsyncCodeStaysInItsLoop()
    {
        var thread = Environment.CurrentManagedThreadId;
        var name = new AsyncLocal<string>();
        var count = 0;
        async Task Work(string text)
        {
            name.Value = text;
            for (var i = 0; i < 2; i++)
            {
                await Task.Yield();
                count++;
                await Task.Run(() => { });
                count++;
                Expect(Environment.CurrentManagedThreadId == thread, "It continues on another thread.");
                Expect(name.Value == text, $"{name.Value} instead of {text}.");
            }
        }

        new Loop().Run(async () =>
        {
            var first = Work("first");
            await Work("second");
            await first;
            var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
            await Task.Factory.StartNew(() => count++, default, None, scheduler);
        });
        Expect(count == 9, $"{count} instead of 9.");
    }

    public static void AYieldKeepsItsPlaceInTheLoop()
    {
        var loop = new Loop();
        var order = "";
        async Task Work()
        {
            await Task.Yield();
            order += "1";
        }

        loop.Run(async () =>
        {
            var work = Work();
            loop.Add(() => order += "2");
            await work;
        });
        Expect(order == "12", $"{order} instead of 12.");
    }

    /// <summary>A bug: the second task cannot start before the first one has ended, which waits for it.</summary>
    public static void WaitsForAnEventOfTheSameScheduler()
    {
        var factory = new TaskFactory(new LimitedScheduler(1));
        factory.StartNew(() =>
        {
            using var signal = new ManualResetEventSlim();
            factory.StartNew(signal.Set);
            signal.Wait();
        }).Wait();
    }
}
