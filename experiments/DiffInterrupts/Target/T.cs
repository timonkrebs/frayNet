// One thread waits for one thing after the other. Another one lets each wait settle, and then sends a signal, an interrupt or both. The result says how each wait ended.
using System.Collections.Concurrent;
namespace DiffI;
public static class T
{
    public const int Kinds = 28;
    static (Action Wait, Action Signal) Create(int kind)
    {
        var gate = new object();
        switch (kind)
        {
            case 0: { var m = new ManualResetEventSlim(); return (() => m.Wait(), m.Set); }
            case 1: { var m = new ManualResetEventSlim(); return (() => m.Wait(60_000), m.Set); }
            case 2: { var m = new ManualResetEventSlim(); var c = new CancellationTokenSource(); return (() => m.Wait(c.Token), m.Set); }
            case 3: { var m = new SemaphoreSlim(0); return (() => m.Wait(), () => m.Release()); }
            case 4: { var m = new SemaphoreSlim(0); var c = new CancellationTokenSource(); return (() => m.Wait(60_000, c.Token), () => m.Release(2)); }
            case 5: { var m = new CountdownEvent(2); return (() => m.Wait(), () => m.Signal(2)); }
            case 6: { var m = new Barrier(2); return (() => m.SignalAndWait(), () => m.SignalAndWait()); }
            case 7: { var m = new TaskCompletionSource(); return (() => m.Task.Wait(), m.SetResult); }
            case 8: { var m = new TaskCompletionSource<int>(); return (() => _ = m.Task.Result, () => m.SetResult(1)); }
            case 9: { var m = new TaskCompletionSource<int>(); return (() => Task.WaitAll(m.Task, Task.CompletedTask), () => m.SetResult(1)); }
            case 10: { var m = new TaskCompletionSource<int>(); var n = new TaskCompletionSource(); return (() => Task.WaitAny(m.Task, n.Task), () => m.SetResult(1)); }
            case 11: { var m = new TaskCompletionSource<int>(); return (() => Plus(m.Task).GetAwaiter().GetResult(), () => m.SetResult(1)); }
            case 12: { var m = new BlockingCollection<int>(); return (() => m.Take(), () => m.Add(1)); }
            case 13: { var m = new BlockingCollection<int>(1) { 1 }; return (() => m.Add(2), () => m.Take()); }
            case 14: { var m = new ReaderWriterLockSlim(); m.EnterWriteLock(); return (() => { m.EnterReadLock(); m.ExitReadLock(); }, m.ExitWriteLock); }
            case 15: { var m = new ReaderWriterLockSlim(); m.EnterReadLock(); return (() => { m.EnterWriteLock(); m.ExitWriteLock(); }, m.ExitReadLock); }
            case 16: { var m = new ReaderWriterLockSlim(); m.EnterUpgradeableReadLock(); return (() => { m.EnterUpgradeableReadLock(); m.ExitUpgradeableReadLock(); }, m.ExitUpgradeableReadLock); }
            case 17: Monitor.Enter(gate); return (() => { lock (gate) { } }, () => Monitor.Exit(gate));
            case 18: Monitor.Enter(gate); return (() => { if (!Monitor.TryEnter(gate, 60_000)) { throw new Exception("late"); } Monitor.Exit(gate); }, () => Monitor.Exit(gate));
            // A pulse is lost if nobody waits yet.
            case 19: { var sent = false; return (() => { lock (gate) { if (!sent) { Monitor.Wait(gate); } } }, () => { lock (gate) { sent = true; Monitor.PulseAll(gate); } }); }
            case 20: { var sent = false; return (() => { lock (gate) { lock (gate) { if (!sent) { Monitor.Wait(gate, 60_000); } } } }, () => { lock (gate) { sent = true; Monitor.Pulse(gate); } }); }
            case 21: { var m = new Mutex(true); return (() => { m.WaitOne(); m.ReleaseMutex(); }, m.ReleaseMutex); }
            case 22: { var m = new AutoResetEvent(false); return (() => m.WaitOne(), () => m.Set()); }
            case 23: { var m = new Semaphore(0, 1); var n = new ManualResetEvent(true); return (() => WaitHandle.WaitAll(new WaitHandle[] { m, n }), () => m.Release()); }
            case 24: { var m = new ManualResetEventSlim(); var t = new Thread(() => m.Wait()); t.Start(); return (t.Join, () => { m.Set(); t.Join(); }); }
            case 25: { var m = new ManualResetEventSlim(); var t = new Thread(() => m.Wait()); t.Start(); return (() => t.Join(60_000), () => { m.Set(); t.Join(); }); }
            case 26: { var m = new Lazy<int>(() => 1); var e = new ManualResetEventSlim(); var started = new ManualResetEventSlim(); var l = new Lazy<int>(() => { started.Set(); e.Wait(); return 1; }); var t = new Thread(() => _ = l.Value); t.Start(); started.Wait(); return (() => _ = l.Value, () => { e.Set(); t.Join(); }); }
            case 27: { var m = new Mutex(true, "di-" + Guid.NewGuid().ToString("N")); return (() => { m.WaitOne(); m.ReleaseMutex(); }, m.ReleaseMutex); }
        }
        throw new ArgumentOutOfRangeException(nameof(kind));
    }
    /// <summary>Whether the wait goes on in spite of an interrupt, which then ends the next one.</summary>
    public static bool IgnoresInterrupts(int kind) => kind switch
    {
        24 or 25 => Environment.Version.Major >= 11,
        27 => !OperatingSystem.IsWindows() && (Environment.Version.Major < 11 || (OperatingSystem.IsLinux() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64)),
        _ => false,
    };
    static async Task<int> Plus(Task<int> t) => await t + 1;
    static void Pause(int settle) { if (settle > 0) { Thread.Sleep(settle); } else { Thread.SpinWait(-settle); } }
    /// <param name="events">For each round: 0 signal, 1 interrupt, 2 signal and interrupt, 3 interrupt and signal.</param>
    /// <param name="settle">The milliseconds before each event, or if negative, how long to spin.</param>
    public static string Run(int[] kinds, int[] events, int settle)
    {
        var pairs = new (Action Wait, Action Signal)[kinds.Length]; for (var i = 0; i < kinds.Length; i++) { pairs[i] = Create(kinds[i]); }
        var log = new char[kinds.Length]; Array.Fill(log, '.'); var at = 0;
        var thread = new Thread(() =>
        {
            for (var i = 0; i < pairs.Length; i++)
            {
                Volatile.Write(ref at, i);
                try { pairs[i].Wait(); log[i] = 'S'; }
                catch (ThreadInterruptedException) { log[i] = 'I'; }
                // If an interrupt comes after the signal, .NET 11.0.1 can lose the lock of Monitor.Wait.
                catch (SynchronizationLockException) when (Environment.Version.Major >= 11) { log[i] = 'I'; }
                catch (Exception e) { log[i] = '?'; Console.WriteLine(e.GetType().Name + " " + kinds[i]); }
            }
            Volatile.Write(ref at, pairs.Length);
        });
        thread.Start(); var sent = new bool[kinds.Length];
        void Signal(int i) { if (i < sent.Length && !sent[i]) { sent[i] = true; pairs[i].Signal(); } }
        foreach (var e in events)
        {
            Pause(settle); var i = Volatile.Read(ref at); if (i == kinds.Length) { break; }
            switch (e) { case 0: Signal(i); break; case 1: thread.Interrupt(); break; case 2: Signal(i); thread.Interrupt(); break; case 3: thread.Interrupt(); Signal(i); break; }
        }
        // Lets it end.
        while (settle > 0) { Pause(settle); var i = Volatile.Read(ref at); if (i == kinds.Length) { break; } Signal(i); }
        for (var i = 0; i < kinds.Length; i++) { Signal(i); }
        thread.Join();
        return new string(log);
    }
}
