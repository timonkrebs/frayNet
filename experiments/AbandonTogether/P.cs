// A thread ends without releasing its mutexes. Can others see that one of them is free while it still holds the next one? AbandonTogether <rounds>
var rounds = int.Parse(args[0]);
string Look(int count, bool together, bool lastFirst)
{
    int partly = 0, all = 0;
    for (var round = 0; round < rounds; round++)
    {
        var m = Enumerable.Range(0, count).Select(_ => new Mutex()).ToArray(); var got = new ManualResetEventSlim(); var end = 0;
        var owner = new Thread(() => { if (together) WaitHandle.WaitAll(m); else foreach (var x in m) x.WaitOne(); got.Set(); while (Volatile.Read(ref end) == 0) { } }); owner.Start(); got.Wait();
        var (first, last) = lastFirst ? (m[^1], m[0]) : (m[0], m[^1]);
        static bool IsFree(Mutex x) { try { return x.WaitOne(0); } catch (AbandonedMutexException) { return true; } }
        Volatile.Write(ref end, 1);
        while (!IsFree(first)) { }
        if (IsFree(last)) all++; else partly++;
        owner.Join(); foreach (var x in m) x.Dispose();
    }
    return $"{partly} of {partly + all}";
}
Console.WriteLine($".NET {Environment.Version}, {Environment.ProcessorCount} processors; the first one is free, but the last one is not: 2 mutexes {Look(2, false, false)}, in the other direction {Look(2, false, true)}; 60 mutexes {Look(60, false, false)}, in the other direction {Look(60, false, true)}; WaitAll with 2 {Look(2, true, false)}, in the other direction {Look(2, true, true)}; WaitAll with 60 {Look(60, true, false)}, in the other direction {Look(60, true, true)}");
