using System.Diagnostics;
using System.Reflection;
using Fray;

public sealed class Account
{
    private readonly object _gate = new();
    private readonly List<string> _log = new();
    private int _balance = 10;
    public int Balance { get { lock (_gate) return _balance; } }
    public int Plain => _balance;
    public int Entries => _log.Count;
    public async Task<int> LaterAsync() { await Task.Yield(); return _balance; }
    public int Later => LaterAsync().Result;
    /// <summary>How many microseconds ago Fray saw the last operation. Reading it is none.</summary>
    public int Pause
    {
        get
        {
            var now = Stopwatch.GetTimestamp();
            var last = typeof(FrayRuntime).GetField("_lastOperation", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            return (int)Stopwatch.GetElapsedTime((long)last, now).TotalMicroseconds;
        }
    }
    public void Withdraw(int amount)
    {
        var enough = Balance >= amount;
        Inspect();
        lock (_gate) { if (enough) _balance -= amount; _log.Add("withdrawn"); }
    }
    public void Inspect() { Program.Hits++; }
}

public static class Program
{
    public static int Hits;
    private static void Test()
    {
        var account = new Account();
        var threads = Enumerable.Range(0, 3).Select(_ => new Thread(() => account.Withdraw(10))).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        if (account.Balance < 0) throw new InvalidOperationException("overdrawn: " + account.Balance);
    }
    public static int Main(string[] args)
    {
        if (args[0] == "loop")
        {
            var sw = Stopwatch.StartNew();
            var r = FrayTestRunner.Run(() =>
            {
                var account = new Account();
                var threads = Enumerable.Range(0, 3).Select(_ => new Thread(() => { for (var i = 0; i < 10; i++) _ = account.Balance + account.Plain; })).ToArray();
                foreach (var t in threads) t.Start();
                foreach (var t in threads) t.Join();
            }, new FrayConfiguration { Iterations = int.Parse(args[1]), Seed = 5 });
            Console.WriteLine($"TARGET loop {Environment.Version}: attached {Debugger.IsAttached}, {r.Iterations} iterations, bug {r.BugFound?.Message ?? "none"}, {sw.ElapsedMilliseconds} ms");
            return 0;
        }
        var record = args[0] == "record";
        var timeout = args.Length > 2 ? int.Parse(args[2]) : 60000;
        var watch = Stopwatch.StartNew();
        var result = FrayTestRunner.Run(Test, record
            ? new FrayConfiguration { Iterations = 1000, Seed = 5, ReportDirectory = args[1] }
            : FrayConfiguration.Replay(Directory.GetDirectories(args[1]).Single()) is var c && (c.IterationTimeoutMs = timeout) > 0 ? c : null);
        Console.WriteLine($"TARGET {Environment.Version} {args[0]}: {result.BugFound?.GetType().Name ?? "no bug"}: {result.BugFound?.Message.Split('\n')[0]}; divergence: {result.ReplayDivergence ?? "none"}; hits {Hits}; {watch.ElapsedMilliseconds} ms");
        return 0;
    }
}
