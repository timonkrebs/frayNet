using System.Reflection; using Fray; using Fray.Rewriter;
// DiffT.Run <target dll> <seed> <seconds>
var dll = Path.GetFullPath(args[0]); var seed = int.Parse(args[1]); var seconds = int.Parse(args[2]);
var o = Path.Combine(AppContext.BaseDirectory, $"rw-{Environment.ProcessId}.dll");
AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = dll, OutputPath = o, NewAssemblyName = "rw-" + Environment.ProcessId });
Func<int[], string> Load(string p) => Assembly.LoadFrom(p).GetType("DiffT.T")!.GetMethod("Run")!.CreateDelegate<Func<int[], string>>();
var model = Load(o); var real = Load(dll);
var rnd = new Random(seed); var clock = System.Diagnostics.Stopwatch.StartNew();
int programs = 0, mismatches = 0; var outcomes = new SortedDictionary<string, int>();
string Model(int[] p, int s)
{
    string? log = null;
    var r = FrayTestRunner.Run(() => { var l = model(p); if (log != null && log != l) throw new Exception($"schedule matters:\n{log}\n{l}"); log = l; }, new FrayConfiguration { Iterations = 6, Seed = s, IterationTimeoutMs = 5000 });
    return r.BugFound != null ? "BUG " + r.ErrorReport : r.AbortedIterations > 0 ? "ABORTED" : log!;
}
bool Differs(int[] p, out string m, out string r) { m = Model(p, 7); r = real(p); return m != r; }
var kinds = 26;
int[] Tree(int depth)
{
    // Leaves get likelier with the depth.
    int[] leaves = { 0, 1, 4, 11, 12, 13, 18, 19, 23, 24, 25 };
    var kind = depth <= 0 ? leaves[rnd.Next(leaves.Length)] : rnd.Next(kinds); var v = rnd.Next(10);
    var children = kind switch { 2 or 3 or 6 or 7 or 8 or 10 or 14 or 15 or 16 or 17 or 20 or 21 => 1, 5 => 2, 9 => v % 4, 22 => 1 + v % 3, _ => 0 };
    IEnumerable<int> l = new[] { kind, v }; for (var i = 0; i < children; i++) l = l.Concat(Tree(depth - 1));
    return l.ToArray();
}
while (clock.Elapsed.TotalSeconds < seconds && mismatches < 4)
{
    var p = new[] { rnd.Next(6) }.Concat(Tree(rnd.Next(1, 5))).ToArray();
    if (p.Length > 90) continue;
    programs++;
    if (!Differs(p, out var m, out var r)) { var k = r[..r.IndexOfAny(new[] { '(', '[', ':', ' ' })]; k = int.TryParse(k, out _) ? "number" : k; outcomes[k] = outcomes.GetValueOrDefault(k) + 1; continue; }
    if (real(p) != r) { continue; } // depends on the timing without Fray, too
    mismatches++;
    // Smaller: cut off the end, or drop pairs.
    for (var i = 1; i + 1 < p.Length;) { var f = p.Where((_, j) => j != i && j != i + 1).ToArray(); if (Differs(f, out var m2, out var r2) && real(f) == r2) { p = f; m = m2; r = r2; } else i += 2; }
    Console.WriteLine($"MISMATCH {string.Join(' ', p)}\n  model {m}\n  real  {r}");
}
Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} seed {seed}: {programs} programs, {mismatches} mismatches; {string.Join(", ", outcomes.Select(o => o.Key + " " + o.Value))}");
Environment.Exit(mismatches == 0 ? 0 : 1);
