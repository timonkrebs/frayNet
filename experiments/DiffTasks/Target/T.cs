namespace DiffT;
public sealed class E1 : Exception { public E1(string m) : base(m) { } }
public static class T
{
    // The program is a tree in prefix notation: node kind, then what it needs.
    sealed class Reader { public int[] Data; public int At; public int Next() => At < Data.Length ? Data[At++] : 0; }
    sealed class Node { public int Kind, V; public Node[] C; }
    static Node Parse(Reader r)
    {
        var kind = r.Next() % 26; var v = r.Next() % 10;
        var children = kind switch { 2 or 3 or 6 or 7 or 8 or 10 or 14 or 15 or 16 or 17 or 20 or 21 => 1, 5 => 2, 9 => v % 4, 22 => 1 + v % 3, _ => 0 };
        var c = new Node[children]; for (var i = 0; i < children; i++) c[i] = Parse(r);
        return new Node { Kind = kind, V = v, C = c };
    }
    static readonly CancellationToken Canceled = new(true);
    static string Describe(Exception e) => e switch
    {
        null => "none",
        AggregateException a => $"Agg[{string.Join(",", a.InnerExceptions.Select(Describe))}]",
        TaskCanceledException c => $"TCE({(c.CancellationToken == Canceled ? "tok" : c.CancellationToken.CanBeCanceled ? "other" : "-")},{(c.Task == null ? "no" : "task")})",
        OperationCanceledException c => $"OCE({(c.CancellationToken == Canceled ? "tok" : c.CancellationToken.CanBeCanceled ? "other" : "-")})",
        _ => $"{e.GetType().Name}:{e.Message}",
    };
    static string State(Task t) => $"{t.Status}/{(t.IsFaulted ? "F" : "")}{(t.IsCanceled ? "C" : "")}{(t.IsCompletedSuccessfully ? "S" : "")}/{Describe(t.Exception)}";
    static string Catch(Func<object> f) { try { return f()?.ToString() ?? "null"; } catch (Exception e) when (Real(e)) { return Describe(e); } }
    // Do not swallow what Fray ends threads with.
    static bool Real(Exception e) => e is E1 or OperationCanceledException or AggregateException or InvalidOperationException or NullReferenceException or ArgumentException;
    static int Hash(string s) { unchecked { var h = 17; foreach (var c in s) h = h * 31 + c; return h & 0xffff; } }
    static async Task<int> Async(Node n, bool configured)
    {
        var a = Make(n.C[0]); var b = Make(n.C[1]);
        if (configured) return await a.ConfigureAwait(false) + await b.ConfigureAwait(false);
        return await a + await b;
    }
    static async Task<int> AsyncAfterYield(Node n) { var a = Make(n.C[0]); await Task.Yield(); return 1 + await a; }
    static async ValueTask<int> Value(Node n, bool wait) { var a = Make(n.C[0]); if (wait) await Task.Yield(); return 2 + await a; }
    static async Task Void(Node n) { var a = Make(n.C[0]); await a; }
    static async Task<int> Catching(Node n) { var a = Make(n.C[0]); try { return await a; } catch (Exception e) when (Real(e)) { return Hash(Describe(e)); } }
    static async Task<int> Throwing(int v, bool wait) { if (wait) await Task.Yield(); throw new E1("async" + v); }
    static async Task<int> CancelInside(int v) { if (v % 2 == 0) await Task.Yield(); throw new OperationCanceledException(v % 3 == 0 ? Canceled : default); }
    public static readonly List<string> Seen = new();
    static void See(string s) { lock (Seen) Seen.Add(s); }
    static readonly List<Task> Made = new();
    static Task<int> Make(Node n) { var t = MakeCore(n); lock (Made) Made.Add(t); return t; }
    static Task<int> MakeCore(Node n)
    {
        var v = n.V;
        switch (n.Kind)
        {
            case 0: return Task.Run(() => v);
            case 1: return Task.Run<int>(new Func<int>(() => throw new E1("run" + v)));
            case 2: return Task.Run(async () => await Make(n.C[0]) + 1);
            case 3: return Task.Run(() => Make(n.C[0]));
            case 4: return Task.Run(() => Throwing(v, v % 2 == 0));
            case 5: return Async(n, v % 2 == 0);
            case 6: return Task.Run(() => { var t = Make(n.C[0]); return t.Result; });
            case 7: return Task.Run(() => { var t = Make(n.C[0]); return t.GetAwaiter().GetResult(); });
            case 8: return Task.Run(() => { var t = Make(n.C[0]); t.Wait(); return 5; });
            case 9: { var children = n.C.Select(c => (Task)Make(c)).ToArray(); return All(children, v); }
            case 10: return Make(n.C[0]).ContinueWith(t => { var s = State(t); See(s); return Hash(s); });
            case 11: return Task.Run(() => v, v % 2 == 0 ? Canceled : default);
            case 12: return Task.Run<int>(new Func<int>(() => throw new OperationCanceledException(v % 2 == 0 ? Canceled : default)), v % 3 == 0 ? new CancellationTokenSource().Token : default);
            case 13: { var c = new TaskCompletionSource<int>(); if (v % 2 == 0) c.SetResult(v); else c.SetException(new[] { new E1("tcs"), new E1("tcs2") }); return c.Task; }
            case 14: return Value(n, v % 2 == 0).AsTask();
            case 15: return Task.Run(() => { var t = Value(n, v % 2 == 0); return v % 3 == 0 ? t.Result : t.GetAwaiter().GetResult(); });
            case 16: return Catching(n);
            case 17: return AsyncAfterYield(n);
            case 18: return CancelInside(v);
            case 19: { var source = new CancellationTokenSource(); var token = source.Token; return Task.Run(async () => { await Task.Yield(); source.Cancel(); token.ThrowIfCancellationRequested(); return 1; }, token); }
            case 20: { var t = Void(n); return Wrap(t, v); }
            case 21: { var t = Task.Run(() => Void(n)); return Wrap(t, v); }
            case 22: return Task.Run(() => { var children = n.C.Select(c => (Task)Make(c)).ToArray(); var s = Catch(() => { Task.WaitAll(children); return "ok"; }); See(s); return Hash(s); });
            case 23: { var c = new TaskCompletionSource<int>(); var t = Task.Run(async () => { await Task.Delay(1); if (v % 2 == 0) c.TrySetResult(v); else c.TrySetException(new E1("late")); }); return Chain(t, c.Task); }
            case 24: return Task.Run(() => (Task<int>)null);
            default: return Task.FromResult(v);
        }
    }
    static async Task<int> Chain(Task first, Task<int> second) { await first; return await second; }
    static async Task<int> All(Task[] children, int v)
    {
        var all = Task.WhenAll(children);
        try { if (v % 2 == 0) { await all; } else { await all.ConfigureAwait(false); } } catch (Exception e) when (Real(e)) { }
        // Which exception comes first depends on the timing.
        if (all.IsFaulted) throw new E1("all " + string.Join("+", all.Exception.InnerExceptions.Select(Describe).OrderBy(x => x, StringComparer.Ordinal)));
        if (all.IsCanceled) throw new OperationCanceledException();
        return children.Length;
    }
    static async Task<int> Wrap(Task t, int v) { await t; return v; }
    public static string Run(int[] program)
    {
        Seen.Clear(); Made.Clear();
        var r = new Reader { Data = program };
        var how = r.Next() % 6;
        var t = Make(Parse(r));
        var observed = how switch
        {
            0 => Catch(() => { t.Wait(); return "waited"; }), 1 => Catch(() => t.Result), 2 => Catch(() => t.GetAwaiter().GetResult()),
            3 => Catch(() => t.ConfigureAwait(false).GetAwaiter().GetResult()), 4 => Catch(() => { Task.WaitAll(t); return "all"; }), _ => Catch(() => { Task.WhenAll(t, Task.CompletedTask).GetAwaiter().GetResult(); return "when"; }),
        };
        // Some still run in the background.
        for (var i = 0; ; i++) { Task m; lock (Made) { if (i >= Made.Count) break; m = Made[i]; } Catch(() => { m.Wait(); return null; }); }
        lock (Seen) { Seen.Sort(StringComparer.Ordinal); return $"{observed} # {State(t)} {(t.IsCompletedSuccessfully ? t.Result : -1)} # {string.Join(";", Seen)}"; }
    }
}
