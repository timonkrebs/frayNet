namespace Fray.TargetCode;

/// <summary>
/// Who goes on first decides how these end. A scheduler easily misses one of the two ends if it always prefers certain
/// threads, such as new ones, or the ones that something has just woken.
/// </summary>
public static class SchedulerTargets
{
    private const int Second = 1_000;

    /// <summary>A thread that has been woken needs the lock again, and somebody else may be faster.</summary>
    public static string WaitsForAnItem()
    {
        var items = new Queue<int>();
        lock (items)
        {
            new Thread(() =>
            {
                lock (items)
                {
                    items.Enqueue(1);
                    Monitor.Pulse(items);
                }
            }).Start();
            new Thread(() =>
            {
                lock (items)
                {
                    items.TryDequeue(out _);
                }
            }).Start();
            Monitor.Wait(items);
            return items.Count == 1 ? "in time" : "too late";
        }
    }

    /// <summary>The others can go on at the same moment as the one that no longer wants to wait for them.</summary>
    private static string WaitsForASecond(Func<object, bool> wait, Action<object, Thread> endWait)
    {
        var myLock = new object();
        var isInTime = false;
        var waiter = new Thread(() => isInTime = wait(myLock));
        waiter.Start();
        endWait(myLock, waiter);
        waiter.Join();
        return isInTime ? "in time" : "too late";
    }

    public static string WaitsForALock()
    {
        var isLocked = new ManualResetEventSlim();
        return WaitsForASecond(myLock =>
        {
            isLocked.Wait();
            var isMine = Monitor.TryEnter(myLock, Second);
            if (isMine)
            {
                Monitor.Exit(myLock);
            }
            return isMine;
        }, (myLock, _) =>
        {
            lock (myLock)
            {
                isLocked.Set();
                Thread.Sleep(Second);
            }
        });
    }

    public static string WaitsForAPulse() => WaitsForASecond(myLock =>
    {
        lock (myLock)
        {
            return Monitor.Wait(myLock, Second);
        }
    }, (myLock, _) =>
    {
        Thread.Sleep(Second);
        lock (myLock)
        {
            Monitor.Pulse(myLock);
        }
    });

    public static string WaitsForAnInterrupt() => WaitsForASecond(myLock =>
    {
        try
        {
            lock (myLock)
            {
                return Monitor.Wait(myLock, Second);
            }
        }
        catch (ThreadInterruptedException)
        {
            return true;
        }
    }, (_, waiter) =>
    {
        Thread.Sleep(Second);
        waiter.Interrupt();
    });

    /// <summary>A new thread can be the first one to do something, but does not have to.</summary>
    public static string UsesASemaphore()
    {
        var semaphore = new SemaphoreSlim(1);
        var other = new Thread(semaphore.Dispose);
        other.Start();
        try
        {
            semaphore.Wait();
            return "in time";
        }
        catch (ObjectDisposedException)
        {
            return "too late";
        }
        finally
        {
            other.Join();
        }
    }
}
