using System.Collections.Concurrent;
using System.Threading.Channels;
namespace Diff6;

public sealed class E1 : Exception { public E1(string m) : base(m) { } }

/// What the steps of a program use. A step is "thread op a b".
abstract class Subject
{
    protected readonly CancellationTokenSource[] Sources = { new(), new() };
    public abstract string Perform(int step, int op, int a, int b);
    /// What is visible from outside when nobody does anything.
    public abstract string State();
    /// Results of asynchronous operations that have completed since the last call.
    public virtual string Poll() => "";
    /// Not while others are waiting.
    public virtual bool NeedsPeace(int op) => false;
    protected static string Try(Func<string> action)
    {
        try { return action(); }
        catch (Exception e) when (e.GetType().Namespace.StartsWith("System") || e is E1) { return Describe(e); }
    }
    public static bool Free;
    public static string Describe(Exception e) => e is ObjectDisposedException && Free ? e.GetType().Name : e.InnerException == null ? $"{e.GetType().Name}({e.Message})" : $"{e.GetType().Name}<{Describe(e.InnerException)}>";
    protected static string Do(Action action) { action(); return "ok"; }
}

sealed class Blocking : Subject
{
    readonly BlockingCollection<int>[] c;
    public Blocking(int v)
    {
        BlockingCollection<int> Create(int capacity, int kind)
        {
            IProducerConsumerCollection<int> items = kind switch { 0 => new ConcurrentQueue<int>(), 1 => new ConcurrentStack<int>(), _ => new ConcurrentQueue<int>() };
            return capacity == 0 ? new BlockingCollection<int>(items) : new BlockingCollection<int>(items, capacity);
        }
        c = new[] { Create(v % 3, v / 3 % 3), Create((v + 1) % 3, v / 3 % 3) };
    }
    public override bool NeedsPeace(int op) => op == 19;
    public override string Perform(int step, int op, int a, int b) => Try(() =>
    {
        var x = c[b % 2]; int item;
        switch (op)
        {
            case 0: case 1: case 2: return Do(() => x.Add(step));
            case 3: return x.TryAdd(step, 0).ToString();
            case 4: return x.TryAdd(step).ToString();
            case 5: case 6: case 7: return x.Take().ToString();
            case 8: return x.TryTake(out item, 0) + " " + item;
            case 9: return Do(x.CompleteAdding);
            case 10: return BlockingCollection<int>.TakeFromAny(c, out item) + " " + item;
            case 11: return BlockingCollection<int>.AddToAny(c, step).ToString();
            case 12: return BlockingCollection<int>.TryTakeFromAny(c, out item, 0) + " " + item;
            case 13: return BlockingCollection<int>.TryAddToAny(c, step, 0).ToString();
            case 14: return x.Take(Sources[a % 2].Token).ToString();
            case 15: return Do(() => x.Add(step, Sources[a % 2].Token));
            case 16: return Do(() => Sources[a % 2].Cancel());
            case 17: { var s = ""; foreach (var i in x.GetConsumingEnumerable()) { s += i + ";"; if (s.Length > 2) break; } return "each " + s; }
            case 18: return string.Join(";", x.ToArray());
            case 19: return a < 6 ? "" : Do(x.Dispose);
            case 20: return BlockingCollection<int>.TakeFromAny(c, out item, Sources[a % 2].Token) + " " + item;
            case 21: return x.TryTake(out item, Timeout.Infinite) + " " + item;
            default: return x.TryAdd(step, Timeout.Infinite, Sources[a % 2].Token).ToString();
        }
    });
    public override string State() => string.Join("|", c.Select(x => Try(() => $"{x.Count},{x.IsAddingCompleted},{x.IsCompleted}")));
}

sealed class Channels : Subject
{
    readonly Channel<int> c; readonly bool single; readonly ConcurrentQueue<int> dropped = new();
    readonly List<(int Step, bool Read, Func<bool> Done, Func<string> Result)> pending = new();
    public Channels(int v)
    {
        single = v / 8 % 2 == 1;
        var full = (v % 8) switch { 3 => BoundedChannelFullMode.DropWrite, 4 => BoundedChannelFullMode.DropOldest, 5 => BoundedChannelFullMode.DropNewest, _ => BoundedChannelFullMode.Wait };
        Channel<int> Unbounded() => Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = single });
        c = (v % 8) switch
        {
            0 => Unbounded(),
#if NET9_0_OR_GREATER
            6 => Channel.CreateUnboundedPrioritized(new UnboundedPrioritizedChannelOptions<int> { SingleReader = single, Comparer = Comparer<int>.Create((x, y) => y.CompareTo(x)) }),
#endif
#if NET10_0_OR_GREATER
            7 => Channel.CreateBounded<int>(new BoundedChannelOptions(0) { SingleReader = single }),
#endif
            _ when v % 8 > 5 => Unbounded(),
            _ => Channel.CreateBounded<int>(new BoundedChannelOptions(v % 8 is 2 or 4 ? 2 : 1) { FullMode = full, SingleReader = single }, dropped.Enqueue),
        };
    }
    string Add<TResult>(int step, bool read, ValueTask<TResult> t) { lock (pending) pending.Add((step, read, () => t.IsCompleted, () => t.Result + "")); return ""; }
    string Add(int step, ValueTask t) { lock (pending) pending.Add((step, false, () => t.IsCompleted, () => Do(() => t.GetAwaiter().GetResult()))); return ""; }
    public override string Perform(int step, int op, int a, int b) => Try(() =>
    {
        var token = Sources[a % 2].Token; int item;
        // The real one supports only one reader at a time then.
        if (single && Free && Thread.CurrentThread.Name != "0" && op is >= 7 and <= 13) op = 0;
        if (single && op is >= 8 and <= 12) lock (pending) if (pending.Any(p => p.Read)) return "busy";
        switch (op)
        {
            case 0: case 1: return c.Writer.TryWrite(step).ToString();
            case 2: case 3: return Add(step, c.Writer.WriteAsync(step));
            case 4: return Add(step, c.Writer.WriteAsync(step, token));
            case 5: return Add(step, false, c.Writer.WaitToWriteAsync());
            case 6: return Add(step, false, c.Writer.WaitToWriteAsync(token));
            case 7: return c.Reader.TryRead(out item) + " " + item;
            case 8: case 9: return Add(step, true, c.Reader.ReadAsync());
            case 10: return Add(step, true, c.Reader.ReadAsync(token));
            case 11: return Add(step, true, c.Reader.WaitToReadAsync());
            case 12: return Add(step, true, c.Reader.WaitToReadAsync(token));
            case 13: return c.Reader.TryPeek(out item) + " " + item;
            case 14: return a < 6 ? c.Writer.TryComplete().ToString() : a < 9 ? c.Writer.TryComplete(new E1("closed")).ToString() : Do(() => c.Writer.Complete());
            case 15: return Do(() => Sources[a % 2].Cancel());
            default: return c.Writer.TryWrite(step).ToString();
        }
    });
    public override string Poll()
    {
        lock (pending)
        {
            var done = pending.Where(p => p.Done()).OrderBy(p => p.Step).ToArray(); pending.RemoveAll(p => done.Contains(p));
            return string.Join(" ", done.Select(p => $"{p.Step}={Try(p.Result)}"));
        }
    }
    public override string State() => (c.Reader.CanCount ? c.Reader.Count + "" : "-") + " " + c.Reader.Completion.Status + " " + string.Join(";", dropped);
}

sealed class ReaderWriter : Subject
{
    readonly ReaderWriterLockSlim l;
    public ReaderWriter(int v) => l = new ReaderWriterLockSlim(v % 2 == 0 ? LockRecursionPolicy.NoRecursion : LockRecursionPolicy.SupportsRecursion);
    public override bool NeedsPeace(int op) => op == 12;
    public override string Perform(int step, int op, int a, int b) => Try(() => op switch
    {
        0 => Do(l.EnterReadLock), 1 or 9 => Do(l.ExitReadLock), 2 => Do(l.EnterWriteLock), 3 or 10 => Do(l.ExitWriteLock),
        4 => Do(l.EnterUpgradeableReadLock), 5 or 11 => Do(l.ExitUpgradeableReadLock), 6 => l.TryEnterReadLock(0).ToString(),
        7 => l.TryEnterWriteLock(0).ToString(), 8 => l.TryEnterUpgradeableReadLock(0).ToString(), _ => a < 9 ? "" : Do(l.Dispose),
    }) + $" r{l.RecursiveReadCount}w{l.RecursiveWriteCount}u{l.RecursiveUpgradeCount}{(l.IsReadLockHeld ? "R" : "")}{(l.IsWriteLockHeld ? "W" : "")}{(l.IsUpgradeableReadLockHeld ? "U" : "")}";
    public override string State() => $"{l.CurrentReadCount} {l.WaitingReadCount} {l.WaitingWriteCount} {l.WaitingUpgradeCount}";
}

sealed class Barriers : Subject
{
    readonly Barrier l; readonly List<string> phases = new();
    public Barriers(int v) => l = new Barrier(v % 4, (v / 4 % 3) switch
    {
        0 => null, 1 => x => phases.Add($"{x.CurrentPhaseNumber}/{x.ParticipantsRemaining}"),
        _ => x => { phases.Add($"{x.CurrentPhaseNumber}"); if (x.CurrentPhaseNumber % 2 == 1) throw new E1("phase"); },
    });
    public override bool NeedsPeace(int op) => op == 12;
    public override string Perform(int step, int op, int a, int b) => Try(() => op switch
    {
        0 or 1 or 2 or 3 => Do(l.SignalAndWait), 4 => l.SignalAndWait(0).ToString(), 5 => l.AddParticipant().ToString(), 6 => Do(l.RemoveParticipant),
        7 => l.AddParticipants(2).ToString(), 8 => Do(() => l.RemoveParticipants(2)), 9 or 10 => Do(() => l.SignalAndWait(Sources[a % 2].Token)),
        11 => Do(() => Sources[a % 2].Cancel()), _ => a < 9 ? "" : Do(l.Dispose),
    });
    public override string State() => Try(() => $"{l.CurrentPhaseNumber} {l.ParticipantCount} {l.ParticipantsRemaining}") + " " + string.Join(";", phases);
}

sealed class Countdowns : Subject
{
    readonly CountdownEvent l;
    public Countdowns(int v) => l = new CountdownEvent(v % 4);
    public override bool NeedsPeace(int op) => op == 15;
    public override string Perform(int step, int op, int a, int b) => Try(() => op switch
    {
        0 or 1 or 2 => l.Signal().ToString(), 3 => l.Signal(2).ToString(), 4 => Do(l.AddCount), 5 => l.TryAddCount(2).ToString(), 6 => Do(l.Reset), 7 => Do(() => l.Reset(2)),
        8 or 9 or 10 => Do(l.Wait), 11 => l.Wait(0).ToString(), 12 => Do(() => l.Wait(Sources[a % 2].Token)), 13 => Do(() => Sources[a % 2].Cancel()),
        14 => l.WaitHandle.WaitOne(a % 2 == 0 ? 0 : -1).ToString(), _ => a < 9 ? "" : Do(l.Dispose),
    });
    public override string State() => $"{l.CurrentCount} {l.InitialCount} {l.IsSet}";
}

public static class T
{
    public const int Kinds = 5;
    public static int Ops(int kind) => kind switch { 0 => 23, 1 => 17, 2 => 13, 3 => 13, 4 => 16, _ => Par.Ops };
    static readonly ManualResetEvent Always = new(true);

    /// program: kind variant threads free, then the steps. In reality, delay is what the threads do between two steps.
    public static string Run(int[] program, int settleMs, bool controlled, int delay)
    {
        if (program[0] == 5) return Par.Run(program.Skip(4).Chunk(4).ToArray());
        var threads = program[2]; var free = Subject.Free = program[3] == 1;
        Subject subject = program[0] switch { 0 => new Blocking(program[1]), 1 => new Channels(program[1]), 2 => new ReaderWriter(program[1]), 3 => new Barriers(program[1]), _ => new Countdowns(program[1]) };
        var steps = program.Skip(4).Chunk(4).ToArray();
        var go = Enumerable.Range(0, threads).Select(_ => new SemaphoreSlim(0)).ToArray();
        var current = new int[threads][]; var busy = new int[threads]; var ended = new bool[threads];
        var logs = Enumerable.Range(0, threads).Select(_ => new List<string>()).ToArray();
        var never = new SemaphoreSlim(0); var log = new List<string>(); var start = new ManualResetEventSlim();
        string Perform(int i) { var s = steps[i]; var r = subject.Perform(i, s[1], s[2], s[3]); return $"{i}:{r}"; }
        var workers = new Thread[threads];
        for (var i = 0; i < threads; i++)
        {
            var me = i;
            workers[i] = new Thread(() =>
            {
                if (free)
                {
                    var random = new Random(delay * 31 + me); var mine = logs[me];
                    var my = Enumerable.Range(0, steps.Length).Where(k => steps[k][0] == me).Select(k => (k, steps[k][1], steps[k][2], steps[k][3])).ToArray();
                    if (!controlled) while (!start.IsSet) { }
                    else start.Wait();
                    foreach (var (k, op, a, b) in my)
                    {
                        if (!controlled) Thread.SpinWait(random.Next(delay));
                        mine.Add($"{k}:{subject.Perform(k, op, a, b)}");
                    }
                    Volatile.Write(ref busy[me], 0); ended[me] = true;
                    return;
                }
                while (true)
                {
                    while (true) { try { go[me].Wait(); break; } catch (ThreadInterruptedException) when (!controlled) { } }
                    var step = current[me];
                    if (step == null) { Volatile.Write(ref busy[me], 0); return; }
                    logs[me].Add(Perform(Array.IndexOf(steps, step)));
                    Volatile.Write(ref busy[me], 0);
                }
            }) { IsBackground = true, Name = i + "" };
            if (free) busy[i] = 1;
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
                for (var i = 0; i < threads; i++) if (Volatile.Read(ref busy[i]) == 1 && (workers[i].ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0) ok = false;
                calm = ok ? calm + 1 : 0;
            }
        }
        void Log(string what)
        {
            var done = string.Join(" ", logs.SelectMany(l => l).Append(subject.Poll()).Where(x => x != "")); foreach (var l in logs) l.Clear();
            log.Add($"{what}{done} ({subject.State()})");
        }
        if (free)
        {
            start.Set(); Settle();
            // A thread that missed that its phase is over looks again after 100 ms.
            if (!controlled && busy.Contains(1)) { /* Before .NET 11, a thread sleeps before the lock counts it as waiting. */ Thread.Sleep(program[0] == 3 ? 130 : program[0] == 2 ? 60 : 15); Settle(); }
            Log("");
        }
        else foreach (var step in steps)
        {
            var t = step[0];
            if (step[1] == 99)
            {
                if (busy[t] == 0) continue;
                workers[t].Interrupt(); Settle(); Log("!"); continue;
            }
            if (busy[t] == 1 || (subject.NeedsPeace(step[1]) && busy.Contains(1))) continue;
            current[t] = step; busy[t] = 1; go[t].Release(); Settle(); Log("");
        }
        log.Add("waiting " + string.Join("", busy));
        for (var round = 0; round < 40 && busy.Contains(1); round++) for (var i = 0; i < threads; i++) if (Volatile.Read(ref busy[i]) == 1) { workers[i].Interrupt(); Settle(); }
        if (!free) for (var i = 0; i < threads; i++) if (busy[i] == 0) { current[i] = null; busy[i] = 1; go[i].Release(); workers[i].Join(); }
        return string.Join("\n    ", log);
    }
}
