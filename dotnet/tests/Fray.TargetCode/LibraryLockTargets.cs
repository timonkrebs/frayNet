using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Fray.TargetLibrary;
using static Fray.TargetCode.Check;
using ThreadState = System.Threading.ThreadState;

namespace Fray.TargetCode;

/// <summary>Plain code that a library calls while it holds a lock which Fray does not know.</summary>
public static class LibraryLockTargets
{
    private sealed class Account
    {
        private readonly object _gate = new();
        private int _balance;

        public Account()
        {
            lock (_gate)
            {
                _balance = 1;
            }
        }

        public int Add()
        {
            lock (_gate)
            {
                return ++_balance;
            }
        }
    }

    // -----------------------------------------------------------------
    // Correct
    // -----------------------------------------------------------------

    public static void TwoThreadsShareASingleton()
    {
        var singleton = new Singleton<Account>(() => new Account());
        var sum = 0;
        Both(() => Interlocked.Add(ref sum, singleton.Value.Add()));
        Expect(sum == 5, $"The sum is {sum}.");
    }

    public static void ObjectsNeedEachOther()
    {
        var services = new Services()
            .Add(_ => new Account())
            .Add(own => new List<int> { own.Get<Account>().Add() });
        Both(() => Expect(services.Get<List<int>>()[0] == 2, "There is more than one account."));
        Expect(services.Get<Account>().Add() == 3, "Somebody has used the account.");
    }

    public static void OnlyOneAtATime(string kind)
    {
        var exclusive = Exclusive.With(kind);
        var count = 0;
        void Add() => exclusive.Run(() =>
        {
            var before = count;
            Thread.Yield();
            count = before + 1;
        });
        Run(Add, Add, Add);
        Expect(count == 3, $"The count is {count}.");
    }

    public static void OnlyOneAtATimeWithoutACallback(string kind)
    {
        var exclusive = Exclusive.With(kind);
        var count = 0;
        Both(() =>
        {
            exclusive.Enter();
            count++;
            exclusive.Exit();
        });
        Expect(count == 2, $"The count is {count}.");
    }

    public static void ManyThreads()
    {
        var exclusive = Exclusive.With("Monitor");
        var count = 0;
        Run(Enumerable.Repeat<ThreadStart>(() =>
        {
            exclusive.Run(() => count++);
            exclusive.Run(() => count++);
        }, 20).ToArray());
        Expect(count == 40, $"The count is {count}.");
    }

    private sealed class GuardedStack : IProducerConsumerCollection<int>
    {
        private readonly Exclusive _exclusive = Exclusive.With("Monitor");
        private readonly Stack<int> _items = new();

        public int Count => _exclusive.Get(() => _items.Count);

        public bool IsSynchronized => false;

        public object SyncRoot => throw new NotSupportedException();

        public bool TryAdd(int item)
        {
            _exclusive.Run(() => _items.Push(item));
            return true;
        }

        public bool TryTake(out int item)
        {
            var taken = _exclusive.Get(() => _items.Count > 0 ? _items.Pop() : (int?)null);
            item = taken ?? 0;
            return taken != null;
        }

        public int[] ToArray() => _exclusive.Get(() => _items.ToArray());

        public void CopyTo(int[] array, int index) => ToArray().CopyTo(array, index);

        void ICollection.CopyTo(Array array, int index) => ToArray().CopyTo(array, index);

        public IEnumerator<int> GetEnumerator() => ToArray().AsEnumerable().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The threads have to wait for the library in the middle of a call that Fray knows.</summary>
    public static void ACollectionUsesTheLibrary()
    {
        using var items = new BlockingCollection<int>(new GuardedStack(), 2);
        var sum = 0;
        Run(() => items.Add(1), () => items.Add(2), () => sum = items.Take() + items.Take());
        Expect(sum == 3 && items.Count == 0, $"The sum is {sum}.");
    }

    /// <summary>In the middle of a call that Fray knows, each of the threads has to wait for the library.</summary>
    /// <param name="how">What calls the code that uses the library.</param>
    public static void ACallLeadsToTheLibrary(string how)
    {
        var exclusive = Exclusive.With("Monitor");
        var count = 0;
        void Use()
        {
            exclusive.Run(() => count++);
            // The library does not get to the test in there, and Fray only notices the thread once the call goes on.
            exclusive.Run(Counter.Increment);
        }
        Both(() =>
        {
            var signal = new TaskCompletionSource();
            var end = Task.CompletedTask;
            switch (how)
            {
                case "Await":
                    end = UseAfterAsync(signal.Task);
                    signal.SetResult();
                    break;
                case "Barrier":
                    using (var barrier = new Barrier(1, _ => Use()))
                    {
                        barrier.SignalAndWait();
                    }
                    break;
                case "Cancel":
                    using (var source = new CancellationTokenSource())
                    {
                        source.Token.Register(Use);
                        source.Cancel();
                    }
                    break;
                case "Channel":
                    var items = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { AllowSynchronousContinuations = true });
                    end = UseAfterAsync(items.Reader.ReadAsync().AsTask());
                    items.Writer.TryWrite(1);
                    break;
                case "Context":
                    SynchronizationContext.SetSynchronizationContext(new NoticingContext(Use));
                    end = WaitForAsync(signal.Task);
                    SynchronizationContext.SetSynchronizationContext(null);
                    signal.SetResult();
                    break;
                case "DroppedItem":
                    var options = new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite };
                    var writer = Channel.CreateBounded<int>(options, _ => Use()).Writer;
                    Expect(writer.TryWrite(1) && writer.TryWrite(2), "There is no place.");
                    break;
                case "Library":
                    end = exclusive.RunAfter(signal.Task, Use);
                    signal.SetResult();
                    break;
                case "Scheduler":
                case "SchedulerOfThePool":
                    end = Task.Factory.StartNew(() => WaitForAsync(signal.Task), CancellationToken.None,
                        TaskCreationOptions.None, new NoticingScheduler(Use)).Unwrap();
                    (how == "Scheduler" ? signal.SetResult : (Action)(() => Task.Run(signal.SetResult)))();
                    break;
                case "Yield":
                    SynchronizationContext.SetSynchronizationContext(new NoticingContext(Use));
                    end = YieldAsync();
                    SynchronizationContext.SetSynchronizationContext(null);
                    break;
            }
            end.Wait();
        });
        Expect(count >= 2, $"The count is {count}.");

        async Task UseAfterAsync(Task task)
        {
            await task;
            Use();
        }

        static async Task WaitForAsync(Task task) => await task;

        static async Task YieldAsync() => await Task.Yield();
    }

    private sealed class NoticingContext : SynchronizationContext
    {
        private readonly Action _onPost;

        public NoticingContext(Action onPost) => _onPost = onPost;

        public override void Post(SendOrPostCallback d, object? state)
        {
            _onPost();
            base.Post(d, state);
        }
    }

    private sealed class NoticingScheduler : TaskScheduler
    {
        private readonly Action _onTask;

        public NoticingScheduler(Action onTask) => _onTask = onTask;

        protected override void QueueTask(Task task)
        {
            _onTask();
            ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task));
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
        {
            _onTask();
            return false;
        }

        protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    }

    /// <summary>.NET asks the test how to wait.</summary>
    public static void AContextTakesPartInWaits()
    {
        var exclusive = Exclusive.With("Monitor");
        var gate = new object();
        var count = 0;
        Both(CallbackTargets.WaitingContext.Around(() =>
        {
            for (var i = 0; i < 2; i++)
            {
                lock (gate)
                {
                    Interlocked.Increment(ref count);
                }
                exclusive.Run(() => Interlocked.Increment(ref count));
            }
        }));
        Expect(count == 8, $"The count is {count}.");
    }

    /// <summary>A timer ticks while somebody has the lock.</summary>
    public static void ATimerUsesTheLibrary()
    {
        var exclusive = Exclusive.With("Monitor");
        var count = 0;
        using var hasTicked = new ManualResetEventSlim();
        using var timer = new System.Timers.Timer(10) { AutoReset = false };
        timer.Elapsed += (_, _) =>
        {
            exclusive.Run(() => count++);
            hasTicked.Set();
        };
        timer.Start();
        exclusive.Run(() =>
        {
            Thread.Sleep(100);
            count++;
        });
        hasTicked.Wait();
        Expect(count == 2, $"The count is {count}.");
    }

    /// <param name="call">Takes some time in reality.</param>
    public static void SomebodyCompletesATaskAfterACall(Func<Task> getTask, Action call, Action complete)
    {
        var task = getTask();
        Run(() =>
        {
            call();
            complete();
        }, () => task.Wait());
    }

    /// <summary>There is nobody else who could go on.</summary>
    public static void OneThreadAlone()
    {
        for (var i = 0; i < 20; i++)
        {
            Thread.Yield();
        }
    }

    /// <summary>Nobody really has to wait a minute.</summary>
    public static void AMinuteUnderTheLock()
    {
        var singleton = new Singleton<Account>(() =>
        {
            Thread.Sleep(60_000);
            return new Account();
        });
        Both(() => singleton.Value.Add());
    }

    /// <summary>What a thread does under the lock needs others that do not need the lock.</summary>
    public static void OthersHelpUnderTheLock()
    {
        var singleton = new Singleton<Account>(() =>
        {
            var account = new Account();
            var helper = new Thread(() => account.Add());
            helper.Start();
            helper.Join();
            return account;
        });
        Both(() => Expect(singleton.Value.Add() > 2, "The helper has not finished."));
    }

    public static void ReadersGoOnTogether()
    {
        var shared = new Shared();
        var value = 0;
        void Read() => shared.Read(() => Expect(value is 0 or 2, $"The value is {value}."));
        Run(Read, Read, Read, () => shared.Write(() =>
        {
            value++;
            value++;
        }));
    }

    public static void AStoreHandsOver()
    {
        var store = new Store<int[]>();
        var consumer = new Thread(() => Expect(store.Take()[0] == 1, "It was not complete."));
        consumer.Start();
        var item = new int[1];
        item[0] = 1;
        store.Put(item);
        consumer.Join();
    }

    /// <summary>One of them can get everything, so that the other one waits as long as the process lives.</summary>
    public static void SomebodyStillWaitsAtTheEnd()
    {
        var store = new Store<int>();
        var consumer = new Thread(() =>
        {
            while (true)
            {
                store.Take();
            }
        }) { IsBackground = true };
        consumer.Start();
        store.Put(1);
    }

    /// <summary>Another thread waits for the lock, which nobody releases before the end.</summary>
    /// <param name="duringACall">Whether it does so in the middle of a call that Fray knows.</param>
    /// <param name="report">Gets to know what the other thread does.</param>
    public static void OneThreadNeverGetsTheLock(Exclusive exclusive, bool duringACall, Action<string> report)
    {
        exclusive.Enter();
        var isWaiting = false;
        void Enter()
        {
            var (library, tell) = (exclusive, report);
            // This is the last step before it waits.
            Volatile.Write(ref isWaiting, true);
            library.Enter();
            tell("got the lock");
        }
        var thread = new Thread(() =>
        {
            var tell = report;
            tell("begin");
            if (!duringACall)
            {
                Enter();
                Thread.Yield();
                tell("went on");
                return;
            }
            using var source = new CancellationTokenSource();
            source.Token.Register(Enter);
            try
            {
                source.Cancel();
                Thread.Yield();
                tell("went on");
            }
            finally
            {
                Thread.Yield();
                tell("went on");
            }
        }) { IsBackground = true };
        thread.Start();
        while (!Volatile.Read(ref isWaiting))
        {
            Thread.Yield();
        }
    }

    public static void AnExceptionReleasesTheLock()
    {
        var attempts = 0;
        var singleton = new Singleton<Account>(() =>
            ++attempts == 1 ? throw new FormatException("Not the first time.") : new Account());
        var failures = 0;
        Both(() =>
        {
            try
            {
                singleton.Value.Add();
            }
            catch (FormatException)
            {
                Interlocked.Increment(ref failures);
            }
        });
        Expect(failures == 1 && attempts == 2, $"{failures} of {attempts} attempts have failed.");
    }

    public static void AnAttemptIsInTime(string kind)
    {
        var exclusive = Exclusive.With(kind);
        var count = 0;
        Both(() =>
        {
            Expect(exclusive.TryEnter(20_000), "It took too long.");
            count++;
            exclusive.Exit();
        });
        Expect(count == 2, $"The count is {count}.");
    }

    /// <summary>The thread needs what nobody gives away before it has ended.</summary>
    public static void OnlyAnInterruptEndsTheWait(string kind)
    {
        var exclusive = Exclusive.With(kind);
        exclusive.Enter();
        var thread = new Thread(() =>
        {
            Throws<ThreadInterruptedException>(exclusive.Enter);
            // It only counts once.
            Thread.Sleep(1);
        });
        thread.Start();
        thread.Interrupt();
        thread.Join();
        exclusive.Exit();
    }

    /// <param name="call">Does not let an interrupt disturb it. The next wait fails instead.</param>
    public static void ALibraryPutsOffAnInterrupt(Action call)
    {
        // On Windows, Thread.Sleep of .NET 11.0.1 can miss an interrupt.
        var never = new object();
        var thread = new Thread(() =>
        {
            call();
            lock (never)
            {
                Throws<ThreadInterruptedException>(() =>
                {
                    while (true)
                    {
                        Monitor.Wait(never);
                    }
                });
            }
            Thread.Sleep(1);
        });
        thread.Start();
        thread.Interrupt();
        thread.Join();
    }

    /// <param name="call">Does something first, and then waits forever.</param>
    public static void AnInterruptComesTooEarly(Action call)
    {
        var thread = new Thread(() => Throws<ThreadInterruptedException>(call));
        var other = new Thread(() => { });
        thread.Start();
        thread.Interrupt();
        other.Start();
        thread.Join();
        other.Join();
    }

    /// <summary>The library does not know that Fray decides when the token is canceled.</summary>
    public static void OnlyATokenEndsTheWait()
    {
        var exclusive = Exclusive.With("SemaphoreSlim");
        exclusive.Enter();
        using var timeout = new CancellationTokenSource(50);
        var thread = new Thread(() => Throws<OperationCanceledException>(() => exclusive.Enter(timeout.Token)));
        thread.Start();
        thread.Join();
        exclusive.Exit();
    }

    /// <summary>The time passes although the thread waits for something that Fray does not know.</summary>
    public static void AJoinGivesUp()
    {
        var exclusive = Exclusive.With("Monitor");
        exclusive.Enter();
        var thread = new Thread(() => exclusive.Run(() => { }));
        thread.Start();
        Expect(!thread.Join(1_000), "It must have had to wait.");
        exclusive.Exit();
        thread.Join();
    }

    public static void AFactoryWaitsForAsyncCode()
    {
        var singleton = new Singleton<Account>(() => CreateAsync().GetAwaiter().GetResult());
        Both(() => singleton.Value.Add());
        Expect(singleton.Value.Add() == 4, "Somebody else has used the account.");

        static async Task<Account> CreateAsync()
        {
            await Task.Delay(100);
            return new Account();
        }
    }

    public static void LoopsAndTasksUseTheLibrary()
    {
        var exclusive = Exclusive.With("Monitor");
        var count = 0;
        void Add() => exclusive.Run(() => count++);
        Parallel.For(0, 4, _ => Add());
        Task.WaitAll(AddLaterAsync(), Task.Run(Add), AddLaterAsync());
        Expect(count == 7, $"The count is {count}.");

        async Task AddLaterAsync()
        {
            await Task.Yield();
            Add();
        }
    }

    // Only once per process does one of the threads create the number. .NET lets the other one wait for that.
    private static class Number<T>
    {
        public static readonly int Value = Create();

        private static int Create()
        {
            Thread.Sleep(100);
            return 1;
        }
    }

    public static void AStaticConstructorTakesSomeTime<T>() => Both(() => Expect(Number<T>.Value == 1, "It is not ready."));

    /// <summary>One thread really waits for something that the other one only has after the answer of a library.</summary>
    public static void AStoreIsFilledAfterAnAnswer()
    {
        var store = new Store<int>();
        var consumer = new Thread(() => Expect(store.Take() == 1, "It is something else."));
        consumer.Start();
        var mailbox = new Mailbox();
        mailbox.AddLater(delayMs: 50);
        store.Put(mailbox.WaitForLettersAsync().AsTask().Result);
        consumer.Join();
    }

    /// <summary>The answer of a library only comes after a thread has gone on that waits there as well.</summary>
    public static void AnAnswerComesAfterACall(Action call)
    {
        var inbox = new Inbox();
        var thread = new Thread(() =>
        {
            call();
            Thread.Yield();
            inbox.Add(1);
        });
        thread.Start();
        Expect(inbox.TakeAsync().AsTask().Result == 1, "It is another letter.");
        thread.Join();
    }

    /// <summary>Returns which thread is the first one to go on: the second one waits for the first one before.</summary>
    /// <param name="how">What lets it go on.</param>
    public static int WhoIsFirstAfterAWait(string how)
    {
        var exclusive = Exclusive.With("Monitor");
        var isWaiting = false;
        var first = 0;
        var second = new Thread(() =>
        {
            var library = exclusive;
            Action goOn = () => Interlocked.CompareExchange(ref first, 2, 0);
            // This is the last step before it waits.
            Volatile.Write(ref isWaiting, true);
            try
            {
                library.Run(goOn);
            }
            catch (ThreadInterruptedException)
            {
                goOn();
            }
        });
        void LetItWait()
        {
            second.Start();
            while (!Volatile.Read(ref isWaiting))
            {
                Thread.Yield();
            }
        }

        switch (how)
        {
            case "Exit":
                exclusive.Enter();
                LetItWait();
                exclusive.Exit();
                break;
            case "Return":
                exclusive.Run(LetItWait);
                break;
            case "Interrupt":
                exclusive.Enter();
                LetItWait();
                second.Interrupt();
                break;
        }
        Interlocked.CompareExchange(ref first, 1, 0);
        second.Join();
        return first;
    }

    // -----------------------------------------------------------------
    // Slow
    // -----------------------------------------------------------------

    /// <summary>The loop waits for the other thread from time to time. This one only gets somewhat further then.</summary>
    public static void WaitsAgainAndAgain(Action wait, Action release)
    {
        var isOver = false;
        var worker = new Thread(() =>
        {
            for (var i = 0; i < 200 && !Volatile.Read(ref isOver); i++)
            {
                release();
            }
            Volatile.Write(ref isOver, true);
            release();
        });
        worker.Start();
        for (var i = 1; !Volatile.Read(ref isOver); i++)
        {
            if (i % 500 == 0)
            {
                wait();
            }
        }
        worker.Join();
    }

    /// <param name="call">Takes some time in reality, like a library that waits for the answer of a server.</param>
    /// <param name="how">What the test does until then.</param>
    public static void SomebodyWaitsForASlowCall(Action call, string how)
    {
        var isDone = false;
        var isLate = false;
        var thread = new Thread(() =>
        {
            call();
            Volatile.Write(ref isDone, true);
        });
        using var timer = new Timer(_ => isLate = true, null, how == "Timer" ? 5_000 : Timeout.Infinite, Timeout.Infinite);
        var clock = Stopwatch.StartNew();
        thread.Start();
        switch (how)
        {
            case "Join":
                Expect(thread.Join(5_000), "It took too long.");
                break;
            case "Loop":
                while (!Volatile.Read(ref isDone))
                {
                }
                break;
            case "LoopWithYield":
                while (!Volatile.Read(ref isDone))
                {
                    Thread.Yield();
                }
                break;
            case "LoopWithSleep":
                while (!Volatile.Read(ref isDone))
                {
                    Thread.Sleep(10);
                }
                break;
            case "LoopWithTimeout":
                while (!Volatile.Read(ref isDone))
                {
                    Expect(clock.ElapsedMilliseconds < 5_000, "The loop took too long.");
                }
                break;
            case "LoopUntilLater":
                while (clock.ElapsedMilliseconds < 1_000)
                {
                }
                Expect(Volatile.Read(ref isDone), "The call took too long.");
                break;
            case "SpinUntil":
                Expect(SpinWait.SpinUntil(() => Volatile.Read(ref isDone), 5_000), "The loop took too long.");
                break;
            case "Callback":
                Exclusive.With("Monitor").Run(thread.Join);
                break;
        }
        thread.Join();
        Expect(!isLate, "The timer was faster.");
    }

    /// <summary>
    /// The second thread waits for the lock right before the call. The main thread waits for both in the code of another library.
    /// </summary>
    /// <param name="call">Takes some time in reality.</param>
    public static void ASlowCallUnderALock(Action call)
    {
        var exclusive = Exclusive.With("Monitor");
        var isNext = new ManualResetEventSlim();
        Exclusive.With("Monitor").Run(() => Run(() => exclusive.Run(() =>
        {
            var slowCall = call;
            isNext.Wait();
            slowCall();
        }), () =>
        {
            var library = exclusive;
            isNext.Set();
            library.Run(() => { });
        }));
    }

    /// <param name="call">Takes some time in reality, or needs something that <paramref name="report"/> does.</param>
    /// <param name="report">Is called again and again until the call has to be over.</param>
    public static void TimePassesDuringACall(Action call, Action report)
    {
        var isDone = false;
        var thread = new Thread(() =>
        {
            call();
            Volatile.Write(ref isDone, true);
        });
        thread.Start();
        for (var i = 0; i < 100; i++)
        {
            Thread.Sleep(10);
            report();
        }
        Expect(Volatile.Read(ref isDone), "The call took too long.");
        thread.Join();
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>Each of the libraries only keeps those out that use the same one.</summary>
    public static void TwoLibrariesDoNotKnowEachOther(string kind)
    {
        var count = 0;
        void Add() => Exclusive.With(kind).Run(() => count++);
        Both(Add);
        Expect(count == 2, "An update was lost.");
    }

    /// <summary>Only happens if the other thread goes on right after it has got the lock.</summary>
    public static void TheOtherOneIsFaster(string kind)
    {
        var exclusive = Exclusive.With(kind);
        var isDone = false;
        var wasFast = false;
        Run(() =>
        {
            exclusive.Run(() => Thread.Yield());
            isDone = true;
        }, () =>
        {
            var hasStarted = false;
            exclusive.Run(() => hasStarted = true);
            wasFast = hasStarted && !isDone;
        });
        Expect(!wasFast, "The other one was faster.");
    }

    /// <summary>Only happens if the first thread goes on although it has just let the other one in.</summary>
    public static void TheFirstOneGoesOn(string kind)
    {
        var exclusive = Exclusive.With(kind);
        var turn = 0;
        var second = 0;
        Run(() =>
        {
            exclusive.Run(() => Volatile.Write(ref turn, 1));
            Interlocked.CompareExchange(ref second, 1, 0);
        }, () =>
        {
            exclusive.Run(() => Volatile.Read(ref turn));
            Interlocked.CompareExchange(ref second, 2, 0);
        });
        Expect(second == 2, "The first one was faster.");
    }

    /// <summary>Can only happen if somebody else goes on during the call, if this takes long enough.</summary>
    public static void SomebodyLooksDuringACall(Action call)
    {
        var isBusy = false;
        Run(() =>
        {
            Volatile.Write(ref isBusy, true);
            call();
            Volatile.Write(ref isBusy, false);
        }, () => Expect(!Volatile.Read(ref isBusy), "Somebody was busy."));
    }

    /// <summary>What somebody else sees at any time.</summary>
    /// <param name="onLooked">Is called as soon as somebody has looked.</param>
    public static ThreadState StateDuringACall(Action call, Action onLooked)
    {
        using var isReady = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            isReady.Set();
            call();
        });
        thread.Start();
        isReady.Wait();
        var state = thread.ThreadState;
        onLooked();
        thread.Join();
        return state;
    }

    /// <summary>
    /// The same. It is no step to release a lock, but others notice that. So they have to go on after the first one is
    /// released, and before the second one is.
    /// </summary>
    public static void SomebodyTriesTheLocksDuringACall(Action call) => SomebodyTriesTheLocksDuringACall(() => { }, call);

    /// <param name="prepare">Is called right before, but nobody can go on in there.</param>
    private static void SomebodyTriesTheLocksDuringACall(Action prepare, Action call)
    {
        var first = new object();
        var second = new object();
        Run(() =>
        {
            var (firstLock, secondLock, start, slowCall) = (first, second, prepare, call);
            Monitor.Enter(firstLock);
            Monitor.Enter(secondLock);
            Monitor.Exit(firstLock);
            start();
            slowCall();
            Monitor.Exit(secondLock);
        }, () =>
        {
            if (Monitor.TryEnter(first))
            {
                Expect(Monitor.TryEnter(second), "Somebody was busy.");
                Monitor.Exit(second);
                Monitor.Exit(first);
            }
        });
    }

    /// <summary>The first thing that a thread does after its wait is none of the business of the others.</summary>
    /// <param name="first">What it looks at then.</param>
    /// <param name="wait">Really waits.</param>
    /// <param name="signal">Ends this, but still does something afterwards.</param>
    /// <param name="goOn">What it does then.</param>
    public static void OneThreadWaitsForAnother(string first, Action wait, Action signal, Action goOn)
    {
        var value = new Lazy<int>(1);
        var countsTimers = first == "Timers";
        Run(() =>
        {
            var (ownValue, counts, waitForIt, next) = (value, countsTimers, wait, goOn);
            waitForIt();
            _ = counts ? Timer.ActiveCount > 0 : ownValue.IsValueCreated;
            next();
        }, signal.Invoke);
    }

    /// <summary>Can only happen if nobody else goes on during the call, and not right after it, either.</summary>
    public static void SomebodyLooksSoonAfterACall(Action call)
    {
        var steps = 0;
        Run(() =>
        {
            call();
            Volatile.Write(ref steps, 1);
            Volatile.Write(ref steps, 2);
            Volatile.Write(ref steps, 3);
        }, () => Expect(Volatile.Read(ref steps) != 2, "It has just done something."));
    }

    /// <summary>After the last step comes the call, and then the bug.</summary>
    public static void TheBugComesRightAfterACall(Action call) => Run(() =>
    {
        call();
        throw new InvalidOperationException("This always happens.");
    }, () => Thread.Yield(), () => Thread.Yield());

    /// <summary>
    /// Always fails. Who goes on after the call matters to the others, although this is not a step: the numbers and the
    /// time are the same for all of them.
    /// </summary>
    /// <param name="call">Takes some time in reality.</param>
    /// <param name="report">Gets what a thread has seen.</param>
    public static void EverybodyLooksAroundTheCall(Action call, Action<string> report)
    {
        Run(() =>
        {
            report($"first: {Random.Shared.Next()}, {Stopwatch.GetTimestamp()}");
            call();
            report($"first: {Random.Shared.Next()}, {Stopwatch.GetTimestamp()}");
        }, () =>
        {
            for (var i = 0; i < 3; i++)
            {
                report($"second: {Random.Shared.Next()}, {Stopwatch.GetTimestamp()}");
                Thread.Yield();
            }
        });
        Expect(false, "This always happens.");
    }

    // Only once per process, so that a replay does not find it anymore.
    private static class Preparation<T>
    {
        public static readonly bool IsLocked = Create();

        private static bool Create()
        {
            for (var i = 0; i < 5; i++)
            {
                AsksFray();
            }
            return AsksFray();
        }
    }

    /// <summary>This is no step, and does not change anything.</summary>
    public static bool AsksFray() => Monitor.IsEntered(new object());

    public static void AStaticConstructorComesFirst<T>(Action call) =>
        SomebodyTriesTheLocksDuringACall(() => Expect(!Preparation<T>.IsLocked, "Nobody has locked it."), call);

    // The same with steps.
    private static class Preparations<T>
    {
        private static int _count;

        static Preparations()
        {
            for (var i = 0; i < 3; i++)
            {
                Interlocked.Increment(ref _count);
                AsksFray();
            }
        }

        /// <summary>This is no step, in contrast to a look at a field.</summary>
        public static void Need()
        {
        }
    }

    /// <summary>
    /// Always fails. One of the threads may have to wait for the lock of a library, and for another one right afterwards. Before
    /// or between them, it needs something that has a static constructor.
    /// </summary>
    /// <typeparam name="T">If it is another one, the constructor runs again.</typeparam>
    /// <param name="comesFirst">Whether this is before both locks.</param>
    /// <param name="report">Gets the numbers of a thread. Everybody draws them from the same ones, but this is no step.</param>
    public static void AStaticConstructorRunsNextToALock<T>(bool comesFirst, Action<string> report)
    {
        void DrawNumbers()
        {
            var log = report;
            for (var i = 0; i < 3; i++)
            {
                log($"second: {Random.Shared.Next()}");
                Thread.Yield();
            }
        }

        object Create()
        {
            DrawNumbers();
            return new object();
        }

        var inner = new Singleton<object>(Create);
        var outer = new Singleton<object>(() =>
        {
            _ = inner.Value;
            return Create();
        });
        Run(() =>
        {
            // Nobody else can go on between this and the last number, unless the thread has to wait for a lock.
            var (first, second, isFirst, log) = (inner, outer, comesFirst, report);
            if (isFirst)
            {
                Preparations<T>.Need();
            }
            var number = Random.Shared.Next();
            _ = first.Value;
            if (!isFirst)
            {
                Preparations<T>.Need();
            }
            var nextNumber = Random.Shared.Next();
            _ = second.Value;
            log($"first: {number}, {nextNumber}, {Random.Shared.Next()}");
        }, () =>
        {
            _ = outer.Value;
            DrawNumbers();
        });
        Expect(false, "This always happens.");
    }

    // Is initialized under the lock, but only once per process.
    private static class Step
    {
        public static readonly int Size = Interlocked.Increment(ref _count);
        private static int _count;
    }

    public static void SomebodyDoesNotUseTheLibrary()
    {
        var exclusive = Exclusive.With("Monitor");
        var count = 0;
        void Add() => exclusive.Run(() =>
        {
            var before = count;
            count = before + Step.Size;
        });
        Run(Add, Add, () => count++);
        Expect(count == 3, "An update was lost.");
    }

    public static void DeadlockWithALibrary(string kind)
    {
        var exclusive = Exclusive.With(kind);
        var gate = new object();
        Run(() => exclusive.Run(() =>
        {
            lock (gate)
            {
            }
        }), () =>
        {
            lock (gate)
            {
                exclusive.Run(() => { });
            }
        });
    }

    private sealed class Customer
    {
        private int _changes;

        public void Change(Exclusive log)
        {
            lock (this)
            {
                _changes++;
                log.Run(() => { });
            }
        }

        public override string ToString()
        {
            lock (this)
            {
                return $"{_changes} changes";
            }
        }
    }

    /// <summary>A library for logging writes one line after the other, and calls the test for that.</summary>
    public static void DeadlockInALog()
    {
        var log = Exclusive.With("Monitor");
        var customer = new Customer();
        Run(() => log.Run(() => string.Concat("Customer with ", customer)), () => customer.Change(log));
    }

    /// <summary>After the deadlock, both threads clean up before they release the lock that they have.</summary>
    /// <param name="enter">Gets one of two locks.</param>
    /// <param name="enterOther">The same for the other one, maybe only to read.</param>
    public static void DeadlockWithACleanUp(Action<int> enter, Action<int> exit, Action<int> enterOther, Action<int> exitOther,
        Action cleanUp)
    {
        void Use(int one, int other)
        {
            // Then, not even a field can be read.
            var (release, action) = (exit, cleanUp);
            var hasBoth = false;
            enter(one);
            try
            {
                enterOther(other);
                hasBoth = true;
                exitOther(other);
            }
            finally
            {
                if (!hasBoth)
                {
                    action();
                }
                release(one);
            }
        }
        Run(() => Use(0, 1), () => Use(1, 0));
    }

    public static void DeadlockOfTwoLibraries()
    {
        var first = Exclusive.With("Monitor");
        var second = Exclusive.With("SemaphoreSlim");
        Run(() => first.Run(() => second.Run(() => { })), () => second.Run(() => first.Run(() => { })));
    }
}
