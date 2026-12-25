// Measures how long Fray takes for some typical tests: per iteration, and per step.
using System.Diagnostics;
using System.Runtime.InteropServices;
using Fray;

public static class Speed
{
    private sealed class Account { public readonly object Gate = new(); public int Balance; public void Add() { lock (Gate) Balance++; } }

    private static void Threads(int count, Action body)
    {
        var threads = Enumerable.Range(0, count).Select(_ => new Thread(() => body())).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
    }

    private static async Task Counts(SemaphoreSlim gate, int[] counter)
    {
        for (var i = 0; i < 5; i++) { await gate.WaitAsync(); counter[0]++; gate.Release(); await Task.Yield(); }
    }

    private static readonly (string Name, int Iterations, Action Test)[] Tests =
    {
        ("two threads that do nothing", 1000, () => Threads(2, () => { })),
        ("fields", 200, () => { var a = new Account(); Threads(3, () => { for (var i = 0; i < 100; i++) a.Balance++; }); }),
        ("locks", 200, () => { var a = new Account(); Threads(3, () => { for (var i = 0; i < 40; i++) a.Add(); }); }),
        ("async methods", 200, () => { var gate = new SemaphoreSlim(1); var c = new int[1]; Task.WaitAll(Counts(gate, c), Counts(gate, c), Counts(gate, c)); }),
        ("sleeping threads", 300, () => Threads(3, () => { for (var i = 0; i < 5; i++) Thread.Sleep(1000); })),
        ("a queue", 300, () => { var q = new System.Collections.Concurrent.BlockingCollection<int>(2); Threads(1, () => { var t = new Thread(() => { for (var i = 0; i < 20; i++) q.Add(i); q.CompleteAdding(); }); t.Start(); foreach (var _ in q.GetConsumingEnumerable()) { } t.Join(); }); }),
    };

    public static void Main()
    {
        Console.WriteLine($".NET {Environment.Version}, {RuntimeInformation.RuntimeIdentifier}, {Environment.ProcessorCount} processors");
        foreach (var (name, iterations, test) in Tests)
        {
            var times = new List<double>(); string problem = "";
            for (var round = 0; round < 5; round++)
            {
                var watch = Stopwatch.StartNew();
                var result = FrayTestRunner.Run(test, new FrayConfiguration { Iterations = iterations, Seed = 5 });
                times.Add(watch.Elapsed.TotalMilliseconds * 1000 / iterations);
                if (result.BugFound != null && name != "fields") problem = " " + result.BugFound.Message;
            }
            // The first round includes the compilation.
            times.RemoveAt(0); times.Sort();
            Console.WriteLine($"  {name,-30} {times[0],7:F0} {times[2],7:F0} µs per iteration (fastest, median){problem}");
        }
    }
}
