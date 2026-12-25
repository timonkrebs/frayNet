using System.Diagnostics;
using Fray;
using Fray.Core;

// Random loop-free programs over the wrapper primitives. Any hang or FrayInternalException is an engine defect.
var from = int.Parse(args[0]); var seconds = int.Parse(args[1]); var only = args.Length > 2 ? int.Parse(args[2]) : -1;
var sw = Stopwatch.StartNew(); int programs = 0; var kinds = new Dictionary<string, (int n, string ex)>();
for (var p = only >= 0 ? only : from; sw.Elapsed.TotalSeconds < seconds; p++)
{
    var g = new Random(p); var prog = Prog.Make(g);
    var cfg = new FrayConfiguration
    {
        Iterations = 25, Seed = p, IterationTimeoutMs = 1200, MaxScheduledSteps = 4000,
        Scheduler = (SchedulerKind)new[] { 0, 2, 3, 4 }[g.Next(4)], AllowSpuriousWakeups = g.Next(2) == 0, AbortThreadsAfterMainExit = g.Next(3) > 0,
        ExploreMode = g.Next(2) == 0,
    };
    if (g.Next(3) == 0) { cfg.IgnoreTimedBlock = false; cfg.VirtualClock = true; }
    var r = FrayTestRunner.Run(prog.Run, cfg); programs++;
    string k = null;
    if (r.ErrorReport != null && r.ErrorReport.Contains("did not finish")) k = "HANG after " + (r.BugFound is FrayInternalException ? "nothing (clean run)" : r.BugFound.GetType().Name);
    else if (r.BugFound is FrayInternalException e) k = "INTERNAL " + new string(e.Message.Split('\n')[0].Where(c => !char.IsDigit(c)).ToArray());
    else if (r.BugFound is SynchronizationLockException) k = "FALSE BUG SynchronizationLockException (locks are always paired)";
    else if (r.BugFound is NullReferenceException or InvalidCastException or KeyNotFoundException or IndexOutOfRangeException or ArgumentException) k = "ENGINE EXCEPTION " + r.BugFound.GetType().Name;
    if (k != null) { if (k.Length > 110) k = k[..110]; kinds.TryGetValue(k, out var v); kinds[k] = (v.n + 1, v.ex ?? $"program {p}: {cfg.Scheduler} spurious={cfg.AllowSpuriousWakeups} abort={cfg.AbortThreadsAfterMainExit} virtual={cfg.VirtualClock}\n{prog}\n{r.ErrorReport}"); }
    if (only >= 0) break;
}
Console.WriteLine($"{programs} programs");
foreach (var (k, v) in kinds.OrderByDescending(x => x.Value.n)) { Console.WriteLine($"## {v.n} x {k}"); if (only >= 0 || Environment.GetEnvironmentVariable("EX") == "1") Console.WriteLine(v.ex); else Console.WriteLine("   e.g. " + v.ex.Split('\n')[0]); }
Environment.Exit(0);

abstract record Op { public abstract void Do(Env e); }
sealed record LockOp(int M, List<Op> Body) : Op { public override void Do(Env e) { FrayMonitor.Enter(e.Mon[M]); if (Env.NoFinally) { foreach (var o in Body) o.Do(e); FrayMonitor.Exit(e.Mon[M]); return; } try { foreach (var o in Body) o.Do(e); } finally { FrayMonitor.Exit(e.Mon[M]); } } public override string ToString() => $"lock{M}{{{string.Join("; ", Body)}}}"; }
sealed record WaitOp(int M, int T) : Op { public override void Do(Env e) { if (T < 0) FrayMonitor.Wait(e.Mon[M]); else FrayMonitor.Wait(e.Mon[M], T); } public override string ToString() => $"wait{M}({T})"; }
sealed record PulseOp(int M, bool All) : Op { public override void Do(Env e) { if (All) FrayMonitor.PulseAll(e.Mon[M]); else FrayMonitor.Pulse(e.Mon[M]); } public override string ToString() => $"pulse{(All ? "All" : "")}{M}"; }
sealed record RwOp(bool W, List<Op> Body) : Op { public override void Do(Env e) { if (W) e.Rw.EnterWriteLock(); else e.Rw.EnterReadLock(); if (Env.NoFinally) { foreach (var o in Body) o.Do(e); if (W) e.Rw.ExitWriteLock(); else e.Rw.ExitReadLock(); return; } try { foreach (var o in Body) o.Do(e); } finally { if (W) e.Rw.ExitWriteLock(); else e.Rw.ExitReadLock(); } } public override string ToString() => $"{(W ? "write" : "read")}{{{string.Join("; ", Body)}}}"; }
sealed record SemOp(int K) : Op { public override void Do(Env e) { if (K == 0) e.Sem.Acquire(); else if (K == 1) e.Sem.Release(); else e.Sem.TryAcquire(); } public override string ToString() => K == 0 ? "sem.Acquire" : K == 1 ? "sem.Release" : "sem.Try"; }
sealed record LatchOp(int K) : Op { public override void Do(Env e) { if (K == 0) e.Latch.Signal(); else if (K == 1) e.Latch.Wait(20); else e.Latch.Wait(); } public override string ToString() => $"latch{K}"; }
sealed record CondOp(int K, int T) : Op { public override void Do(Env e) { e.L.Lock(); if (Env.NoFinally) { if (K == 0) e.C.Await(T); else if (K == 1) e.C.Signal(); else e.C.SignalAll(); e.L.Unlock(); return; } try { if (K == 0) e.C.Await(T); else if (K == 1) e.C.Signal(); else e.C.SignalAll(); } finally { e.L.Unlock(); } } public override string ToString() => $"cond{K}({T})"; }
sealed record SleepOp(int T) : Op { public override void Do(Env e) => FrayThread.Sleep(T); public override string ToString() => $"sleep{T}"; }
sealed record WriteOp : Op { public override void Do(Env e) => e.X.Value = e.X.Value + 1; public override string ToString() => "x++"; }
sealed record IntOp(int I) : Op { public override void Do(Env e) { var t = e.T[I]; t?.Interrupt(); } public override string ToString() => $"interrupt{I}"; }
sealed record TryOp(List<Op> Body) : Op { public override void Do(Env e) { try { foreach (var o in Body) o.Do(e); } catch (Exception) { } } public override string ToString() => $"try{{{string.Join("; ", Body)}}}"; }
sealed record ThrowOp : Op { public override void Do(Env e) => throw new ApplicationException("injected"); public override string ToString() => "throw"; }
sealed class Env { public static readonly bool Swallow = Environment.GetEnvironmentVariable("SWALLOW") == "1", Hot = Environment.GetEnvironmentVariable("HOT") == "1"; public static readonly bool NoFinally = Environment.GetEnvironmentVariable("NOFINALLY") == "1"; public object[] Mon = { new(), new() }; public FraySemaphore Sem = new(1); public FrayCountdownEvent Latch = new(2); public FrayLock L = new(); public FrayCondition C; public FrayReaderWriterLock Rw = new(); public FrayShared<int> X = new(0); public FrayThread[] T; public Env() { C = L.NewCondition(); } }
sealed class Prog
{
    List<Op>[] _th; List<Op> _main; bool[] _join;
    public static Prog Make(Random g)
    {
        var n = g.Next(2, 5); var bugs = g.Next(2) == 0; var ints = g.Next(3) == 0;
        List<Op> Body(int depth, int held, bool rw) { var l = new List<Op>(); for (var i = g.Next(1, 4); i > 0; i--) l.Add(One(depth, held, rw)); return l; }
        Op One(int d, int held, bool rw)
        {
            if (Env.Swallow && d < 3 && g.Next(6) == 0) return new TryOp(Body(d + 1, held, rw));
            // HOT=1: almost only monitors, waits, pulses and exceptions.
            if (Env.Hot) { var h = g.Next(20); if (h < 6) return d >= 2 ? new WriteOp() : new Func<Op>(() => { var m = g.Next(2); return new LockOp(m, Body(d + 1, held | (1 << m), rw)); })(); if (h < 14 && held != 0) { var m = held == 3 ? g.Next(2) : held - 1; return h < 10 ? new WaitOp(m, g.Next(4) == 0 ? g.Next(1, 50) : -1) : new PulseOp(m, g.Next(2) == 0); } if (h < 17) return new ThrowOp(); }
            switch (g.Next(bugs ? 15 : 14))
            {
                case 0: case 1: { if (d >= 2) return new WriteOp(); var m = g.Next(2); return new LockOp(m, Body(d + 1, held | (1 << m), rw)); }
                case 2: case 3: { if (held == 0) return new WriteOp(); var m = held == 3 ? g.Next(2) : held - 1; return new WaitOp(m, g.Next(2) == 0 ? -1 : g.Next(1, 50)); }
                case 4: { if (held == 0) return new SleepOp(g.Next(1, 30)); var m = held == 3 ? g.Next(2) : held - 1; return new PulseOp(m, g.Next(2) == 0); }
                case 5: { if (rw || d >= 2) return new WriteOp(); return new RwOp(g.Next(2) == 0, Body(d + 1, held, true)); }
                case 6: return new SemOp(0); case 7: return new SemOp(1); case 8: return new SemOp(2);
                case 9: return new LatchOp(g.Next(3)); case 10: return new CondOp(g.Next(3), g.Next(2) == 0 ? -1 : g.Next(1, 40));
                case 11: return new SleepOp(g.Next(0, 40)); case 12: return new WriteOp();
                case 13: return ints ? new IntOp(g.Next(n)) : new WriteOp();
                default: return new ThrowOp();
            }
        }
        return new Prog { _th = Enumerable.Range(0, n).Select(_ => Body(0, 0, false)).ToArray(), _main = Body(0, 0, false), _join = Enumerable.Range(0, n).Select(_ => g.Next(4) > 0).ToArray() };
    }
    public void Run()
    {
        var e = new Env { T = new FrayThread[_th.Length] };
        for (var i = 0; i < _th.Length; i++) { var ops = _th[i]; e.T[i] = new FrayThread(() => { foreach (var o in ops) o.Do(e); }); e.T[i].Start(); }
        foreach (var o in _main) o.Do(e);
        for (var i = 0; i < _th.Length; i++) if (_join[i]) e.T[i].Join();
    }
    public override string ToString() => string.Join("\n", _th.Select((t, i) => $"  T{i}{(_join[i] ? "" : " (not joined)")}: {string.Join("; ", t)}")) + "\n  main: " + string.Join("; ", _main);
}
