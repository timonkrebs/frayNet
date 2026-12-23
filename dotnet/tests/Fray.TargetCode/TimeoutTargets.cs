namespace Fray.TargetCode;

/// <summary>Plain code that relies on the exact meaning of its timeouts.</summary>
public static class TimeoutTargets
{
    public static void InfiniteSleep()
    {
        Thread.Sleep(Timeout.Infinite);
        throw new InvalidOperationException("Returned from an infinite sleep.");
    }

    public static void InfiniteDelay()
    {
        Task.Delay(Timeout.InfiniteTimeSpan).Wait();
        throw new InvalidOperationException("An infinite delay elapsed.");
    }

    public static void AwaitedInfiniteDelay()
    {
        static async Task WaitForever()
        {
            await Task.Delay(Timeout.Infinite);
            throw new InvalidOperationException("An infinite delay elapsed.");
        }

        WaitForever().Wait();
    }

    public static void WaitingForADelayRespectsBothTimes()
    {
        var never = Task.Delay(Timeout.Infinite);
        Expect(!never.Wait(10), "An infinite delay elapsed within a timed wait.");
        Expect(!never.IsCompleted, "An infinite delay is completed.");
        Expect(!Task.Delay(60_000).Wait(10), "A long delay elapsed within a short wait.");

        Expect(Task.Delay(10).Wait(60_000), "A short delay did not elapse within a long wait.");
        Expect(Task.Delay(0).IsCompleted, "A delay of zero is not completed.");
        // More milliseconds than fit into an int.
        Task.Delay(TimeSpan.FromDays(30)).Wait();
    }

    public static void ThreadsAndLocksUnderstandTimeSpans()
    {
        var gate = new object();
        var (soon, late) = (TimeSpan.FromMilliseconds(10), TimeSpan.FromMinutes(1));
        bool TryEnter(TimeSpan timeout)
        {
            var taken = false;
            Monitor.TryEnter(gate, timeout, ref taken);
            return taken;
        }

        var givesUp = new Thread(() => Expect(!TryEnter(soon), "Two threads have the lock."));
        var waits = new Thread(() =>
        {
            Expect(TryEnter(late), "Gave up on the lock.");
            Monitor.Exit(gate);
        });
        lock (gate)
        {
            givesUp.Start();
            waits.Start();
            Expect(givesUp.Join(late), "The thread still waits for the lock.");
            Expect(!waits.Join(soon), "The thread does not wait for the lock.");
        }
        Expect(waits.Join(Timeout.InfiniteTimeSpan) && TryEnter(Timeout.InfiniteTimeSpan), "Gave up on the thread.");
    }

    public static void InfiniteTryEnterWaitsForTheLock()
    {
        var gate = new object();
        var holder = new Thread(() =>
        {
            lock (gate)
            {
                Thread.Yield();
            }
        });
        holder.Start();

        Expect(Monitor.TryEnter(gate, Timeout.Infinite), "Gave up on the lock.");
        Monitor.Exit(gate);
        holder.Join();
    }

    public static void TooLongTimeoutsAreRejected()
    {
        var gate = new object();
        // More milliseconds than fit into an int.
        var timeout = TimeSpan.FromDays(100);
        var taken = false;
        lock (gate)
        {
            foreach (var wait in new Action[]
            {
                () => Thread.Sleep(timeout),
                () => Thread.CurrentThread.Join(timeout),
                () => Monitor.TryEnter(gate, timeout),
                () => Monitor.TryEnter(gate, timeout, ref taken),
                () => Monitor.Wait(gate, timeout),
#if NET9_0_OR_GREATER
                () => new Lock().TryEnter(timeout),
#endif
            })
            {
                try
                {
                    wait();
                }
                catch (ArgumentOutOfRangeException)
                {
                    continue;
                }
                throw new InvalidOperationException("Accepted a timeout that .NET rejects.");
            }
        }
    }

    private static void Expect(bool condition, string failure)
    {
        if (!condition)
        {
            throw new InvalidOperationException(failure);
        }
    }
}
