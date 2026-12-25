// Libraries strip <il dir> <framework dir>...: copies of all managed assemblies without the native code of ReadyToRun, which nobody has in the assemblies of a test.
// Libraries rewrite <il dir> <target dir> <part> <parts>: rewrites them and reports every failure.
// Libraries jit <il dir> <target dir> <part> <parts>: lets the runtime compile every method of the originals and of the rewritten ones, and prints the differences.
using System.Reflection; using System.Runtime.CompilerServices; using System.Runtime.Loader; using Fray.Rewriter; using Mono.Cecil;
var failed = 0;
if (args[0] == "strip")
{
    Directory.CreateDirectory(args[1]); var ok = 0; var mixed = new List<string>();
    foreach (var directory in args.Skip(2))
    foreach (var file in Directory.GetFiles(directory, "*.dll").Order())
    {
        try
        {
            var resolver = new DefaultAssemblyResolver(); foreach (var other in args.Skip(2).Reverse()) resolver.AddSearchDirectory(other); // Both have a WindowsBase.dll, and that of the later one is the real one.
            using var assembly = AssemblyDefinition.ReadAssembly(file, new ReaderParameters { AssemblyResolver = resolver }); var module = assembly.MainModule;
            // The compiler for C++ mixes managed methods with others.
            if (Path.GetFileName(file) is "DirectWriteForwarder.dll" or "System.Printing.dll") { mixed.Add(file); Directory.CreateDirectory(Path.Combine(args[1], "mixed")); foreach (var other in Directory.GetFiles(directory, "*_cor3.dll").Append(file)) File.Copy(other, Path.Combine(args[1], "mixed", Path.GetFileName(other)), true); continue; }
            // That of PresentationCore.dll loads native libraries, which are elsewhere. Without them, nothing of it can be compiled.
            if (module.Types[0].Methods.FirstOrDefault(m => m.Name == ".cctor") is { } initializer) { module.Types[0].Methods.Remove(initializer); Console.WriteLine($"   without its module initializer: {Path.GetFileName(file)}"); }
            module.Attributes = (module.Attributes | ModuleAttributes.ILOnly) & ~ModuleAttributes.ILLibrary; module.Architecture = TargetArchitecture.I386;
            assembly.Write(Path.Combine(args[1], Path.GetFileName(file))); ok++;
        }
        catch (BadImageFormatException) { }
        catch (Exception e) { failed++; Console.WriteLine($"strip {Path.GetFileName(file)}: {e.GetType().Name} {e.Message}"); }
    }
    Console.WriteLine($"{ok} assemblies, {mixed.Count} with native code");
    foreach (var file in mixed)
    {
        try { AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = file, OutputPath = Path.Combine(args[1], "mixed.dll") }); failed++; Console.WriteLine($"REWRITTEN ALTHOUGH IT CANNOT WORK: {file}"); }
        catch (Exception e) { if (!e.Message.Contains("contains native code")) failed++; Console.WriteLine($"   {Path.GetFileName(file)}: {e.GetType().Name}: {e.Message.Replace(Path.GetDirectoryName(file) + Path.DirectorySeparatorChar, "")}"); }
    }
    return failed == 0 ? 0 : 1;
}
var part = int.Parse(args[3]); var parts = int.Parse(args[4]);
var list = Directory.GetFiles(args[1], "*.dll").OrderByDescending(f => new FileInfo(f).Length).ToArray(); var mine = list.Where((_, i) => i % parts == part).ToArray();
if (args[0] == "rewrite")
{
    Directory.CreateDirectory(args[2]); int done = 0, redirected = 0, instrumented = 0; var apis = new SortedDictionary<string, int>();
    foreach (var file in mine)
    {
        try
        {
            var result = AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = file, OutputPath = Path.Combine(args[2], Path.GetFileName(file)) });
            done++; redirected += result.RedirectedCalls; instrumented += result.InstrumentedMemoryAccesses;
        }
        catch (Exception e) { failed++; Console.WriteLine($"FAILED {Path.GetFileName(file)}: {e.GetType().Name}: {e.Message.Split('\n')[0]}\n{string.Join("\n", (e.StackTrace ?? "").Split('\n').Take(6))}"); }
    }
    Console.WriteLine($"part {part}: {done} rewritten, {failed} failed, {redirected:N0} calls redirected, {instrumented:N0} accesses instrumented"); return failed == 0 ? 0 : 1;
}
mine = mine.Where(f => Path.GetFileName(f) != "System.Private.CoreLib.dll").ToArray(); // There can only be one.
int methods = 0, both = 0; var reasons = new Dictionary<string, int>(); var samples = new[] { typeof(string), typeof(int), typeof(Guid), typeof((string, long)), typeof(double), typeof(object) };
foreach (var file in mine)
{
    var before = Compile(Path.GetFullPath(file), reasons); var after = Compile(Path.GetFullPath(Path.Combine(args[2], Path.GetFileName(file))));
    var worse = after.Where(x => !x.StartsWith("ok") && !before.Contains(x)).ToList(); methods += before.Count(x => x.StartsWith("ok")); both += before.Count(x => !x.StartsWith("ok")); failed += worse.Count;
    if (worse.Count > 0) { Console.WriteLine($"{Path.GetFileName(file)}: {worse.Count} methods only fail when rewritten"); foreach (var x in worse.Take(5)) Console.WriteLine("   " + (x.Length > 500 ? x[..500] : x)); }
}
Console.WriteLine($"part {part}: {mine.Length} assemblies, {methods:N0} methods compiled, {both:N0} fail in both, {failed} only when rewritten");
foreach (var (reason, count) in reasons.OrderByDescending(r => r.Value).Take(12)) Console.WriteLine($"   both, {count:N0} times {reason}");
return failed == 0 ? 0 : 1;

IEnumerable<Type[]> Arguments(Type[] parameters)
{
    foreach (var s in samples) yield return parameters.Select(_ => s).ToArray();
    // One that fits the constraints of each parameter
    yield return parameters.Select(p => samples.FirstOrDefault(s => p.GetGenericParameterConstraints().All(c => c.ContainsGenericParameters || c.IsAssignableFrom(s)) && (!p.GenericParameterAttributes.HasFlag(System.Reflection.GenericParameterAttributes.NotNullableValueTypeConstraint) || s.IsValueType) && (!p.GenericParameterAttributes.HasFlag(System.Reflection.GenericParameterAttributes.ReferenceTypeConstraint) || !s.IsValueType)) ?? p.GetGenericParameterConstraints().FirstOrDefault(c => !c.ContainsGenericParameters) ?? typeof(object)).ToArray();
}
HashSet<string> Compile(string path, Dictionary<string, int> reasons = null)
{
    var r = new HashSet<string>(); var alc = new AssemblyLoadContext(path); alc.Resolving += (c, n) => { var f = list.FirstOrDefault(x => Path.GetFileNameWithoutExtension(x) == n.Name) ?? Path.Combine(args[1], "mixed", n.Name + ".dll"); return File.Exists(f) ? c.LoadFromAssemblyPath(Path.GetFullPath(f)) : null; };
    var assembly = alc.LoadFromAssemblyPath(path); Type[] types; try { types = assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
    foreach (var definition in types)
    {
        var instances = new List<Type>();
        if (!definition.ContainsGenericParameters) instances.Add(definition); else foreach (var x in Arguments(definition.GetGenericArguments())) { try { instances.Add(definition.MakeGenericType(x)); } catch { } }
        foreach (var t in instances)
        {
            MethodBase[] all; try { all = t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance).Cast<MethodBase>().Concat(t.GetConstructors(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)).ToArray(); } catch { continue; }
            foreach (var m in all)
            {
                try { if (m.IsAbstract || m.GetMethodBody() == null) continue; } catch { continue; }
                var variants = new List<MethodBase>();
                if (m is MethodInfo { IsGenericMethodDefinition: true } g) { foreach (var x in Arguments(g.GetGenericArguments())) { try { variants.Add(g.MakeGenericMethod(x)); } catch { } } } else variants.Add(m);
                foreach (var v in variants)
                {
                    string s; try
                    {
                        var typeArguments = (t.IsGenericType ? t.GetGenericArguments() : Type.EmptyTypes).Concat(v.IsGenericMethod ? v.GetGenericArguments() : Type.EmptyTypes).Select(x => x.TypeHandle).ToArray();
                        if (typeArguments.Length == 0) RuntimeHelpers.PrepareMethod(v.MethodHandle); else RuntimeHelpers.PrepareMethod(v.MethodHandle, typeArguments);
                        s = "ok";
                    }
                    catch (Exception e)
                    {
                        s = e.GetType().Name + " " + e.Message.Split('\n')[0].Replace(path, ""); if (reasons == null) goto name;
                        var reason = Path.GetFileName(path) + " " + (s.Contains("violates the constraint") ? "arguments that do not fit" : s.Length > 200 ? s[..200] : s); reasons[reason] = reasons.GetValueOrDefault(reason) + 1; name: ;
                    }
                    string n; try { n = v.ToString(); } catch { n = v.Name; } r.Add($"{s} {t.FullName}.{n}");
                }
            }
        }
    }
    return r;
}
