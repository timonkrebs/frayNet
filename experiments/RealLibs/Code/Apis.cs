using System.Collections.Concurrent; using System.ComponentModel;
namespace RealLibs;

/// <summary>APIs of .NET that Fray does not control, used by the code of the test itself.</summary>
public static class Apis
{
    public static void OldLock() { var gate = new ReaderWriterLock(); var n = 0; Use.Both(() => { gate.AcquireWriterLock(-1); n++; gate.ReleaseWriterLock(); }); Use.Expect(n == 2, "Lost"); }
    public static void OldLockReads() { var gate = new ReaderWriterLock(); var n = 0; Use.Run(() => { gate.AcquireWriterLock(-1); n++; gate.ReleaseWriterLock(); }, () => { gate.AcquireReaderLock(-1); _ = n; gate.ReleaseReaderLock(); }); }
    public static void SpinLockOwn() { var gate = new SpinLock(false); var n = 0; Use.Both(() => { var taken = false; try { gate.Enter(ref taken); n++; } finally { if (taken) gate.Exit(); } }); Use.Expect(n == 2, "Lost"); }
    public static void SpinLockWithTimeout() { var gate = new SpinLock(false); var n = 0; Use.Both(() => { var taken = false; try { gate.TryEnter(60_000, ref taken); if (taken) n++; } finally { if (taken) gate.Exit(); } }); Use.Expect(n == 2, "Lost"); }
    public static void OldLockAndTime() { var gate = new ReaderWriterLock(); var n = 0; Use.Both(() => { gate.AcquireWriterLock(-1); Thread.Sleep(1000); n++; gate.ReleaseWriterLock(); }); Use.Expect(n == 2, "Lost"); }
    public static void OldLockAndEvent() { var gate = new ReaderWriterLock(); var ready = new ManualResetEventSlim(); var n = 0; Use.Run(() => { gate.AcquireWriterLock(-1); ready.Wait(); n++; gate.ReleaseWriterLock(); }, () => { ready.Set(); gate.AcquireWriterLock(-1); n++; gate.ReleaseWriterLock(); }); Use.Expect(n == 2, "Lost"); }
    public static void Worker() { var worker = new BackgroundWorker(); var done = new ManualResetEventSlim(); var n = 0; worker.DoWork += (_, e) => { n++; e.Result = n; }; worker.RunWorkerCompleted += (_, _) => done.Set(); worker.RunWorkerAsync(); done.Wait(); Use.Expect(n == 1, "Lost"); }
    public static void Plinq() { var n = 0; Enumerable.Range(0, 10).AsParallel().WithDegreeOfParallelism(2).ForAll(i => Interlocked.Add(ref n, i)); Use.Expect(n == 45, "Lost"); }
    public static void Registered() { using var signal = new AutoResetEvent(false); var done = new ManualResetEventSlim(); ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => done.Set(), null, -1, true); signal.Set(); done.Wait(); }
    public static void ThreadLocalStorage() { var slot = new ThreadLocal<int>(() => 1); Use.Both(() => slot.Value++); }
    public static void ConcurrentBagBlocks() { var bag = new ConcurrentBag<int>(); Use.Both(() => bag.Add(1)); Use.Expect(bag.Count == 2, "Lost"); }
    public static void ProcessMutex() { using var gate = new Mutex(false, "reallibs-" + Environment.ProcessId); var n = 0; Use.Both(() => { gate.WaitOne(); n++; gate.ReleaseMutex(); }); Use.Expect(n == 2, "Lost"); }
    public static void AsyncResultLoop() { IAsyncResult task = Task.Run(() => 1); while (!task.IsCompleted) { } }
    public static void AsyncResultLoopYields() { IAsyncResult task = Task.Run(() => 1); while (!task.IsCompleted) Thread.Yield(); }
    public static void AsyncResultLoopSleeps() { IAsyncResult task = Task.Run(() => 1); while (!task.IsCompleted) Thread.Sleep(10); }
    public static void AsyncResultLoopTwo() { IAsyncResult task = Task.Run(() => { Thread.Sleep(100); return 1; }); Use.Both(() => { while (!task.IsCompleted) { } }); }
}
