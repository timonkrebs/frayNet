// Inflate <seconds> <pairs> [monitor|semaphore|ring]: plain .NET. Two threads use a NEW object at almost the same moment: one waits, the other one signals.
// .NET 11 then moves the lock from the header of the object into a Lock. Does anybody get lost in between? "ring" takes turns like Fray, with new threads each time.
var seconds = int.Parse(args[0]); var pairs = int.Parse(args[1]); var kind = args.Length > 2 ? args[2] : "monitor";
var clock = System.Diagnostics.Stopwatch.StartNew(); long End = seconds * 1000L, rounds = 0; var lost = 0;
string Fields(object o) => string.Join(" ", o.GetType().GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Where(f => f.FieldType == typeof(int) || f.FieldType == typeof(uint)).Select(f => $"{f.Name}={f.GetValue(o)}"));
var threads = new List<Thread>();
if (kind != "ring") for (var p = 0; p < pairs; p++)
{
    var pair = new Pair(); var seed = p;
    threads.Add(new Thread(() =>
    {
        var random = new Random(seed * 2);
        for (long round = 1; ; round++)
        {
            while (Volatile.Read(ref pair.Round) < round) { if (pair.Stop) return; }
            Thread.SpinWait(random.Next(40));
            if (kind == "monitor") { var o = pair.Object; lock (o) { while (!pair.Signaled) Monitor.Wait(o); } }
            else pair.Semaphore.Wait();
            Volatile.Write(ref pair.Waited, round);
        }
    }) { IsBackground = true });
    threads.Add(new Thread(() =>
    {
        var random = new Random(seed * 2 + 1);
        for (long round = 1; clock.ElapsedMilliseconds < End; round++)
        {
            pair.Object = new object(); pair.Signaled = false; if (kind != "monitor") pair.Semaphore = new SemaphoreSlim(0);
            Volatile.Write(ref pair.Round, round);
            // A semaphore spins for a while before it waits.
            Thread.SpinWait(kind == "monitor" ? random.Next(80) : random.Next(3) == 0 ? random.Next(200) : random.Next(6000));
            if (kind == "monitor") { var o = pair.Object; lock (o) { pair.Signaled = true; Monitor.Pulse(o); } } else pair.Semaphore.Release();
            var since = clock.ElapsedMilliseconds; var spins = 0;
            while (Volatile.Read(ref pair.Waited) < round)
            {
                if (++spins % 1000 == 0) Thread.Yield();
                if (spins % 100_000 == 0 && clock.ElapsedMilliseconds - since > 5000) { Interlocked.Increment(ref lost); Console.WriteLine($"{kind}: LOST in round {round}: " + (kind == "monitor" ? "" : Fields(pair.Semaphore))); return; }
            }
            Interlocked.Increment(ref rounds);
        }
        pair.Stop = true;
    }) { IsBackground = true });
}
else for (var p = 0; p < pairs; p++)
{
    var seed = p;
    threads.Add(new Thread(() =>
    {
        var random = new Random(seed); const int n = 6, turns = 120;
        while (clock.ElapsedMilliseconds < End)
        {
            var signals = Enumerable.Range(0, n).Select(_ => new SemaphoreSlim(0)).ToArray(); var turn = 0; var finished = new ManualResetEventSlim(); var at = 0;
            var picks = Enumerable.Range(0, turns + 1).Select(_ => random.Next(n)).ToArray(); var spins = Enumerable.Range(0, turns + 1).Select(_ => random.Next(4) == 0 ? random.Next(3000) : random.Next(100)).ToArray();
            var ring = Enumerable.Range(0, n).Select(i => new Thread(() =>
            {
                while (true)
                {
                    signals[i].Wait(); at = i;
                    while (true)
                    {
                        if (turn >= turns) { if (turn++ == turns) finished.Set(); foreach (var s in signals) if (s != signals[i]) s.Release(); return; }
                        Thread.SpinWait(spins[turn]); var next = picks[turn++]; if (next == i) continue; signals[next].Release(); break;
                    }
                }
            }) { IsBackground = true }).ToArray();
            foreach (var t in ring) t.Start(); signals[0].Release();
            if (!finished.Wait(10_000)) { Interlocked.Increment(ref lost); Console.WriteLine($"ring: LOST in turn {turn}, last ran {at}: " + string.Join("; ", signals.Select((s, i) => $"{i}: {Fields(s)} {ring[i].ThreadState}"))); return; }
            foreach (var t in ring) if (!t.Join(10_000)) { Interlocked.Increment(ref lost); Console.WriteLine("ring: a thread does not end"); return; }
            Interlocked.Add(ref rounds, turns);
        }
    }) { IsBackground = true });
}
foreach (var t in threads) t.Start(); Thread.Sleep((int)End + 500); foreach (var t in threads) t.Join(12_000);
Console.WriteLine($".NET {Environment.Version} on {Environment.OSVersion}: {kind} {rounds:N0} rounds, {lost} lost");

sealed class Pair { public long Round, Waited; public volatile bool Stop, Signaled; public object Object = new(); public SemaphoreSlim Semaphore = new(0); }
