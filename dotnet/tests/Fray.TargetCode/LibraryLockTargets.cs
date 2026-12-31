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
}
