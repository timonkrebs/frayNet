// Usage: SignalThenInterrupt <runs per case>: a thread waits, gets what it waits for, and is interrupted right after that. Does its wait fail?
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

var runs = int.Parse(args[0]);
Console.WriteLine($"# .NET {Environment.Version} on {RuntimeInformation.RuntimeIdentifier}");
// (wait, signal): the thread waits as soon as the case has been created.
var cases = new (string Name, Func<(Action Wait, Action Signal)> Create)[]
{
    ("lock", () => { var gate = new object(); Monitor.Enter(gate); return (() => { lock (gate) { } }, () => Monitor.Exit(gate)); }),
    ("Monitor.Wait, Pulse", () => { var gate = new object(); return (() => { lock (gate) { Monitor.Wait(gate); } }, () => { lock (gate) { Monitor.Pulse(gate); } }); }),
    ("Monitor.Wait, Pulse and Interrupt with the lock", () => { var gate = new object(); return (() => { lock (gate) { Monitor.Wait(gate); } }, () => { Monitor.Enter(gate); Monitor.Pulse(gate); }); }),
    ("AutoResetEvent", () => { var e = new AutoResetEvent(false); return (() => e.WaitOne(), () => e.Set()); }),
    ("ManualResetEvent", () => { var e = new ManualResetEvent(false); return (() => e.WaitOne(), () => e.Set()); }),
    ("WaitAny", () => { var e = new AutoResetEvent(false); var f = new AutoResetEvent(false); return (() => WaitHandle.WaitAny(new[] { e, f }), () => f.Set()); }),
    ("WaitAll of mutexes", () => { var m = new Mutex(true); var n = new Mutex(); return (() => { WaitHandle.WaitAll(new[] { m, n }); m.ReleaseMutex(); n.ReleaseMutex(); }, m.ReleaseMutex); }),
    ("Mutex with a name", () => { var m = new Mutex(true, "si-" + Guid.NewGuid().ToString("N")); return (() => { m.WaitOne(); m.ReleaseMutex(); }, m.ReleaseMutex); }),
    ("Mutex with a name, limited", () => { var m = new Mutex(true, "si-" + Guid.NewGuid().ToString("N")); return (() => { if (!m.WaitOne(60_000)) { throw new TimeoutException(); } m.ReleaseMutex(); }, m.ReleaseMutex); }),
    ("Mutex with a name, opened again", () => { var name = "si-" + Guid.NewGuid().ToString("N"); var m = new Mutex(true, name); var n = new Mutex(false, name); return (() => { n.WaitOne(); n.ReleaseMutex(); }, m.ReleaseMutex); }),
    ("WaitAll", () => { var e = new AutoResetEvent(false); var f = new AutoResetEvent(true); return (() => WaitHandle.WaitAll(new[] { e, f }), () => e.Set()); }),
    ("Mutex", () => { var m = new Mutex(true); return (() => { m.WaitOne(); m.ReleaseMutex(); }, m.ReleaseMutex); }),
    ("Semaphore", () => { var s = new Semaphore(0, 1); return (() => s.WaitOne(), () => s.Release()); }),
    ("ManualResetEventSlim", () => { var e = new ManualResetEventSlim(); return (e.Wait, e.Set); }),
    ("SemaphoreSlim", () => { var s = new SemaphoreSlim(0); return (s.Wait, () => s.Release()); }),
    ("CountdownEvent", () => { var c = new CountdownEvent(1); return (c.Wait, () => c.Signal()); }),
    ("Barrier", () => { var b = new Barrier(2); return (b.SignalAndWait, () => b.SignalAndWait()); }),
    ("Task.Wait", () => { var t = new TaskCompletionSource(); return (t.Task.Wait, t.SetResult); }),
    ("Task.Result", () => { var t = new TaskCompletionSource<int>(); return (() => _ = t.Task.Result, () => t.SetResult(1)); }),
    ("Join", () => { var end = new ManualResetEventSlim(); var other = new Thread(end.Wait); other.Start(); return (other.Join, () => { end.Set(); other.Join(); }); }),
    ("ReaderWriterLockSlim, reader", () => { var l = new ReaderWriterLockSlim(); l.EnterWriteLock(); return (() => { l.EnterReadLock(); l.ExitReadLock(); }, l.ExitWriteLock); }),
    ("ReaderWriterLockSlim, writer", () => { var l = new ReaderWriterLockSlim(); l.EnterReadLock(); return (() => { l.EnterWriteLock(); l.ExitWriteLock(); }, l.ExitReadLock); }),
    ("BlockingCollection", () => { var c = new BlockingCollection<int>(); return (() => c.Take(), () => c.Add(1)); }),
};
foreach (var (name, create) in cases)
{
    foreach (var interruptFirst in new[] { false, true })
    {
        int fails = 0, returns = 0, returnsAndNothingLeft = 0;
        for (var i = 0; i < runs; i++)
        {
            var (wait, signal) = create();
            string? result = null;
            var thread = new Thread(() =>
            {
                try
                {
                    wait();
                    result = "returned";
                }
                catch (Exception e) when (e is ThreadInterruptedException or SynchronizationLockException)
                {
                    // .NET 11.0.1 can lose the lock that the thread waits for.
                    result = "failed";
                }
                try
                {
                    Thread.Sleep(0);
                    result += ", nothing left";
                }
                catch (ThreadInterruptedException)
                {
                }
            });
            thread.Start();
            // Since .NET 11, the state does not tell whether a thread waits for a mutex with a name.
            SpinWait.SpinUntil(() => thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), 10);
            Thread.Sleep(1);
            if (interruptFirst)
            {
                thread.Interrupt();
                if (name == "Barrier" || name.StartsWith("Monitor.Wait"))
                {
                    // The other one would wait for a third thread.
                    thread.Join();
                }
                else
                {
                    signal();
                }
            }
            else
            {
                signal();
                thread.Interrupt();
                if (name.EndsWith("with the lock"))
                {
                    Monitor.Exit(((dynamic)wait.Target!).gate);
                }
            }
            thread.Join();
            _ = result switch { "returned" => returns++, "returned, nothing left" => returnsAndNothingLeft++, _ => fails++ };
        }
        Console.WriteLine($"{name}{(interruptFirst ? ", interrupted first" : "")}: fails {fails}, returns {returns}, returns and nothing is left {returnsAndNothingLeft}");
    }
}
