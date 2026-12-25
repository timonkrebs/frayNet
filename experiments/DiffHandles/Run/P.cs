using System.Reflection; using Fray; using Fray.Rewriter;
// Diff.Run <target dll> <seed> <seconds>
var dll = Path.GetFullPath(args[0]); var seed = int.Parse(args[1]); var seconds = int.Parse(args[2]);
var o = Path.Combine(AppContext.BaseDirectory, $"rw-{Environment.ProcessId}.dll");
AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = dll, OutputPath = o, NewAssemblyName = "rw-" + Environment.ProcessId });
Func<string, int, int[][], int, bool, string, string> Load(string p) => Assembly.LoadFrom(p).GetType("Diff.T")!.GetMethod("Run")!.CreateDelegate<Func<string, int, int[][], int, bool, string, string>>();
var model = Load(o); var real = Load(dll);
var name = "fray-diff-" + Environment.ProcessId;
var runs = 0; string Name() => $"{name}-{runs++}"; // .NET 11 keeps a mutex as long as its owner lives
var rnd = new Random(seed); var clock = System.Diagnostics.Stopwatch.StartNew();
int programs = 0, retries = 0, mismatches = 0, races = 0; var outcomes = new SortedDictionary<string, int>();
// On Windows, it is not certain which of several WaitAll gets the handles first.
bool MayRace(int[][] steps) => OperatingSystem.IsWindows() && steps.Count(s => s[1] == 2 && (s[2] & 1) == 0 && s.Length > 4) > 1;
bool IsPossible(string kinds, int threads, int[][] steps, string result)
{
    var isPossible = false;
    FrayTestRunner.Run(() => isPossible |= model(kinds, threads, steps, 0, true, Name()) == result, new FrayConfiguration { Iterations = 500, Seed = 7, MaxScheduledSteps = 1_000_000 });
    if (isPossible) races++;
    return isPossible;
}
// On Windows, it is not certain either which mutex becomes free first when a thread ends that got several by one WaitAll. Fray always starts with the first one.
bool IsSame(string kinds, int[][] steps, string m, string r)
{
    if (m == r) return true;
    if (!OperatingSystem.IsWindows() || !steps.Any(s => s[1] == 2 && s.Skip(3).Count(h => kinds[h] is 'm' or 'n') > 1)) return false;
    static string WithoutNumbers(string x) => System.Text.RegularExpressions.Regex.Replace(x, @"Abandoned\(\d+,\d+\)", "Abandoned");
    return WithoutNumbers(m) == WithoutNumbers(r);
}
string Model(string kinds, int threads, int[][] steps)
{
    string? log = null;
    var r = FrayTestRunner.Run(() => { var l = model(kinds, threads, steps, 0, true, Name()); if (log != null && log != l) throw new Exception($"schedule matters:\n{log}\n{l}"); log = l; }, new FrayConfiguration { Iterations = 3, Seed = 7, MaxScheduledSteps = 1_000_000 });
    return r.BugFound != null ? "BUG " + r.ErrorReport : r.AbortedIterations > 0 ? "ABORTED" : log!;
}
bool Differs(string kinds, int threads, int[][] steps, out string m, out string r)
{
    m = Model(kinds, threads, steps); r = real(kinds, threads, steps, 1, false, Name());
    foreach (var settle in new[] { 4, 30 }) { if (IsSame(kinds, steps, m, r)) return false; retries++; r = real(kinds, threads, steps, settle, false, Name()); }
    return !IsSame(kinds, steps, m, r) && !(MayRace(steps) && IsPossible(kinds, threads, steps, r));
}
while (clock.Elapsed.TotalSeconds < seconds && mismatches < 5)
{
    var named = rnd.Next(3) == 0;
    var kinds = named ? "nn" + "mas"[rnd.Next(3)] : new string(Enumerable.Range(0, rnd.Next(1, 5)).Select(_ => "mmaArRessS"[rnd.Next(10)]).ToArray());
    var isFair = !named || OperatingSystem.IsWindows(); // otherwise, any thread can be the next one to get the mutex
    var threads = isFair ? rnd.Next(2, 5) : 2;
    int[] Step()
    {
        var t = rnd.Next(threads); var op = rnd.Next(100); var flags = (rnd.Next(5) < 2 ? 1 : 0) | (rnd.Next(12) == 0 ? 2 : 0);
        op = op < 30 ? 0 : op < 42 ? 1 : op < 54 ? 2 : op < 60 ? 3 : op < 84 ? 4 : op < 90 ? 5 : op < 93 ? 6 : 7;
        int[] hs = op switch
        {
            1 => Enumerable.Range(0, rnd.Next(1, 4)).Select(_ => rnd.Next(kinds.Length)).ToArray(),
            2 => Enumerable.Range(0, kinds.Length).OrderBy(_ => rnd.Next()).Take(rnd.Next(1, kinds.Length + 1)).ToArray(),
            3 => new[] { isFair ? rnd.Next(kinds.Length) : 2, rnd.Next(kinds.Length) },
            6 or 7 => Array.Empty<int>(),
            _ => new[] { rnd.Next(kinds.Length) },
        };
        return new[] { t, op, flags }.Concat(hs).ToArray();
    }
    var steps = Enumerable.Range(0, rnd.Next(4, 22)).Select(_ => Step()).ToArray();
    programs++;
    if (Environment.GetEnvironmentVariable("TRACE") != null) Console.WriteLine($"{programs}: {kinds} {threads} {string.Join(" ; ", steps.Select(x => string.Join(' ', x)))}");
    if (!Differs(kinds, threads, steps, out var m, out var r))
    {
        foreach (System.Text.RegularExpressions.Match x in System.Text.RegularExpressions.Regex.Matches(r, @"\d+:([A-Za-z0-9]+)")) { var k = int.TryParse(x.Groups[1].Value, out _) ? "number" : x.Groups[1].Value; outcomes[k] = outcomes.GetValueOrDefault(k) + 1; }
        continue;
    }
    mismatches++;
    for (var i = 0; i < steps.Length;) { var fewer = steps.Where((_, j) => j != i).ToArray(); if (Differs(kinds, threads, fewer, out var m2, out var r2)) { steps = fewer; m = m2; r = r2; } else i++; }
    Console.WriteLine($"MISMATCH kinds={kinds} threads={threads}\n  steps {string.Join(" ; ", steps.Select(s => string.Join(' ', s)))}\n  model {m}\n  real  {r}");
}
Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} seed {seed}: {programs} programs, {retries} retries, {races} races, {mismatches} mismatches; {string.Join(", ", outcomes.Select(o => o.Key + " " + o.Value))}");
Environment.Exit(mismatches == 0 ? 0 : 1);
