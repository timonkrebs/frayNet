using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that depends on more than Fray controls. It is correct unless it says otherwise.</summary>
public static class ElsewhereTargets
{
    // What the signals below are for is used once before anybody can signal it.
    // Fray takes over its state then and does not notice any changes afterwards.
    private const string TooEarly = "The signal has not even been requested.";

    /// <summary>Fray does not control this: the thread pool gives up waiting for something that never happens.</summary>
    private static void SignalAfter(int milliseconds, Action signal) => ThreadPool.RegisterWaitForSingleObject(
        new AutoResetEvent(false), (_, _) => signal(), null, milliseconds, executeOnlyOnce: true);

    public static void WaitsForTheThreadPool()
    {
        using var signal = new AutoResetEvent(false);
        Expect(!signal.WaitOne(0), TooEarly);
        SignalAfter(1, () => signal.Set());
        signal.WaitOne();
    }

    public static void WaitsForTheThreadPoolWithATimeout()
    {
        using var signal = new ManualResetEvent(false);
        Expect(!signal.WaitOne(0), TooEarly);
        SignalAfter(1, () => signal.Set());
        Expect(signal.WaitOne(10_000), "There was no signal.");
    }

    /// <param name="mayEnd">Gets a thread that will never go on by itself. Another one has already ended.</param>
    public static void DoesNotGetToAnEnd(Func<Thread, bool> mayEnd)
    {
        var first = new Thread(() => { });
        first.Start();
        first.Join();
        var thread = new Thread(() => Thread.Sleep(Timeout.Infinite));
        thread.Start();
        while (!mayEnd(thread))
        {
            Thread.Yield();
        }
    }

    public static void WaitsForAnInterrupt(Action<Thread> interrupt)
    {
        var thread = new Thread(() => Throws<ThreadInterruptedException>(() => Thread.Sleep(Timeout.Infinite)));
        thread.Start();
        interrupt(thread);
        thread.Join();
    }

    /// <summary>A thread can have to wait for the other one.</summary>
    /// <param name="hold">What each of them does meanwhile.</param>
    public static void SharesALock(Action hold)
    {
        var writing = new ReaderWriterLock();
        var number = 0;
        void Count()
        {
            writing.AcquireWriterLock(Timeout.Infinite);
            hold();
            number++;
            writing.ReleaseWriterLock();
        }

        var thread = new Thread(Count);
        thread.Start();
        Count();
        thread.Join();
        Expect(number == 2, "Lost update.");
    }

    /// <summary>Always fails. The compiled code jumps right to the call that Fray does not control.</summary>
    public static void FailsWithEitherLock(bool first)
    {
        var one = new ReaderWriterLock();
        var two = new ReaderWriterLock();
        Expect((first ? one : two).IsWriterLockHeld, "It is not held.");
    }

    public static Timer CreateTimer(ManualResetEventSlim ticked) => new(_ =>
    {
        SignalAfter(1, () => { });
        ticked.Set();
    });

    /// <summary>Always fails.</summary>
    public static void FailsAfterATick(Timer timer, ManualResetEventSlim ticked)
    {
        timer.Change(0, Timeout.Infinite);
        ticked.Wait();
        Expect(false, "Something is wrong.");
    }

    public static void EventIsSetByTheThreadPool(Action then)
    {
        using var signal = new ManualResetEvent(false);
        Expect(!signal.WaitOne(0), TooEarly);
        SignalAfter(20, () =>
        {
            signal.Set();
            then();
        });
        signal.WaitOne();
    }

    public static void SemaphoreIsReleasedByTheThreadPool(Action then)
    {
        using var signal = new Semaphore(0, 1);
        Expect(!signal.WaitOne(0), TooEarly);
        SignalAfter(20, () =>
        {
            signal.Release();
            then();
        });
        signal.WaitOne();
    }

    public static void SlimSemaphoreIsReleasedByTheThreadPool(Action then)
    {
        using var signal = new SemaphoreSlim(0);
        Expect(!signal.Wait(0), TooEarly);
        SignalAfter(20, () =>
        {
            signal.Release();
            then();
        });
        signal.Wait();
    }
}
