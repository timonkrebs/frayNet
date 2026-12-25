using System.Diagnostics;
/// Timers that somebody starts, changes and stops at certain times. A program is: kind, then "time op number" for every step.
public static class T
{
    static string Try(Func<string> f) { try { return f(); } catch (Exception e) when (e.GetType().Namespace == "System" || e is ObjectDisposedException) { return e.GetType().Name; } }
    static string Do(Action a) { a(); return "ok"; }
    public static string Run(double[] p, double unit, bool controlled)
    {
        var clock = Stopwatch.StartNew(); double now = 0; var log = new List<string>(); var ticks = 0; Func<int, double, string> perform; Func<string> state; Action end;
        switch ((int)p[0])
        {
            case 0:
            {
                var t = new System.Timers.Timer(1.3 * unit); t.Elapsed += (_, _) => Interlocked.Increment(ref ticks); end = t.Dispose;
                perform = (op, x) => op switch
                {
                    0 or 1 => Do(t.Start), 2 => Do(t.Stop), 3 or 4 => Do(() => t.Interval = x * unit), 5 => Do(() => t.AutoReset = false), 6 => Do(() => t.AutoReset = true),
                    7 => Do(t.BeginInit), 8 => Do(t.EndInit), 9 => Do(() => t.Enabled = true), 10 => x < 2 ? Do(t.Close) : "", 11 => x < 2 ? Do(t.Dispose) : "", _ => "",
                };
                state = () => (t.Enabled ? "on" : "off") + (t.AutoReset ? "" : " once"); break;
            }
            case 1:
            {
                var t = new PeriodicTimer(TimeSpan.FromMilliseconds(1.3 * unit)); var sources = new[] { new CancellationTokenSource(), new CancellationTokenSource() }; var waits = new List<Task<bool>>(); end = t.Dispose;
                async Task Loop() { try { while (await t.WaitForNextTickAsync(sources[1].Token)) Interlocked.Increment(ref ticks); Interlocked.Add(ref ticks, 1000); } catch (OperationCanceledException) { Interlocked.Add(ref ticks, 100000); } }
                perform = (op, x) => op switch
                {
                    0 or 1 or 2 or 3 or 4 => Do(() => waits.Add(t.WaitForNextTickAsync(sources[0].Token).AsTask())), 5 or 6 => Do(() => t.Period = TimeSpan.FromMilliseconds(x * unit)),
                    7 => x < 1.7 ? Do(() => { sources[0].Cancel(); sources[0] = new(); }) : "", 8 => x < 1.4 ? Do(t.Dispose) : "", 9 => x < 1.6 && waits.All(w => w.IsCompleted) && ticks == 0 ? Do(() => { ticks = 10; _ = Loop(); }) : "", 10 => x < 1.4 ? Do(sources[1].Cancel) : "", _ => "",
                };
                state = () => string.Join("", waits.Select(w => w.Status switch { TaskStatus.RanToCompletion => w.Result ? "T" : "F", TaskStatus.Canceled => "C", TaskStatus.Faulted => "X", _ => "-" })); break;
            }
            default:
            {
                var t = new Timer(_ => Interlocked.Increment(ref ticks)); end = () => t.Dispose();
                TimeSpan Of(double x) => x < 1.25 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(x * unit);
                perform = (op, x) => op switch
                {
                    < 6 => t.Change(Of(x), Of(3.4 - x + 1.1)).ToString(), 6 => t.Change(Timeout.Infinite, 0).ToString(), 7 => x < 1.4 ? Do(t.Dispose) : "", _ => "",
                };
                state = () => ""; break;
            }
        }
        for (var i = 1; i + 2 < p.Length; i += 3)
        {
            var target = p[i] * unit;
            if (controlled) Thread.Sleep(TimeSpan.FromMilliseconds(target - now)); else { var rest = target - clock.Elapsed.TotalMilliseconds; if (rest > 0) Thread.Sleep((int)Math.Round(rest)); }
            now = target; var before = $"{Volatile.Read(ref ticks)} {state()}"; var r = Try(() => perform((int)p[i + 1], p[i + 2])); log.Add($"{p[i]}: {before} > {p[i + 1]} {r} {state()}");
        }
        end(); return string.Join("\n    ", log);
    }
}
