namespace DiffN;
public sealed class E1 : Exception { public E1(string m) : base(m) { } }
public sealed class Threads : TaskScheduler
{
    protected override void QueueTask(Task task) { var t = new Thread(() => TryExecuteTask(task)); t.IsBackground = true; t.Start(); }
    protected override bool TryExecuteTaskInline(Task task, bool previously) => false;
    protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
}
public static class T
{
    public const int Kinds = 49;
    /// How many children a node has.
    public static int Arity(int kind, int v) => kind switch
    {
        7 or 9 or 10 or 11 or 17 or 18 or 19 or 20 or 24 or 25 or 26 or 28 or 31 or 33 => 1, 13 or 38 => 2, 14 => 1, 8 => v % 3, 27 or 34 => 1 + v % 2, 35 or 36 or 37 or 39 or 40 or 41 or 43 or 44 => 1, _ => 0,
    };
    sealed class Reader { public int[] Data; public int At; public int Next() => At < Data.Length ? Data[At++] : 0; }
    sealed class Node { public int Kind, V; public Node[] C; }
    static Node Parse(Reader r)
    {
        var kind = r.Next() % Kinds; var v = r.Next() % 12;
        var c = new Node[Arity(kind, v)]; for (var i = 0; i < c.Length; i++) c[i] = Parse(r);
        return new Node { Kind = kind, V = v, C = c };
    }
    static readonly CancellationToken Canceled = new(true);
    static readonly TaskScheduler PerThread = new Threads();
    static TaskScheduler exclusive;
    static readonly AsyncLocal<int> Ambient = new();
    static bool Real(Exception e) => e is E1 or OperationCanceledException or AggregateException or InvalidOperationException or NullReferenceException or ArgumentException or TimeoutException or SemaphoreFullException;
    static string Describe(Exception e) => e switch
    {
        null => "none",
        AggregateException a => $"Agg[{string.Join(",", a.InnerExceptions.Select(Describe).OrderBy(x => x, StringComparer.Ordinal))}]",
        TaskCanceledException c => $"TCE({(c.CancellationToken == Canceled ? "tok" : c.CancellationToken.CanBeCanceled ? "other" : "-")},{(c.Task == null ? "no" : "task")})",
        OperationCanceledException c => $"OCE({(c.CancellationToken == Canceled ? "tok" : c.CancellationToken.CanBeCanceled ? "other" : "-")})",
        _ => $"{e.GetType().Name}:{e.Message}",
    };
    static string State(Task t) => $"{t.Status}/{(t.IsFaulted ? "F" : "")}{(t.IsCanceled ? "C" : "")}{(t.IsCompletedSuccessfully ? "S" : "")}/{Describe(t.Exception)}";
    static string Catch(Func<object> f) { try { return f()?.ToString() ?? "null"; } catch (Exception e) when (Real(e)) { return Describe(e); } }
    static int Hash(string s) { unchecked { var h = 17; foreach (var c in s) h = h * 31 + c; return h & 0xffff; } }
    static readonly List<string> Seen = new();
    static readonly List<Task> Made = new();
    static void See(string s) { lock (Seen) Seen.Add(s); }
    static string Scheduler() => TaskScheduler.Current == TaskScheduler.Default ? "default" : TaskScheduler.Current == PerThread ? "threads" : TaskScheduler.Current == exclusive ? "exclusive" : "?";
    static string Where(bool thread = true) => $"{Scheduler()},{Ambient.Value}{(thread ? "," + (Thread.CurrentThread.IsThreadPoolThread ? "pool" : "own") : "")}";
    static int Body(string name, int v, bool thread = true) { See($"{name}{v}@{Where(thread)}"); return v; }
    static int Fail(string name, int v) { See($"{name}{v}@{Where()}"); throw new E1(name + v); }
    static TaskScheduler Pick(int v) => (v % 4) switch { 0 => TaskScheduler.Default, 1 => PerThread, 2 => exclusive, _ => TaskScheduler.Current };
    // Whoever blocks the only thread of a scheduler may wait forever.
    static bool MayBlock => TaskScheduler.Current != exclusive;
    static Task<int> Make(Node n) { var t = MakeCore(n); lock (Made) Made.Add(t); return t; }
    static readonly TaskContinuationOptions[] Options =
    {
        TaskContinuationOptions.None, TaskContinuationOptions.OnlyOnFaulted, TaskContinuationOptions.NotOnFaulted, TaskContinuationOptions.OnlyOnCanceled,
        TaskContinuationOptions.OnlyOnRanToCompletion, TaskContinuationOptions.NotOnRanToCompletion, TaskContinuationOptions.NotOnCanceled, TaskContinuationOptions.LazyCancellation,
        TaskContinuationOptions.HideScheduler, TaskContinuationOptions.LongRunning, TaskContinuationOptions.DenyChildAttach, TaskContinuationOptions.PreferFairness,
    };
    static Task<int> MakeCore(Node n)
    {
        var v = n.V; var factory = Task.Factory;
        switch (n.Kind)
        {
            case 0: return Task.FromResult(v);
            case 1: return factory.StartNew(() => Body("start", v));
            case 2: return factory.StartNew(s => Body("state", (int)s), v, v % 5 == 0 ? Canceled : default, v % 3 == 0 ? TaskCreationOptions.LongRunning : v % 3 == 1 ? TaskCreationOptions.HideScheduler : TaskCreationOptions.None, Pick(v));
            case 3: return factory.StartNew(() => Fail("fail", v), default, TaskCreationOptions.None, Pick(v));
            case 4: { var source = new CancellationTokenSource(); return factory.StartNew(() => { if (v % 2 == 0) source.Cancel(); throw new OperationCanceledException(source.Token); return 0; }, v % 3 == 0 ? default : source.Token); }
            case 5: { var t = new Task<int>(() => Body("new", v), v % 5 == 0 ? Canceled : default, v % 2 == 0 ? TaskCreationOptions.None : TaskCreationOptions.LongRunning); if (v % 5 != 0) { if (v % 3 == 0) t.Start(); else t.Start(Pick(v)); } return t; }
            case 6: { var t = new Task<int>(s => v % 3 == 0 ? Fail("sync", v) : Body("sync", v, thread: false), v); if (MayBlock) t.RunSynchronously(); else t.Start(); return t; }
            case 7: return factory.StartNew(async () => { var w = Where(false); var x = await Make(n.C[0]) + 1; See($"unwrap@{w}->{Where(false)}"); return x; }).Unwrap();
            case 8: return factory.StartNew(() =>
                {
                    for (var i = 0; i < n.C.Length; i++) { var c = i; factory.StartNew(() => c == 1 ? Fail("child", v) : Body("child", v), TaskCreationOptions.AttachedToParent); }
                    if (v % 4 == 3) throw new E1("parent"); return n.C.Length;
                }, v % 5 == 4 ? TaskCreationOptions.DenyChildAttach : TaskCreationOptions.None);
            case 9: return Make(n.C[0]).ContinueWith(t => { See($"after{v} {State(t)}@{Where()}"); return v; }, v == 10 ? Canceled : default, Options[v], v % 2 == 0 ? TaskScheduler.Current : PerThread);
            case 10: return Make(n.C[0]).ContinueWith((t, s) => { See($"with{s} {State(t)}@{Where(false)}"); return v % 4 == 0 ? throw new E1("cont" + s) : (int)s; }, v, default, v % 2 == 0 ? TaskContinuationOptions.ExecuteSynchronously : TaskContinuationOptions.None, Pick(v));
            case 11: return v % 3 == 0 ? Make(n.C[0]).WaitAsync(TimeSpan.FromMinutes(1)) : v % 3 == 1 ? Make(n.C[0]).WaitAsync(new CancellationTokenSource().Token) : Make(n.C[0]).WaitAsync(TimeSpan.FromMinutes(1), new CancellationTokenSource(60_000).Token);
            case 12: { var c = new TaskCompletionSource<int>(); if (v % 2 == 0) ThreadPool.QueueUserWorkItem(_ => c.SetResult(Body("pool", v))); else ThreadPool.UnsafeQueueUserWorkItem(s => c.SetResult(Body("unsafe", s)), v, v % 3 == 0); return c.Task; }
            case 13: return Both(n);
            case 14: return LazyValue(n);
            case 15: return Callbacks(v);
            case 16: return CancelLater(v);
            case 17: return AmbientOf(n);
            case 18: return Task.Run(() => Make(n.C[0]), new CancellationTokenSource().Token);
            case 19: return Catching(n);
            case 20: return Blocking(n);
            case 21: { var never = new TaskCompletionSource<int>().Task; return v % 3 == 0 ? never.WaitAsync(Canceled) : v % 3 == 1 ? never.WaitAsync(TimeSpan.FromMilliseconds(1)) : never.WaitAsync(new CancellationTokenSource(1).Token); }
            case 22: return Delays(v);
            case 23: return Permits(v);
            case 24: return Make(n.C[0]).ContinueWith(async t => { var s = State(t); await Task.Yield(); See($"async {s}@{Where(false)}"); return Hash(s); }).Unwrap();
            case 25: return Leaves(n);
            case 26: return factory.StartNew(() => Make(n.C[0]), default, TaskCreationOptions.None, Pick(v)).Unwrap();
            case 27: return All(n);
            case 28: return Linked(n);
            case 29: { var x = 0; object gate = null; var ready = false; var a = Task.Run(() => LazyInitializer.EnsureInitialized(ref x, ref ready, ref gate, () => Body("init", v, false))); var b = Task.Run(() => LazyInitializer.EnsureInitialized(ref x, ref ready, ref gate, () => Body("init", v, false))); return Sum(a, b); }
            case 30: return Shared(v);
            case 31: return Events(n);
            case 32: return v % 2 == 0 ? Task.FromCanceled<int>(Canceled) : Task.FromException<int>(new E1("done"));
            case 33: return Sources(n);
            case 34: return Results(n);
            case 35: return Winner(n);
            case 36: return Sequence(n);
            case 37: return WaitsForAny(n);
            case 38: return Race(n);
            case 39: return InTime(n);
            case 40: return v % 2 == 0 ? Task.WhenAny(Make(n.C[0]), Never).Unwrap() : AwaitTwice(n);
            case 41: return OnTimer(n);
            case 42: return Ticking(v);
            case 43: return LastCallback(n);
            case 44: return Operations(n);
            case 45: return OwnClock(v);
            case 46: return Flow(v);
            case 47: return Restarted(v);
            default: return Elapsed(v);
        }
    }
    static async Task<int> Sum(Task<int> a, Task<int> b) => await a + await b;
    static async Task<int> Both(Node n)
    {
        using var one = new SemaphoreSlim(1); var count = 0;
        async Task<int> Guarded(Node c)
        {
            if (n.V % 3 == 0) await one.WaitAsync(); else if (n.V % 3 == 1) await one.WaitAsync(new CancellationTokenSource().Token); else if (!await one.WaitAsync(60_000)) throw new E1("no permit");
            try { var before = count; var r = await Make(c); await Task.Yield(); count = before + 1; return r; } finally { one.Release(); }
        }
        var a = Guarded(n.C[0]); var b = Guarded(n.C[1]);
        var x = Hash(await StateOf(a)); var y = Hash(await StateOf(b));
        See($"both {count} {one.CurrentCount}");
        return x + y;
    }
    static async Task<string> StateOf(Task t) { try { await t; } catch (Exception e) when (Real(e)) { return State(t) + Describe(e); } return State(t); }
    static async Task<int> LazyValue(Node n)
    {
        var calls = 0; var mode = n.V % 2 == 0 ? LazyThreadSafetyMode.ExecutionAndPublication : LazyThreadSafetyMode.PublicationOnly;
        // The factory blocks its thread, so it stays away from the only one.
        var lazy = new Lazy<int>(() => { Interlocked.Increment(ref calls); return Task.Run(() => Make(n.C[0])).GetAwaiter().GetResult(); }, mode);
        var readers = new[] { Task.Run(() => Catch(() => lazy.Value)), Task.Run(() => Catch(() => lazy.Value)) };
        var a = await readers[0]; var b = await readers[1];
        See($"lazy {(mode == LazyThreadSafetyMode.PublicationOnly && lazy.IsValueCreated ? "?" : calls.ToString())} {a} {a == b} {lazy.IsValueCreated}".Replace(mode == LazyThreadSafetyMode.PublicationOnly && !lazy.IsValueCreated ? "lazy 2" : "none", "lazy 2"));
        return Hash(a);
    }
    static async Task<int> Callbacks(int v)
    {
        var source = new CancellationTokenSource(); var order = new List<string>(); var old = Ambient.Value;
        Ambient.Value = 1; source.Token.Register(() => order.Add("a" + Ambient.Value));
        Ambient.Value = 2; var second = source.Token.Register(s => order.Add($"b{s}{Ambient.Value}"), v);
        Ambient.Value = 3; source.Token.UnsafeRegister(_ => order.Add("c" + Ambient.Value), null);
        if (v % 3 == 0) source.Token.Register(() => throw new E1("callback"));
        if (v % 2 == 0) second.Dispose();
        Ambient.Value = 4;
        var cancel = v % 4 == 0 ? source.CancelAsync() : Task.Run(() => { Ambient.Value = 5; source.Cancel(v % 5 == 0); });
        var s = await StateOf(cancel); Ambient.Value = old;
        See($"callbacks {string.Join(" ", order)} {s} {source.IsCancellationRequested} {second.Unregister()}");
        return order.Count;
    }
    static async Task<int> CancelLater(int v)
    {
        var source = v % 2 == 0 ? new CancellationTokenSource(1) : new CancellationTokenSource(); if (v % 2 != 0) source.CancelAfter(TimeSpan.FromMilliseconds(1));
        var s = await StateOf(v % 3 == 0 ? Task.Delay(-1, source.Token) : v % 3 == 1 ? new SemaphoreSlim(0).WaitAsync(source.Token) : Task.Run(() => new ManualResetEventSlim().Wait(source.Token)));
        See("later " + s); if (v % 5 == 0) source.Token.ThrowIfCancellationRequested(); return v;
    }
    static async Task<int> AmbientOf(Node n)
    {
        var before = Ambient.Value; Ambient.Value = 10 + n.V; var w = Where(false);
        int r; try { r = await Make(n.C[0]); } finally { See($"ambient {w}->{Where(false)}"); Ambient.Value = before; }
        await Task.Yield(); See($"ambient {Where(false)}"); return r;
    }
    static async Task<int> Catching(Node n) { var t = Make(n.C[0]); try { return await t; } catch (Exception e) when (Real(e)) { See($"caught {Describe(e)}@{Where(false)}"); return n.V; } }
    static Task<int> Blocking(Node n)
    {
        if (!MayBlock) return Make(n.C[0]);
        return Task.Factory.StartNew(() =>
        {
            if (!MayBlock) return -1;
            var t = Make(n.C[0]);
            return (n.V % 4) switch { 0 => t.Result, 1 => t.GetAwaiter().GetResult(), 2 => t.Wait(60_000) ? t.Result : -2, _ => t.Wait(TimeSpan.FromMinutes(1), new CancellationTokenSource().Token) ? t.Result : -2 };
        }, default, TaskCreationOptions.None, n.V % 3 == 0 ? PerThread : TaskScheduler.Default);
    }
    static async Task<int> Delays(int v)
    {
        var w = Where(false);
        switch (v % 4) { case 0: await Task.Delay(1); break; case 1: await Task.Delay(TimeSpan.FromMilliseconds(1), new CancellationTokenSource().Token); break; case 2: await Task.Delay(0); break; default: await Task.Delay(1, TimeProvider.System.GetTimestamp() == 0 ? Canceled : default); break; }
        See($"delay@{w}->{Where(false)}"); if (v % 3 == 0) await Task.Delay(1, Canceled); return v;
    }
    static async Task<int> Permits(int v)
    {
        using var s = new SemaphoreSlim(v % 3, 3); var got = 0; var log = "";
        for (var i = 0; i < 3; i++) if (await s.WaitAsync(v % 2 == 0 ? 0 : 1)) got++;
        log += $"{got} {s.CurrentCount} "; var waiting = s.WaitAsync(); log += waiting.IsCompleted + " ";
        log += Catch(() => s.Release(v % 4)) + " "; if (v % 4 == 0) s.Release(); await waiting; log += s.CurrentCount + " " + Catch(() => s.Release(3)) + " " + s.CurrentCount;
        See("permits " + log); return got;
    }
    /// Leaves its scheduler, so it must not matter where it continues.
    static async Task<int> Leaves(Node n) { var r = await Make(n.C[0]).ConfigureAwait(false); await Task.Delay(1).ConfigureAwait(false); See($"leaves {Where(false).Split(',')[1]} {Scheduler()}"); return r; }
    static async Task<int> All(Node n)
    {
        var all = Task.WhenAll(n.C.Select(c => (Task)Make(c))); var s = await StateOf(all);
        // Which exception comes first depends on the timing.
        See("all " + (all.IsCompletedSuccessfully ? s : State(all))); return n.C.Length;
    }
    static async Task<int> Linked(Node n)
    {
        using var a = new CancellationTokenSource(); using var b = new CancellationTokenSource();
        using var linked = n.V % 2 == 0 ? CancellationTokenSource.CreateLinkedTokenSource(a.Token, b.Token) : CancellationTokenSource.CreateLinkedTokenSource(b.Token, default, new CancellationToken(false));
        var wait = Task.Delay(-1, linked.Token); var r = await Make(n.C[0]).WaitAsync(linked.Token);
        if (n.V % 3 == 0) await b.CancelAsync(); else b.Cancel();
        See($"linked {await StateOf(wait)} {linked.IsCancellationRequested} {a.IsCancellationRequested} {b.TryReset()}"); return r;
    }
    static async Task<int> Shared(int v)
    {
        // Counts without a lock, on a scheduler that runs one at a time.
        var one = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler; var count = 0; var f = new TaskFactory(one);
        async Task Work() { for (var i = 0; i < 2; i++) { count++; await Task.Yield(); if (v % 2 == 0) await Task.Delay(1); } }
        await Task.WhenAll(f.StartNew(Work).Unwrap(), f.StartNew(Work).Unwrap(), f.StartNew(() => { count++; })); See($"shared {count}@{Where(false)}"); return count;
    }
    static async Task<int> Events(Node n)
    {
        using var set = new ManualResetEventSlim(); var token = new CancellationTokenSource(60_000).Token;
        var waits = new[] { Task.Factory.StartNew(() => { set.Wait(token); Body("event", n.V); }, default, TaskCreationOptions.LongRunning, MayBlock ? TaskScheduler.Current : TaskScheduler.Default), Task.Run(() => { if (!set.Wait(60_000)) throw new E1("not set"); }) };
        int r; try { r = await Make(n.C[0]); } finally { set.Set(); await Task.WhenAll(waits); }
        return r;
    }
    static async Task<int> Sources(Node n)
    {
        var source = new TaskCompletionSource<int>(n.V % 2 == 0 ? TaskCreationOptions.RunContinuationsAsynchronously : TaskCreationOptions.None);
        var own = Make(n.C[0]).ContinueWith(t => { if (t.IsFaulted) source.SetException(t.Exception.InnerExceptions); else if (t.IsCanceled) source.SetCanceled(Canceled); else source.SetResult(t.Result); });
        var s = await StateOf(source.Task); await own; See($"source {s} {source.TrySetResult(1)}"); return Hash(s);
    }
    // ---------------------------------------------------------------- new
    static Task<int> Never => new TaskCompletionSource<int>().Task;
    static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(1), Forever = Timeout.InfiniteTimeSpan;
    static readonly List<object> Kept = new();
    static X Keep<X>(X x) { lock (Kept) Kept.Add(x); return x; }
    static async Task<int> Results(Node n)
    {
        var tasks = n.C.Select(Make).ToArray(); Task<int[]> all;
        switch (n.V % 5)
        {
            case 0: all = Task.WhenAll(tasks); break;
            case 1: all = Task.WhenAll(tasks.ToList()); break;
            case 2: all = Task.WhenAll(tasks.Where(_ => true)); break;
            case 3: all = Task.WhenAll(tasks[0], tasks[^1], Task.FromResult(7)); break;
#if NET9_0_OR_GREATER
            default: all = Task.WhenAll(new ReadOnlySpan<Task<int>>(tasks)); break;
#else
            default: all = Task.WhenAll(tasks.AsEnumerable()); break;
#endif
        }
        var s = await StateOf(all); tasks[0] = null;
        See($"results {(all.IsCompletedSuccessfully ? string.Join(",", all.Result) : State(all))}@{Where(false)}"); return n.C.Length;
    }
    static async Task<int> Winner(Node n)
    {
        var child = Make(n.C[0]);
        Task first = (n.V % 10) switch
        {
            0 => await Task.WhenAny(child, Never), 1 => await Task.WhenAny(Never, child), 2 => await Task.WhenAny((Task)child, Never),
            3 => await Task.WhenAny(Never, (Task)child, Never), 4 => await Task.WhenAny(new List<Task<int>> { Never, child }),
            5 => await Task.WhenAny(new Task[] { Never, child }.Where(_ => true)), 6 => await Task.WhenAny(new[] { child }),
            7 => await Task.WhenAny(Never, Never, child), 8 => await Task.WhenAny(new HashSet<Task<int>> { child, Never }),
            _ => await Task.WhenAny(Never, child).WaitAsync(TimeSpan.FromMinutes(1)),
        };
        See($"winner {first == child} {State(first)}@{Where(false)}"); return n.V;
    }
    static async Task<int> Sequence(Node n)
    {
        var a = new TaskCompletionSource<int>(n.V % 2 == 0 ? TaskCreationOptions.RunContinuationsAsynchronously : TaskCreationOptions.None); var child = Make(n.C[0]);
        var one = await Task.WhenAny(a.Task, child) == child; var pending = Task.WhenAny(a.Task, Never); var early = pending.IsCompleted;
        if (n.V % 3 == 0) a.SetResult(1); else if (n.V % 3 == 1) a.SetException(new E1("a")); else a.SetCanceled(Canceled);
        See($"sequence {one} {early} {await pending == a.Task} {await Task.WhenAny(a.Task, child) == a.Task} {await Task.WhenAny(new Task[] { child, a.Task }) == child} {State(a.Task)}");
        return n.V;
    }
    static Task<int> WaitsForAny(Node n)
    {
        if (!MayBlock) return Winner(n);
        return Task.Factory.StartNew(() =>
        {
            if (!MayBlock) return -1;
            var child = Make(n.C[0]); var never = Never;
            var i = (n.V % 7) switch
            {
                0 => Task.WaitAny(never, child), 1 => Task.WaitAny(new Task[] { child, never }, 60_000), 2 => Task.WaitAny(new Task[] { never, child }, TimeSpan.FromMinutes(1)),
                3 => Task.WaitAny(new Task[] { never, never, child }, new CancellationTokenSource().Token), 4 => Task.WaitAny(new Task[] { never, never }, 1),
                5 => Task.WaitAny(new Task[] { child, child }, 60_000, new CancellationTokenSource().Token), _ => Task.WaitAny(new Task[] { never, null, child }.Where(t => t != null).ToArray()),
            };
            See($"waitany {i} {Catch(() => Task.WaitAny(new Task[] { never }, new CancellationTokenSource(1).Token))} {Catch(() => Task.WaitAny(new Task[] { never }, -1, Canceled))} {Task.WaitAny(new Task[] { never }, 0)}"); return i;
        }, default, TaskCreationOptions.None, n.V % 3 == 0 ? PerThread : TaskScheduler.Default);
    }
    static async Task<int> Race(Node n)
    {
        var tasks = n.C.Select(Make).ToList(); if (n.V % 3 == 0) tasks.Add(Task.Delay(1).ContinueWith(_ => 5)); var states = new List<string>();
        while (tasks.Count > 0)
        {
            var t = n.V % 2 == 0 ? await Task.WhenAny(tasks) : (Task<int>)await Task.WhenAny(tasks.ToArray<Task>());
            if (!t.IsCompleted || !tasks.Remove(t)) throw new E1("not one of them"); states.Add(State(t));
        }
        states.Sort(StringComparer.Ordinal); See($"race {string.Join("|", states)}@{Where(false)}"); return states.Count;
    }
    static async Task<int> InTime(Node n)
    {
        var delay = Task.Delay(1 + n.V % 2); var late = await Task.WhenAny(Never, delay) == delay; var child = Make(n.C[0]);
        using var stop = new CancellationTokenSource(); var timeout = Task.Delay(60_000, stop.Token); var first = await Task.WhenAny(child, timeout); stop.Cancel();
        See($"in time {late} {first == child} {await StateOf(timeout)}"); return await child;
    }
    static async Task<int> AwaitTwice(Node n) => await await Task.WhenAny(Never, Make(n.C[0]));
    static Task<int> OnTimer(Node n)
    {
        var done = new TaskCompletionSource<int>(); var v = n.V;
        TimerCallback callback = s =>
        {
            See($"timer{v} {(v % 7 == 4 ? s is Timer : Equals(s, v))}@{Where()}");
            Make(n.C[0]).ContinueWith(t => { if (t.IsFaulted) done.SetException(t.Exception.InnerExceptions); else if (t.IsCanceled) done.SetCanceled(Canceled); else done.SetResult(t.Result); });
        };
        switch (v % 7)
        {
            case 0: Keep(new Timer(callback, v, 1, -1)); break; case 1: Keep(new Timer(callback, v, 0L, 0L)); break; case 2: Keep(new Timer(callback, v, Soon, Forever)); break;
            case 3: Keep(new Timer(callback, v, 1u, uint.MaxValue)); break; case 4: Keep(new Timer(callback)).Change(1, 0); break;
            case 5: Keep(TimeProvider.System.CreateTimer(callback, v, Soon, Forever)); break; default: Keep(TimeProvider.System.CreateTimer(callback, v, Forever, Forever)).Change(TimeSpan.Zero, Forever); break;
        }
        return done.Task;
    }
    static async Task<int> Ticking(int v)
    {
        var ticks = 0; var wanted = 1 + v % 3; var enough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new Timer(_ => { if (Interlocked.Increment(ref ticks) == wanted) enough.SetResult(); }, null, v % 2, 1 + v % 2);
        await enough.Task;
        switch (v % 5)
        {
            case 0: await timer.DisposeAsync(); break;
            case 1 when MayBlock: { using var signal = new ManualResetEvent(false); if (!timer.Dispose(signal)) throw new E1("disposed"); signal.WaitOne(); break; }
            case 2: timer.Dispose(); await timer.DisposeAsync(); break;
            case 3: await using (timer.ConfigureAwait(false)) { } break;
            default: await using (timer) { await Task.Yield(); } break;
        }
        var last = ticks; await Task.Delay(20); See($"ticking {ticks == last} {last >= wanted} {timer.Change(0, 1)}"); return wanted;
    }
    static async Task<int> LastCallback(Node n)
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var gate = new ManualResetEventSlim(); var done = false; using var signal = new ManualResetEvent(false);
        var timer = Keep(new Timer(_ => { running.SetResult(); gate.Wait(); done = true; }, null, 0, -1)); await running.Task;
        if (n.V % 3 == 0) timer.Dispose(); var handle = n.V % 3 == 1 && MayBlock; if (handle) See($"last {timer.Dispose(signal)}");
        var ends = new[] { timer.DisposeAsync().AsTask(), timer.DisposeAsync().AsTask() };
        See($"last {ends[0].IsCompleted} {ends[1].IsCompleted} {done} {timer.Change(0, 0)} {signal.WaitOne(0)}"); var r = await StateOf(Make(n.C[0])); gate.Set();
        if (handle) signal.WaitOne(); See($"last {await StateOf(ends[0])} {await StateOf(ends[1])} {done} {timer.Dispose(signal)}"); return Hash(r);
    }
    /// A timer that is used in a random way but never ticks.
    static async Task<int> Operations(Node n)
    {
        var rnd = new Random(n.V + 12 * n.C[0].Kind + 1000 * n.C[0].V); var log = new List<string>(); var signal = new ManualResetEvent(false);
        TimerCallback callback = _ => See("operations: it ticks"); var bad = TimeSpan.FromMilliseconds(-2); var hour = TimeSpan.FromHours(1);
        var timer = rnd.Next(3) switch { 0 => new Timer(callback), 1 => new Timer(callback, null, 3_600_000, 1), _ => new Timer(callback, null, -1, 1) }; Keep(timer);
        for (var i = 0; i < 6; i++)
        {
            var step = rnd.Next(14);
            log.Add(step + ":" + Catch(() => step switch
            {
                0 => timer.Change(-1, -1), 1 => timer.Change(3_600_000L, 0), 2 => timer.Change(-2, 0), 3 => timer.Change(0, -2L), 4 => timer.Change(hour, bad), 5 => timer.Change(uint.MaxValue, 1u),
                6 => ((ITimer)timer).Change(hour, Forever), 7 => timer.Change(4294967295L, 0), 8 => timer.Dispose(signal) + "," + signal.WaitOne(0), 9 => Ended(timer.DisposeAsync()), 10 => Ended(((IAsyncDisposable)timer).DisposeAsync()),
                11 => Disposed(timer.Dispose), 12 => Disposed(((IDisposable)timer).Dispose), _ => signal.Reset() + "," + signal.WaitOne(0),
            }).Split(" (")[0]);
        }
        await Task.Delay(5); See($"operations {string.Join(" ", log)}"); return log.Count;
        static string Ended(ValueTask t) => $"{t.IsCompletedSuccessfully},{Catch(() => { t.AsTask().Wait(); return "ended"; })}";
        static string Disposed(Action dispose) { dispose(); return "disposed"; }
    }
    sealed class Tomorrow : TimeProvider { public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddDays(1); }
    static async Task<int> OwnClock(int v)
    {
        TimeProvider time = v % 2 == 0 ? TimeProvider.System : new Tomorrow(); string s; var ticks = 0;
        switch (v % 5)
        {
            case 0: s = await StateOf(Task.Delay(Soon, time)); break; case 1: s = await StateOf(Never.WaitAsync(Soon, time)); break;
            case 2: { using var source = new CancellationTokenSource(Soon, time); s = await StateOf(Task.Delay(-1, source.Token)); break; }
            case 3: s = await StateOf(Never.WaitAsync(Soon, time, new CancellationTokenSource().Token)); break;
            default: { var done = new TaskCompletionSource(); await using var timer = time.CreateTimer(_ => { if (Interlocked.Increment(ref ticks) == 1) See($"clock@{Where()}"); done.TrySetResult(); }, null, Soon, Soon); s = await StateOf(done.Task); break; }
        }
        See($"clock {s} {(time.GetUtcNow() - DateTimeOffset.UtcNow).TotalHours > 12}"); return v;
    }
    static async Task<int> Flow(int v)
    {
        var old = Ambient.Value; Ambient.Value = 100 + v; var seen = -1; var done = new TaskCompletionSource(); Timer timer; TimerCallback callback = _ => { seen = Ambient.Value; Ambient.Value = 1; done.SetResult(); };
        if (v % 3 == 0) using (ExecutionContext.SuppressFlow()) timer = new Timer(callback); else timer = v % 3 == 1 ? new Timer(callback) : new Timer(callback, null, 60_000, 1);
        Ambient.Value = 200; timer.Change(v % 2, -1); await done.Task; See($"flow {seen} {Ambient.Value}@{Where(false)}"); Ambient.Value = old; await timer.DisposeAsync(); return seen;
    }
    static async Task<int> Restarted(int v)
    {
        var ticks = 0; var done = new SemaphoreSlim(0); using var timer = new Timer(_ => { Interlocked.Increment(ref ticks); done.Release(); }, null, v % 3 == 0 ? -1 : 60_000, 1);
        timer.Change(-1, 1); await Task.Delay(5); var none = ticks;
        for (var i = 0; i < 1 + v % 3; i++) { timer.Change(v % 2, v % 4 == 0 ? 0 : -1); await done.WaitAsync(); }
        await Task.Delay(5); See($"restarted {none} {ticks} {done.CurrentCount}"); return ticks;
    }
    static async Task<int> Elapsed(int v)
    {
        // Timers whose times are far apart.
        var order = new List<int>(); var all = new CountdownLatch(3); void Add(int i) { lock (order) order.Add(i); all.Signal(); }
        using var c = new Timer(_ => Add(3), null, 1300, -1); using var a = new Timer(_ => Add(1), null, v % 2, -1); using var b = new Timer(_ => Add(2), null, 650, -1);
        await all.Task; See("elapsed " + string.Join(",", order)); return order.Count;
    }
    sealed class CountdownLatch { int left; readonly TaskCompletionSource done = new(); public CountdownLatch(int n) => left = n; public Task Task => done.Task; public void Signal() { if (Interlocked.Decrement(ref left) == 0) done.SetResult(); } }
    public static string Run(int[] program)
    {
        lock (Seen) Seen.Clear(); lock (Made) Made.Clear(); lock (Kept) Kept.Clear(); exclusive = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
        var r = new Reader { Data = program }; var how = r.Next(); Ambient.Value = 0;
        var root = Parse(r); var scheduler = (how / 4 % 3) switch { 0 => TaskScheduler.Default, 1 => PerThread, _ => exclusive };
        var t = Task.Factory.StartNew(() => Make(root), default, TaskCreationOptions.None, scheduler).Unwrap();
        var observed = (how % 4) switch { 0 => Catch(() => { t.Wait(); return "waited"; }), 1 => Catch(() => t.Result), 2 => Catch(() => t.GetAwaiter().GetResult()), _ => Catch(() => { Task.WaitAll(t); return "all"; }) };
        for (var i = 0; ; i++) { Task m; lock (Made) { if (i >= Made.Count) break; m = Made[i]; } if (m.Status != TaskStatus.Created) Catch(() => { m.Wait(); return null; }); }
        lock (Seen) { Seen.Sort(StringComparer.Ordinal); return $"{observed} # {State(t)} {(t.IsCompletedSuccessfully ? t.Result : -1)} # {string.Join(";", Seen)}"; }
    }
}
