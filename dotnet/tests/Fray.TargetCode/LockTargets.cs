#if NET9_0_OR_GREATER
namespace Fray.TargetCode;

/// <summary>Plain code that locks with <see cref="Lock"/> instead of an object.</summary>
public static class LockTargets
{
    private static readonly Lock Shared = new();

    public static void HoldTheLockDuring(Action action)
    {
        lock (Shared)
        {
            action();
        }
    }

    /// <summary>Every way to hold the lock excludes all others.</summary>
    public static void LockedUpdates()
    {
        var gate = new Lock();
        var counter = 0;

        void Increment()
        {
            var tmp = counter;
            counter = tmp + 1;
        }

        var threads = new[]
        {
            new Thread(() =>
            {
                lock (gate)
                {
                    Increment();
                }
            }),
            new Thread(() =>
            {
                using (gate.EnterScope())
                {
                    Increment();
                }
            }),
            new Thread(() =>
            {
                gate.Enter();
                Increment();
                gate.Exit();
            }),
            new Thread(() =>
            {
                while (!gate.TryEnter())
                {
                    Thread.Yield();
                }
                Increment();
                gate.Exit();
            }),
        };
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }
        Expect(counter == threads.Length, $"Lost update: counter is {counter}.");
    }

    public static void DeadlockProne()
    {
        var a = new Lock();
        var b = new Lock();
        var t1 = new Thread(() =>
        {
            lock (a)
            {
                lock (b)
                {
                }
            }
        });
        var t2 = new Thread(() =>
        {
            lock (b)
            {
                lock (a)
                {
                }
            }
        });
        t1.Start();
        t2.Start();
        t1.Join();
        t2.Join();
    }

    /// <summary>A mistake the compiler warns about: the second thread uses the lock as a monitor.</summary>
    public static void MixedUpWithMonitor()
    {
        var gate = new Lock();
        var counter = 0;
        var t1 = new Thread(() =>
        {
            lock (gate)
            {
                counter++;
            }
        });
        var t2 = new Thread(() =>
        {
#pragma warning disable CS9216
            lock ((object)gate)
#pragma warning restore CS9216
            {
                counter++;
            }
        });
        t1.Start();
        t2.Start();
        t1.Join();
        t2.Join();
        Expect(counter == 2, $"Lost update: counter is {counter}.");
    }

    public static void CanBeEnteredRepeatedly()
    {
        var gate = new Lock();
        gate.Enter();
        Expect(gate.TryEnter(), "The owner cannot enter again.");
        lock (gate)
        {
            Expect(gate.TryEnter(Timeout.Infinite), "The owner cannot enter again.");
            gate.Exit();
        }
        gate.Exit();
        Expect(gate.IsHeldByCurrentThread, "The lock was left too early.");
        gate.Exit();
        Expect(!gate.IsHeldByCurrentThread, "The lock was not left.");
    }

    public static void MistakesAreRejected()
    {
        var gate = new Lock();
        Expect(Throws<SynchronizationLockException>(gate.Exit), "Left a lock that nobody holds.");
        Expect(Throws<ArgumentOutOfRangeException>(() => gate.TryEnter(-2)), "Accepted a negative timeout.");

        default(Lock.Scope).Dispose();
        var scope = gate.EnterScope();
        var copy = scope;
        scope.Dispose();
        scope.Dispose(); // Does nothing, unlike leaving the copy.
        try
        {
            copy.Dispose();
        }
        catch (SynchronizationLockException)
        {
            return;
        }
        throw new InvalidOperationException("Left the same scope twice.");
    }

    public static void OtherThreadsCannotEnter()
    {
        var gate = new Lock();
        var entered = true;
        var interrupted = false;
        var impatient = new Thread(() => entered = gate.IsHeldByCurrentThread ||
            gate.TryEnter() || gate.TryEnter(10) || gate.TryEnter(TimeSpan.FromMilliseconds(10)));
        var patient = new Thread(() =>
        {
            try
            {
                lock (gate)
                {
                }
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }
        });
        lock (gate)
        {
            impatient.Start();
            impatient.Join();
            patient.Start();
            patient.Interrupt();
            patient.Join();
        }
        Expect(!entered, "Two threads hold the lock.");
        Expect(interrupted, "The waiting thread could not be interrupted.");
    }

    private static bool Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return true;
        }
        return false;
    }

    private static void Expect(bool condition, string failure)
    {
        if (!condition)
        {
            throw new InvalidOperationException(failure);
        }
    }
}
#endif
