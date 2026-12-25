using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Fray;
using Fray.Core;
using Fray.Core.Observers;

// Hang <seeds>: the test that did not end once on Windows with .NET 11, in a new process like there. Shows where the time goes if an execution takes longer than some seconds.
// Hang busy <threads>: keeps the processors busy until the end of its input.
if (args[0] == "busy")
{
    for (var i = 0; i < int.Parse(args[1]); i++)
    {
        new Thread(() => { var x = 0; while (true) { x++; } }) { IsBackground = true }.Start();
    }
    Console.In.ReadToEndAsync().Wait(TimeSpan.FromMinutes(20));
    return 0;
}
var seeds = int.Parse(args[0]);
var clock = Stopwatch.StartNew();
var slowest = 0L;
var hits = 0;
foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Surw, SchedulerKind.Pct, SchedulerKind.Pos })
{
    for (var seed = 0; seed < seeds; seed++)
    {
        var log = new Log();
        var began = clock.ElapsedMilliseconds;
        var result = FrayTestRunner.Run(() =>
        {
            log.Attach();
            Body();
        }, new FrayConfiguration { Scheduler = scheduler, Iterations = 1, Seed = seed, IterationTimeoutMs = 10_000 });
        var time = clock.ElapsedMilliseconds - began;
        slowest = Math.Max(slowest, time);
        var hangs = result.ErrorReport?.Contains("did not finish") == true;
        if (hangs || time > 4000)
        {
            hits++;
            Console.WriteLine($"{(hangs ? "HANG" : "slow")}: {scheduler}, seed {seed}, {time} ms, {began} ms after the start of the process, garbage collections {GC.CollectionCount(0)}/{GC.CollectionCount(2)}, paused {GC.GetTotalPauseDuration().TotalMilliseconds:N0} ms");
            Console.WriteLine(log.Describe());
            if (hangs)
            {
                Console.WriteLine(result.ErrorReport);
                Stacks();
                Thread.Sleep(5000);
                Console.WriteLine("After another moment:\n" + log.Describe());
            }
        }
    }
}
Console.WriteLine($".NET {Environment.Version}: {hits} hits, slowest {slowest} ms, all {clock.ElapsedMilliseconds} ms");
return hits > 0 ? 1 : 0;

static void Stacks()
{
    try
    {
        var tool = Process.Start(new ProcessStartInfo("dotnet-stack", ["report", "-p", Environment.ProcessId.ToString()]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = tool.StandardOutput.ReadToEndAsync();
        Console.WriteLine(output.Wait(60_000) ? output.Result : "dotnet-stack takes too long");
    }
    catch (Exception e)
    {
        Console.WriteLine($"no stacks: {e.Message}");
    }
}

static void Body()
{
    var gate = new object();
    var queue = new Queue<int>();
    var failures = new FrayShared<int>(0);
    void Consume()
    {
        FrayMonitor.Enter(gate);
        try
        {
            while (queue.Count == 0)
            {
                FrayMonitor.Wait(gate);
            }
            queue.Dequeue();
        }
        finally
        {
            FrayMonitor.Exit(gate);
        }
    }
    void Fail()
    {
        failures.Value = failures.Value + 1;
        if (failures.Value == 1)
        {
            throw new InvalidOperationException("expected failure");
        }
    }
    var threads = new List<FrayThread>
    {
        FrayThread.StartNew(Consume), FrayThread.StartNew(Consume), FrayThread.StartNew(Fail), FrayThread.StartNew(Fail),
        FrayThread.StartNew(() =>
        {
            for (var i = 0; i < 2; i++)
            {
                FrayMonitor.Enter(gate);
                queue.Enqueue(i);
                FrayMonitor.Pulse(gate);
                FrayMonitor.Exit(gate);
            }
        }),
    };
    threads.ForEach(t => t.Join());
}

/// <summary>When which thread got the turn.</summary>
sealed class Log : IScheduleObserver
{
    private readonly long _began = Stopwatch.GetTimestamp();
    private readonly string[] _entries = new string[1000];
    private int _count;
    private RunContext? _context;

    private void Add(string what)
    {
        var index = Interlocked.Increment(ref _count) - 1;
        if (index < _entries.Length)
        {
            _entries[index] = $"{Stopwatch.GetElapsedTime(_began).TotalMilliseconds:N1} ms: {what}";
        }
    }

    public void Attach()
    {
        _context = FrayRuntime.CurrentThreadContext!.RunContext;
        ((IList)_context.Observers).Add(this);
        Add("the test begins");
    }

    public void OnExecutionStart() { }

    public void OnNewSchedule(IReadOnlyList<ThreadContext> allThreads, ThreadContext scheduled) =>
        Add($"{Environment.CurrentManagedThreadId} gives the turn to {scheduled.Index}, {scheduled.PendingOperation.GetType().Name}, step {_context!.Step}");

    public void OnContextSwitch(ThreadContext current, ThreadContext next) { }

    public void OnReportError(Exception exception) => Add($"{Environment.CurrentManagedThreadId} has reported {exception.GetType().Name}");

    public void OnExecutionDone(Exception? bugFound) => Add("done");

    public string Describe()
    {
        var text = string.Join("\n", _entries.Where(entry => entry != null).Select(entry => "    " + entry));
        foreach (var thread in _context?.RegisteredThreads.ToList() ?? new List<ThreadContext>())
        {
            var signal = typeof(ThreadContext).GetField("_signal", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(thread)!;
            var fields = signal.GetType().GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Where(field => field.FieldType == typeof(int)).Select(field => $"{field.Name}={field.GetValue(signal)}");
            text += $"\n    thread {thread.Index} (managed {thread.Thread.ManagedThreadId}): {thread.State}, {thread.PendingOperation.GetType().Name}, {thread.Thread.ThreadState}, {string.Join(" ", fields)}";
        }
        return text;
    }
}
