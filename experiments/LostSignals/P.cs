// Usage: LostSignals <seconds per case>: does .NET itself lose an interrupt, or miss that a token is canceled?
using System.Diagnostics;
using System.Runtime.InteropServices;

var limit = TimeSpan.FromSeconds(double.Parse(args[0]));
Console.WriteLine($".NET {Environment.Version} on {RuntimeInformation.RuntimeIdentifier}, {Environment.ProcessorCount} processors");
using var never = new ManualResetEvent(false);
var neverSlim = new ManualResetEventSlim();
var neverEnds = new TaskCompletionSource().Task;

// Every wait has a time limit. Whoever is still there when it is over was not woken up.
const int Long = 2_000;
Interrupted("Thread.Sleep", () => Thread.Sleep(Long));
Interrupted("WaitHandle.WaitOne", () => never.WaitOne(Long));
Interrupted("Thread.Join", () => Forever.Thread.Join(Long));
Interrupted("Monitor.Wait", () => { var o = new object(); lock (o) { Monitor.Wait(o, Long); } });
Interrupted("SemaphoreSlim.Wait", () => new SemaphoreSlim(0).Wait(Long));
Canceled("Task.Wait", token => neverEnds.Wait(Long, token));
Canceled("ManualResetEventSlim.Wait", token => neverSlim.Wait(Long, token));
Canceled("SemaphoreSlim.Wait", token => new SemaphoreSlim(0).Wait(Long, token));
Canceled("WaitHandle.WaitAny", token => { if (WaitHandle.WaitAny(new[] { never, token.WaitHandle }, Long) == 1) { throw new OperationCanceledException(); } });

void Interrupted(string name, Action wait) => Measure($"interrupt during {name}", () =>
{
    using var signal = new AutoResetEvent(false);
    var wasInterrupted = false;
    var thread = new Thread(() =>
    {
        try
        {
            signal.WaitOne();
            wait();
        }
        catch (ThreadInterruptedException)
        {
            wasInterrupted = true;
        }
    });
    thread.Start();
    signal.Set();
    thread.Interrupt();
    thread.Join();
    return wasInterrupted;
});

void Canceled(string name, Action<CancellationToken> wait) => Measure($"cancellation of {name}", () =>
{
    using var source = new CancellationTokenSource();
    var token = source.Token;
    var canceler = Task.Run(source.Cancel);
    var wasCanceled = false;
    try
    {
        wait(token);
    }
    catch (OperationCanceledException)
    {
        wasCanceled = true;
    }
    canceler.Wait();
    return wasCanceled;
});

// Several at once, so that they get in each other's way.
void Measure(string name, Func<bool> succeeds)
{
    long runs = 0, lost = 0;
    var time = Stopwatch.StartNew();
    var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(() =>
    {
        while (time.Elapsed < limit)
        {
            Interlocked.Increment(ref runs);
            if (!succeeds())
            {
                Interlocked.Increment(ref lost);
            }
        }
    })).ToList();
    threads.ForEach(t => t.Start());
    threads.ForEach(t => t.Join());
    Console.WriteLine($"  {name}: {lost} of {runs:N0} lost{(lost > 0 ? "   <=====" : "")}");
}

internal static class Forever
{
    public static readonly Thread Thread = Start();

    private static Thread Start()
    {
        var thread = new Thread(() => System.Threading.Thread.Sleep(Timeout.Infinite)) { IsBackground = true };
        thread.Start();
        return thread;
    }
}
