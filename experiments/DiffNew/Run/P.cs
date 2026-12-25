using System.Reflection; using Fray; using Fray.Rewriter;
// DiffN.Run <target dll> <seed> <seconds> | <target dll> program <numbers>
var dll = Path.GetFullPath(args[0]);
var o = Path.Combine(AppContext.BaseDirectory, $"rw-{Environment.ProcessId}.dll");
AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = dll, OutputPath = o, NewAssemblyName = "rw-" + Environment.ProcessId });
(Func<int[], string>, Type) Load(string p) { var t = Assembly.LoadFrom(p).GetType("DiffN.T")!; return (t.GetMethod("Run")!.CreateDelegate<Func<int[], string>>(), t); }
var (model, _) = Load(o); var (real, type) = Load(dll);
var arity = type.GetMethod("Arity")!.CreateDelegate<Func<int, int, int>>(); var kinds = (int)type.GetField("Kinds")!.GetRawConstantValue()!;
string Model(int[] p, int s, int iterations = 6)
{
    string? log = null;
    var r = FrayTestRunner.Run(() => { var l = model(p); if (log != null && log != l) throw new Exception($"schedule matters:\n{log}\n{l}"); log = l; }, new FrayConfiguration { Iterations = iterations, Seed = s, IterationTimeoutMs = 5000 });
    return r.BugFound != null ? "BUG " + r.ErrorReport : r.AbortedIterations > 0 ? "ABORTED" : log!;
}
HashSet<string> Results(int[] p, int iterations) { var set = new HashSet<string>(); FrayTestRunner.Run(() => { var l = model(p); lock (set) set.Add(l); }, new FrayConfiguration { Iterations = iterations, Seed = 3, IterationTimeoutMs = 5000 }); return set; }
string Real(int[] p) { var t = Task.Factory.StartNew(() => real(p), TaskCreationOptions.LongRunning); return t.Wait(10_000) ? t.Result : "HANG"; }
if (args[1] == "program") { var p = args[2].Split(' ').Select(int.Parse).ToArray(); Console.WriteLine($"model {Model(p, 7, 50)}\nreal  {Real(p)}"); return; }
var seed = int.Parse(args[1]); var seconds = int.Parse(args[2]);
bool Differs(int[] p, out string m, out string r) { m = Model(p, 7); r = Real(p); return m != r; }
var rnd = new Random(seed); var clock = System.Diagnostics.Stopwatch.StartNew(); var used = new int[kinds];
int programs = 0, mismatches = 0, timing = 0; var leaves = Enumerable.Range(0, kinds).Where(k => Enumerable.Range(0, 12).All(v => arity(k, v) == 0)).ToArray();
IEnumerable<int> Tree(int depth)
{
    var kind = depth <= 0 ? leaves[rnd.Next(leaves.Length)] : rnd.Next(kinds); var v = rnd.Next(12); used[kind]++;
    IEnumerable<int> l = new[] { kind, v }; for (var i = arity(kind, v); i > 0; i--) l = l.Concat(Tree(depth - 1).ToArray());
    return l;
}
while (clock.Elapsed.TotalSeconds < seconds && mismatches < 4)
{
    var p = new[] { rnd.Next(12) }.Concat(Tree(rnd.Next(0, 5))).ToArray();
    if (p.Length > 60) continue;
    programs++;
    if (!Differs(p, out var m, out var r)) continue;
    if (Enumerable.Range(0, 5).Any(_ => Real(p) != r)) { timing++; continue; } // depends on the timing without Fray, too
    if (Results(p, 600).Contains(r)) { timing++; continue; } // or only with Fray, because this machine is slow
    mismatches++;
    for (var i = 1; i + 1 < p.Length && clock.Elapsed.TotalSeconds < seconds + 40;) { var f = p.Where((_, j) => j != i && j != i + 1).ToArray(); if (Differs(f, out var m2, out var r2) && Real(f) == r2) { p = f; m = m2; r = r2; } else i += 2; }
    Console.WriteLine($"MISMATCH {string.Join(' ', p)}\n  model {m}\n  real  {r}");
}
Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} seed {seed}: {programs} programs, {mismatches} mismatches, {timing} depend on timing; least used kind {used.Min()} times");
Environment.Exit(mismatches == 0 ? 0 : 1);
