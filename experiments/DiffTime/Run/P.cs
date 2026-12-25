using System.Reflection; using System.Globalization; using Fray; using Fray.Rewriter;
// DiffT.Run <target dll> <seed> <seconds> <kinds> | <target dll> program <numbers>
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture; Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture; ThreadPool.SetMinThreads(64, 64);
var dll = Path.GetFullPath(args[0]); var o = Path.Combine(AppContext.BaseDirectory, $"rw-{Environment.ProcessId}.dll");
AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = dll, OutputPath = o, NewAssemblyName = "rw-" + Environment.ProcessId });
Func<double[], double, bool, string> Load(string p) => Assembly.LoadFrom(p).GetType("T")!.GetMethod("Run")!.CreateDelegate<Func<double[], double, bool, string>>();
var model = Load(o); var real = Load(dll);
string Model(double[] p)
{
    var set = new HashSet<string>();
    var r = FrayTestRunner.Run(() => { var l = model(p, 8000, true); lock (set) set.Add(l); }, new FrayConfiguration { Iterations = 4, Seed = 7 });
    return r.BugFound != null ? "BUG " + r.ErrorReport : r.AbortedIterations > 0 ? "ABORTED" : set.Count > 1 ? "SEVERAL\n    " + string.Join("\n    ----\n    ", set) : set.Single();
}
if (args[1] == "program") { var p = args[2].Split(' ').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray(); Console.WriteLine("model\n    " + Model(p)); foreach (var u in new[] { 40, 160 }) Console.WriteLine($"real {u} ms\n    " + real(p, u, false)); return; }
var rnd = new Random(int.Parse(args[1])); var seconds = int.Parse(args[2]); var clock = System.Diagnostics.Stopwatch.StartNew(); int programs = 0, retries = 0, mismatches = 0, ticks = 0; var kindsSeen = new Dictionary<int, int>();
double[]? Generate()
{
    var kind = args[3][rnd.Next(args[3].Length)] - '0'; var p = new List<double> { kind }; double t = 0; var times = new List<double>(); var spans = new List<double> { 1.3 };
    for (var n = rnd.Next(3, 11); n > 0; n--) { t += 0.4 + rnd.Next(26) / 10.0; var x = Math.Round(1.13 + rnd.Next(23) / 10.0, 2); p.AddRange(new[] { Math.Round(t, 2), rnd.Next(12), x }); times.Add(t); spans.Add(x); if (kind == 2) spans.Add(4.5 - x); }
    // Nothing may happen shortly before or after a step. Every tick comes a sum of the given times after one.
    var last = times[^1];
    foreach (var from in times.Append(0))
        foreach (var first in kind == 2 ? spans : new List<double> { 0 })
            foreach (var span in spans)
                for (var m = kind == 2 ? 0 : 1; from + first + m * span < last + 1; m++)
                    if (times.Any(x => x != from && Math.Abs(from + first + m * span - x) < 0.13)) return null;
    return p.ToArray();
}
while (clock.Elapsed.TotalSeconds < seconds && mismatches < 4)
{
    var batch = new List<(double[] P, string M)>(); while (batch.Count < 48) if (Generate() is { } p) batch.Add((p, Model(p)));
    var results = new string[batch.Count]; var threads = batch.Select((b, i) => new Thread(() => { Thread.Sleep(i * 3); results[i] = real(b.P, 60, false); })).ToList(); threads.ForEach(x => x.Start()); threads.ForEach(x => x.Join());
    for (var i = 0; i < batch.Count; i++)
    {
        programs++; var k = (int)batch[i].P[0]; kindsSeen[k] = kindsSeen.GetValueOrDefault(k) + 1; if (System.Text.RegularExpressions.Regex.IsMatch(batch[i].M, @": [1-9]|[TF]")) ticks++;
        var r = results[i]; foreach (var u in new[] { 120, 300 }) if (r != batch[i].M) { retries++; r = real(batch[i].P, u, false); }
        if (r == batch[i].M) continue;
        mismatches++; Console.WriteLine($"MISMATCH {string.Join(' ', batch[i].P)}\n  model\n    {batch[i].M}\n  real\n    {r}");
    }
}
Console.WriteLine($"{Environment.Version} seed {args[1]}: {programs} programs ({string.Join(", ", kindsSeen.OrderBy(x => x.Key).Select(x => $"kind {x.Key}: {x.Value}"))}), {ticks} with ticks, {mismatches} mismatches, {retries} retries");
Environment.Exit(mismatches == 0 ? 0 : 1);
