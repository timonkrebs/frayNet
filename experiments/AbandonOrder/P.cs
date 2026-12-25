var go = new SemaphoreSlim(0);
// Which of its mutexes does a thread abandon first? One thread waits for any of them.
string Order(int count, Action<Mutex[]> acquire)
{
    var results = new SortedDictionary<string, int>();
    for (var round = 0; round < 20; round++)
    {
        var m = Enumerable.Range(0, count).Select(_ => new Mutex()).ToArray(); var got = new ManualResetEventSlim(); var end = new ManualResetEventSlim(); var index = "";
        var owner = new Thread(() => { acquire(m); got.Set(); end.Wait(); }); owner.Start(); got.Wait();
        var waiter = new Thread(() => { try { index = "not abandoned " + WaitHandle.WaitAny(m); } catch (AbandonedMutexException e) { index = e.MutexIndex.ToString(); } }); waiter.Start();
        while ((waiter.ThreadState & ThreadState.WaitSleepJoin) == 0) Thread.Yield(); Thread.Sleep(3); end.Set(); owner.Join(); waiter.Join();
        results[index] = results.GetValueOrDefault(index) + 1;
    }
    return string.Join(" ", results.Select(r => $"{r.Key} ({r.Value}x)"));
}
Console.WriteLine($".NET {Environment.Version}: takes 0,1,2: {Order(3, m => { m[0].WaitOne(); m[1].WaitOne(); m[2].WaitOne(); })}; takes 2,1,0: {Order(3, m => { m[2].WaitOne(); m[1].WaitOne(); m[0].WaitOne(); })}; takes 1,2,0: {Order(3, m => { m[1].WaitOne(); m[2].WaitOne(); m[0].WaitOne(); })}; 0,1 then 0 again: {Order(2, m => { m[0].WaitOne(); m[1].WaitOne(); m[0].WaitOne(); })}; WaitAll(0,1): {Order(2, m => WaitHandle.WaitAll(m))}; WaitAll(1,0): {Order(2, m => WaitHandle.WaitAll(new[] { m[1], m[0] }))}; 0,1, releases 0, takes 0: {Order(2, m => { m[0].WaitOne(); m[1].WaitOne(); m[0].ReleaseMutex(); m[0].WaitOne(); })}");
// The whole order of three: the first of two waiting threads gets the first one, the other one gets the second one.
string All(Action<Mutex[]> acquire)
{
    var results = new SortedDictionary<string, int>();
    for (var round = 0; round < 120; round++)
    {
        var m = Enumerable.Range(0, 3).Select(_ => new Mutex()).ToArray(); var got = new ManualResetEventSlim(); var end = new ManualResetEventSlim(); var index = new int[2];
        var owner = new Thread(() => { acquire(m); got.Set(); end.Wait(); }); owner.Start(); got.Wait();
        var waiters = new Thread[2];
        for (var i = 0; i < 2; i++)
        {
            var me = i;
            waiters[i] = new Thread(() => { try { WaitHandle.WaitAny(m); index[me] = 9; } catch (AbandonedMutexException e) { index[me] = e.MutexIndex; } go.Wait(); });
            waiters[i].Start(); while ((waiters[i].ThreadState & ThreadState.WaitSleepJoin) == 0) Thread.Yield(); Thread.Sleep(2);
        }
        end.Set(); owner.Join(); Thread.Sleep(2); go.Release(2); foreach (var w in waiters) w.Join();
        var order = $"{index[0]}{index[1]}"; results[order] = results.GetValueOrDefault(order) + 1;
    }
    return string.Join(" ", results.Select(r => $"{r.Key} ({r.Value}x)"));
}
Console.WriteLine($".NET {Environment.Version}: takes 1,0,2: {All(m => { m[1].WaitOne(); m[0].WaitOne(); m[2].WaitOne(); })}; WaitAll(0,1,2): {All(m => WaitHandle.WaitAll(m))}; WaitAll(2,0,1): {All(m => WaitHandle.WaitAll(new[] { m[2], m[0], m[1] }))}; takes 1, then WaitAll(0,1,2): {All(m => { m[1].WaitOne(); WaitHandle.WaitAll(m); })}");
