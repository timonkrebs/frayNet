using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that asks what a thread is doing, or whether it holds a lock.</summary>
public static class ThreadStateTargets
{
    public static void AThreadGoesThroughItsStates()
    {
        foreach (var isBackground in new[] { false, true })
        {
            var usual = isBackground ? ThreadState.Background : ThreadState.Running;
            var gate = new object();
            using var end = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                var self = Thread.CurrentThread;
                Expect(self.IsAlive && self.ThreadState == usual, $"At the start, its state is {self.ThreadState}.");
                lock (gate)
                {
                }
                end.Wait();
            })
            { IsBackground = isBackground };
            Expect(!thread.IsAlive && thread.ThreadState == (ThreadState.Unstarted | usual), "It has already started.");
            lock (gate)
            {
                thread.Start();
                Expect(thread.IsAlive && !thread.ThreadState.HasFlag(ThreadState.Unstarted), "It has not started.");
                AwaitState(thread, ThreadState.WaitSleepJoin | usual);
            }
            end.Set();
            thread.Join();
            Expect(!thread.IsAlive && thread.ThreadState == ThreadState.Stopped, "It is still running.");
        }
        Throws<NullReferenceException>(() => _ = ((Thread)null!).IsAlive);
    }

    private static void AwaitState(Thread thread, ThreadState state)
    {
        while (thread.ThreadState != state)
        {
        }
    }

    /// <summary>Under Fray, the real thread waits for its turn.</summary>
    public static void WhoeverCanGoOnIsNotWaiting(Action pause)
    {
        var isOver = false;
        var thread = new Thread(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
            }
        });
        thread.Start();
        pause();
        Expect(thread.ThreadState == ThreadState.Running, $"Its state is {thread.ThreadState}.");
        Volatile.Write(ref isOver, true);
        thread.Join();
    }

    public static void EveryWayToWait()
    {
        foreach (var wait in new Action<object>[]
        {
            gate =>
            {
                // It can wake up without any reason.
                while (true)
                {
                    Monitor.Wait(gate);
                }
            },
            _ => Thread.Sleep(Timeout.Infinite), _ => new TaskCompletionSource().Task.Wait(),
            _ => new SemaphoreSlim(0).Wait(), _ => new AutoResetEvent(false).WaitOne(), _ => new Barrier(2).SignalAndWait(),
        })
        {
            var gate = new object();
            var isReady = false;
            var thread = new Thread(() =>
            {
                lock (gate)
                {
                    Volatile.Write(ref isReady, true);
                    try
                    {
                        wait(gate);
                    }
                    catch (ThreadInterruptedException)
                    {
                    }
                }
            });
            thread.Start();
            while (!Volatile.Read(ref isReady))
            {
                Thread.Yield();
            }
            AwaitState(thread, ThreadState.WaitSleepJoin);
            Expect(thread.IsAlive, "It has ended.");
            thread.Interrupt();
            thread.Join();
        }
    }

    public static void ALoopWaitsForTheEnd()
    {
        var thread = new Thread(() => Thread.Sleep(5));
        thread.Start();
        while (thread.IsAlive)
        {
        }
        var other = new Thread(() => Thread.Sleep(5));
        other.Start();
        AwaitState(other, ThreadState.Stopped);
    }

    /// <summary>Those that .NET has created itself.</summary>
    public static void OtherThreadsHaveStatesAsWell()
    {
        var main = Thread.CurrentThread;
        var state = new TaskCompletionSource<ThreadState>();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            while (!main.ThreadState.HasFlag(ThreadState.WaitSleepJoin))
            {
            }
            var self = Thread.CurrentThread;
            state.SetResult(self.IsAlive && main.IsAlive ? self.ThreadState : ThreadState.Stopped);
        });
        Expect(state.Task.Result == ThreadState.Background, $"The state of a pool thread is {state.Task.Result}.");
        Expect(main.IsAlive && !main.ThreadState.HasFlag(ThreadState.WaitSleepJoin), "The main thread is still waiting.");
    }

    public static void OnlyTheOwnerHasEntered()
    {
        var gate = new object();
        Expect(!Monitor.IsEntered(gate), "Nobody has entered.");
        lock (gate)
        {
            lock (gate)
            {
            }
            Expect(Monitor.IsEntered(gate), "It was left too early.");
            Run(() => Expect(!Monitor.IsEntered(gate), "Another thread claims to have entered."));
            Monitor.Wait(gate, 1);
            Expect(Monitor.IsEntered(gate), "It was not entered again.");
        }
        Expect(!Monitor.IsEntered(gate), "It was not left.");
        Throws<ArgumentNullException>(() => Monitor.IsEntered(null!));
    }

    public static bool HasEntered(object gate) => Monitor.IsEntered(gate);

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>A bug: it can end at any time.</summary>
    public static void AssumesThatItIsStillAlive()
    {
        var thread = new Thread(() => { });
        thread.Start();
        Expect(thread.IsAlive, "It has already ended.");
    }

    /// <summary>A bug: both threads can come to the same conclusion.</summary>
    public static void StartsAThreadTwice()
    {
        var thread = new Thread(() => { });
        Both(() =>
        {
            if (thread.ThreadState == ThreadState.Unstarted)
            {
                thread.Start();
            }
        });
    }
}
