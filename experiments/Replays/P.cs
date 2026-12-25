using System.Reflection;
using Fray;
using Fray.Rewriter;
// ApiReplay4 explore <Fray.TargetCode.dll> <names file> <seeds> <dir>: explores every buggy target with every scheduler, saves the reports, replays each one right away.
// ApiReplay4 replay <dir>: replays them in a new process.
var dir = args[^1];
string Of(FrayResult r) => r.BugFound == null ? "no bug" : r.BugFound.GetType().Name + ": " + r.BugFound.Message.Split('\n')[0].TrimEnd('\r');
Action Target(Assembly assembly, string name) => name.Contains('.') && !name.Contains(':') ? assembly.GetType("Fray.TargetCode." + name.Split('.')[0]).GetMethod(name.Split('.')[1]).CreateDelegate<Action>() : name.Contains(':') ? Bind(assembly, name.Split(':', 2)) : assembly.GetTypes().Where(t => t.Namespace == "Fray.TargetCode").Select(t => t.GetMethod(name, BindingFlags.Public | BindingFlags.Static)).First(m => m != null).CreateDelegate<Action>();
Action Bind(Assembly assembly, string[] parts) { var m = new[] { "MemoryTargets", "CallbackTargets", "CollectionTargets" }.Select(t => assembly.GetType("Fray.TargetCode." + t).GetMethod(parts[0])).First(x => x != null).CreateDelegate<Action<string>>(); return () => m(parts[1]); }
var dll = Path.Combine(dir, "Rewritten.dll"); int all = 0, exact = 0;
void Check(string target, string expected, Action code, string report)
{
    var again = FrayTestRunner.Run(code, FrayConfiguration.Replay(report)); all++;
    if (Of(again) == expected && again.ReplayDivergence == null) exact++; else Console.WriteLine($"{target}: <{expected}> replayed <{Of(again)}>, divergence {again.ReplayDivergence?.ToString().Split('\n')[0]}");
}
if (args[0] == "explore")
{
    AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = args[1], OutputPath = dll, NewAssemblyName = "Rewritten" });
    var assembly = Assembly.LoadFrom(dll); var seeds = int.Parse(args[3]); var missed = new List<string>();
    foreach (var name in File.ReadAllLines(args[2]).Where(n => n.Contains(":") || !n.Contains(".") || assembly.GetType("Fray.TargetCode." + n.Split(".")[0]) != null))
    {
        var code = Target(assembly, name);
        foreach (var kind in new[] { SchedulerKind.Random, SchedulerKind.Fifo, SchedulerKind.Pct, SchedulerKind.Pos, SchedulerKind.Surw })
            for (var seed = 0; seed < seeds; seed++)
            {
                var reports = Path.Combine(dir, $"{Array.IndexOf(File.ReadAllLines(args[2]), name)}-{kind}-{seed}");
                var r = FrayTestRunner.Run(code, new FrayConfiguration { Iterations = 200, Seed = seed, ReportDirectory = reports, Scheduler = kind });
                if (r.BugFound == null) { if (kind == SchedulerKind.Random) missed.Add($"{name} seed {seed}"); continue; }
                var report = Directory.GetDirectories(reports).Single(); File.WriteAllText(Path.Combine(report, "expected"), Of(r)); File.WriteAllText(Path.Combine(report, "target"), name);
                Check($"{name} {kind} {seed}", Of(r), code, report);
            }
    }
    if (missed.Count > 0) Console.WriteLine("not found by Random: " + string.Join(", ", missed));
}
else
{
    var assembly = Assembly.LoadFrom(dll);
    foreach (var report in Directory.GetFiles(dir, "expected", SearchOption.AllDirectories).Select(Path.GetDirectoryName).OrderBy(x => x, StringComparer.Ordinal))
        Check(Path.GetFileName(Path.GetDirectoryName(report)), File.ReadAllText(Path.Combine(report, "expected")), Target(assembly, File.ReadAllText(Path.Combine(report, "target"))), report);
}
Console.WriteLine($".NET {Environment.Version} {args[0]}: {exact} of {all} bugs replayed exactly");
