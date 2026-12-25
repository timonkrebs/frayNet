using System.Collections.Concurrent;
using System.Threading.Channels;
namespace Diff6;

/// Loops of Parallel and partitioners. Only what must not depend on the schedule ends up in the result.
static class Par
{
    public const int Ops = 20;
    sealed class Reader { public int X; public int Next(int n) { var r = X % n; X /= n; return r; } }
    static readonly int[] Degrees = { -1, -1, -1, 1, 2, 3, 8 };

    static string Failures(Exception e, bool all = true)
    {
        var list = e is AggregateException a ? a.InnerExceptions.ToArray() : new[] { e };
        var names = list.Select(x => x is AggregateException ? "[" + Failures(x, all) + "]" : x is E1 ? x.Message : x is OperationCanceledException ? x.GetType().Name : x.GetType().Name + " " + x.Message).Distinct().OrderBy(x => x).ToArray();
        // After a failure, others may fail or not.
        return (e is AggregateException ? "" : "direct ") + (all || names.Length <= 1 ? string.Join(",", names) : names.Count(x => x.StartsWith("E")) > 0 ? "some E" : string.Join(",", names));
    }

    public static string Loop(int op, int a, int b, int depth)
    {
        var ra = new Reader { X = a }; var rb = new Reader { X = b };
        var n = ra.Next(3) == 0 ? ra.Next(60) : ra.Next(9); var degree = Degrees[ra.Next(Degrees.Length)]; var how = ra.Next(4); var from = ra.Next(3) - 1;
        var exit = rb.Next(9); var at = n == 0 ? 0 : rb.Next(n); var body = rb.Next(8); var at2 = n == 0 ? 0 : rb.Next(n);
        var seen = new int[n]; var inits = 0; var finals = 0; var total = 0; var wrong = 0; var gate = new object(); var inside = 0; var bad = new SortedSet<string>();
        using var source = new CancellationTokenSource(); if (op is >= 15 and <= 17) { degree = -1; how = 0; }
        TaskScheduler scheduler = how switch { 1 => new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler, 2 => new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, 2).ConcurrentScheduler, 3 => TaskScheduler.Default, _ => depth == 0 ? null : TaskScheduler.Default };
        var options = new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = source.Token, TaskScheduler = scheduler };
        void Visit(int i)
        {
            Interlocked.Increment(ref seen[i]);
            if (scheduler != null && how == 1 && TaskScheduler.Current != scheduler) Interlocked.Increment(ref wrong);
            if (degree > 0 && Interlocked.Increment(ref inside) > degree) Interlocked.Increment(ref wrong);
            switch (body)
            {
                case 1: lock (gate) total++; break;
                case 2: if (depth < 1) { var r = Loop((op + i) % Ops, a / 7 % 997, b / 3 % 997, depth + 1); lock (gate) bad.Add("{" + r + "}"); } break;
                case 3: Thread.Sleep(1); break;
                case 4: if (how != 1) Task.Run(() => { lock (gate) total++; }).Wait(); break;
                case 5: Thread.Yield(); break;
            }
            if (degree > 0) Interlocked.Decrement(ref inside);
        }
        void Leave(int i, ParallelLoopState state)
        {
            switch (exit)
            {
                case 4 when state != null && i == at: state.Break(); break;
                case 5 when state != null && (i == at || i == at2): state.Break(); break;
                case 6 when state != null && i == at: state.Stop(); break;
                case 7 when i == at || (body == 6 && i == at2): throw new E1("E" + (body == 6 && at != at2 ? "" : i));
                case 8 when i == at: source.Cancel(); break;
            }
        }
        string Seen(string result)
        {
            var once = seen.All(x => x <= 1); var all = seen.All(x => x == 1);
            var broke = exit is 4 or 5 && result.Contains("break") ? (exit == 4 ? at : Math.Min(at, at2)) : -1;
            var below = broke < 0 || seen.Take(broke + 1).All(x => x == 1);
            return $"{op}:{result}{(once ? "" : " TWICE")}{(exit > 3 ? "" : all ? " all" : " MISSING " + string.Join("", seen))}{(below ? "" : " HOLE")}{(inits == finals ? "" : $" {inits}/{finals}")}{(wrong > 0 ? " WRONG " + wrong : "")}{(exit > 3 ? "" : string.Join("", bad))}";
        }
        string Result(ParallelLoopResult r) => $"{(r.IsCompleted ? "completed" : r.LowestBreakIteration is { } l ? "break " + l : "stopped")}";
        var items = Enumerable.Range(0, n).ToArray();
        IEnumerable<int> Lazy() { for (var i = 0; i < n; i++) { if (exit == 3 && i == at && body == 7) throw new E1("source"); yield return i; } }
        string Run(Func<string> loop) { try { return Seen(loop()); } catch (Exception e) when (e is AggregateException or OperationCanceledException or E1 or InvalidOperationException) { return Seen(Failures(e, all: exit != 7 || body != 6)) ; } }
        string Lost(string s) => (exit == 3 && body == 7) || s.Contains("dynamic") ? s.Replace(" MISSING " + string.Join("", seen), "") : s; // the source failed
        switch (op)
        {
            case 0: return Run(() => Result(Parallel.For(from, from + n, options, i => { Visit(i - from); Leave(i - from, null); })));
            case 1: return Run(() => Result(Parallel.For(from, from + n, options, (i, s) => { Visit(i - from); Leave(i - from, s); })));
            case 2: return Run(() => Result(Parallel.For((long)from, from + n, options, (i, s) => { Visit((int)i - from); Leave((int)i - from, s); })));
            case 3: return Run(() => { var sum = 0; var r = Parallel.For(from, from + n, options, () => { Interlocked.Increment(ref inits); return 0; }, (i, s, l) => { Visit(i - from); Leave(i - from, s); return l + 1; }, l => { Interlocked.Increment(ref finals); Interlocked.Add(ref sum, l); }); return Result(r) + (sum == seen.Sum() ? "" : " SUM"); });
            case 4: return Run(() => Result(Parallel.ForEach(items, options, (i, s) => { Visit(i); Leave(i, s); })));
            case 5: return Run(() => Result(Parallel.ForEach(items.ToList(), options, (i, s, index) => { if (i != index) Interlocked.Increment(ref wrong); Visit(i); Leave(i, s); })));
            case 6: return Lost(Run(() => Result(Parallel.ForEach(Lazy(), options, (i, s) => { Visit(i); Leave(i, s); }))));
            case 7: return Lost(Run(() => { var sum = 0; var r = Parallel.ForEach(Lazy(), options, () => { Interlocked.Increment(ref inits); return 0; }, (i, s, index, l) => { if (i != index) Interlocked.Increment(ref wrong); Visit(i); Leave(i, s); return l + 1; }, l => { Interlocked.Increment(ref finals); Interlocked.Add(ref sum, l); }); return Result(r) + (sum == seen.Sum() ? "" : " SUM"); }));
            case 8: return Lost(Run(() => Result(Parallel.ForEach(body % 3 == 0 ? Partitioner.Create(Lazy(), EnumerablePartitionerOptions.NoBuffering) : body % 3 == 1 ? Partitioner.Create(items, body == 1) : Partitioner.Create(items.ToList(), body == 2), options, (i, s, index) => { if (i != index) Interlocked.Increment(ref wrong); Visit(i); Leave(i, s); }))));
            case 9: return n == 0 ? "" : Run(() => Result(Parallel.ForEach(how % 2 == 0 ? Partitioner.Create(0, n) : Partitioner.Create(0, n, 1 + at % 4), options, (range, s) => { for (var i = range.Item1; i < range.Item2; i++) { Visit(i); if (exit is 7 or 8) Leave(i, null); } })));
            case 10: return Run(() => { Parallel.ForAsync(from, from + n, options, Body).Wait(); return "completed"; });
            case 11: return Lost(Run(() => { Parallel.ForEachAsync(Lazy(), options, Body0).Wait(); return "completed"; }));
            case 12: return Run(() => { var c = Channel.CreateBounded<int>(1 + at % 3); var writer = Task.Run(async () => { for (var i = 0; i < n; i++) await c.Writer.WriteAsync(i); c.Writer.TryComplete(); }); try { Parallel.ForEachAsync(c.Reader.ReadAllAsync(), options, Body0).Wait(); } finally { c.Writer.TryComplete(); try { writer.Wait(); } catch (AggregateException) { } } return "completed"; });
            case 13: return Run(() => { var t = Parallel.ForEachAsync(items, options, Body0); Task.WhenAny(t).Wait(); return t.Status + " " + (t.Exception == null ? "" : Failures(t.Exception, exit != 7 || body != 6)); });
            case 14: return Run(() => { Parallel.Invoke(options, items.Select(i => (Action)(() => { Visit(i); Leave(i, null); })).ToArray()); return "completed"; });
            case 15: return Run(() => { var parts = Partitioner.Create(items, body % 2 == 0).GetPartitions(1 + at % 3); Task.WaitAll(parts.Select(p => Task.Run(() => { using (p) while (p.MoveNext()) Visit(p.Current); })).ToArray()); return "completed"; });
            case 16: return Lost(Run(() => { var parts = Partitioner.Create(Lazy()).GetDynamicPartitions(); Task.WaitAll(Enumerable.Range(0, 1 + at2 % 3).Select(_ => Task.Run(() => { foreach (var i in parts) Visit(i); })).ToArray()); return "completed"; }));
            case 17: return Lost(Run(() => { var parts = Partitioner.Create(Lazy(), EnumerablePartitionerOptions.NoBuffering).GetOrderablePartitions(1 + at2 % 3); Task.WaitAll(parts.Select(p => Task.Run(() => { using (p) while (p.MoveNext()) { if (p.Current.Key != p.Current.Value) Interlocked.Increment(ref wrong); Visit(p.Current.Value); } })).ToArray()); return "completed"; }));
            case 18: return Run(() => { var q = new BlockingCollection<int>(1 + at % 3); var writer = Task.Run(() => { foreach (var i in items) q.Add(i); q.CompleteAdding(); }); Parallel.ForEach(Partitioner.Create(q.GetConsumingEnumerable(), EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = degree }, i => Visit(i)); writer.Wait(); return "completed"; });
            default: return Run(() => { using var outer = new CancellationTokenSource(); if (exit == 1) outer.Cancel(); var o = new ParallelOptions { CancellationToken = outer.Token, MaxDegreeOfParallelism = degree }; if (exit == 1) Array.Fill(seen, 1); return Result(Parallel.For(0, exit == 1 ? 0 : n, o, i => Visit(i))); });
        }
        async ValueTask Body(int i, CancellationToken token)
        {
            if (body == 3) { try { await Task.Delay(1, token); } catch (OperationCanceledException) when (exit is 7 or 8) { } }
            else if (body == 5) await Task.Yield();
            Visit(i - (op == 10 ? from : 0)); Leave(i - (op == 10 ? from : 0), null);
        }
        ValueTask Body0(int i, CancellationToken token) => Body(i, token);
    }

    public static string Run(int[][] steps)
    {
        var results = new string[steps.Length];
        var threads = steps.Select((s, k) => (s, k)).GroupBy(x => x.s[0] % 2).Select(g => new Thread(() => { foreach (var (s, k) in g) results[k] = Loop(s[1], s[2], s[3], 0); })).ToArray();
        foreach (var t in threads) t.Start(); foreach (var t in threads) t.Join();
        return string.Join("\n    ", results);
    }
}
