// Usage: EarlySignal <runs per case>: a thread starts to wait, and almost at the same time, it gets what it waits for and is then interrupted. Can its wait still fail?
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

var runs = int.Parse(args[0]);
Console.WriteLine($"# .NET {Environment.Version} on {RuntimeInformation.RuntimeIdentifier}, {Environment.ProcessorCount} processors");
var cases = new (string Name, Func<(Action Wait, Action Signal)> Create)[]
{
    ("lock", () => { var gate = new object(); Monitor.Enter(gate); return (() => { lock (gate) { } }, () => Monitor.Exit(gate)); }),
    ("Monitor.TryEnter", () => { var gate = new object(); Monitor.Enter(gate); return (() => { if (!Monitor.TryEnter(gate, 60_000)) { throw new TimeoutException(); } Monitor.Exit(gate); }, () => Monitor.Exit(gate)); }),
    // The thread starts to wait with the lock, so it is there as soon as somebody else gets the lock.
    ("Monitor.Wait, Pulse", () => { var gate = new object(); var waits = false; return (() => { lock (gate) { waits = true; Monitor.Wait(gate); } }, () => { while (true) { lock (gate) { if (waits) { Monitor.Pulse(gate); return; } } } }); }),
    ("Monitor.Wait(ms), PulseAll", () => { var gate = new object(); var waits = false; return (() => { lock (gate) { waits = true; if (!Monitor.Wait(gate, 60_000)) { throw new TimeoutException(); } } }, () => { while (true) { lock (gate) { if (waits) { Monitor.PulseAll(gate); return; } } } }); }),
    ("AutoResetEvent", () => { var e = new AutoResetEvent(false); return (() => e.WaitOne(), () => e.Set()); }),
    ("WaitAny", () => { var e = new AutoResetEvent(false); var f = new AutoResetEvent(false); return (() => WaitHandle.WaitAny(new[] { e, f }), () => f.Set()); }),
    ("Mutex", () => { var m = new Mutex(true); return (() => { m.WaitOne(); m.ReleaseMutex(); }, m.ReleaseMutex); }),
    ("ManualResetEventSlim", () => { var e = new ManualResetEventSlim(); return (e.Wait, e.Set); }),
    ("SemaphoreSlim", () => { var s = new SemaphoreSlim(0); return (s.Wait, () => s.Release()); }),
    ("CountdownEvent", () => { var c = new CountdownEvent(1); return (c.Wait, () => c.Signal()); }),
    ("Barrier", () => { var b = new Barrier(2); return (b.SignalAndWait, () => b.SignalAndWait()); }),
    ("Task.Wait", () => { var t = new TaskCompletionSource(); return (t.Task.Wait, t.SetResult); }),
    ("Task.Result", () => { var t = new TaskCompletionSource<int>(); return (() => _ = t.Task.Result, () => t.SetResult(1)); }),
    ("Task.WaitAll", () => { var t = new TaskCompletionSource<int>(); return (() => Task.WaitAll(t.Task, Task.CompletedTask), () => t.SetResult(1)); }),
    ("Task.WaitAny", () => { var t = new TaskCompletionSource<int>(); var u = new TaskCompletionSource<int>(); return (() => Task.WaitAny(t.Task, u.Task), () => t.SetResult(1)); }),
    ("BlockingCollection", () => { var c = new BlockingCollection<int>(); return (() => c.Take(), () => c.Add(1)); }),
    ("ReaderWriterLockSlim, reader", () => { var l = new ReaderWriterLockSlim(); l.EnterWriteLock(); return (() => { l.EnterReadLock(); l.ExitReadLock(); }, l.ExitWriteLock); }),
    ("ReaderWriterLockSlim, writer", () => { var l = new ReaderWriterLockSlim(); l.EnterReadLock(); return (() => { l.EnterWriteLock(); l.ExitWriteLock(); }, l.ExitReadLock); }),
    ("Join", () => { var end = new ManualResetEventSlim(); var other = new Thread(end.Wait); other.Start(); return (other.Join, () => { end.Set(); other.Join(); }); }),
};
var random = new Random(1);
foreach (var (name, create) in cases)
{
    int fails = 0, returns = 0;
    for (var i = 0; i < runs; i++)
    {
        var (wait, signal) = create();
        var isThere = false;
        var failed = false;
        var thread = new Thread(() =>
        {
            Volatile.Write(ref isThere, true);
            try
            {
                wait();
            }
            catch (Exception e) when (e is ThreadInterruptedException or SynchronizationLockException)
            {
                // .NET 11.0.1 can lose a lock that the thread waits for.
                failed = true;
            }
            try
            {
                Thread.Sleep(0);
            }
            catch (ThreadInterruptedException)
            {
            }
        });
        thread.Start();
        while (!Volatile.Read(ref isThere))
        {
        }
        Thread.SpinWait(random.Next(3000));
        signal();
        thread.Interrupt();
        thread.Join();
        _ = failed ? fails++ : returns++;
    }
    Console.WriteLine($"{name}: fails {fails}, returns {returns}");
}
