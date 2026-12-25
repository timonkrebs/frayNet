// Is a mutex abandoned as soon as Join of its owner returns? And IsAlive, a continuation of a task with a thread of its own, or the event that the owner sets last?
using System.Runtime.InteropServices;
Console.WriteLine($"# {RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier}");
void Measure(string name, bool named, Action<Thread, ManualResetEventSlim> wait)
{
    var seen = new SortedDictionary<string, int>(); var clock = System.Diagnostics.Stopwatch.StartNew(); var n = 0;
    while (clock.Elapsed.TotalSeconds < 4)
    {
        n++;
        using var mutex = named ? new Mutex(false, $"fray-abandon-{Environment.ProcessId}-{n}") : new Mutex(); using var last = new ManualResetEventSlim();
        var owner = new Thread(() => { mutex.WaitOne(); last.Set(); }) { IsBackground = true }; owner.Start(); wait(owner, last);
        string result;
        try { result = mutex.WaitOne(0).ToString(); } catch (AbandonedMutexException) { result = "abandoned"; }
        if (result == "False") { var spin = System.Diagnostics.Stopwatch.StartNew(); while (true) { try { if (mutex.WaitOne(0)) { result += ", then True"; break; } } catch (AbandonedMutexException) { result += ", then abandoned"; break; } } }
        seen[result] = seen.GetValueOrDefault(result) + 1; mutex.ReleaseMutex(); owner.Join();
    }
    Console.WriteLine($"{name}{(named ? ", named" : "")}: {string.Join("; ", seen.Select(x => $"{x.Value} times {x.Key}"))}");
}
foreach (var named in new[] { false, true })
{
    Measure("Join()", named, (t, _) => t.Join());
    Measure("Join(1000)", named, (t, _) => t.Join(1000));
    Measure("IsAlive", named, (t, _) => { while (t.IsAlive) { } });
    Measure("ThreadState", named, (t, _) => { while ((t.ThreadState & ThreadState.Stopped) == 0) { } });
    Measure("last operation", named, (_, last) => last.Wait());
}
