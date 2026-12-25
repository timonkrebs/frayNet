using System.Collections.Concurrent;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>
/// Plain code that interrupts waiting threads. Whatever comes first ends the wait: after a signal,
/// or once the wait has taken too long, an interrupt only ends the next one.
/// </summary>
public static class InterruptTargets
{
    private static void AwaitBlocked(Thread thread)
    {
        while (!thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin))
        {
        }
    }

    private static bool IsInterrupted(Action wait)
    {
        try
        {
            wait();
            return false;
        }
        catch (ThreadInterruptedException)
        {
            return true;
        }
    }

    /// <summary>What a thread waits for, and how it gets it.</summary>
    private static (Action Wait, Action Signal) Create(string kind)
    {
        var gate = new object();
        var auto = new AutoResetEvent(false);
        var manual = new ManualResetEvent(false);
        var slim = new ManualResetEventSlim();
        var semaphore = new Semaphore(0, 1);
        var semaphoreSlim = new SemaphoreSlim(0);
        var countdown = new CountdownEvent(1);
        var barrier = new Barrier(2);
        var promise = new TaskCompletionSource<int>();
        var items = new BlockingCollection<int>();
        var rwLock = new ReaderWriterLockSlim();
        switch (kind)
        {
            case "lock":
                Monitor.Enter(gate);
                return (() => { lock (gate) { } }, () => Monitor.Exit(gate));
            case "Monitor.TryEnter":
                Monitor.Enter(gate);
                return (() =>
                {
                    Expect(Monitor.TryEnter(gate, 60_000), "It took too long.");
                    Monitor.Exit(gate);
                }, () => Monitor.Exit(gate));
            case "Monitor.Wait":
                return (() => { lock (gate) { Monitor.Wait(gate); } }, () => { lock (gate) { Monitor.Pulse(gate); } });
            case "Mutex":
                var mutex = new Mutex(true);
                return (() =>
                {
                    mutex.WaitOne();
                    mutex.ReleaseMutex();
                }, mutex.ReleaseMutex);
            case "AutoResetEvent":
                return (() => auto.WaitOne(), () => auto.Set());
            case "ManualResetEvent":
                return (() => manual.WaitOne(60_000), () => manual.Set());
            case "Semaphore":
                return (() => semaphore.WaitOne(), () => semaphore.Release());
            case "WaitAny":
                return (() => WaitHandle.WaitAny(new WaitHandle[] { auto, semaphore }), () => semaphore.Release());
            case "WaitAll":
                manual.Set();
                return (() => WaitHandle.WaitAll(new WaitHandle[] { auto, manual }), () => auto.Set());
            case "ManualResetEventSlim":
                return (slim.Wait, slim.Set);
            case "SemaphoreSlim":
                return (semaphoreSlim.Wait, () => semaphoreSlim.Release());
            case "CountdownEvent":
                return (countdown.Wait, () => countdown.Signal());
            case "Barrier":
                return (barrier.SignalAndWait, barrier.SignalAndWait);
            case "Task.Wait":
                return (promise.Task.Wait, () => promise.SetResult(1));
            case "Task.Result":
                return (() => _ = promise.Task.Result, () => promise.SetResult(1));
            case "Task.GetAwaiter().GetResult()":
                return (() => promise.Task.GetAwaiter().GetResult(), () => promise.SetResult(1));
            case "BlockingCollection":
                return (() => items.Take(), () => items.Add(1));
            case "ReaderWriterLockSlim, reader":
                rwLock.EnterWriteLock();
                return (() =>
                {
                    rwLock.EnterReadLock();
                    rwLock.ExitReadLock();
                }, rwLock.ExitWriteLock);
            case "ReaderWriterLockSlim, writer":
                rwLock.EnterReadLock();
                return (() =>
                {
                    rwLock.EnterWriteLock();
                    rwLock.ExitWriteLock();
                }, rwLock.ExitReadLock);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    /// <param name="pause">Gets the thread that waits.</param>
    public static void TheFirstEventCounts(string kind, bool interruptFirst, Action<Thread> pause)
    {
        var (wait, signal) = Create(kind);
        using var never = new ManualResetEvent(false);
        var wasInterrupted = false;
        var thread = new Thread(() =>
        {
            wasInterrupted = IsInterrupted(wait);
            if (!wasInterrupted)
            {
                Expect(IsInterrupted(() => never.WaitOne()), "Nothing else can end this wait.");
            }
        });
        thread.Start();
        AwaitBlocked(thread);
        pause(thread);
        if (interruptFirst)
        {
            thread.Interrupt();
            signal();
        }
        else
        {
            signal();
            thread.Interrupt();
        }
        thread.Join();
        Expect(wasInterrupted == interruptFirst, interruptFirst ? "The interrupt was first." : "The signal was first.");
    }

    /// <summary>The thread does not wait yet.</summary>
    public static void TheInterruptCanBeEarly(string kind)
    {
        var (wait, _) = Create(kind);
        var interrupts = new List<bool>();
        var thread = new Thread(() =>
        {
            Thread.CurrentThread.Interrupt();
            interrupts.Add(IsInterrupted(wait));
            interrupts.Add(IsInterrupted(() => Thread.Sleep(0)));
        });
        thread.Start();
        thread.Join();
        Expect(interrupts[0], "Nothing else can end this wait.");
        Expect(!interrupts[1], "There was only one interrupt.");
    }

    /// <param name="pause">Gets the thread that waits.</param>
    public static void AnInterruptEndsOnlyOneWait(Action<Thread> pause)
    {
        using var never = new ManualResetEvent(false);
        var gate = new object();
        var waits = 0;
        var thread = new Thread(() =>
        {
            Expect(IsInterrupted(() => never.WaitOne()), "Nothing else can end this wait.");
            lock (gate)
            {
                Volatile.Write(ref waits, 1);
                Monitor.Wait(gate);
            }
            Expect(IsInterrupted(() => never.WaitOne()), "The interrupt was lost.");
        });
        thread.Start();
        AwaitBlocked(thread);
        pause(thread);
        thread.Interrupt();
        while (Volatile.Read(ref waits) == 0)
        {
        }
        lock (gate)
        {
            Monitor.Pulse(gate);
        }
        thread.Interrupt();
        thread.Join();
    }

    /// <param name="pause">Gets each of the threads that wait.</param>
    public static void TheTimeoutCanComeFirst(Action<Thread> pause)
    {
        var gate = new object();
        using var never = new ManualResetEvent(false);
        using var neverSlim = new ManualResetEventSlim();
        var failures = new ConcurrentQueue<string>();
        var threads = new Func<bool>[]
        {
            () => { lock (never) { return Monitor.Wait(never, 10); } },
            () => Monitor.TryEnter(gate, 10),
            () => never.WaitOne(10),
            () => WaitHandle.WaitAny(new WaitHandle[] { never, new AutoResetEvent(false) }, 10) != WaitHandle.WaitTimeout,
            () => neverSlim.Wait(10),
            () => new SemaphoreSlim(0).Wait(10),
            () => new TaskCompletionSource().Task.Wait(10),
            () => { Thread.Sleep(10); return false; },
        }.Select((wait, i) => new Thread(() =>
        {
            var hasSignal = false;
            if (IsInterrupted(() => hasSignal = wait()))
            {
                failures.Enqueue($"The timeout of wait {i} was first.");
            }
            else if (hasSignal)
            {
                failures.Enqueue($"Nobody has sent a signal to wait {i}.");
            }
            else if (!IsInterrupted(() => never.WaitOne()))
            {
                failures.Enqueue($"Nothing else can end the wait after wait {i}.");
            }
        })).ToList();
        lock (gate)
        {
            threads.ForEach(thread => thread.Start());
            threads.ForEach(AwaitBlocked);
            threads.ForEach(pause);
            Thread.Sleep(1_000);
            threads.ForEach(thread => thread.Interrupt());
            threads.ForEach(thread => thread.Join());
        }
        Expect(failures.IsEmpty, string.Join(" ", failures));
    }

    /// <summary>Since .NET 11, only Windows notices it, and only during the wait. The documentation says something else.</summary>
    /// <param name="pause">Gets the thread that waits.</param>
    public static void AnInterruptMayEndAJoin(Action<Thread> pause)
    {
        var isNoticedBefore = Environment.Version.Major < 11;
        var isNoticedDuring = isNoticedBefore || OperatingSystem.IsWindows();
        foreach (var join in new Func<Thread, bool>[]
        {
            thread =>
            {
                thread.Join();
                return true;
            },
            thread => thread.Join(60_000),
            thread => thread.Join(TimeSpan.FromMinutes(1)),
        })
        {
            using var end = new ManualResetEventSlim();
            var running = new Thread(end.Wait);
            running.Start();
            foreach (var timeout in new[] { 0, 1 })
            {
                Thread.CurrentThread.Interrupt();
                Expect(IsInterrupted(() => Expect(!running.Join(timeout), "It has ended.")) == isNoticedBefore, $"{timeout} ms");
                Expect(IsInterrupted(() => Thread.Sleep(1)) != isNoticedBefore, "The interrupt was lost, or there were two.");
            }

            var hasEnded = false;
            var wasInterrupted = false;
            var isPending = false;
            var waiting = new Thread(() =>
            {
                wasInterrupted = IsInterrupted(() => hasEnded = join(running));
                isPending = IsInterrupted(() => Thread.Sleep(1));
            });
            waiting.Start();
            AwaitBlocked(waiting);
            pause(waiting);
            waiting.Interrupt();
            if (isNoticedDuring)
            {
                waiting.Join();
            }
            end.Set();
            waiting.Join();
            Expect(wasInterrupted == isNoticedDuring && hasEnded != isNoticedDuring, "It should be the other way round.");
            Expect(isPending != wasInterrupted, "The interrupt was lost, or there were two.");

            running.Join();
            Thread.CurrentThread.Interrupt();
            Expect(join(running), "It has ended.");
            Throws<ThreadInterruptedException>(() => Thread.Sleep(1));
        }
    }

    /// <summary>It does not have to wait, but may only get there after the interrupt.</summary>
    public static bool IsInterruptedAlthoughItGotBothSignals()
    {
        using var first = new ManualResetEvent(false);
        using var second = new ManualResetEvent(true);
        var wasInterrupted = false;
        var thread = new Thread(() =>
        {
            first.WaitOne();
            wasInterrupted = IsInterrupted(() => second.WaitOne());
        });
        thread.Start();
        AwaitBlocked(thread);
        first.Set();
        thread.Interrupt();
        thread.Join();
        return wasInterrupted;
    }

    /// <summary>It has got the signal, but cannot go on yet, because another thread still holds the lock.</summary>
    public static bool IsInterruptedWhileItWaitsForTheLock()
    {
        var gate = new object();
        var wasInterrupted = false;
        var isPending = false;
        var hasLock = false;
        var thread = new Thread(() =>
        {
            Monitor.Enter(gate);
            wasInterrupted = IsInterrupted(() => Monitor.Wait(gate));
            hasLock = Monitor.IsEntered(gate);
            isPending = IsInterrupted(() => Thread.Sleep(0));
        });
        thread.Start();
        AwaitBlocked(thread);
        lock (gate)
        {
            Monitor.Pulse(gate);
            thread.Interrupt();
        }
        thread.Join();
        Expect(hasLock, "It has lost the lock.");
        Expect(isPending != wasInterrupted, "The interrupt was lost, or there were two.");
        return wasInterrupted;
    }
}
