using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that synchronizes with a <see cref="Mutex"/>, with events and with a <see cref="Semaphore"/>.</summary>
public static class WaitHandleTargets
{
    private static readonly ManualResetEvent SharedEvent = new(false);

    /// <summary>Without Fray, other processes that run the same tests see the names, too.</summary>
    private static string UniqueName(string name) => $"fray-{name}-{Environment.ProcessId}";

    private static void Run(params ThreadStart[] bodies)
    {
        var threads = bodies.Select(body => new Thread(body)).ToArray();
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }
    }

    private static T OnAnotherThread<T>(Func<T> function)
    {
        var result = default(T)!;
        Run(() => result = function());
        return result;
    }

    private static Mutex AbandonedMutex(string? name = null)
    {
        var mutex = new Mutex(false, name);
        Run(() =>
        {
            mutex.WaitOne();
            mutex.WaitOne();
        });
        return mutex;
    }

    // -----------------------------------------------------------------
    // Mutex
    // -----------------------------------------------------------------

    /// <summary>Every way to get a mutex excludes all others.</summary>
    public static void MutexExcludesOthers()
    {
        using var mutex = new Mutex();
        var counter = 0;
        void Increment()
        {
            var tmp = counter;
            counter = tmp + 1;
            mutex.ReleaseMutex();
        }

        Run(
            () =>
            {
                mutex.WaitOne();
                Increment();
            },
            () =>
            {
                while (!mutex.WaitOne(0))
                {
                    Thread.Yield();
                }
                Increment();
            },
            () =>
            {
                while (!mutex.WaitOne(TimeSpan.FromMilliseconds(1)))
                {
                }
                Increment();
            },
            () =>
            {
                WaitHandle.WaitAny(new WaitHandle[] { mutex });
                Increment();
            });
        Expect(counter == 4, $"Lost update: counter is {counter}.");
    }

    public static void MutexBelongsToItsThread()
    {
        using var mutex = new Mutex(initiallyOwned: true);
        Expect(mutex.WaitOne() && mutex.WaitOne(0), "The owner cannot take it again.");
        Expect(!OnAnotherThread(() => mutex.WaitOne(0) || mutex.WaitOne(5)), "Two threads own the mutex.");
        Run(() => Throws<ApplicationException>(mutex.ReleaseMutex));
        mutex.ReleaseMutex();
        mutex.ReleaseMutex();
        Expect(!OnAnotherThread(() => mutex.WaitOne(0)), "It was released too early.");
        mutex.ReleaseMutex();
        Throws<ApplicationException>(mutex.ReleaseMutex);
        Expect(OnAnotherThread(() =>
        {
            var free = mutex.WaitOne(0);
            mutex.ReleaseMutex();
            return free;
        }), "It was not released.");
    }

    public static void AbandonedMutexIsReportedOnce()
    {
        var mutex = AbandonedMutex();
        // Not with a timeout of 0: up to .NET 10, this can take a moment after the end of the thread.
        var e = Throws<AbandonedMutexException>(() => mutex.WaitOne());
        Expect(e is { Mutex: null, MutexIndex: -1 }, "Wrong mutex.");
        mutex.ReleaseMutex(); // It belongs to this thread nevertheless, once.
        Throws<ApplicationException>(mutex.ReleaseMutex);
        Expect(mutex.WaitOne(), "It is not free.");

        mutex = AbandonedMutex();
        using var never = new ManualResetEvent(false);
        e = Throws<AbandonedMutexException>(() => WaitHandle.WaitAny(new WaitHandle[] { never, mutex }));
        Expect(e.Mutex == mutex && e.MutexIndex == 1, "Wrong mutex.");

        using var gate = new AutoResetEvent(true);
        mutex = AbandonedMutex();
        e = Throws<AbandonedMutexException>(() => WaitHandle.WaitAll(new WaitHandle[] { gate, mutex }));
        Expect(e is { Mutex: null, MutexIndex: -1 }, "Wrong mutex.");
        Expect(!gate.WaitOne(0), "Did not take the event.");
        mutex.ReleaseMutex();
    }

    public static void WaitingThreadGetsAbandonedMutex()
    {
        using var mutex = new Mutex();
        using var taken = new ManualResetEvent(false);
        var owner = new Thread(() =>
        {
            mutex.WaitOne();
            taken.Set();
        });
        owner.Start();
        taken.WaitOne();
        Throws<AbandonedMutexException>(() => mutex.WaitOne());
        mutex.ReleaseMutex();
        owner.Join();
    }

    public static void MutexesAreAbandonedOneAfterTheOther()
    {
        var mutexes = new[] { new Mutex(), new Mutex(), new Mutex() };
        using var taken = new ManualResetEvent(false);
        var owner = new Thread(() =>
        {
            mutexes[1].WaitOne();
            mutexes[0].WaitOne();
            mutexes[2].WaitOne();
            taken.Set();
            Thread.Sleep(1_500); // Long enough for the other thread to wait.
        });
        owner.Start();
        taken.WaitOne();
        var e = Throws<AbandonedMutexException>(() => WaitHandle.WaitAny(mutexes));
        var lastOneFirst = Environment.Version.Major >= 11 && !OperatingSystem.IsWindows();
        Expect(e.MutexIndex == (lastOneFirst ? 2 : 1), $"Got mutex {e.MutexIndex}.");
        mutexes[e.MutexIndex].ReleaseMutex();
        owner.Join();
    }

    public static void ClosedHandlesAreRejected()
    {
        var mutex = new Mutex(initiallyOwned: true);
        mutex.Dispose();
        Throws<ObjectDisposedException>(() => mutex.WaitOne());
        Throws<ObjectDisposedException>(mutex.ReleaseMutex);
        Throws<ArgumentOutOfRangeException>(() => mutex.WaitOne(-2));

        var signal = new ManualResetEvent(true);
        using var other = new ManualResetEvent(true);
        signal.Close();
        Throws<ObjectDisposedException>(() => signal.WaitOne(0));
        Throws<ObjectDisposedException>(() => signal.Set());
        Throws<ObjectDisposedException>(() => signal.Reset());
        Throws<ObjectDisposedException>(() => WaitHandle.WaitAny(new WaitHandle[] { other, signal }));

        var semaphore = new Semaphore(0, 1);
        semaphore.Dispose();
        Throws<ObjectDisposedException>(() => semaphore.Release());
    }

    public static void NamedMutexesAreShared()
    {
        var name = UniqueName("shared");
        using var first = new Mutex(true, name, out var createdFirst);
        using var second = new Mutex(true, name, out var createdSecond);
        Expect(createdFirst && !createdSecond, $"created: {createdFirst}, {createdSecond}");
        Expect(!OnAnotherThread(() => second.WaitOne(0)), "Two threads own the mutex.");
        Expect(second.WaitOne(0), "It is another mutex.");
        first.ReleaseMutex();
        second.ReleaseMutex();
        Expect(OnAnotherThread(() =>
        {
            using var third = Mutex.OpenExisting(name);
            var free = third.WaitOne(0);
            third.ReleaseMutex();
            return free;
        }), "It was owned more than twice.");

        Expect(Mutex.TryOpenExisting(@"Local\" + name, out var local), "The prefix makes it another one.");
        local!.Dispose();
        Expect(!Mutex.TryOpenExisting(name + "-other", out _), "Found an unknown name.");
        Throws<WaitHandleCannotBeOpenedException>(() => Mutex.OpenExisting(name + "-other"));
        using var global = new Mutex(false, @"Global\" + name, out var createdGlobal);
        Expect(createdGlobal, "Other sessions share the mutex.");

        first.Dispose();
        second.Dispose();
        Expect(!Mutex.TryOpenExisting(name, out _), "It outlives all of its instances.");
        using var next = new Mutex(false, name, out var createdNext);
        Expect(createdNext, "It outlives all of its instances.");

        using var nameless1 = new Mutex(false, "", out var created1);
        using var nameless2 = new Mutex(false, null, out var created2);
        Expect(created1 && created2, "A mutex without a name is always new.");
    }

    public static void NamedMutexExcludesOthers()
    {
        var counter = 0;
        void Increment()
        {
            using var mutex = new Mutex(false, UniqueName("counter"));
            mutex.WaitOne();
            var tmp = counter;
            counter = tmp + 1;
            mutex.ReleaseMutex();
        }

        Run(Increment, Increment);
        Expect(counter == 2, $"Lost update: counter is {counter}.");
    }

#if NET10_0_OR_GREATER
    public static void NamedMutexesHaveAScope()
    {
        var name = UniqueName("scope");
        var everybody = new NamedWaitHandleOptions { CurrentUserOnly = false };
        using var mine = new Mutex(name, new NamedWaitHandleOptions());
        using var own = new Mutex(true, name, new NamedWaitHandleOptions(), out var createdOwn);
        using var shared = new Mutex(false, name, everybody, out var createdShared);
        using var plain = new Mutex(false, name, out var createdPlain);
        Expect(!createdOwn && createdShared && !createdPlain, $"{createdOwn}, {createdShared}, {createdPlain}");
        Expect(Mutex.TryOpenExisting(name, everybody, out var opened), "Did not find it.");
        opened!.Dispose();
        Mutex.OpenExisting(name, new NamedWaitHandleOptions()).Dispose();
        var machine = new NamedWaitHandleOptions { CurrentSessionOnly = false };
        Expect(!Mutex.TryOpenExisting(name, machine, out _), "Found it in another session.");
        Throws<WaitHandleCannotBeOpenedException>(() => Mutex.OpenExisting(name, machine));
        using var elsewhere = new Mutex(true, @"Global\" + name, machine);
        Expect(Mutex.TryOpenExisting(name, machine, out opened), "The prefix makes it another one.");
        opened!.Dispose();
    }
#endif

    // -----------------------------------------------------------------
    // Events
    // -----------------------------------------------------------------

    public static void AutoResetEventsPassTheTurn()
    {
        using var ping = new AutoResetEvent(false);
        using var pong = new EventWaitHandle(false, EventResetMode.AutoReset);
        var turns = 0;
        var player = new Thread(() =>
        {
            for (var i = 0; i < 3; i++)
            {
                ping.WaitOne();
                turns++;
                pong.Set();
            }
        });
        player.Start();
        for (var i = 1; i <= 3; i++)
        {
            ping.Set();
            Expect(pong.WaitOne(Timeout.Infinite, false), "The turn did not come back.");
            Expect(turns == i, $"It is turn {turns}.");
        }
        player.Join();
        Expect(!ping.WaitOne(0) && !pong.WaitOne(0), "There is a turn left.");
    }

    public static void EventsKeepTheirState()
    {
        using var automatic = new AutoResetEvent(true);
        Expect(automatic.WaitOne(0) && !automatic.WaitOne(0), "One thread too many or too few got through.");
        Expect(automatic.Set() && automatic.Set(), "Set has failed.");
        Expect(automatic.WaitOne() && !automatic.WaitOne(5), "Two signals did not become one.");
        automatic.Set();
        Expect(automatic.Reset() && !automatic.WaitOne(TimeSpan.Zero), "It is still signaled.");

        using var manual = new EventWaitHandle(true, EventResetMode.ManualReset);
        Expect(manual.WaitOne() && manual.WaitOne(0) && manual.WaitOne(TimeSpan.FromMilliseconds(1), true),
            "It is not signaled any longer.");
        manual.Reset();
        Expect(!manual.WaitOne(0), "It is still signaled.");
        Throws<ArgumentException>(() => new EventWaitHandle(false, (EventResetMode)7));
    }

    public static void ManualResetEventLetsEverybodyPass()
    {
        using var start = new ManualResetEvent(false);
        using var arrived = new Semaphore(0, 2);
        var ready = false;
        void Wait()
        {
            start.WaitOne();
            Expect(ready, "Passed too early.");
            arrived.Release();
        }

        Run(Wait, Wait, () =>
        {
            ready = true;
            start.Set();
            Expect(arrived.WaitOne() && arrived.WaitOne(), "Somebody is missing.");
        });
    }

    public static void WaitsAndSignalsAsDelegates()
    {
        using var mutex = new Mutex();
        using var signal = new AutoResetEvent(false);
        Func<bool> wait = signal.WaitOne;
        Func<int, bool> tryWait = signal.WaitOne;
        Run(() => signal.Set(), () => Expect(wait(), "It is not signaled."));
        Expect(!tryWait(0), "It is still signaled.");
        Func<bool> set = signal.Set;
        Expect(set() && tryWait(5), "It is not signaled.");
        Task.Run(mutex.WaitOne).Wait();
        Expect(!mutex.WaitOne(0), "Two threads own the mutex.");
    }

    /// <summary>Only the model knows for sure that the thread is waiting by then.</summary>
    public static void WaitingThreadsDoNotMissAPulse()
    {
        using var ready = new Semaphore(0, 2);
        using var pulse = new ManualResetEvent(false);
        Run(
            () => WaitHandle.SignalAndWait(ready, pulse),
            () => WaitHandle.SignalAndWait(ready, pulse),
            () =>
            {
                ready.WaitOne();
                pulse.Set();
                pulse.Reset();
                ready.WaitOne();
                pulse.Set();
                pulse.Reset();
            });
    }

    /// <summary>In the order in which they have started to wait, which only the model knows for sure.</summary>
    public static void WaitingThreadsTakeTurns()
    {
        using var ready = new Semaphore(0, 1);
        using var turn = new AutoResetEvent(false);
        using var done = new Semaphore(0, 1);
        var order = "";
        for (var i = 1; i <= 3; i++)
        {
            var name = i.ToString();
            new Thread(() =>
            {
                WaitHandle.SignalAndWait(ready, turn);
                order += name;
                done.Release();
            }).Start();
            ready.WaitOne();
        }
        for (var i = 1; i <= 3; i++)
        {
            turn.Set();
            done.WaitOne();
        }
        Expect(order == "123", $"The order is {order}.");
    }

    public static void SharedEventStartsAnew()
    {
        Expect(!SharedEvent.WaitOne(0), "It is still signaled.");
        SharedEvent.Set();
        Expect(SharedEvent.WaitOne(0), "It is not signaled.");
    }

    public static void SetSharedEvent(bool isSet)
    {
        if (isSet)
        {
            SharedEvent.Set();
        }
        else
        {
            SharedEvent.Reset();
        }
    }

    // -----------------------------------------------------------------
    // Semaphore
    // -----------------------------------------------------------------

    public static void SemaphoreCounts()
    {
        using var semaphore = new Semaphore(1, 3);
        Expect(semaphore.Release() == 1 && semaphore.Release(1) == 2, "Wrong count.");
        Throws<SemaphoreFullException>(() => semaphore.Release());
        Throws<SemaphoreFullException>(() => semaphore.Release(int.MaxValue));
        Throws<ArgumentOutOfRangeException>(() => semaphore.Release(0));
        Expect(semaphore.WaitOne() && semaphore.WaitOne(0) && semaphore.WaitOne(5), "It is empty too early.");
        Expect(!semaphore.WaitOne(0), "It is not empty.");
        Expect(!OnAnotherThread(() => semaphore.WaitOne(5)), "It is not empty.");
        Throws<SemaphoreFullException>(() => semaphore.Release(4));
        Expect(semaphore.Release(3) == 0, "The failed release has changed the count.");
        Throws<ArgumentException>(() => new Semaphore(3, 2));
    }

    public static void SemaphoreLimitsTheThreads()
    {
        using var semaphore = new Semaphore(2, 2);
        var gate = new object();
        var inside = 0;
        void Enter()
        {
            semaphore.WaitOne();
            lock (gate)
            {
                inside++;
                Expect(inside <= 2, "Three threads are inside.");
            }
            lock (gate)
            {
                inside--;
            }
            semaphore.Release();
        }

        Run(Enter, Enter, Enter);
    }

    // -----------------------------------------------------------------
    // Several handles
    // -----------------------------------------------------------------

    public static void WaitAnyTakesTheFirstOne()
    {
        using var one = new AutoResetEvent(false);
        using var two = new AutoResetEvent(false);
        using var mutex = new Mutex();
        var handles = new WaitHandle[] { one, two, two };
        Expect(WaitHandle.WaitAny(handles, 0) == WaitHandle.WaitTimeout, "Nothing was signaled.");
        Expect(WaitHandle.WaitAny(handles, TimeSpan.FromMilliseconds(5)) == WaitHandle.WaitTimeout,
            "Nothing was signaled.");
        two.Set();
        Expect(WaitHandle.WaitAny(handles) == 1, "Wrong index.");
        one.Set();
        two.Set();
        Expect(WaitHandle.WaitAny(new WaitHandle[] { mutex, one, two }, 5, false) == 0, "Wrong index.");
        mutex.ReleaseMutex();
        Expect(one.WaitOne(0) && two.WaitOne(0), "Took more than one.");

        var index = -1;
        Run(() => index = WaitHandle.WaitAny(handles), () => two.Set());
        Expect(index == 1, $"Woken by {index}.");
    }

    public static void WaitAllTakesEverythingOrNothing()
    {
        using var one = new AutoResetEvent(true);
        using var semaphore = new Semaphore(0, 2);
        using var mutex = new Mutex();
        var handles = new WaitHandle[] { one, semaphore, mutex };
        Expect(!WaitHandle.WaitAll(handles, 0) && !WaitHandle.WaitAll(handles, TimeSpan.FromMilliseconds(5)),
            "One of them was not available.");
        Expect(one.WaitOne(0), "Took one of them.");
        Throws<ApplicationException>(mutex.ReleaseMutex);

        Run(
            () =>
            {
                WaitHandle.WaitAll(handles);
                mutex.ReleaseMutex();
            },
            () => one.Set(),
            () => semaphore.Release());
        Expect(!one.WaitOne(0) && !semaphore.WaitOne(0), "Did not take everything.");
    }

    /// <summary>Unlike taking them one after the other.</summary>
    public static void WaitAllAvoidsLockInversion()
    {
        using var a = new Mutex();
        using var b = new Mutex();
        var counter = 0;
        void Increment(params WaitHandle[] both)
        {
            WaitHandle.WaitAll(both);
            counter++;
            a.ReleaseMutex();
            b.ReleaseMutex();
        }

        Run(() => Increment(a, b), () => Increment(b, a));
        Expect(counter == 2, $"Lost update: counter is {counter}.");
    }

    public static void SignalAndWaitSignalsEveryHandle()
    {
        using var signaled = new ManualResetEvent(true);
        using var never = new ManualResetEvent(false);
        using var signal = new AutoResetEvent(false);
        Expect(WaitHandle.SignalAndWait(signal, signaled) && signal.WaitOne(0), "Did not signal the event.");
        Expect(!WaitHandle.SignalAndWait(signal, never, 5, false) && signal.WaitOne(0), "Did not signal the event.");
        Expect(WaitHandle.SignalAndWait(signal, signal) && !signal.WaitOne(0), "Did not take the own signal.");

        using var mutex = new Mutex(initiallyOwned: true);
        Expect(WaitHandle.SignalAndWait(mutex, signaled, TimeSpan.Zero, true), "Did not wait.");
        Expect(OnAnotherThread(() => mutex.WaitOne(0)), "Did not release the mutex.");
        signal.Set();
        Throws<ApplicationException>(() => WaitHandle.SignalAndWait(mutex, signal));
        using var semaphore = new Semaphore(0, 1);
        WaitHandle.SignalAndWait(semaphore, signaled);
        Throws<InvalidOperationException>(() => WaitHandle.SignalAndWait(semaphore, signal));
        Expect(semaphore.WaitOne(0) && !semaphore.WaitOne(0), "Wrong count.");
        Expect(signal.WaitOne(0), "Waited although it could not signal.");
        Throws<AbandonedMutexException>(() => WaitHandle.SignalAndWait(signal, AbandonedMutex()));
    }

    public static void InvalidArgumentsAreRejected()
    {
        using var set = new ManualResetEvent(true);
        using var other = new ManualResetEvent(true);
        Throws<ArgumentOutOfRangeException>(() => set.WaitOne(-2));
        Throws<ArgumentOutOfRangeException>(() => set.WaitOne(TimeSpan.FromDays(30)));
        Throws<ArgumentOutOfRangeException>(() => WaitHandle.WaitAny(new WaitHandle[] { set }, -2));
        Throws<ArgumentNullException>(() => WaitHandle.WaitAny(null!));
        Throws<ArgumentNullException>(() => WaitHandle.WaitAll(null!));
        Throws<ArgumentNullException>(() => WaitHandle.WaitAll(new WaitHandle[] { set, null! }));
        Throws<ArgumentException>(() => WaitHandle.WaitAll(Array.Empty<WaitHandle>()));
        Throws<DuplicateWaitObjectException>(() => WaitHandle.WaitAll(new WaitHandle[] { set, other, set }));
        Throws<NotSupportedException>(() =>
            WaitHandle.WaitAny(Enumerable.Repeat<WaitHandle>(set, 65).ToArray()));
        Throws<ArgumentNullException>(() => WaitHandle.SignalAndWait(set, null!));
        Throws<ArgumentNullException>(() => WaitHandle.SignalAndWait(null!, set));
        Throws<ArgumentOutOfRangeException>(() => WaitHandle.SignalAndWait(set, set, -2, false));
        Throws<NullReferenceException>(() => ((WaitHandle)null!).WaitOne());
    }

    public static void AnInterruptEndsTheWait()
    {
        using var never = new ManualResetEvent(false);
        using var set = new AutoResetEvent(true);
        using var signal = new ManualResetEvent(false);
        var thread = new Thread(() =>
        {
            Throws<ThreadInterruptedException>(() => never.WaitOne());

            // It does not matter whether there is a reason to wait.
            Thread.CurrentThread.Interrupt();
            Throws<ThreadInterruptedException>(() => set.WaitOne(0));
            Thread.CurrentThread.Interrupt();
            Throws<ThreadInterruptedException>(() => WaitHandle.SignalAndWait(signal, never));
        });
        thread.Start();
        thread.Interrupt();
        thread.Join();
        // Not in the thread itself: after an interrupt, it can overlook a signal up to .NET 10.
        Expect(set.WaitOne(0), "Took the event nevertheless.");
        Expect(!signal.WaitOne(0), "Signaled the event nevertheless.");
    }

    /// <summary>Whoever takes the signal is interrupted later.</summary>
    public static void AnInterruptDoesNotLoseTheSignal()
    {
        using var signal = new AutoResetEvent(false);
        var hasSignal = false;
        var thread = new Thread(() => Throws<ThreadInterruptedException>(() =>
        {
            hasSignal = signal.WaitOne();
            Thread.Sleep(Timeout.Infinite);
        }));
        thread.Start();
        signal.Set();
        thread.Interrupt();
        thread.Join();
        Expect(hasSignal != signal.WaitOne(0), hasSignal ? "It is still signaled." : "The signal is lost.");
    }

    // -----------------------------------------------------------------
    // Mistakes
    // -----------------------------------------------------------------

    public static void MutexInversion()
    {
        using var a = new Mutex();
        using var b = new Mutex();
        void Lock(Mutex first, Mutex second)
        {
            first.WaitOne();
            second.WaitOne();
            second.ReleaseMutex();
            first.ReleaseMutex();
        }

        Run(() => Lock(a, b), () => Lock(b, a));
    }

    public static void ForgottenRelease()
    {
        using var mutex = new Mutex();
        Run(() => mutex.WaitOne(), () => mutex.WaitOne());
    }

    /// <summary>The threads of the pool live on, so nobody ever gets the mutex.</summary>
    public static void ForgottenReleaseInATask()
    {
        using var mutex = new Mutex();
        Task.Run(() => { mutex.WaitOne(); }).Wait();
        mutex.WaitOne();
    }

    public static void MutexAcrossAnAwait()
    {
        using var mutex = new Mutex();
        async Task UpdateAsync()
        {
            mutex.WaitOne();
            await Task.Yield();
            mutex.ReleaseMutex();
        }

        UpdateAsync().GetAwaiter().GetResult();
    }

    public static void AssumesThatAPollSucceeds()
    {
        using var mutex = new Mutex();
        void Update()
        {
            Expect(mutex.WaitOne(0), "Somebody else has it.");
            mutex.ReleaseMutex();
        }

        Run(Update, Update);
    }

    /// <summary>The owner does nothing after it took the mutex, but it takes a while to end.</summary>
    public static void AssumesThatTheOwnerHasEnded()
    {
        using var mutex = new Mutex();
        var owner = new Thread(() => mutex.WaitOne());
        owner.Start();
        try
        {
            Expect(mutex.WaitOne(0), "The owner still has it.");
        }
        catch (AbandonedMutexException)
        {
        }
    }

    public static void SemaphoreOfTwoAsMutex()
    {
        using var semaphore = new Semaphore(2, 2);
        var counter = 0;
        void Increment()
        {
            semaphore.WaitOne();
            var tmp = counter;
            counter = tmp + 1;
            semaphore.Release();
        }

        Run(Increment, Increment);
        Expect(counter == 2, $"Lost update: counter is {counter}.");
    }

    /// <summary>Two signals become one if nobody waits in between.</summary>
    public static void CountsOnEverySignal()
    {
        using var signal = new AutoResetEvent(false);
        Run(() => signal.Set(), () => signal.Set(), () =>
        {
            signal.WaitOne();
            signal.WaitOne();
        });
    }

    private sealed class Mailbox
    {
        public readonly Queue<int> Items = new();

        public void Add(EventWaitHandle signal)
        {
            lock (Items)
            {
                Items.Enqueue(1);
            }
            signal.Set();
        }

        public void ResetIfEmpty(EventWaitHandle signal)
        {
            bool isEmpty;
            lock (Items)
            {
                isEmpty = Items.Count == 0;
            }
            if (isEmpty)
            {
                signal.Reset();
                signal.WaitOne();
            }
        }

        public void Take(EventWaitHandle signal, int count)
        {
            for (var i = 0; i < count; i++)
            {
                signal.WaitOne();
                lock (Items)
                {
                    Expect(Items.Count > 0, "There was a signal, but no item.");
                    Items.Dequeue();
                    if (Items.Count == 0)
                    {
                        signal.Reset();
                    }
                }
            }
        }
    }

    /// <summary>An item arrives between looking for it and resetting the event.</summary>
    public static void ResetLosesASignal()
    {
        using var signal = new ManualResetEvent(false);
        ResetLosesASignal(new Mailbox(), signal);
    }

    private static void ResetLosesASignal(Mailbox mailbox, ManualResetEvent signal) => Run(
        Bind(mailbox.Add, signal),
        Bind(mailbox.ResetIfEmpty, signal));

    /// <summary>The item is already gone when its signal arrives.</summary>
    public static void SignalComesLate()
    {
        using var signal = new ManualResetEvent(false);
        var mailbox = new Mailbox();
        var add = Bind(mailbox.Add, signal);
        Run(add, add, add, Bind(s => mailbox.Take(s, 3), signal));
    }

    /// <summary>Passes the event on as an argument, so that no field access gives other threads a turn.</summary>
    private static ThreadStart Bind(Action<EventWaitHandle> action, EventWaitHandle signal) => () => action(signal);

    public static void WaitsForASlimSemaphoreToo()
    {
        using var semaphore = new SemaphoreSlim(1);
        using var signal = new ManualResetEvent(false);
        WaitHandle.WaitAny(new[] { signal, semaphore.AvailableWaitHandle });
    }

    // -----------------------------------------------------------------
    // Not modeled
    // -----------------------------------------------------------------

    /// <summary>Compiled into a call that the rewriter cannot redirect.</summary>
    public static void WaitThroughAReference()
    {
        using var signal = new ManualResetEvent(true);
        static bool WaitFor<T>(ref T waitHandle) where T : WaitHandle => waitHandle.WaitOne();
        var reference = signal;
        Expect(WaitFor(ref reference), "It is not signaled.");
    }

    /// <summary>Common for waiting for a process, for example.</summary>
    public static void HandleOfSomethingElse()
    {
        using var other = new ManualResetEvent(true);
        using var signal = new ManualResetEvent(false);
        Expect(!signal.WaitOne(0), "It is signaled from the beginning.");
        signal.SafeWaitHandle = other.SafeWaitHandle;
        Expect(signal.WaitOne(0), "Still waits for the first handle.");
    }

    private sealed class CountingEvent : EventWaitHandle
    {
        public int Waits { get; private set; }

        public CountingEvent() : base(true, EventResetMode.ManualReset)
        {
        }

        public override bool WaitOne(int millisecondsTimeout)
        {
            Waits++;
            return base.WaitOne(millisecondsTimeout);
        }
    }

    public static void OverriddenWait()
    {
        using var signal = new CountingEvent();
        Expect(signal.WaitOne(0) && ((WaitHandle)signal).WaitOne(5), "It is not signaled.");
        Expect(signal.Waits == 2, $"The override was called {signal.Waits} times.");
    }
}
