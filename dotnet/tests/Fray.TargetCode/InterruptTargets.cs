using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>
/// Plain code that interrupts waiting threads. Whatever comes first ends the wait: after a signal,
/// or once the wait has taken too long, an interrupt usually only ends the next one. But a thread
/// that has only just decided to wait can still notice the interrupt first. Nobody can tell for sure
/// when that is over, so most methods get the time in milliseconds after which they assume it.
/// </summary>
public static class InterruptTargets
{
    /// <summary>
    /// Hands an exception to whoever waits for the end of the thread. Outside of Fray, it would end
    /// the whole process otherwise.
    /// </summary>
    private sealed class Worker
    {
        private Exception? _failure;

        public Worker(Action body)
        {
            Thread = new Thread(() =>
            {
                try
                {
                    body();
                }
                catch (Exception e)
                {
                    _failure = e;
                }
            });
            Thread.Start();
        }

        public Thread Thread { get; }

        /// <summary>Also returns if the thread has ended, for example because of an exception.</summary>
        public void AwaitBlocked(int patience = 0)
        {
            while ((Thread.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0)
            {
            }
            if (patience > 0)
            {
                Thread.Sleep(patience);
            }
        }

        public void Join()
        {
            Thread.Join();
            if (_failure != null)
            {
                ExceptionDispatchInfo.Throw(_failure);
            }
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

    /// <summary>
    /// Sends a signal and an interrupt to a thread, right after each other. Whether the interrupt ends the
    /// wait, or only the next one.
    /// </summary>
    /// <param name="patience">Without any, the thread may only just have decided to wait.</param>
    public static bool IsInterrupted(string kind, bool interruptFirst, int patience)
    {
        var (wait, signal) = Create(kind);
        using var never = new ManualResetEvent(false);
        var isThere = false;
        var wasInterrupted = false;
        var worker = new Worker(() =>
        {
            Volatile.Write(ref isThere, true);
            wasInterrupted = IsInterrupted(wait);
            if (!wasInterrupted)
            {
                Expect(IsInterrupted(() => never.WaitOne()), "Nothing else can end this wait.");
            }
        });
        while (!Volatile.Read(ref isThere))
        {
        }
        // A pulse is lost if nobody waits for it.
        if (patience > 0 || kind == "Monitor.Wait")
        {
            worker.AwaitBlocked(patience);
        }
        if (interruptFirst)
        {
            worker.Thread.Interrupt();
            signal();
        }
        else
        {
            signal();
            worker.Thread.Interrupt();
        }
        worker.Join();
        return wasInterrupted;
    }

    /// <summary>The thread does not wait yet.</summary>
    public static void TheInterruptCanBeEarly(string kind)
    {
        var (wait, _) = Create(kind);
        new Worker(() =>
        {
            Thread.CurrentThread.Interrupt();
            Expect(IsInterrupted(wait), "Nothing else can end this wait.");
            Expect(!IsInterrupted(() => Thread.Sleep(0)), "There was only one interrupt.");
        }).Join();
    }

    public static void AnInterruptEndsOnlyOneWait(int patience)
    {
        foreach (var kind in new[] { "lock", "AutoResetEvent" })
        {
            var (wait, signal) = Create(kind);
            using var never = new ManualResetEvent(false);
            var waits = 0;
            var worker = new Worker(() =>
            {
                Expect(IsInterrupted(() => never.WaitOne()), "Nothing else can end this wait.");
                Volatile.Write(ref waits, 1);
                Expect(!IsInterrupted(wait), "The signal was first.");
                Expect(IsInterrupted(() => never.WaitOne()), "The interrupt was lost.");
            });
            worker.AwaitBlocked(patience);
            worker.Thread.Interrupt();
            while (Volatile.Read(ref waits) == 0)
            {
            }
            worker.AwaitBlocked(patience);
            signal();
            worker.Thread.Interrupt();
            worker.Join();
        }
    }

    private static readonly string[] TimedWaits =
    {
        "Monitor.TryEnter", "Monitor.Wait", "WaitOne", "WaitAny", "WaitAll", "ManualResetEventSlim", "SemaphoreSlim",
        "Task.Wait", "ReaderWriterLockSlim, reader", "ReaderWriterLockSlim, writer", "Thread.Sleep",
    };

    /// <summary>Waits for something that nobody else ever does.</summary>
    private static void WaitInVain(string kind, int milliseconds, object gate, ReaderWriterLockSlim rwLock)
    {
        using var never = new ManualResetEvent(false);
        using var auto = new AutoResetEvent(false);
        using var slim = new ManualResetEventSlim();
        using var semaphore = new SemaphoreSlim(0);
        switch (kind)
        {
            case "Monitor.TryEnter":
                Expect(!Monitor.TryEnter(gate, milliseconds), kind);
                break;
            case "Monitor.Wait":
                lock (never)
                {
                    Expect(!Monitor.Wait(never, milliseconds), kind);
                }
                break;
            case "WaitOne":
                Expect(!never.WaitOne(milliseconds), kind);
                break;
            case "WaitAny":
                Expect(WaitHandle.WaitAny(new WaitHandle[] { never, auto }, milliseconds) == WaitHandle.WaitTimeout, kind);
                break;
            case "WaitAll":
                Expect(!WaitHandle.WaitAll(new WaitHandle[] { never, auto }, milliseconds), kind);
                break;
            case "ManualResetEventSlim":
                Expect(!slim.Wait(milliseconds), kind);
                break;
            case "SemaphoreSlim":
                Expect(!semaphore.Wait(milliseconds), kind);
                break;
            case "Task.Wait":
                Expect(!new TaskCompletionSource().Task.Wait(milliseconds), kind);
                break;
            case "ReaderWriterLockSlim, reader":
                Expect(!rwLock.TryEnterReadLock(milliseconds), kind);
                break;
            case "ReaderWriterLockSlim, writer":
                Expect(!rwLock.TryEnterWriteLock(milliseconds), kind);
                break;
            case "Thread.Sleep":
                Thread.Sleep(milliseconds);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    /// <summary>
    /// Lets threads wait for the given time, and interrupts all of them later. Returns which of these waits
    /// the interrupt has ended.
    /// </summary>
    private static string InterruptAfter(int milliseconds, int patience, int timeout, params string[] kinds)
    {
        using var never = new ManualResetEvent(false);
        var gate = new object();
        var rwLock = new ReaderWriterLockSlim();
        var interrupted = new ConcurrentQueue<string>();
        lock (gate)
        {
            rwLock.EnterWriteLock();
            var workers = kinds.Select(kind => new Worker(() =>
            {
                if (IsInterrupted(() => WaitInVain(kind, timeout, gate, rwLock)))
                {
                    interrupted.Enqueue(kind);
                }
                else
                {
                    Expect(IsInterrupted(() => never.WaitOne()), "Nothing else can end this wait.");
                }
            })).ToList();
            workers.ForEach(worker => worker.AwaitBlocked(patience));
            Thread.Sleep(milliseconds);
            workers.ForEach(worker => worker.Thread.Interrupt());
            workers.ForEach(worker => worker.Join());
            rwLock.ExitWriteLock();
        }
        return string.Join(" and ", interrupted);
    }

    public static void TheTimeoutCanComeFirst(int patience)
    {
        var interrupted = InterruptAfter(1_000, patience, timeout: 10, TimedWaits);
        Expect(interrupted == "", $"The timeout was first: {interrupted}");
    }

    /// <summary>Whether the interrupt ends a wait of a second. No thread is punctual.</summary>
    public static bool IsInterruptedAfter(int milliseconds, string kind) =>
        InterruptAfter(milliseconds, patience: 0, timeout: 1_000, kind) == kind;

    /// <summary>Since .NET 11, only Windows notices it, and only during the wait. The documentation says something else.</summary>
    public static void AnInterruptMayEndAJoin(int patience)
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
            var waiting = new Worker(() =>
            {
                wasInterrupted = IsInterrupted(() => hasEnded = join(running));
                Expect(IsInterrupted(() => Thread.Sleep(1)) != wasInterrupted, "The interrupt was lost, or there were two.");
            });
            waiting.AwaitBlocked(patience);
            waiting.Thread.Interrupt();
            if (isNoticedDuring)
            {
                // On Windows, .NET 11.0.1 can lose it.
                waiting.Thread.Join(10_000);
            }
            end.Set();
            waiting.Join();
            Expect(wasInterrupted == isNoticedDuring && hasEnded != isNoticedDuring, "It should be the other way round.");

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
        var worker = new Worker(() =>
        {
            first.WaitOne();
            wasInterrupted = IsInterrupted(() => second.WaitOne());
        });
        worker.AwaitBlocked();
        first.Set();
        worker.Thread.Interrupt();
        worker.Join();
        return wasInterrupted;
    }

    /// <summary>On Windows, the thread has to look itself whether it can have all of them.</summary>
    public static bool IsInterruptedAfterTheLastOfAllSignals()
    {
        using var first = new ManualResetEvent(true);
        using var last = new AutoResetEvent(false);
        var wasInterrupted = false;
        var worker = new Worker(() =>
            wasInterrupted = IsInterrupted(() => WaitHandle.WaitAll(new WaitHandle[] { first, last })));
        worker.AwaitBlocked(1_000);
        last.Set();
        worker.Thread.Interrupt();
        worker.Join();
        Expect(last.WaitOne(0) == wasInterrupted, "The signal was lost, or it is still there.");
        return wasInterrupted;
    }

    /// <summary>
    /// It has got the signal, but cannot go on yet, because another thread still holds the lock.
    /// Returns null if it could go on before the interrupt.
    /// </summary>
    /// <param name="isFreeInBetween">Whether the other thread releases the lock and takes it again.</param>
    public static bool? IsInterruptedWhileItWaitsForTheLock(bool isFreeInBetween)
    {
        var gate = new object();
        using var never = new ManualResetEvent(false);
        var wasInterrupted = false;
        var wasFast = false;
        var hasGoneOn = false;
        var worker = new Worker(() =>
        {
            lock (gate)
            {
                wasInterrupted = IsInterrupted(() => Monitor.Wait(gate));
                hasGoneOn = true;
            }
            Expect(IsInterrupted(() => never.WaitOne(1)) != wasInterrupted || wasFast, "The interrupt was lost, or there were two.");
        });
        worker.AwaitBlocked(1_000);
        lock (gate)
        {
            Monitor.Pulse(gate);
            if (isFreeInBetween)
            {
                Monitor.Exit(gate);
                Monitor.Enter(gate);
            }
            wasFast = hasGoneOn;
            worker.Thread.Interrupt();
        }
        worker.Join();
        return wasFast ? null : wasInterrupted;
    }
}
