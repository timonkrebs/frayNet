// What others can see of a thread that really has to wait: its state, whether .NET counts it as a contention, how
// long it takes until it shows, and how long the thread needs to come back after it could go on.
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;

static class P
{
    static double Us(long ticks) => ticks * 1e6 / Stopwatch.Frequency;

    static string Stats(List<double> values)
    {
        values.Sort();
        double At(double p) => values[Math.Min(values.Count - 1, (int)(values.Count * p))];
        return $"median {At(0.5),7:F0}  90% {At(0.9),7:F0}  99% {At(0.99),7:F0}  max {values[^1],7:F0} us";
    }

    /// <param name="hold">Called by the holder before the other thread comes.</param>
    /// <param name="wait">Has to wait until the holder has called release.</param>
    static void Measure(string name, int rounds, Func<(Action hold, Action wait, Action release)> create)
    {
        var visible = new List<double>();
        var back = new List<double>();
        var states = new Dictionary<string, int>();
        var contentions = 0L;
        var notSeen = 0;
        for (var round = 0; round < rounds; round++)
        {
            var (hold, wait, release) = create();
            hold();
            long begin = 0, end = 0;
            var ready = false;
            var thread = new Thread(() =>
            {
                Volatile.Write(ref ready, true);
                Volatile.Write(ref begin, Stopwatch.GetTimestamp());
                wait();
                Volatile.Write(ref end, Stopwatch.GetTimestamp());
            }) { IsBackground = true };
            var before = Monitor.LockContentionCount;
            thread.Start();
            while (!Volatile.Read(ref ready)) Thread.Yield();
            var watch = Stopwatch.StartNew();
            var seen = 0L;
            while (watch.ElapsedMilliseconds < 20)
            {
                if ((thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0)
                {
                    seen = Stopwatch.GetTimestamp();
                    break;
                }
                Thread.SpinWait(20);
            }
            if (seen != 0) visible.Add(Us(seen - Volatile.Read(ref begin))); else notSeen++;
            // It must really wait by now.
            Thread.Sleep(1);
            var state = thread.ThreadState.ToString();
            states[state] = states.GetValueOrDefault(state) + 1;
            contentions += Monitor.LockContentionCount - before;
            if (Volatile.Read(ref end) != 0) states["(did not wait)"] = states.GetValueOrDefault("(did not wait)") + 1;
            var start = Stopwatch.GetTimestamp();
            release();
            while (Volatile.Read(ref end) == 0) Thread.SpinWait(10);
            back.Add(Us(Volatile.Read(ref end) - start));
            thread.Join();
        }
        Console.WriteLine($"{name,-22} {string.Join(", ", states.Select(s => $"{s.Key} x{s.Value}")),-44} contentions {contentions / (double)rounds:F2}  not seen {notSeen}");
        if (visible.Count > 0) Console.WriteLine($"{"",-22}   shows after    {Stats(visible)}");
        Console.WriteLine($"{"",-22}   back after     {Stats(back)}");
    }

    static int _typeNumber, _nextType;
    static readonly ManualResetEventSlim[] TypeGates = Enumerable.Range(0, 64).Select(_ => new ManualResetEventSlim()).ToArray();
    static readonly ManualResetEventSlim[] TypeStarted = Enumerable.Range(0, 64).Select(_ => new ManualResetEventSlim()).ToArray();

    struct N0; struct N1; struct N2; struct N3; struct N4; struct N5; struct N6; struct N7; struct N8; struct N9;

    static class Slow<T>
    {
        public static int Value;
        static Slow()
        {
            var i = Volatile.Read(ref _typeNumber);
            TypeStarted[i].Set();
            TypeGates[i].Wait();
            Value = 1;
        }
        [MethodImpl(MethodImplOptions.NoInlining)] public static int Get() => Value;
    }

    static readonly Func<int>[] Types =
        [Slow<N0>.Get, Slow<N1>.Get, Slow<N2>.Get, Slow<N3>.Get, Slow<N4>.Get, Slow<N5>.Get, Slow<N6>.Get, Slow<N7>.Get, Slow<N8>.Get, Slow<N9>.Get];

    static void Main(string[] args)
    {
        var rounds = args.Length > 0 ? int.Parse(args[0]) : 200;
        Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}, {Environment.ProcessorCount} processors");
        for (var warmUp = 0; warmUp < 2; warmUp++)
        {
            if (warmUp == 0) Console.SetOut(TextWriter.Null);
            else Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            var n = warmUp == 0 ? 5 : rounds;
            Measure("Monitor", n, () => { var o = new object(); return (() => Monitor.Enter(o), () => { lock (o) { } }, () => Monitor.Exit(o)); });
#if NET9_0_OR_GREATER
            Measure("Lock", n, () => { var o = new Lock(); return (() => o.Enter(), () => { lock (o) { } }, () => o.Exit()); });
#endif
            Measure("SemaphoreSlim", n, () => { var o = new SemaphoreSlim(1); return (() => o.Wait(), () => { o.Wait(); o.Release(); }, () => o.Release()); });
            Measure("ManualResetEventSlim", n, () => { var o = new ManualResetEventSlim(); return (() => { }, () => o.Wait(), () => o.Set()); });
            Measure("ManualResetEvent", n, () => { var o = new ManualResetEvent(false); return (() => { }, () => o.WaitOne(), () => o.Set()); });
            Measure("Mutex", n, () => { var o = new Mutex(); return (() => o.WaitOne(), () => { o.WaitOne(); o.ReleaseMutex(); }, () => o.ReleaseMutex()); });
            Measure("RWLS write/write", n, () => { var o = new ReaderWriterLockSlim(); return (() => o.EnterWriteLock(), () => { o.EnterWriteLock(); o.ExitWriteLock(); }, () => o.ExitWriteLock()); });
            Measure("RWLS write/read", n, () => { var o = new ReaderWriterLockSlim(); return (() => o.EnterWriteLock(), () => { o.EnterReadLock(); o.ExitReadLock(); }, () => o.ExitWriteLock()); });
            Measure("Monitor.Wait", n, () => { var o = new object(); var set = false; return (() => { }, () => { lock (o) while (!set) Monitor.Wait(o); }, () => { lock (o) { set = true; Monitor.PulseAll(o); } }); });
            Measure("Task.Wait", n, () => { var o = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); return (() => { }, () => o.Task.Wait(), () => o.SetResult()); });
            Measure("SpinLock", Math.Min(n, 20), () => { var o = new StrongBox<SpinLock>(new SpinLock()); return (() => { var t = false; o.Value.Enter(ref t); }, () => { var t = false; o.Value.Enter(ref t); o.Value.Exit(); }, () => o.Value.Exit()); });
            Measure("Lazy", n, () =>
            {
                var gate = new ManualResetEventSlim(); var inside = new ManualResetEventSlim();
                var o = new Lazy<int>(() => { inside.Set(); gate.Wait(); return 1; });
                return (() => { new Thread(() => _ = o.Value) { IsBackground = true }.Start(); inside.Wait(); }, () => _ = o.Value, gate.Set);
            });
            Measure("pipe (native)", Math.Min(n, 20), () =>
            {
                var server = new AnonymousPipeServerStream(PipeDirection.Out);
                var client = new AnonymousPipeClientStream(PipeDirection.In, server.ClientSafePipeHandle);
                return (() => { }, () => client.ReadByte(), () => { server.WriteByte(1); server.Flush(); });
            });
            if (warmUp == 1)
            {
                Measure("static constructor", Types.Length, () =>
                {
                    var i = _nextType++;
                    Volatile.Write(ref _typeNumber, i);
                    var get = Types[i];
                    return (() => { new Thread(() => get()) { IsBackground = true }.Start(); TypeStarted[i].Wait(); }, () => get(),
                        () => TypeGates[i].Set());
                });
            }
        }
        Costs();
    }

    static void Cost(string name, int times, Action action)
    {
        for (var i = 0; i < Math.Min(times, 2000); i++) action();
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < times; i++) action();
        Console.WriteLine($"{name,-34} {Us(Stopwatch.GetTimestamp() - start) / times,10:F3} us");
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    static void Deep(int depth, Action action) { if (depth == 0) action(); else Deep(depth - 1, action); }

    static void Costs()
    {
        var other = new Thread(() => Thread.Sleep(Timeout.Infinite)) { IsBackground = true };
        other.Start();
        Cost("ThreadState of another thread", 1_000_000, () => _ = other.ThreadState);
        Cost("IsAlive of another thread", 1_000_000, () => _ = other.IsAlive);
        Cost("LockContentionCount", 1_000_000, () => _ = Monitor.LockContentionCount);
        Cost("MemoryBarrierProcessWide", 5_000, Interlocked.MemoryBarrierProcessWide);
        Cost("Thread.Yield", 100_000, () => Thread.Yield());
        Cost("Join(0) of another thread", 100_000, () => other.Join(0));
        Cost("Join(1) of another thread", 100, () => other.Join(1));
        Cost("Thread.Sleep(1)", 100, () => Thread.Sleep(1));
        Deep(20, () => Cost("StackTrace, 20 frames deep", 5_000, () => _ = new StackTrace(false).FrameCount));
        Deep(60, () => Cost("StackTrace, 60 frames deep", 2_000, () => _ = new StackTrace(false).FrameCount));
        Deep(300, () => Cost("StackTrace, 300 frames deep", 500, () => _ = new StackTrace(false).FrameCount));
    }
}
