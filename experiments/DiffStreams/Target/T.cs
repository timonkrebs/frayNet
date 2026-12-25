using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
namespace Diff7;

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

abstract class Async : Subject
{
    readonly List<(int Step, bool Moves, bool Held, bool Raw, Func<bool> Done, Func<string> Result)> pending = new();
    protected readonly List<string> trace = new(); protected readonly AsyncLocal<string> local = new();
    protected readonly TaskCompletionSource<int>[] gates;
    protected Async(Random r) => gates = Enumerable.Range(0, 4).Select(i => new TaskCompletionSource<int>(r.Next(3) == 0 ? TaskCreationOptions.RunContinuationsAsynchronously : TaskCreationOptions.None)).ToArray();
    protected void Trace(string s) { lock (trace) trace.Add(s + "@" + local.Value); }
    protected static bool IsFirst => Thread.CurrentThread.Name == "0";
    protected bool Moving { get { lock (pending) return pending.Any(p => p.Moves); } }
    static async Task<string> Await<T>(ValueTask<T> t) => Show(await t);
    static async Task<string> AwaitPlain<T>(ValueTask<T> t) => Show(await t.ConfigureAwait(false));
    static async Task<string> Await(ValueTask t) { await t; return "ok"; }
    /// way: 0 looks at it from time to time, 1 as a task, 2 and 3 await it, 4 does not use the result at once
    protected string Add<T>(int step, bool moves, int way, ValueTask<T> t)
    {
        if (Free) return (way % 4) switch { 0 => Show(t.AsTask().Result), 1 => Show(t.AsTask().GetAwaiter().GetResult()), 2 => Await(t).GetAwaiter().GetResult(), _ => AwaitPlain(t).Result };
        switch (way % 5)
        {
            case 0: case 4: lock (pending) pending.Add((step, moves, way % 5 == 4, true, () => t.IsCompleted, () => Show(t.Result))); break;
            default: var task = way % 5 == 1 ? ToText(t.AsTask()) : way % 5 == 2 ? Await(t) : AwaitPlain(t); lock (pending) pending.Add((step, moves, false, false, () => task.IsCompleted, () => task.GetAwaiter().GetResult())); break;
        }
        return "";
    }
    static async Task<string> ToText<T>(Task<T> t) => Show(await t);
    protected string AddHere(int step, int way, Func<bool> done, Func<string> result) { lock (pending) pending.Add((step, true, way % 5 == 4, true, done, result)); return ""; }
    protected static string ShowIt<T>(T x) => Show(x);
    /// What somebody sees who does not wait.
    protected string Look() { lock (pending) return string.Concat(pending.Where(p => p.Raw).OrderBy(p => p.Step).Select(p => p.Step + (IsDone(p.Done) ? "+" : "-"))); }
    /// Asks for the result of the first one, whether there is one or not.
    protected string Ask()
    {
        (int Step, bool Moves, bool Held, bool Raw, Func<bool> Done, Func<string> Result) first;
        lock (pending) { first = pending.Where(p => p.Raw).OrderBy(p => p.Step).FirstOrDefault(); }
        if (first.Result == null) return "nobody";
        try { var x = first.Result(); lock (pending) pending.RemoveAll(p => p.Step == first.Step); return $"asked {first.Step}={x}"; }
        catch (Exception e) { if (e is not InvalidOperationException) lock (pending) pending.RemoveAll(p => p.Step == first.Step); return $"asked {first.Step}={e.GetType().Name}"; }
    }
#if NET10_0_OR_GREATER
    static string Show<T>(T x) => Diff7.Library.Tube.Describe(x);
#else
    static string Show<T>(T x) => x + "";
#endif
    protected string Add(int step, bool moves, int way, ValueTask t)
    {
        if (Free) { t.AsTask().GetAwaiter().GetResult(); return "ok"; }
        if (way % 2 == 0) lock (pending) pending.Add((step, moves, false, true, () => t.IsCompleted, () => Do(() => t.GetAwaiter().GetResult())));
        else { var task = Await(t); lock (pending) pending.Add((step, moves, false, false, () => task.IsCompleted, () => task.GetAwaiter().GetResult())); }
        return "";
    }
    static bool IsDone(Func<bool> done) { try { return done(); } catch (InvalidOperationException) { return true; } }
    protected string Release() { lock (pending) { pending.Where(p => p.Held).ToList().ForEach(p => { pending.Remove(p); pending.Add((p.Step, p.Moves, false, p.Raw, p.Done, p.Result)); }); } return "released"; }
    public override string Poll()
    {
        (int Step, bool Moves, bool Held, bool Raw, Func<bool> Done, Func<string> Result)[] done;
        lock (pending) { done = pending.Where(p => !p.Held && IsDone(p.Done)).OrderBy(p => p.Step).ToArray(); pending.RemoveAll(p => done.Contains(p)); }
        return string.Join(" ", done.Select(p => $"{p.Step}={Try(p.Result)}"));
    }
    protected string Traces() { lock (trace) { var s = string.Join(",", trace); trace.Clear(); return s; } }
    public override string State() => Traces();
    protected string Gate(int step, int op, int a) => op switch { 0 or 1 or 2 or 3 => Do(() => gates[op].SetResult(step)), 4 => Do(() => gates[a % 4].SetException(new E1("gate"))), _ => Do(() => gates[a % 4].SetCanceled()) };
}

/// An async iterator that does something random, and whoever uses it.
sealed class Streams : Async
{
    readonly int v; readonly int[] code; readonly IAsyncEnumerable<string> stream; IAsyncEnumerator<string> e;
    public Streams(int v) : this(v, new Random(v)) { }
    Streams(int v, Random r) : base(r)
    {
        this.v = v; code = Enumerable.Range(0, r.Next(1, 9)).Select(_ => r.Next(1000)).ToArray();
        stream = Wrap(Body(1), r.Next(12)); e = stream.GetAsyncEnumerator(Sources[0].Token);
    }
    IAsyncEnumerable<string> Wrap(IAsyncEnumerable<string> s, int way) => way switch
    {
        0 => Pass(s),
#if NET10_0_OR_GREATER
        1 => s.Where(x => x.Length > 0).Select(x => x + "'"),
        2 => s.Select(async (string x, CancellationToken t) => { await Task.Yield(); t.ThrowIfCancellationRequested(); return x + "*"; }),
        3 => s.Take(2).Concat(Body(0)),
        4 => s.SelectMany(x => Body(0)),
#endif
        _ => s,
    };
    async IAsyncEnumerable<string> Pass(IAsyncEnumerable<string> s, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var x in s.WithCancellation(ct).ConfigureAwait(false)) yield return x + "!";
        Trace("passed");
    }
    async IAsyncEnumerable<string> Body(int depth, [EnumeratorCancellation] CancellationToken ct = default)
    {
        Trace("begin" + depth);
        try
        {
            foreach (var x in code)
            {
                var g = gates[x / 10 % 4];
                switch (x % 14)
                {
                    case 0: case 1: case 10: case 11: case 12: case 13: yield return depth + ":" + x; Trace("resumed"); break;
                    case 2: Trace("got " + await g.Task); break;
                    case 3: await Task.Yield(); Trace("yielded"); break;
                    case 4: await ((Task)g.Task).ConfigureAwait(false); Trace("configured"); break;
                    case 5: if (x > 800) throw new E1("body " + x); local.Value = "b" + x; Trace("changed"); break;
                    case 6: Trace("check"); ct.ThrowIfCancellationRequested(); break;
                    case 7: if (depth > 0) await foreach (var i in Body(depth - 1, ct)) yield return "<" + i; break;
                    case 8: await g.Task.WaitAsync(ct); Trace("waited"); break;
                    default: if (x > 800) yield break; Trace("go on " + await new ValueTask<int>(g.Task)); break;
                }
            }
        }
        finally { Trace("finally" + depth); if (v % 3 == 0) { await gates[3].Task; Trace("end" + depth); } }
    }
    public override string Perform(int step, int op, int a, int b) => Try(() =>
    {
        local.Value = "s" + step;
        if (Free && !IsFirst && op is < 5 or > 10) op = op == 11 ? 11 : 5 + op % 6;
        switch (op)
        {
            case 0: case 1: case 2: case 3: return Moving ? "busy" : Add(step, true, a, e.MoveNextAsync());
            case 4: return Moving && a < 9 ? "busy" : Add(step, !Moving, a, e.DisposeAsync());
            case 5: case 6: case 7: case 8: case 9: case 10: return Gate(step, op - 5, a);
            case 11: return a < 6 ? "" : Do(() => Sources[0].Cancel());
            case 12: return Moving ? "busy" : "current " + e.Current;
            case 13: if (Moving) return "busy"; e = stream.GetAsyncEnumerator(Sources[1].Token); return "anew";
            default: return Free ? "blocking " + string.Join(";", e2()) : Release();
        }
    }) + (local.Value == "s" + step ? "" : " LEAKED " + local.Value);
    IEnumerable<string> e2() => stream.ToBlockingEnumerable(Sources[1].Token).Take(3);
}

sealed class Periodic : Async
{
    sealed class Manual : TimeProvider
    {
        TimerCallback c; object s; public TimeSpan Now; public bool IsOver;
        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan due, TimeSpan period) { c = callback; s = state; Now = period; return new T1(this); }
        public void Tick() { if (!IsOver) c(s); }
    }
    sealed class T1 : ITimer
    {
        readonly Manual m; public T1(Manual m) => this.m = m;
        public bool Change(TimeSpan due, TimeSpan period) { m.Now = period; return !m.IsOver; }
        public void Dispose() => m.IsOver = true;
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }
    readonly Manual time = new(); readonly PeriodicTimer t;
    public Periodic(int v) : base(new Random(v)) => t = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
    public override string Perform(int step, int op, int a, int b) => Try(() =>
    {
        if (Free && !IsFirst && op is < 6 or > 9) op = 6 + op % 4;
        switch (op)
        {
            case 0: case 1: case 2: case 3: return Add(step, true, a, t.WaitForNextTickAsync());
            case 4: case 5: return Add(step, true, b, t.WaitForNextTickAsync(Sources[a % 2].Token));
            case 6: case 7: case 8: time.Tick(); return "tick";
            case 9: return a > 7 ? Do(t.Dispose) : Do(Sources[a % 2].Cancel);
            case 10: t.Period = a == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(a); return "ok";
            case 11: return t.Period.ToString();
            default: return Free ? "" : Release();
        }
    });
    public override string State() => Try(() => t.Period + "") + " " + time.Now + " " + time.IsOver;
}

/// A value task whose source belongs to the test.
sealed class Own : Async, IValueTaskSource<int>, IValueTaskSource
{
    ManualResetValueTaskSourceCore<int> core; bool registered;
    public Own(int v) : base(new Random(v)) => core.RunContinuationsAsynchronously = v % 2 == 0;
    public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
    public int GetResult(short token) => core.GetResult(token);
    void IValueTaskSource.GetResult(short token) => core.GetResult(token);
    public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags) => core.OnCompleted(continuation, state, token, flags);
    public override string Perform(int step, int op, int a, int b) => Try(() =>
    {
        if (Free && !IsFirst && op is < 3 or > 5) op = 3 + op % 2;
        switch (op)
        {
            case 0: case 1: if (Free ? registered : Moving) return "busy"; registered = true; return Add(step, true, a, new ValueTask<int>(this, core.Version));
            case 2: if (Free ? registered : Moving) return "busy"; registered = true; return Add(step, true, a, new ValueTask(this, core.Version));
            // Only one thread may complete it.
            case 3: case 4: if (Free && Thread.CurrentThread.Name != "1") return ""; return op == 3 ? Do(() => core.SetResult(step)) : Do(() => core.SetException(a % 2 == 0 ? new E1("own") : new OperationCanceledException()));
            case 5: if (Free) return ""; if (Moving) return "busy"; core.Reset(); return "reset " + core.Version;
            case 6: return core.GetStatus((short)(core.Version - a / 9)).ToString();
            case 7: return Free ? "" : core.GetResult((short)(core.Version - a / 9)).ToString();
            case 8: if (!Free) core.RunContinuationsAsynchronously = a % 2 == 0; return "";
            default: return Free ? "" : Release();
        }
    });
}

/// Methods that nobody can wait for, with and without a context.
sealed class Voids : Async
{
    sealed class Ctx : SynchronizationContext
    {
        public readonly Queue<(SendOrPostCallback, object)> Queue = new(); public int Started, Completed;
        public override void Post(SendOrPostCallback d, object state) { lock (Queue) Queue.Enqueue((d, state)); }
        public override void OperationStarted() => Interlocked.Increment(ref Started);
        public override void OperationCompleted() => Interlocked.Increment(ref Completed);
    }
    readonly Ctx context = new(); readonly int v; int running;
    public Voids(int v) : base(new Random(v)) => this.v = v;
    async void Go(int step, int seed, bool canFail)
    {
        Interlocked.Increment(ref running); var r = new Random(seed); var c = 0;
        try
        {
            for (var n = r.Next(5); n >= 0; n--)
            {
                var g = gates[r.Next(4)];
                switch (r.Next(6))
                {
                    case 0: await g.Task; break;
                    case 1: await g.Task.ConfigureAwait(false); break;
                    case 2: await Task.Yield(); break;
                    case 3: if (canFail) throw new E1("void " + step); break;
                    case 4: try { await new ValueTask<int>(g.Task); } catch (Exception) { c += 100; } break;
                    default: local.Value = "v" + step; break;
                }
                c++;
                lock (trace) trace.Add($"{step}.{c}@{local.Value}{(SynchronizationContext.Current == context ? "C" : "")}");
            }
        }
        catch (Exception) when (!canFail) { c = -1; }
        finally { Interlocked.Decrement(ref running); }
        lock (trace) trace.Add($"{step} end {c}");
    }
    public override string Perform(int step, int op, int a, int b) => Try(() =>
    {
        local.Value = "s" + step;
        switch (op)
        {
            case 0: case 1: case 2: case 3:
                var old = SynchronizationContext.Current; var with = b % 3 != 0;
                if (with) SynchronizationContext.SetSynchronizationContext(context);
                try { Go(step, v + a * 13 + b, with); } finally { SynchronizationContext.SetSynchronizationContext(old); }
                return "started";
            case 4: case 5: case 6: case 7: case 8: case 9: return Gate(step, op - 4, a);
            default:
                var s = "pumped"; var before = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    while (true)
                    {
                        (SendOrPostCallback D, object S) next; lock (context.Queue) if (!context.Queue.TryDequeue(out next)) return s;
                        s += " " + Try(() => Do(() => next.D(next.S)));
                    }
                }
                finally { SynchronizationContext.SetSynchronizationContext(before); }
        }
    }) + (local.Value == "s" + step ? "" : " LEAKED " + local.Value);
    // Independent methods have no order.
    public override string State() { lock (trace) { var s = string.Join(",", trace.Order(StringComparer.Ordinal)); trace.Clear(); return $"{running} {context.Started} {context.Completed} {context.Queue.Count} {s}"; } }
}

/// Tasks in the order of their end.
sealed class Each : Async
{
    readonly IAsyncEnumerator<Task>[] e = new IAsyncEnumerator<Task>[2]; readonly Task[] all;
    public Each(int v) : this(v, new Random(v)) { }
    Each(int v, Random r) : base(r)
    {
        async Task After(int i) { await gates[i].Task; if (v % 5 == 0) throw new E1("after"); }
        all = new Task[] { gates[0].Task, gates[1].Task, v % 3 == 0 ? After(1) : gates[2].Task, v % 4 == 0 ? Task.CompletedTask : gates[3].Task, v % 7 == 0 ? gates[0].Task : After(0) };
        if (Free) all = all.Take(2 + v % 3).ToArray();
#if NET9_0_OR_GREATER
        var each = v % 2 == 0 ? Task.WhenEach(all) : Task.WhenEach(all.Select(x => x)); e[0] = each.GetAsyncEnumerator(Sources[0].Token); e[1] = (v % 11 == 0 ? each : Task.WhenEach(all)).GetAsyncEnumerator(Sources[1].Token);
#endif
    }
    string Name(Task t) => t == null ? "-" : Array.IndexOf(all, t) + "" + t.Status.ToString()[0];
    async ValueTask<string> Next(IAsyncEnumerator<Task> x) => await x.MoveNextAsync() ? Name(x.Current) : "end";
    readonly bool[] moving = new bool[2];
    async ValueTask<string> Next(int i) { moving[i] = true; try { return await Next(e[i]); } finally { moving[i] = false; } }
    public override string Perform(int step, int op, int a, int b) => Try(() =>
    {
        if (e[0] == null) return "";
        if (Free && !IsFirst && op is < 6 or > 11) op = 6 + op % 6;
        var i = b % 4 == 0 ? 1 : 0;
        switch (op)
        {
            case 0: case 1: case 2: case 3: case 4: return moving[i] ? "busy" : Add(step, true, a, Next(i));
            case 5: return moving[i] && Free ? "busy" : a < 8 ? "" : Add(step, true, a, e[i].DisposeAsync());
            case 6: case 7: case 8: case 9: case 10: case 11: return Gate(step, op - 6, a);
            default: return a < 6 || (Free && !IsFirst) ? "" : Do(() => Sources[i].Cancel());
        }
    });
    public override string State() => base.State() + (Free || e[0] == null ? "" : string.Join(" ", e.Select((x, i) => moving[i] ? "?" : Name(x.Current))));
}

/// Value tasks of a library, all of which the test completes itself.
sealed class Foreign : Async
{
    readonly Diff7.Library.Box box; readonly Diff7.Library.Source source; readonly Diff7.Library.Tube tube; readonly int v; readonly IAsyncEnumerator<int> all; bool reading, writing, moves;
    public Foreign(int v) : base(new Random(v)) { this.v = v; box = new(v / 3); source = new(v); tube = new(v); if (v % 3 == 0) all = box.All(Sources[1].Token).GetAsyncEnumerator(); }
    CancellationToken Token(int b) => b < 5 ? default : Sources[b % 2].Token;
    async ValueTask<T> Then<T>(ValueTask<T> t, Action after) { try { return await t; } finally { after(); } }
    public override string Perform(int step, int op, int a, int b) => Try(() =>
    {
        if (Free && !IsFirst && op < 8) op = 8 + op;
        var r = "";
        switch (v % 3)
        {
            case 0:
                switch (op)
                {
                    case 0: case 1: r = Add(step, true, a, box.Take(Token(b))); break;
                    case 2: r = Add(step, true, a, box.Wait(Token(b))); break;
                    case 3: r = Free ? "" : Add(step, true, a, box.TakeTwo(Token(b))); break;
                    case 4: r = Add(step, true, a, box.PutAsync(step, Token(b))); break;
                    case 5: r = Add(step, true, a, box.WaitForRoom(Token(b))); break;
                    case 6: r = Free ? "" : moves ? "busy" : Add(step, true, a, Then(Next(), () => moves = false)); break;
                    case 7: r = box.TryTake(); break;
                    case 8: case 9: case 10: case 11: case 12: r = "put " + box.Put(step); break;
                    case 13: r = a > 7 ? "end " + box.End(b > 7 ? new E1("end") : null) : box.TryTake(); break;
                    case 14: r = a > 5 ? Do(Sources[a % 2].Cancel) : box.TryTake(); break;
                    case 15: r = Free ? "" : Release(); break;
                    default: r = Free ? "" : Ask(); break;
                }
                break;
            case 1:
                switch (op)
                {
                    case 0: case 1: case 2: case 3: case 4: case 5: r = b % 3 == 0 ? Add(step, true, a, source.Wait()) : Add(step, true, a, source.Take()); break;
                    case 6: case 7: case 8: case 9: case 10: case 11: case 12: r = "put " + source.Put(step); break;
                    case 13: case 14: r = "fail " + source.Fail(a % 2 == 0 ? new E1("own") : new OperationCanceledException()); break;
                    case 15: r = Free ? "" : Release(); break;
                    default: r = Free ? "" : Ask(); break;
                }
                break;
            default:
#if NET10_0_OR_GREATER
                // Only one thread may read, and one may write.
                if (Free && Thread.CurrentThread.Name is not ("0" or "1")) return "";
                if (Free) op = IsFirst ? op % 7 : 7 + op % 7;
                switch (op)
                {
                    case 0: case 1: case 2: case 3: if (reading) return "reading"; reading = true; if (a % 5 is 0 or 4) { r = AddRaw(step, a, tube.ReadRaw(Token(b))); break; } r = Add(step, true, a, Then(tube.Read(Token(b)), () => reading = false)); break;
                    case 4: r = tube.TryRead(); break;
                    case 5: tube.Advance(a / 2); r = "advanced"; break;
                    case 6: if (a > 8) tube.EndReading(b > 8 ? new E1("reader") : null); else tube.CancelRead(); r = "cr"; break;
                    case 7: case 8: case 9: case 10: case 11: if (writing) return "writing"; writing = true; r = Add(step, true, a, Then(tube.Write(1 + b, Token(a)), () => writing = false)); break;
                    case 12: tube.CancelFlush(); r = "cf"; break;
                    case 13: if (a > 6) tube.EndWriting(b > 8 ? new E1("writer") : null); r = "ew"; break;
                    case 14: r = a > 5 ? Do(Sources[a % 2].Cancel) : ""; break;
                    case 15: r = Free ? "" : Release(); break;
                    default: r = Free ? "" : Ask(); break;
                }
#endif
                break;
        }
        return Free ? r : r + " " + Look();
    });
    /// Until somebody has the result, nobody else may read.
    string AddRaw<T>(int step, int a, ValueTask<T> t)
    {
        if (Free) { try { return Add(step, true, a, t); } finally { reading = false; } }
        return AddHere(step, a, () => t.IsCompleted, () => { if (t.IsCompleted) reading = false; return ShowIt(t.Result); });
    }
    ValueTask<string> Next() { moves = true; return Name(all.MoveNextAsync()); }
    async ValueTask<string> Name(ValueTask<bool> t) => await t ? all.Current + "" : "end";
}

public static class T
{
    public static int Ops(int kind) => kind switch { 0 => 15, 1 => 14, 2 => 10, 3 => 11, 5 => 18, _ => 13 };
    static readonly ManualResetEvent Always = new(true);

    /// program: kind variant threads free, then the steps. In reality, delay is what the threads do between two steps.
    public static string Run(int[] program, int settleMs, bool controlled, int delay)
    {
        var threads = program[2]; var free = Subject.Free = program[3] == 1;
        Subject subject = program[0] switch { 0 => new Streams(program[1]), 1 => new Periodic(program[1]), 2 => new Own(program[1]), 3 => new Voids(program[1]), 5 => new Foreign(program[1]), _ => new Each(program[1]) };
        var steps = program.Skip(4).Chunk(4).ToArray();
        var go = Enumerable.Range(0, threads).Select(_ => new SemaphoreSlim(0)).ToArray();
        var current = new int[threads][]; var busy = new int[threads]; var ended = new bool[threads];
        var logs = Enumerable.Range(0, threads).Select(_ => new List<string>()).ToArray();
        var isOver = false; var never = new SemaphoreSlim(0); var turns = 0; var log = new List<string>(); var start = new ManualResetEventSlim();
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
                        if (Volatile.Read(ref isOver)) break;
                        if (!controlled) Thread.SpinWait(random.Next(delay));
                        // Some orders need one thread to be much faster than another one.
                        else if (program[0] == 5) for (var n = new[] { 0, 0, 4, 12, 40 }[Random.Shared.Next(5)]; n > 0; n--) Interlocked.Increment(ref turns);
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
            if (controlled && program[0] == 5)
            {
                // Before time passes, Fray waits for what a library may still do. Nothing in here takes any time.
                for (var quiet = 0; quiet < 60;)
                {
                    Interlocked.Increment(ref turns); quiet++;
                    for (var i = 0; i < threads; i++) if (Volatile.Read(ref busy[i]) == 1 && (workers[i].ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0) quiet = 0;
                }
                return;
            }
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
            // The rest of an async method may still be on its way through the thread pool.
            if (!controlled) { Thread.Sleep(Math.Max(2, settleMs)); Settle(); }
            // A thread that missed that its phase is over looks again after 100 ms.
            if (!controlled && busy.Contains(1)) { Thread.Sleep(program[0] == 3 ? 130 : 15); Settle(); }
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
        // Whoever has been interrupted must not go on with the next step: it could ask an iterator for the next item that is still busy with the last one.
        Volatile.Write(ref isOver, true);
        for (var round = 0; round < 40 && busy.Contains(1); round++) for (var i = 0; i < threads; i++) if (Volatile.Read(ref busy[i]) == 1) { workers[i].Interrupt(); Settle(); }
        if (!free) for (var i = 0; i < threads; i++) if (busy[i] == 0) { current[i] = null; busy[i] = 1; go[i].Release(); workers[i].Join(); }
        return string.Join("\n    ", log);
    }
}
