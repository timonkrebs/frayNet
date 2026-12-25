using System.Reflection; using Fray; using Fray.Rewriter;
// DiffI.Run <target dll> <seed> <seconds>: under Fray, every iteration must have the result of .NET.
var dll = Path.GetFullPath(args[0]); var seed = int.Parse(args[1]); var seconds = int.Parse(args[2]);
var o = Path.Combine(AppContext.BaseDirectory, $"rw-{Environment.ProcessId}.dll");
AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = dll, OutputPath = o, NewAssemblyName = "rw-" + Environment.ProcessId });
Func<int[], int[], int, string> Load(string p) => Assembly.LoadFrom(p).GetType("DiffI.T")!.GetMethod("Run")!.CreateDelegate<Func<int[], int[], int, string>>();
var model = Load(o); var real = Load(dll);
var rnd = new Random(seed); var clock = System.Diagnostics.Stopwatch.StartNew(); int programs = 0, retries = 0, mismatches = 0, interrupted = 0, signaled = 0; var perKind = new int[27];
string Model(int[] kinds, int[] events)
{
    string log = null;
    var r = FrayTestRunner.Run(() => { var l = model(kinds, events, 1000); if (log != null && log != l) throw new Exception($"schedule matters: {log} {l}"); log = l; }, new FrayConfiguration { Iterations = 20, Seed = 7, MaxScheduledSteps = 1_000_000, AllowSpuriousWakeups = false });
    return r.BugFound != null ? "BUG " + r.ErrorReport : r.AbortedIterations > 0 ? "ABORTED" : log!;
}
bool Differs(int[] kinds, int[] events, out string m, out string r)
{
    m = Model(kinds, events); r = "";
    foreach (var settle in new[] { 3, 20, 100 }) { r = real(kinds, events, settle); if (r == m) return false; retries++; }
    return true;
}
while (clock.Elapsed.TotalSeconds < seconds && mismatches < 5)
{
    // On Windows, .NET 11 only notices an interrupt during a join (24 and 25), so the result would depend on luck.
    var kinds = Enumerable.Range(0, rnd.Next(1, 6)).Select(_ => rnd.Next(27)).Select(k => k is 24 or 25 && OperatingSystem.IsWindows() && Environment.Version.Major >= 11 ? k - 5 : k).ToArray(); var events = Enumerable.Range(0, rnd.Next(1, 8)).Select(_ => rnd.Next(4)).ToArray(); programs++;
    if (!Differs(kinds, events, out var m, out var r)) { for (var i = 0; i < kinds.Length; i++) { perKind[kinds[i]]++; if (r[i] == 'I') interrupted++; else signaled++; } continue; }
    mismatches++;
    for (var i = 0; i < events.Length;) { var fewer = events.Where((_, j) => j != i).ToArray(); if (Differs(kinds, fewer, out var m2, out var r2)) { events = fewer; m = m2; r = r2; } else i++; }
    for (var i = 0; i < kinds.Length && kinds.Length > 1;) { var fewer = kinds.Where((_, j) => j != i).ToArray(); if (Differs(fewer, events, out var m2, out var r2)) { kinds = fewer; m = m2; r = r2; } else i++; }
    Console.WriteLine($"MISMATCH kinds {string.Join(' ', kinds)} events {string.Join(' ', events)}\n  model {(m.Length > 1500 ? m[..1500] : m)}\n  real  {r}");
}
Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} seed {seed}: {programs} programs, {retries} retries, {mismatches} mismatches; {signaled} waits ended by signals, {interrupted} by interrupts; least used kind {perKind.Where(n => n > 0).DefaultIfEmpty().Min()} times");
Environment.Exit(mismatches == 0 ? 0 : 1);
