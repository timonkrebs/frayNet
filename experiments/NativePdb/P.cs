class P
{
    static readonly object Lock = new();
    static int count;
    static void Fail()
    {
        lock (Lock)
        {
            count++;
            throw new InvalidOperationException("fails in line 10");
        }
    }
    static async Task FailLater()
    {
        await Task.Yield();
        throw new InvalidOperationException("fails in line 16");
    }
    static void Main()
    {
        foreach (var fail in new Action[] { Fail, () => FailLater().Wait() })
        {
            try { fail(); } catch (Exception e) { Console.WriteLine(e); }
        }
        ThreadPool.GetAvailableThreads(out var threads, out _);
        ((IAsyncResult)Task.CompletedTask).AsyncWaitHandle.WaitOne();
    }
}
