using System.Runtime.CompilerServices;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>
/// Plain code exercising less-happy paths under rewriting: exceptions
/// unwinding through <c>lock</c>, interrupting a lock-blocked thread, and
/// timed joins.
/// </summary>
public static class HardeningTargets
{
    public static void ExceptionInsideLockReleasesIt()
    {
        var gate = new object();
        var secondEntered = false;

        var thrower = new Thread(() =>
        {
            try
            {
                lock (gate)
                {
                    throw new InvalidOperationException("inside lock");
                }
            }
            catch (InvalidOperationException)
            {
                // Swallowed: the lock must have been released by the unwind.
            }
        });
        var second = new Thread(() =>
        {
            lock (gate)
            {
                secondEntered = true;
            }
        });

        thrower.Start();
        second.Start();
        thrower.Join();
        second.Join();
        if (!secondEntered)
        {
            throw new InvalidOperationException("Second thread never got the lock.");
        }
    }

    /// <summary>
    /// A background thread that keeps calling an async void event handler, also
    /// when the caller is done.
    /// </summary>
    public static void EventHandlingThreadOutlivesTheTest()
    {
        var gate = new object();
        var handled = 0;

        async void OnEvent()
        {
            lock (gate)
            {
                handled++;
            }
            await Task.CompletedTask;
        }

        new Thread(() =>
        {
            while (true)
            {
                OnEvent();
            }
        })
        { IsBackground = true }.Start();

        lock (gate)
        {
            handled++;
        }
    }

    /// <summary>A background consumer that is still waiting for work when the caller is done.</summary>
    public static void BackgroundConsumerOutlivesTheTest()
    {
        var gate = new object();
        var queue = new Queue<int>();
        var consumed = 0;

        var consumer = new Thread(() =>
        {
            while (true)
            {
                lock (gate)
                {
                    while (queue.Count == 0)
                    {
                        Monitor.Wait(gate);
                    }
                    queue.Dequeue();
                    consumed++;
                    Monitor.PulseAll(gate);
                }
            }
        })
        { IsBackground = true };
        consumer.Start();

        lock (gate)
        {
            queue.Enqueue(1);
            Monitor.PulseAll(gate);
            while (consumed == 0)
            {
                Monitor.Wait(gate);
            }
        }
        // Meanwhile the consumer goes back to waiting. The caller may be done
        // at any point of that, also in the middle of the Monitor.Wait call.
        if (consumed != 1)
        {
            throw new InvalidOperationException($"Consumed {consumed} items instead of 1.");
        }
    }

    /// <summary>Its message is computed from a field, like in many custom exceptions.</summary>
    private sealed class ErrorCodeException : Exception
    {
        private readonly int _code;

        public ErrorCodeException(int code) => _code = code;

        public override string Message => $"Error code {_code}";
    }

    public static void WorkerThrowsExceptionWithComputedMessage()
    {
        var worker = new Thread(() => throw new ErrorCodeException(42));
        worker.Start();
        worker.Join();
    }

    public static void InterruptWakesLockStatement()
    {
        var gate = new object();
        var caught = false;

        lock (gate)
        {
            var blocked = new Thread(() =>
            {
                try
                {
                    lock (gate)
                    {
                    }
                }
                catch (ThreadInterruptedException)
                {
                    caught = true;
                }
            });
            blocked.Start();
            blocked.Interrupt();
            blocked.Join();
        }
        if (!caught)
        {
            throw new InvalidOperationException("Interrupt did not wake the lock statement.");
        }
    }

    public static void InterruptReachesEveryThread()
    {
        using var never = new ManualResetEventSlim();
        using var isRunning = new ManualResetEventSlim();

        var main = Thread.CurrentThread;
        main.Interrupt();
        Throws<ThreadInterruptedException>(() => Thread.Sleep(1));
        var other = new Thread(main.Interrupt);
        other.Start();
        Throws<ThreadInterruptedException>(never.Wait);
        other.Join();

        Thread? ofThePool = null;
        var task = Task.Run(() =>
        {
            ofThePool = Thread.CurrentThread;
            isRunning.Set();
            Throws<ThreadInterruptedException>(never.Wait);
        });
        isRunning.Wait();
        ofThePool!.Interrupt();
        task.Wait();

        var notStarted = new Thread(() =>
        {
            Throws<ThreadInterruptedException>(never.Wait);
            Thread.Sleep(1);
        });
        notStarted.Interrupt();
        notStarted.Start();
        notStarted.Join();
        notStarted.Interrupt();
    }

    public static void TimedJoinTimesOutThenSucceeds()
    {
        var gate = new object();
        var go = false;

        var waiter = new Thread(() =>
        {
            lock (gate)
            {
                while (!go)
                {
                    Monitor.Wait(gate);
                }
            }
        });
        waiter.Start();

        if (waiter.Join(50))
        {
            throw new InvalidOperationException("Join should have timed out.");
        }
        lock (gate)
        {
            go = true;
            Monitor.PulseAll(gate);
        }
        waiter.Join();
    }

    private static class Settings
    {
        private static readonly object Gate = new();
        private static int _loads;
        public static readonly int Value = Load();

        private static int Load()
        {
            lock (Gate)
            {
                return ++_loads;
            }
        }
    }

    /// <summary>
    /// Two threads need a type whose static constructor uses a lock. The runtime
    /// lets only one of them run it and blocks the other one.
    /// </summary>
    public static void StaticConstructorRace()
    {
        var first = 0;
        var second = 0;
        var t1 = new Thread(() => first = Settings.Value);
        var t2 = new Thread(() => second = Settings.Value);
        t1.Start();
        t2.Start();
        t1.Join();
        t2.Join();
        if (first != 1 || second != 1)
        {
            throw new InvalidOperationException($"Expected 1 and 1, got {first} and {second}.");
        }
    }

    public static void FailureAfterStaticConstructor()
    {
        StaticConstructorRace();
        throw new InvalidOperationException("after the static constructor");
    }

    private static bool _stop;

    public static int LineOfTheLoop { get; private set; }

    private static int CurrentLine([CallerLineNumber] int line = 0) => line;

    /// <summary>The first thing that the loop does is reading a static field.</summary>
    public static void EndlessLoop()
    {
        _stop = false;
        LineOfTheLoop = CurrentLine() + 1;
        while (!_stop)
        {
        }
    }
}
