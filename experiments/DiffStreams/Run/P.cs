using System.Reflection; using Fray; using Fray.Rewriter;
// Diff7.Run <target dll> <seed> <seconds> <kinds, such as 01234> <s|f> | <target dll> program <numbers> [iterations]
var dll = Path.GetFullPath(args[0]);
System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (c, n) => Path.Combine(Path.GetDirectoryName(dll)!, n.Name + ".dll") is var x && File.Exists(x) ? c.LoadFromAssemblyPath(x) : null;
var o = Path.Combine(AppContext.BaseDirectory, $"rw-{Environment.ProcessId}.dll");
AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = dll, OutputPath = o, NewAssemblyName = "rw-" + Environment.ProcessId });
(Func<int[], int, bool, int, string>, Type) Load(string p) { var t = Assembly.LoadFrom(p).GetType("Diff7.T")!; return (t.GetMethod("Run")!.CreateDelegate<Func<int[], int, bool, int, string>>(), t); }
var (model, _) = Load(o); var (real, type) = Load(dll); var ops = type.GetMethod("Ops")!.CreateDelegate<Func<int, int>>();
string? bug = null;
Dictionary<string, int> Model(int[] p, int iterations, int seed = 7, bool all = false)
{
    var set = new Dictionary<string, int>(); bug = null;
    foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos })
    {
    if (bug != null && !all) break;
    if (!all && Environment.GetEnvironmentVariable("SCHED") is { } only && only != scheduler.ToString()) continue;
    var r = FrayTestRunner.Run(() => { var l = model(p, 0, true, 0); lock (set) set[l] = set.GetValueOrDefault(l) + 1; }, new FrayConfiguration { Iterations = (iterations + 2) / 3, Seed = seed, Scheduler = scheduler, MaxScheduledSteps = int.Parse(Environment.GetEnvironmentVariable("STEPS") ?? "1000000"), ReportLivelocks = Environment.GetEnvironmentVariable("LIVE") != null, IterationTimeoutMs = 20_000, AllowUncontrolledThreads = p[0] == 5 });
    if (r.BugFound != null) bug = $"BUG {scheduler} " + r.ErrorReport; else if (r.AbortedIterations > 0) bug = "ABORTED";
    }
    return set;
}
if (args[1] == "program")
{
    var p = args[2].Split(' ').Select(int.Parse).ToArray(); var m = Model(p, args.Length > 3 ? int.Parse(args[3]) : 100);
    foreach (var (k, v) in m.OrderByDescending(x => x.Value).Take(int.Parse(Environment.GetEnvironmentVariable("SHOWN") ?? "12"))) Console.WriteLine($"model {v} times\n    {k}"); if (bug != null) Console.WriteLine(bug);
    foreach (var g in Enumerable.Range(0, 60).Select(i => real(p, 1, false, 1 << (i % 12))).GroupBy(x => x).OrderByDescending(g => g.Count()).Take(12)) Console.WriteLine($"real {g.Count()} times{(m.ContainsKey(g.Key) ? "" : " (NOT IN THE MODEL)")}\n    {g.Key}");
    return;
}
var seed = int.Parse(args[1]); var seconds = int.Parse(args[2]); var kinds = args[3]; var free = args[4] == "f";
var rnd = new Random(seed); var clock = System.Diagnostics.Stopwatch.StartNew();
int programs = 0, mismatches = 0, retries = 0, several = 0, unseen = 0; var words = new SortedDictionary<string, int>();
// How long to look for a result that Fray hardly ever finds: a thread may have to be slow in the middle of a method, for example.
var patience = 240;
// Says what takes so long, and whether that is Fray or .NET.
var now = ""; var phase = ""; var since = 0.0; var hasEnded = false;
void Enter(string what) { phase = what; since = clock.Elapsed.TotalSeconds; }
new Thread(() =>
{
    for (var next = 60.0; !Volatile.Read(ref hasEnded); Thread.Sleep(1000))
    {
        var duration = clock.Elapsed.TotalSeconds - since;
        if (duration < 60) { next = 60; continue; }
        if (duration >= next) { Console.WriteLine($"SLOW {phase} for {duration:0} s after {clock.Elapsed.TotalSeconds:0} s: {now}"); Console.Out.Flush(); next *= 2; }
        if (clock.Elapsed.TotalSeconds > seconds + 1200) { Console.WriteLine($"GIVES UP {phase}: {now}"); Console.Out.Flush(); Environment.Exit(3); }
    }
}) { IsBackground = true }.Start();
// Whether reality shows something that the model does not know.
bool Differs(int[] p, out string m, out string r)
{
    now = string.Join(' ', p); Enter("Fray");
    var slow = p[0] == 5 && free ? 8 : 1; /* waits in vain for the library */ var set = Model(p, (free ? 150 : 6) / slow); r = "";
    if (bug != null) { m = bug; return true; }
    if (set.Count > 1) { several++; if (!free && Environment.GetEnvironmentVariable("SHOW") != null && several <= 6) { Console.WriteLine($"SEVERAL {string.Join(' ', p)}"); foreach (var (k, v) in set.OrderByDescending(x => x.Value).Take(3)) Console.WriteLine($"   {v} times {k}"); } }
    var seen = new HashSet<string>();
    for (var i = 0; i < (free ? 25 : 1); i++)
    {
        Enter(".NET"); r = real(p, 1, false, 1 << rnd.Next(12)); seen.Add(r); Enter("Fray");
        if (set.ContainsKey(r)) continue;
        retries++;
        foreach (var (k, v) in Model(p, (free ? 3000 : 60) / slow, 11 + i)) set[k] = set.GetValueOrDefault(k) + v;
        if (set.ContainsKey(r)) continue;
        // The threads had not come to rest yet?
        Enter(".NET"); foreach (var settle in new[] { 4, 30, 100 }) { r = real(p, settle, false, free ? 1 << rnd.Next(12) : 0); if (set.ContainsKey(r)) break; }
        if (set.ContainsKey(r)) continue;
        // Or this is one of the results that Fray only finds in one of many attempts.
        var look = System.Diagnostics.Stopwatch.StartNew(); var looks = 0;
        for (; looks < 400_000 && !set.ContainsKey(r) && look.Elapsed.TotalSeconds < patience; looks += 300) { Enter("last look"); foreach (var (k, v) in Model(p, 300, 1_000_000 * (i + 1) + looks, true)) set[k] = set.GetValueOrDefault(k) + v; }
        if (set.ContainsKey(r)) continue;
        m = $"{looks} last looks\n    " + string.Join("\n    ----\n    ", set.OrderByDescending(x => x.Value).Take(4).Select(x => x.Value + " times " + x.Key)); return true;
    }
    if (set.Count > seen.Count) unseen++;
    m = ""; return false;
}
while (clock.Elapsed.TotalSeconds < seconds && mismatches < 4)
{
    var kind = kinds[rnd.Next(kinds.Length)] - '0'; var threads = !free ? 1 : rnd.Next(2, 5); if (free) threads = Math.Min(threads, 3);
    var steps = Enumerable.Range(0, free ? rnd.Next(2, 8) : rnd.Next(3, 24)).Select(_ => new[] { rnd.Next(threads), rnd.Next(ops(kind)), rnd.Next(12), rnd.Next(12) }).ToArray();
    var head = new[] { kind, rnd.Next(100000), threads, free ? 1 : 0 };
    var p = head.Concat(steps.SelectMany(x => x)).ToArray(); programs++;
    if (Environment.GetEnvironmentVariable("TRACE") != null) Console.WriteLine(string.Join(' ', p));
    if (!Differs(p, out var m, out var r))
    {
        foreach (System.Text.RegularExpressions.Match x in System.Text.RegularExpressions.Regex.Matches(r, @"[A-Za-z]+Exception|True|False|ok|completed|break|stopped|E\d+|all")) words[kind + x.Value] = words.GetValueOrDefault(kind + x.Value) + 1;
        continue;
    }
    mismatches++;
    Console.WriteLine($"MISMATCH {string.Join(' ', p)}\n  model\n    {m}\n  real\n    {r}");
    patience = 20;
    for (var i = 0; i < steps.Length && clock.Elapsed.TotalSeconds < seconds + 30;) { var fewer = steps.Where((_, j) => j != i).ToArray(); if (Differs(head.Concat(fewer.SelectMany(x => x)).ToArray(), out var m2, out var r2)) { steps = fewer; m = m2; r = r2; } else i++; }
    patience = 240;
    var shorter = head.Concat(steps.SelectMany(x => x)).ToArray();
    if (shorter.Length < p.Length) Console.WriteLine($"  perhaps also {string.Join(' ', shorter)}\n  model\n    {m}\n  real\n    {r}");
}
Volatile.Write(ref hasEnded, true);
Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} seed {seed} kinds {kinds} {args[4]}: {programs} programs, {mismatches} mismatches, {retries} retries, {several} with several results, {unseen} of them with some that reality did not show; {string.Join(", ", words.Select(x => x.Key + " " + x.Value))}");
Environment.Exit(mismatches == 0 ? 0 : 1);
