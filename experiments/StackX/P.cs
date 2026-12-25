using System.Runtime.CompilerServices;
unsafe class P
{
    static long top;
    [MethodImpl(MethodImplOptions.NoInlining)] static long Down() { var local = stackalloc byte[64]; if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) return top - (long)local; return Down() + (local[0] == 1 ? 1 : 0); }
    static void Main()
    {
        var t = new Thread(() => { byte b; top = (long)&b; Console.WriteLine($"{Environment.Version} {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}: usable stack of a thread {Down() / 1024} KB"); }); t.Start(); t.Join();
        Task.Run(() => { byte b; top = (long)&b; Console.WriteLine($"  of a pool thread {Down() / 1024} KB"); }).Wait();
        byte c; top = (long)&c; Console.WriteLine($"  of the main thread {Down() / 1024} KB");
    }
}
