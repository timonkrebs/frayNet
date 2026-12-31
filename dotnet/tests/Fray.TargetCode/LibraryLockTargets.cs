using System.Diagnostics;
using Fray.TargetLibrary;
using static Fray.TargetCode.Check;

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

    /// <param name="lend">Gets a thread that waits for the lock, which nobody releases before the end.</param>
    public static void OneThreadNeverGetsTheLock(Exclusive exclusive, Action<Thread> lend)
    {
        exclusive.Enter();
        var thread = new Thread(() =>
        {
            exclusive.Enter();
            while (true)
            {
                Thread.Yield();
            }
        }) { IsBackground = true };
        thread.Start();
        lend(thread);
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
        var thread = new Thread(() => Throws<ThreadInterruptedException>(exclusive.Enter));
        thread.Start();
        thread.Interrupt();
        thread.Join();
        exclusive.Exit();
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
        Expect(!thread.Join(100), "It must have had to wait.");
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

    // -----------------------------------------------------------------
    // Slow
    // -----------------------------------------------------------------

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
        }
        thread.Join();
        Expect(!isLate, "The timer was faster.");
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

    public static void DeadlockOfTwoLibraries()
    {
        var first = Exclusive.With("Monitor");
        var second = Exclusive.With("SemaphoreSlim");
        Run(() => first.Run(() => second.Run(() => { })), () => second.Run(() => first.Run(() => { })));
    }
}
