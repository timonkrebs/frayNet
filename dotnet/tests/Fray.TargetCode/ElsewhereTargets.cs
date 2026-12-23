using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that depends on more than Fray controls. It is correct unless it says otherwise.</summary>
public static class ElsewhereTargets
{
    // What the signals below are for is used once before a timer can signal it.
    // Fray takes over its state then and does not notice any changes afterwards.
    private const string TooEarly = "The timer has not even been started.";

    // Keeps it from being collected before it has fired.
    private static Timer? _timer;

    public static void WaitsForATimer()
    {
        using var signal = new AutoResetEvent(false);
        Expect(!signal.WaitOne(0), TooEarly);
        using var timer = new Timer(_ => signal.Set(), null, 1, Timeout.Infinite);
        signal.WaitOne();
    }

    public static void WaitsForATimerWithATimeout()
    {
        using var signal = new ManualResetEvent(false);
        Expect(!signal.WaitOne(0), TooEarly);
        using var timer = new Timer(_ => signal.Set(), null, 1, Timeout.Infinite);
        Expect(signal.WaitOne(10_000), "There was no signal.");
    }

    /// <summary>A thread can have to wait for the other one.</summary>
    public static void SharesALock()
    {
        var writing = new ReaderWriterLock();
        var number = 0;
        void Count()
        {
            writing.AcquireWriterLock(Timeout.Infinite);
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

    public static void EventIsSetByATimer(Action then)
    {
        using var signal = new ManualResetEvent(false);
        Expect(!signal.WaitOne(0), TooEarly);
        SignalLater(() => signal.Set(), then);
        signal.WaitOne();
    }

    public static void SemaphoreIsReleasedByATimer(Action then)
    {
        using var signal = new Semaphore(0, 1);
        Expect(!signal.WaitOne(0), TooEarly);
        SignalLater(() => signal.Release(), then);
        signal.WaitOne();
    }

    public static void SlimSemaphoreIsReleasedByATimer(Action then)
    {
        using var signal = new SemaphoreSlim(0);
        Expect(!signal.Wait(0), TooEarly);
        SignalLater(() => signal.Release(), then);
        signal.Wait();
    }

    private static void SignalLater(Action signal, Action then) => _timer = new Timer(_ =>
    {
        signal();
        then();
    }, null, 20, Timeout.Infinite);
}
