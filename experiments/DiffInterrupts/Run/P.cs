#nullable enable
using System.Reflection; using Fray; using Fray.Rewriter;
// DiffI.Run <target dll> <seed> <seconds>: whatever happens in .NET has to be among the results that Fray finds, and if the order of the events decides, that must be the only one.
var dll = Path.GetFullPath(args[0]); var seed = int.Parse(args[1]); var seconds = int.Parse(args[2]);
var o = Path.Combine(AppContext.BaseDirectory, $"rw-{Environment.ProcessId}.dll");
AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = dll, OutputPath = o, NewAssemblyName = "rw-" + Environment.ProcessId });
Func<int[], int[], int, string> Load(string p) => Assembly.LoadFrom(p).GetType("DiffI.T")!.GetMethod("Run")!.CreateDelegate<Func<int[], int[], int, string>>();
var model = Load(o); var real = Load(dll); var ignores = Assembly.LoadFrom(dll).GetType("DiffI.T")!.GetMethod("IgnoresInterrupts")!.CreateDelegate<Func<int, bool>>();
var rnd = new Random(seed); var clock = System.Diagnostics.Stopwatch.StartNew(); int settled = 0, early = 0, retries = 0, mismatches = 0, interrupted = 0, signaled = 0, several = 0, severalInReality = 0; var perKind = new int[28];
var windows = OperatingSystem.IsWindows(); var is11 = Environment.Version.Major >= 11;
// Whether it is certain that a signal ends the wait if an interrupt follows right after it, as soon as the thread really waits.
bool IsSure(int kind) => !ignores(kind) && (kind is >= 14 and <= 18 or 21 or 22 or 26 or 27 || (kind == 23 && !windows));
(SortedSet<string> Logs, string? Bug) Model(int[] kinds, int[] events, bool settle, int iterations, int modelSeed)
{
    var logs = new SortedSet<string>();
    foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos })
    {
        var r = FrayTestRunner.Run(() => { logs.Add(model(kinds, events, settle ? 1000 : -1)); }, new FrayConfiguration { Iterations = iterations, Seed = modelSeed, MaxScheduledSteps = 1_000_000, AllowSpuriousWakeups = false, Scheduler = scheduler });
        if (r.BugFound != null || r.AbortedIterations > 0) { return (logs, r.BugFound != null ? r.ErrorReport : "ABORTED"); }
    }
    return (logs, null);
}
string? Check(int[] kinds, int[] events, bool settle)
{
    var (logs, bug) = Model(kinds, events, settle, settle ? 20 : 100, 7);
    if (bug != null) return "BUG " + bug;
    if (settle && logs.Count > 1 && events.Where(e => e == 2).Any() == false && !kinds.Any(ignores)) return "several results without a reason: " + string.Join(' ', logs);
    if (settle && logs.Count > 1 && kinds.All(IsSure)) return "several results, although the order decides: " + string.Join(' ', logs);
    if (logs.Count > 1) several++;
    var seen = new SortedSet<string>(); string? wrong = null;
    for (var attempt = 0; attempt < (settle ? 1 : 400); attempt++)
    {
        var pauses = settle ? new[] { 3, 20, 100, 500 } : new[] { -rnd.Next(1, 3000) }; wrong = null;
        foreach (var pause in pauses)
        {
            var log = real(kinds, events, pause);
            if (logs.Contains(log)) { seen.Add(log); wrong = null; foreach (var c in log) { if (c == 'I') interrupted++; else signaled++; } break; }
            // Perhaps it is only rare.
            for (var s = 100; s < 104 && !logs.Contains(log); s++) { var (more, b) = Model(kinds, events, settle, 3000, s); if (b != null) return "BUG " + b; logs.UnionWith(more); }
            if (logs.Contains(log)) { retries++; break; }
            wrong = log; retries++;
        }
        if (wrong != null) return $"real {wrong}, model {string.Join(' ', logs)}";
    }
    if (seen.Count > 1) severalInReality++;
    return null;
}
while (clock.Elapsed.TotalSeconds < seconds && mismatches < 5)
{
    var settle = rnd.Next(3) > 0; if (settle) settled++; else early++;
    // On Windows, .NET 11 only notices an interrupt during a join (24 and 25), so the result would depend on luck.
    var kinds = Enumerable.Range(0, rnd.Next(1, settle ? 6 : 4)).Select(_ => rnd.Next(28)).Select(k => k is 24 or 25 && windows && is11 ? k - 5 : k).ToArray(); var events = Enumerable.Range(0, rnd.Next(1, settle ? 8 : 5)).Select(_ => rnd.Next(4)).ToArray();
    var difference = Check(kinds, events, settle); if (difference == null) { foreach (var k in kinds) perKind[k]++; continue; }
    mismatches++;
    for (var i = 0; i < events.Length;) { var fewer = events.Where((_, j) => j != i).ToArray(); if (Check(kinds, fewer, settle) is { } d) { events = fewer; difference = d; } else i++; }
    for (var i = 0; i < kinds.Length && kinds.Length > 1;) { var fewer = kinds.Where((_, j) => j != i).ToArray(); if (Check(fewer, events, settle) is { } d) { kinds = fewer; difference = d; } else i++; }
    Console.WriteLine($"MISMATCH {(settle ? "settled" : "early")} kinds {string.Join(' ', kinds)} events {string.Join(' ', events)}\n  {(difference.Length > 1500 ? difference[..1500] : difference)}");
}
Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} seed {seed}: {settled} settled and {early} early programs, {retries} retries, {mismatches} mismatches; {signaled} waits ended by signals, {interrupted} by interrupts; {several} programs with several results, {severalInReality} also in reality; least used kind {perKind.Where(n => n > 0).DefaultIfEmpty().Min()} times");
Environment.Exit(mismatches == 0 ? 0 : 1);
