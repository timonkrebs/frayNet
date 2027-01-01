using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks.Sources;
using Fray.Interception;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Fray.Rewriter;

public sealed class RewriterOptions
{
    public required string InputPath { get; init; }

    /// <summary>May be <see cref="InputPath"/> itself to rewrite the assembly in place.</summary>
    public required string OutputPath { get; init; }

    /// <summary>Renames the rewritten assembly (avoids identity clashes when the original is also loaded).</summary>
    public string? NewAssemblyName { get; init; }

    /// <summary>
    /// Insert scheduling points before accesses to memory that threads can share, and before
    /// calls on collections and other objects that are not thread-safe.
    /// </summary>
    public bool InstrumentMemoryAccesses { get; init; } = true;
}

public sealed class RewriteResult
{
    public required string OutputPath { get; init; }
    public int RedirectedCalls { get; init; }
    public int InstrumentedMemoryAccesses { get; init; }

    /// <summary>The input had been rewritten before; its code was not changed again.</summary>
    public bool AlreadyRewritten { get; init; }

    /// <summary>
    /// What the assembly uses beyond Fray's control, most important first. Tests
    /// should not depend on it.
    /// </summary>
    public required IReadOnlyList<UncontrolledApi> UncontrolledApis { get; init; }
}

/// <summary>
/// Rewrites an assembly so its concurrency operations run under the Fray
/// engine: calls to <see cref="Monitor"/>, <see cref="Thread"/> (including
/// constructors), and <see cref="Interlocked"/> are redirected to the
/// <c>Fray.Interception</c> shims, and accesses to memory that threads can
/// share get scheduling-point hooks. This is the .NET analog of the JVM
/// implementation's bytecode instrumentation agent; outside a Fray run the
/// shims fall through to the original BCL behavior.
/// </summary>
public static class AssemblyRewriter
{
    /// <summary>
    /// Packages that call the test on threads of their own, and that hide from these whom they work for. If nobody rewrites
    /// them, Fray cannot even notice at run time that it does not control this code.
    /// </summary>
    private static readonly IReadOnlySet<string> PackagesThatHide = new HashSet<string> { "Microsoft.AspNetCore.TestHost" };

    /// <exception cref="RewriteException">The assembly cannot be rewritten.</exception>
    public static RewriteResult Rewrite(RewriterOptions options)
    {
        using var assembly = AssemblyFile.Read(options.InputPath);
        RequireRewritable(assembly, options.InputPath);

        using var redirections = Redirections.For(assembly, options.InputPath);
        var alreadyRewritten = IsRewritten(assembly);
        var (redirected, instrumented) = alreadyRewritten
            ? (0, 0)
            : Instrument(assembly, redirections, options.InstrumentMemoryAccesses);
        var scanner = new UncontrolledApiScanner(redirections);
        var uncontrolledApis = scanner.Scan(assembly.MainModule);
        if (!alreadyRewritten)
        {
            AnnounceUses(scanner.Unsupported, assembly.MainModule, redirections);
        }
        if (options.NewAssemblyName != null)
        {
            assembly.Name.Name = options.NewAssemblyName;
            assembly.MainModule.Name = options.NewAssemblyName + ".dll";
        }

        var inPlace = Path.GetFullPath(options.InputPath) == Path.GetFullPath(options.OutputPath);
        if (!alreadyRewritten || !inPlace || options.NewAssemblyName != null)
        {
            AssemblyFile.Write(assembly, options.OutputPath);
        }
        return new RewriteResult
        {
            OutputPath = options.OutputPath,
            RedirectedCalls = redirected,
            InstrumentedMemoryAccesses = instrumented,
            AlreadyRewritten = alreadyRewritten,
            UncontrolledApis = uncontrolledApis,
        };
    }

    /// <summary>The assemblies in <paramref name="directory"/> that were built from source, unlike packages.</summary>
    public static IReadOnlyList<string> FindOwnAssemblies(string directory) =>
        AssemblyFile.Insist(() => OwnAssemblies.In(directory).Where(IsManaged).Order().ToArray());

    /// <summary>
    /// The assemblies used by the one at <paramref name="path"/> that were built
    /// from source as well but have not been rewritten. Fray does not see their
    /// threads, locks and fields. The same goes for <see cref="PackagesThatHide"/>.
    /// </summary>
    public static IReadOnlyList<string> FindForgottenReferences(string path)
    {
        using var assembly = AssemblyFile.Read(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var ownAssemblies = OwnAssemblies.In(directory);
        return assembly.MainModule.AssemblyReferences
            .Select(reference => (reference.Name, File: Path.Combine(directory, reference.Name + ".dll")))
            .Where(reference => ownAssemblies.Contains(reference.File) ||
                (PackagesThatHide.Contains(reference.Name) && File.Exists(reference.File)))
            .Select(reference => reference.File)
            .Where(file =>
            {
                using var reference = AssemblyFile.Read(file);
                return !IsRewritten(reference);
            })
            .ToArray();
    }

    private static bool IsManaged(string file)
    {
        try
        {
            System.Reflection.AssemblyName.GetAssemblyName(file);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static void RequireRewritable(AssemblyDefinition assembly, string path)
    {
        // The shims would redirect their own calls to themselves.
        if (assembly.Name.Name == typeof(FrayRuntime).Assembly.GetName().Name)
        {
            throw new RewriteException($"{path} is Fray itself and must not be rewritten.");
        }
        if ((assembly.MainModule.Attributes & ModuleAttributes.ILOnly) == 0)
        {
            throw new RewriteException(
                $"{path} contains native code (ReadyToRun or C++/CLI). Only pure IL can be rewritten.");
        }
        if (Redirections.FindFray(path) == null && OldFrameworkOf(assembly, path) is { } framework)
        {
            throw new RewriteException($"{path} was built for {framework}, but Fray needs .NET 8 or later. " +
                "Leave out this target framework.");
        }
    }

    /// <summary>
    /// The version of .NET that this code runs on, if it cannot load Fray. Newer tests can use the same
    /// libraries as older ones, but these have Fray next to them.
    /// </summary>
    private static string? OldFrameworkOf(AssemblyDefinition assembly, string path)
    {
        var name = assembly.CustomAttributes
            .FirstOrDefault(a => a.AttributeType.FullName == typeof(TargetFrameworkAttribute).FullName)
            ?.ConstructorArguments[0].Value as string;
        var match = Regex.Match(name ?? "", @"^\.NET(Framework|CoreApp),Version=v((\d+)[\d.]*)");
        if (!match.Success)
        {
            return null;
        }
        var version = match.Groups[2].Value;
        if (match.Groups[1].Value == "Framework")
        {
            return $".NET Framework {version}";
        }
        var major = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        var isApplication = File.Exists(Path.ChangeExtension(path, ".runtimeconfig.json"));
        return !isApplication || major >= 8 ? null : major < 5 ? $".NET Core {version}" : $".NET {version}";
    }

    private static bool IsRewritten(AssemblyDefinition assembly) =>
        assembly.CustomAttributes.Any(a => a.AttributeType.FullName == typeof(FrayRewrittenAttribute).FullName);

    private static (int Redirected, int Instrumented) Instrument(AssemblyDefinition assembly,
        Redirections redirections, bool instrumentMemory)
    {
        var module = assembly.MainModule;
        var redirected = 0;
        var instrumented = 0;
        MethodGroups.Unfold(module);
        var timedLoops = new TimedLoops(module);
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasCode())
                {
                    continue;
                }
                ProcessMethod(method, module, redirections, timedLoops, instrumentMemory, ref redirected, ref instrumented);
                if (method.IsConstructor && method.IsStatic)
                {
                    Guard(method, typeof(StaticConstructorHooks), module, redirections);
                }
                else if (CallbackHooks.IsCallback(method.Name, method.IsVirtual))
                {
                    Guard(method, typeof(CallbackHooks), module, redirections);
                }
                else if (IsWaitOfContext(method))
                {
                    Guard(method, typeof(WaitHooks), module, redirections);
                }
            }
        }
        assembly.CustomAttributes.Add(new CustomAttribute(
            redirections.FindHelper(typeof(FrayRewrittenAttribute), ".ctor", module)));
        DisableOptimizations(assembly);
        module.Mvid = RewrittenId(module.Mvid, redirections.Id, instrumentMemory);
        return (redirected, instrumented);
    }

    /// <summary>Whether the method overrides <see cref="SynchronizationContext.Wait"/>.</summary>
    private static bool IsWaitOfContext(MethodDefinition method) =>
        method is { Name: nameof(SynchronizationContext.Wait), IsVirtual: true, IsReuseSlot: true, Parameters.Count: 3 } &&
        method.Parameters[0].ParameterType.FullName == typeof(IntPtr[]).FullName;

    /// <summary>
    /// Fray recognizes a place in the code by the stack trace. That would change as
    /// soon as the runtime optimizes the code, because inlined methods are missing in it.
    /// </summary>
    private static void DisableOptimizations(AssemblyDefinition assembly)
    {
        var attributes = assembly.CustomAttributes;
        for (var i = 0; i < attributes.Count; i++)
        {
            // Every compiler writes [assembly: Debuggable(modes)], which is stored as a
            // prefix of two bytes, the modes and the number of named arguments (none).
            if (attributes[i].AttributeType.FullName == typeof(DebuggableAttribute).FullName &&
                attributes[i].GetBlob() is { Length: 8 } value)
            {
                const DebuggableAttribute.DebuggingModes debugBuild =
                    DebuggableAttribute.DebuggingModes.Default | DebuggableAttribute.DebuggingModes.DisableOptimizations;
                var modes = BinaryPrimitives.ReadInt32LittleEndian(value.AsSpan(2)) | (int)debugBuild;
                BinaryPrimitives.WriteInt32LittleEndian(value.AsSpan(2), modes);
                attributes[i] = new CustomAttribute(attributes[i].Constructor, value);
            }
        }
    }

    /// <summary>
    /// The runtime takes two files with the same id for the same assembly and
    /// silently uses the one it finds first. The rewritten assembly needs an id
    /// of its own, or tests would keep running the original unnoticed; rewriting
    /// the same input in the same way again yields the same id.
    /// </summary>
    private static Guid RewrittenId(Guid original, Guid redirections, bool instrumentMemory)
    {
        var rewriter = typeof(AssemblyRewriter).Module.ModuleVersionId;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{original}/{rewriter}/{redirections}/{instrumentMemory}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static void ProcessMethod(MethodDefinition method, ModuleDefinition module, Redirections redirections,
        TimedLoops timedLoops, bool instrumentMemory, ref int redirected, ref int instrumented)
    {
        var body = method.Body;
        body.SimplifyMacros();
        LetTerminationThrough(body, module, redirections);
        var il = body.GetILProcessor();

        foreach (var instruction in body.Instructions.ToList())
        {
            var code = instruction.OpCode.Code;
            if (code is not (Code.Call or Code.Callvirt or Code.Newobj or Code.Ldftn or Code.Ldvirtftn) ||
                instruction.Operand is not MethodReference target)
            {
                continue;
            }
            if (instruction.Previous is { OpCode.Code: Code.Constrained } prefix)
            {
                // The end of a using block with a struct, for example: a method
                // of an interface is called through a pointer to the instance.
                // That is just what a replacement for a method of a struct expects.
                if (redirections.Find(target, module, (TypeReference)prefix.Operand) is { } implementation)
                {
                    prefix.OpCode = OpCodes.Nop;
                    prefix.Operand = null;
                    instruction.OpCode = OpCodes.Call;
                    instruction.Operand = implementation;
                    redirected++;
                }
                continue;
            }
            if (code == Code.Call && CompletesAsyncIterator(instruction, target, method.DeclaringType))
            {
                // The iterator is an additional argument.
                instruction.OpCode = OpCodes.Ldarg;
                instruction.Operand = body.ThisParameter;
                var hook = redirections.FindHelper(typeof(AsyncIteratorHooks), target.Name, module);
                il.InsertAfter(instruction, il.Create(OpCodes.Call, hook));
                redirected++;
                continue;
            }
            var isVirtualCall = code is Code.Callvirt or Code.Ldvirtftn;
            if (!isVirtualCall && code != Code.Newobj && target.Name is ".ctor" or nameof(WaitHandle.WaitOne))
            {
                // A derived class uses its base class: that creates no object,
                // and base.WaitOne() has to stay the real one, or the
                // replacement would call the override again.
                continue;
            }
            var redirection = redirections.Find(target, module, isVirtualCall);
            if (redirection == null)
            {
                continue;
            }
            if (code is not (Code.Ldftn or Code.Ldvirtftn))
            {
                // Instance methods and constructors become static shim calls
                // taking the instance / returning it: identical stack effect.
                instruction.OpCode = OpCodes.Call;
            }
            else if (target.HasThis && redirection.Parameters[0].ParameterType.IsByReference)
            {
                // A delegate (new Thread(resetEvent.Set)) can be bound to the
                // first argument of the shim, but only if that is an object.
                continue;
            }
            else if (code == Code.Ldvirtftn)
            {
                // The method is static now, so there is no override to look up in the instance.
                il.InsertBefore(instruction, il.Create(OpCodes.Pop));
                instruction.OpCode = OpCodes.Ldftn;
            }
            instruction.Operand = redirection;
            redirected++;
        }

        // Other threads wait until a static constructor has initialized its type.
        if (!(method.IsConstructor && method.IsStatic))
        {
            instrumented += InstrumentAccesses(new InstrumentedMethod(method, redirections), body, instrumentMemory);
        }
        AnnounceNewRandom(body, module, redirections);
        timedLoops.Instrument(method, redirections);

        body.OptimizeMacros();
    }

    /// <summary>Inserts a call to <see cref="RandomHooks"/> after a derived class has called the constructor without a seed.</summary>
    private static void AnnounceNewRandom(MethodBody body, ModuleDefinition module, Redirections redirections)
    {
        var il = body.GetILProcessor();
        foreach (var call in body.Instructions.Where(instruction => instruction is
        {
            OpCode.Code: Code.Call,
            Operand: MethodReference { Name: ".ctor", Parameters.Count: 0, DeclaringType.FullName: "System.Random" },
        }).ToList())
        {
            var onCreated = redirections.FindHelper(typeof(RandomHooks), nameof(RandomHooks.OnCreated), module);
            il.InsertAfter(call, il.Create(OpCodes.Call, onCreated));
            il.InsertAfter(call, il.Create(OpCodes.Ldarg, body.ThisParameter));
        }
    }

    /// <summary>Inserts calls to <see cref="CatchHooks"/>.</summary>
    private static void LetTerminationThrough(MethodBody body, ModuleDefinition module, Redirections redirections)
    {
        var inserter = new CodeInserter(body);
        foreach (var handler in body.ExceptionHandlers.Where(CanSwallowEverything))
        {
            var hook = redirections.FindHelper(typeof(CatchHooks), nameof(CatchHooks.OnCatch), module);
            inserter.InsertBefore(handler.HandlerStart,
                inserter.Il.Create(OpCodes.Dup), inserter.Il.Create(OpCodes.Call, hook));
        }
        inserter.Complete();
    }

    /// <summary>
    /// Whether the code can go on after the handler, no matter which exception it was. Code
    /// that only cleans up before the exception goes on is as welcome as a finally block.
    /// </summary>
    private static bool CanSwallowEverything(ExceptionHandler handler)
    {
        var catchesEverything = handler.HandlerType == ExceptionHandlerType.Filter ||
            handler.CatchType is GenericParameter or { FullName: "System.Exception" or "System.Object" };
        if (!catchesEverything)
        {
            return false;
        }
        var code = new List<Instruction>();
        for (var instruction = handler.HandlerStart; instruction != handler.HandlerEnd; instruction = instruction.Next)
        {
            code.Add(instruction);
        }
        var canOnlyRethrow = !code.Exists(instruction => instruction.OpCode.Code == Code.Throw ||
            (instruction.OpCode.Code == Code.Leave && !code.Contains((Instruction)instruction.Operand)));
        // An exception cannot leave a finally block with an await right away. The compiler
        // stores it in a field, and throws it again at the end of the block.
        var isFinally = code.Select(instruction => instruction.OpCode.Code)
            .SequenceEqual(new[] { Code.Stloc, Code.Ldarg, Code.Ldloc, Code.Stfld, Code.Leave });
        return !canOnlyRethrow && !isFinally;
    }

    /// <summary>Whether this is the last thing that an async iterator does before its caller goes on.</summary>
    private static bool CompletesAsyncIterator(Instruction call, MethodReference target, TypeDefinition type) =>
        target.Name is "SetResult" or "SetException" &&
        target.DeclaringType.GetElementType().FullName == typeof(ManualResetValueTaskSourceCore<>).FullName &&
        // Unlike one that belongs to the code of the test, which can be in there as well.
        call.Previous?.Previous is { OpCode.Code: Code.Ldflda, Operand: FieldReference { Name: var name } field } &&
        name.StartsWith("<>v__", StringComparison.Ordinal) && field.DeclaringType.Resolve() == type;

    /// <summary>Returns how many instructions got a hook.</summary>
    private static int InstrumentAccesses(InstrumentedMethod method, MethodBody body, bool instrumentMemory)
    {
        var memory = new MemoryInstrumenter(method);
        var calls = new CallInstrumenter(method);
        var returned = new ReturnInstrumenter(method);
        var count = 0;
        foreach (var instruction in body.Instructions.ToList())
        {
            var isInstrumented = instrumentMemory && memory.TryInstrument(instruction);
            if (instruction.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj &&
                // A thread-safe collection is there to be shared, like a lock.
                (instrumentMemory || CollectionCalls.IsConcurrent((MethodReference)instruction.Operand)))
            {
                isInstrumented |= calls.TryInstrument(instruction);
            }
            if (instruction.OpCode.Code is Code.Call or Code.Callvirt)
            {
                returned.Instrument(instruction);
            }
            count += isInstrumented ? 1 : 0;
        }
        method.Inserter.Complete();
        foreach (var token in body.Method.Parameters.Where(p => p.ParameterType.FullName == typeof(CancellationToken).FullName))
        {
            // A loop that goes back to the first instruction does not need it again.
            var first = body.Instructions[0];
            method.Il.InsertBefore(first, method.Il.Create(OpCodes.Ldarg, token));
            method.Il.InsertBefore(first, method.CallTo(typeof(CancellationTokenHooks), nameof(CancellationTokenHooks.OnToken)));
            method.Il.InsertBefore(first, method.Il.Create(OpCodes.Pop));
        }
        return count;
    }

    /// <summary>Turns the body into <c>Enter(); try { body } finally { Leave(); }</c>.</summary>
    private static void Guard(MethodDefinition method, Type hooks, ModuleDefinition module, Redirections redirections)
    {
        var body = method.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var first = body.Instructions[0];
        var leave = il.Create(OpCodes.Call, redirections.FindHelper(hooks, nameof(CallbackHooks.Leave), module));
        var end = il.Create(OpCodes.Ret);
        var afterwards = end;
        var result = method.ReturnType.MetadataType == MetadataType.Void ? null : new VariableDefinition(method.ReturnType);
        if (result != null)
        {
            body.Variables.Add(result);
            body.InitLocals = true;
            afterwards = il.Create(OpCodes.Ldloc, result);
        }
        foreach (var instruction in body.Instructions.ToList())
        {
            if (instruction.OpCode.Code == Code.Tail)
            {
                // Nothing may follow such a call.
                instruction.OpCode = OpCodes.Nop;
            }
            else if (instruction.OpCode.Code == Code.Ret && result == null)
            {
                instruction.OpCode = OpCodes.Leave;
                instruction.Operand = afterwards;
            }
            else if (instruction.OpCode.Code == Code.Ret)
            {
                instruction.OpCode = OpCodes.Stloc;
                instruction.Operand = result;
                il.InsertAfter(instruction, il.Create(OpCodes.Leave, afterwards));
            }
        }
        // Null stands for the end of the method, which moves now.
        foreach (var handler in body.ExceptionHandlers.Where(h => h.HandlerEnd == null))
        {
            handler.HandlerEnd = leave;
        }
        il.InsertBefore(first,
            il.Create(OpCodes.Call, redirections.FindHelper(hooks, nameof(CallbackHooks.Enter), module)));
        il.Append(leave);
        il.Append(il.Create(OpCodes.Endfinally));
        if (afterwards != end)
        {
            il.Append(afterwards);
        }
        il.Append(end);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = first,
            TryEnd = leave,
            HandlerStart = leave,
            HandlerEnd = afterwards,
        });
        body.OptimizeMacros();
    }

    /// <summary>Inserts calls to <see cref="UncontrolledApiHooks"/>.</summary>
    private static void AnnounceUses(IEnumerable<(MethodDefinition Method, Instruction Instruction, string Api)> uses,
        ModuleDefinition module, Redirections redirections)
    {
        foreach (var usesInMethod in uses.GroupBy(use => use.Method))
        {
            var body = usesInMethod.Key.Body;
            body.SimplifyMacros();
            var inserter = new CodeInserter(body);
            foreach (var (_, instruction, api) in usesInMethod)
            {
                var onUse = redirections.FindHelper(typeof(UncontrolledApiHooks), nameof(UncontrolledApiHooks.OnUse), module);
                inserter.InsertBefore(instruction,
                    inserter.Il.Create(OpCodes.Ldstr, api), inserter.Il.Create(OpCodes.Call, onUse));
            }
            inserter.Complete();
            body.OptimizeMacros();
        }
    }
}
