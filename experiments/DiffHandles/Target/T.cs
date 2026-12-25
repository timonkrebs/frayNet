namespace Diff;
public static class T
{
    // A step is encoded as "thread op flags handle handle ..." with ints. op: 0 WaitOne, 1 WaitAny, 2 WaitAll, 3 SignalAndWait, 4 Signal, 5 Reset/Release(2), 6 End, 7 Interrupt(thread)
    // flags: 1 = timeout 0 (else infinite), 2 = interrupt self first
    static readonly ManualResetEvent Always = new(true);
    static readonly bool Windows = OperatingSystem.IsWindows();
    static WaitHandle Create(char kind, string name) => kind switch
    {
        'm' => new Mutex(), 'n' => new Mutex(false, name), 'a' => new AutoResetEvent(false), 'A' => new AutoResetEvent(true),
        'r' => new ManualResetEvent(false), 'R' => new ManualResetEvent(true), 'e' => new EventWaitHandle(false, EventResetMode.AutoReset),
        's' => new Semaphore(0, 2), 'S' => new Semaphore(1, 2), _ => throw new Exception("kind"),
    };
    static string Perform(int op, int flags, WaitHandle[] h)
    {
        var timeout = (flags & 1) != 0 ? 0 : -1;
        try
        {
            if ((flags & 2) != 0) Thread.CurrentThread.Interrupt();
            switch (op)
            {
                case 0: return h[0].WaitOne(timeout).ToString();
                case 1: return WaitHandle.WaitAny(h, timeout).ToString();
                // On Unix, .NET forgets to report an abandoned mutex if the thread had to wait for another of the handles.
                case 2: try { return WaitHandle.WaitAll(h, timeout).ToString(); } catch (AbandonedMutexException e) when (!Windows && e.MutexIndex == -1 && e.Mutex == null) { return "True"; }
                case 3: return WaitHandle.SignalAndWait(h[0], h[1], timeout, false).ToString();
                case 4: switch (h[0]) { case Mutex m: m.ReleaseMutex(); return "released"; case Semaphore s: return s.Release().ToString(); default: return ((EventWaitHandle)h[0]).Set().ToString(); }
                case 5: switch (h[0]) { case Mutex m: m.ReleaseMutex(); return "released"; case Semaphore s: return s.Release(2).ToString(); default: return ((EventWaitHandle)h[0]).Reset().ToString(); }
                default: throw new Exception("op");
            }
        }
        catch (AbandonedMutexException e) { return $"Abandoned({e.MutexIndex},{(e.Mutex == null ? "-" : Array.IndexOf(h, e.Mutex).ToString())})"; }
        catch (Exception e) when (e.GetType().Namespace.StartsWith("System")) { return e.GetType().Name; }
    }
    // An interrupt that is still pending must not reach the harness.
    static string Pending() { try { Always.WaitOne(0); return ""; } catch (ThreadInterruptedException) { return "!"; } }
    public static string Run(string kinds, int threads, int[][] steps, int settleMs, bool controlled, string name)
    {
        var handles = kinds.Select(k => Create(k, name)).ToArray();
        var go = Enumerable.Range(0, threads).Select(_ => new SemaphoreSlim(0)).ToArray();
        var current = new int[threads][]; var busy = new int[threads]; var ended = new bool[threads];
        var logs = Enumerable.Range(0, threads).Select(_ => new List<string>()).ToArray();
        var never = new SemaphoreSlim(0);
        var workers = new Thread[threads];
        // Some waits do not end with an interrupt: on Windows those of SignalAndWait since .NET 11, elsewhere those for a named mutex, since .NET 11 only on Linux with x64.
        bool GoesOn(int[] step) => Windows ? step[1] == 3 && Environment.Version.Major >= 11 : !(Environment.Version.Major >= 11 && !(OperatingSystem.IsLinux() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64)) && step[1] switch { 3 => kinds[step[4]] == 'n', 6 => false, _ => step.Length == 4 && kinds[step[3]] == 'n' };
        for (var i = 0; i < threads; i++)
        {
            var me = i;
            workers[i] = new Thread(() =>
            {
                while (true)
                {
                    while (true) { try { go[me].Wait(); break; } catch (ThreadInterruptedException) when (!controlled) { } }
                    var step = current[me];
                    if (step[1] == 6) { Volatile.Write(ref busy[me], 0); return; }
                    var result = Perform(step[1], step[2], step.Skip(3).Select(x => handles[x]).ToArray()) + Pending();
                    logs[me].Add($"{Array.IndexOf(steps, step)}:{result}");
                    Volatile.Write(ref busy[me], 0);
                }
            }) { IsBackground = true };
            workers[i].Start();
        }
        void Settle()
        {
            if (controlled) { never.Wait(10_000); return; } // longer than what may overtake a running thread
            if (settleMs > 1) Thread.Sleep(settleMs);
            for (var calm = 0; calm < 3;)
            {
                Thread.Sleep(settleMs > 1 ? 1 : 0); Thread.SpinWait(3000);
                var ok = true;
                // .NET 11 does not always show such a wait in the state of the thread.
                for (var i = 0; i < threads; i++) if (Volatile.Read(ref busy[i]) == 1 && !ended[i] && GoesOn(current[i])) Thread.Sleep(2);
                for (var i = 0; i < threads; i++) if (Volatile.Read(ref busy[i]) == 1 && (ended[i] || !GoesOn(current[i])) && (workers[i].ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0) ok = false;
                calm = ok ? calm + 1 : 0;
            }
        }
        foreach (var step in steps)
        {
            var t = step[0];
            if (ended[t]) continue;
            if (step[1] == 7)
            {
                if (busy[t] == 0) continue; // only threads that wait for a handle
                workers[t].Interrupt();
                Settle();
                continue;
            }
            if (busy[t] == 1) continue; // still waits
            if (step[1] == 6) ended[t] = true;
            current[t] = step; busy[t] = 1; go[t].Release();
            if (step[1] == 6 && !controlled) workers[t].Join();
            Settle();
        }
        // Who still waits; then end them all.
        var waiting = string.Join("", busy.Select(b => b.ToString()));
        for (var round = 0; ended.Contains(false) && round < 20; round++)
        {
            for (var i = 0; i < threads; i++)
            {
                if (busy[i] == 0 || ended[i]) continue;
                if (!GoesOn(current[i])) workers[i].Interrupt();
                else if (handles[current[i][^1]] is EventWaitHandle e) e.Set();
                else if (handles[current[i][^1]] is Semaphore s) { try { s.Release(); } catch (SemaphoreFullException) { } }
                else continue; // The mutex becomes free when its owner ends.
                Settle();
            }
            for (var i = 0; i < threads; i++) if (busy[i] == 0 && !ended[i]) { ended[i] = true; current[i] = new[] { i, 6, 0 }; busy[i] = 1; go[i].Release(); workers[i].Join(); Settle(); }
        }
        if (ended.Contains(false)) return "STUCK";
        // What is left.
        var state = string.Join(",", handles.Select(h => Perform(0, 1, new[] { h })));
        foreach (var h in handles) if (h is Mutex m) { try { while (true) m.ReleaseMutex(); } catch (Exception e) when (e is ApplicationException or InvalidOperationException) { } }
        foreach (var h in handles) h.Dispose();
        return string.Join(" | ", logs.Select(l => string.Join(" ", l))) + $" # waiting {waiting} # left {state}";
    }
}
