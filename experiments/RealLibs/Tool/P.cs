// RealLibs correct <regex> [iterations] [schedulers]   | RealLibs bugs <regex> [iterations] [schedulers] | RealLibs replay (in a new process: what REPORTS=<dir> holds)
using System.Diagnostics; using System.Reflection; using System.Text.RegularExpressions; using Fray; using Fray.Core; using Fray.Rewriter; using RealLibs;
var mode = args[0]; var filter = new Regex(args.Length > 1 ? args[1] : "."); var iterations = args.Length > 2 ? int.Parse(args[2]) : 100;
var schedulers = args.Length > 3 ? args[3].Split(',').Select(Enum.Parse<SchedulerKind>).ToArray() : [SchedulerKind.Random, SchedulerKind.Pct]; var bad = 0;
var type = Environment.GetEnvironmentVariable("TYPE") ?? "Correct"; var dir = Directory.CreateTempSubdirectory("reallibs-"); var keep = Environment.GetEnvironmentVariable("REPORTS"); var reports = keep ?? Path.Combine(dir.FullName, "reports");
var from = AppContext.BaseDirectory; var libraries = Environment.GetEnvironmentVariable("REWRITE")?.Split(',') ?? [];
foreach (var f in Directory.GetFiles(from, "*.dll").Where(f => !Path.GetFileName(f).StartsWith("Mono.Cecil") && Path.GetFileName(f) != "RealLibs.dll").Concat(Directory.GetFiles(from, "RealLibs.Code.pdb"))) File.Copy(f, Path.Combine(dir.FullName, Path.GetFileName(f)));
foreach (var f in libraries.Append("RealLibs.Code.dll")) AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = Path.Combine(dir.FullName, f), OutputPath = Path.Combine(dir.FullName, f), InstrumentMemoryAccesses = true });
var alc = new System.Runtime.Loader.AssemblyLoadContext("code"); alc.Resolving += (c, n) => { var p = Path.Combine(dir.FullName, n.Name + ".dll"); return n.Name is "Fray" || !File.Exists(p) ? null : c.LoadFromAssemblyPath(p); };
var code = alc.LoadFromAssemblyPath(Path.Combine(dir.FullName, "RealLibs.Code.dll"));
Action Target(string type, string name) => code.GetType("RealLibs." + type)!.GetMethod(name)!.CreateDelegate<Action>();
IEnumerable<string> Names(string type) => code.GetType("RealLibs." + type)!.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name).Where(n => filter.IsMatch(n));
static string First(string? text) => string.Join(" | ", (text ?? "").Split('\n').Where(l => l.Trim().Length > 0).Take(14).Select(l => l.Trim())).Replace("System.", "");
if (mode == "correct")
    foreach (var name in Names(type))
    {
        var line = $"{name,-28}"; var target = Target(type, name);
        foreach (var scheduler in schedulers)
        {
            var t = Stopwatch.GetTimestamp(); var r = FrayTestRunner.Run(target, new FrayConfiguration { Iterations = iterations, Seed = 1, Scheduler = scheduler, AllowUncontrolledThreads = true }); var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            line += $" {scheduler} {ms / r.Iterations,7:0.00} ms"; if (r.AbortedIterations > 0) line += $" {r.AbortedIterations} CUT OFF";
            if (r.BugFound != null) { bad++; line += $"\n  BAD {scheduler} iteration {r.Iterations} after {ms / 1000:0.0} s: {First(r.ErrorReport)}"; }
        }
        Console.WriteLine(line);
    }
else if (mode == "bugs")
    foreach (var name in Names("Bugs"))
    {
        var expected = name.Split('_')[^1]; var line = $"{name,-24}"; var target = Target("Bugs", name);
        foreach (var scheduler in schedulers)
        {
            var t = Stopwatch.GetTimestamp(); var r = FrayTestRunner.Run(target, new FrayConfiguration { Iterations = iterations, Seed = 1, Scheduler = scheduler, AllowUncontrolledThreads = true, ReportDirectory = Path.Combine(reports, name + "." + scheduler) }); var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            var ok = expected == "Deadlock" ? r.BugFound is DeadlockException : r.BugFound?.Message == expected; line += $" {scheduler} #{r.Iterations} {ms / 1000:0.0} s"; if (!ok) { bad++; line += $" BAD: {First(r.ErrorReport)}"; continue; }
            for (var i = 0; i < 3; i++) line += Replay(target, r.ReportPath!, r.BugFound!.GetType().Name + ": " + r.BugFound.Message.Split('\n')[0]);
        }
        Console.WriteLine(line);
    }
else
    foreach (var report in Directory.GetDirectories(reports, "recording_*", SearchOption.AllDirectories))
    {
        var name = Path.GetFileName(Path.GetDirectoryName(report))!; if (!filter.IsMatch(name)) continue; var expected = name.Split('.')[0].Split('_')[^1];
        Console.WriteLine($"{name,-34}{Replay(Target("Bugs", name.Split('.')[0]), report, expected == "Deadlock" ? "Deadlock" : expected)}");
    }
Console.WriteLine($"END {mode}: {bad} BAD, .NET {Environment.Version}"); try { dir.Delete(true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Windows still uses it. */ } return bad == 0 ? 0 : 1;
string Replay(Action target, string report, string expected)
{
    var r = FrayTestRunner.Run(target, FrayConfiguration.Replay(report)); var found = r.BugFound == null ? "nothing" : r.BugFound.GetType().Name + ": " + r.BugFound.Message.Split('\n')[0];
    if (r.ReplayDivergence == null && found.Contains(expected)) return " =";
    bad++; return $" BAD REPLAY: {r.ReplayDivergence} | {found}";
}
