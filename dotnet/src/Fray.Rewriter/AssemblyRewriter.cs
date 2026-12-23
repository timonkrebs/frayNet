using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>Insert scheduling points before accesses to fields declared in the assembly.</summary>
    public bool InstrumentMemoryAccesses { get; init; } = true;
}

public sealed class RewriteResult
{
    public required string OutputPath { get; init; }
    public int RedirectedCalls { get; init; }
    public int InstrumentedFieldAccesses { get; init; }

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
/// <c>Fray.Interception</c> shims, and accesses to fields declared in the
/// assembly get scheduling-point hooks. This is the .NET analog of the JVM
/// implementation's bytecode instrumentation agent; outside a Fray run the
/// shims fall through to the original BCL behavior.
/// </summary>
public static class AssemblyRewriter
{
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
            InstrumentedFieldAccesses = instrumented,
            AlreadyRewritten = alreadyRewritten,
            UncontrolledApis = uncontrolledApis,
        };
    }

    /// <summary>The assemblies in <paramref name="directory"/> that were built from source, unlike packages.</summary>
    public static IReadOnlyList<string> FindOwnAssemblies(string directory) =>
        OwnAssemblies.In(directory).Where(IsManaged).Order().ToArray();

    /// <summary>
    /// The assemblies used by the one at <paramref name="path"/> that were built
    /// from source as well but have not been rewritten. Fray does not see their
    /// threads, locks and fields.
    /// </summary>
    public static IReadOnlyList<string> FindForgottenReferences(string path)
    {
        using var assembly = AssemblyFile.Read(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return assembly.MainModule.AssemblyReferences
            .Select(reference => Path.Combine(directory, reference.Name + ".dll"))
            .Where(OwnAssemblies.In(directory).Contains)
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
    }

    private static bool IsRewritten(AssemblyDefinition assembly) =>
        assembly.CustomAttributes.Any(a => a.AttributeType.FullName == typeof(FrayRewrittenAttribute).FullName);

    private static (int Redirected, int Instrumented) Instrument(AssemblyDefinition assembly,
        Redirections redirections, bool instrumentMemory)
    {
        var module = assembly.MainModule;
        var redirected = 0;
        var instrumented = 0;
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody)
                {
                    continue;
                }
                ProcessMethod(method, module, redirections, instrumentMemory, ref redirected, ref instrumented);
                if (method.IsConstructor && method.IsStatic)
                {
                    GuardStaticConstructor(method, module, redirections);
                }
            }
        }
        assembly.CustomAttributes.Add(new CustomAttribute(
            redirections.FindHelper(typeof(FrayRewrittenAttribute), ".ctor", module)));
        DisableOptimizations(assembly);
        module.Mvid = RewrittenId(module.Mvid, redirections.Id, instrumentMemory);
        return (redirected, instrumented);
    }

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
        bool instrumentMemory, ref int redirected, ref int instrumented)
    {
        var body = method.Body;
        body.SimplifyMacros();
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
            if (code is Code.Call or Code.Ldftn && target.Name is ".ctor" or nameof(WaitHandle.WaitOne)
                or nameof(TimeProvider.CreateTimer))
            {
                // A derived class uses its base class: that creates no object,
                // and base.WaitOne() has to stay the real one, or the
                // replacement would call the override again.
                continue;
            }
            var redirection = redirections.Find(target, module);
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

        // Skip constructors: hooks would observe partially constructed
        // objects (and `this` before the base call is not verifiable).
        if (instrumentMemory && !method.IsConstructor)
        {
            foreach (var instruction in body.Instructions.ToList())
            {
                if (TryInstrumentFieldAccess(body, il, module, redirections, instruction))
                {
                    instrumented++;
                }
            }
        }

        body.OptimizeMacros();
    }

    /// <summary>
    /// Turns the body into <c>Enter(); try { body } finally { Leave(); }</c>
    /// (see <see cref="StaticConstructorHooks"/>).
    /// </summary>
    private static void GuardStaticConstructor(MethodDefinition method, ModuleDefinition module, Redirections redirections)
    {
        var body = method.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var hooks = typeof(StaticConstructorHooks);
        var first = body.Instructions[0];
        var leave = il.Create(OpCodes.Call, redirections.FindHelper(hooks, nameof(StaticConstructorHooks.Leave), module));
        var end = il.Create(OpCodes.Ret);
        foreach (var instruction in body.Instructions.Where(i => i.OpCode.Code == Code.Ret))
        {
            instruction.OpCode = OpCodes.Leave;
            instruction.Operand = end;
        }
        // Null stands for the end of the method, which moves now.
        foreach (var handler in body.ExceptionHandlers.Where(h => h.HandlerEnd == null))
        {
            handler.HandlerEnd = leave;
        }
        il.InsertBefore(first,
            il.Create(OpCodes.Call, redirections.FindHelper(hooks, nameof(StaticConstructorHooks.Enter), module)));
        il.Append(leave);
        il.Append(il.Create(OpCodes.Endfinally));
        il.Append(end);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = first,
            TryEnd = leave,
            HandlerStart = leave,
            HandlerEnd = end,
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
            var il = body.GetILProcessor();
            foreach (var (_, instruction, api) in usesInMethod)
            {
                var onUse = redirections.FindHelper(typeof(UncontrolledApiHooks), nameof(UncontrolledApiHooks.OnUse), module);
                InsertBeforeWithRetarget(body, il, FirstPrefixOf(instruction),
                    new[] { il.Create(OpCodes.Ldstr, api), il.Create(OpCodes.Call, onUse) });
            }
            body.OptimizeMacros();
        }
    }

    /// <summary>
    /// Prefixes (<c>volatile.</c>, <c>constrained.</c>) must stay glued to their
    /// instruction: hooks are inserted before the first one.
    /// </summary>
    private static Instruction FirstPrefixOf(Instruction instruction)
    {
        while (instruction.Previous != null && instruction.Previous.OpCode.OpCodeType == OpCodeType.Prefix)
        {
            instruction = instruction.Previous;
        }
        return instruction;
    }

    /// <summary>
    /// Where the compiler keeps what it creates only once, such as the delegate for a
    /// lambda that captures nothing. It does not matter which thread does so. But with a
    /// scheduling point, a schedule would depend on whether the code has run before.
    /// </summary>
    private static bool IsCompilerCache(FieldDefinition field) =>
        field.IsStatic && field.DeclaringType.Name.StartsWith('<') &&
        // Unlike a type of the test that is only visible in its file.
        field.DeclaringType.CustomAttributes.Any(a =>
            a.AttributeType.FullName == typeof(CompilerGeneratedAttribute).FullName);

    private static bool TryInstrumentFieldAccess(MethodBody body, ILProcessor il, ModuleDefinition module,
        Redirections redirections, Instruction instruction)
    {
        var code = instruction.OpCode.Code;
        if (code is not (Code.Ldfld or Code.Stfld or Code.Ldsfld or Code.Stsfld))
        {
            return false;
        }
        var fieldReference = (FieldReference)instruction.Operand;
        // Only fields declared in the assembly being rewritten. Others are not
        // even looked up: their assembly may not be available.
        if (fieldReference.DeclaringType.GetElementType().Scope != module)
        {
            return false;
        }
        var fieldDefinition = fieldReference.Resolve();
        if (fieldDefinition == null || IsCompilerCache(fieldDefinition))
        {
            return false;
        }
        // Instance hooks pass the target as object: only safe for classes
        // (a value-type target on the stack would need boxing).
        if (code is Code.Ldfld or Code.Stfld && fieldDefinition.DeclaringType.IsValueType)
        {
            return false;
        }
        // Stores need a temporary local of the field's type.
        if (code == Code.Stfld && fieldReference.FieldType.ContainsGenericParameter)
        {
            return false;
        }

        var fieldId = MemoryHooks.StableHash($"{fieldDefinition.DeclaringType.FullName}::{fieldDefinition.Name}");

        List<Instruction> hook;
        switch (code)
        {
            case Code.Ldfld:
            {
                // [obj] -> dup, push id, hook(obj, id) -> [obj]
                var onFieldRead = redirections.FindHelper(typeof(MemoryHooks), nameof(MemoryHooks.OnFieldRead), module);
                hook = new List<Instruction>
                {
                    il.Create(OpCodes.Dup),
                    il.Create(OpCodes.Ldc_I4, fieldId),
                    il.Create(OpCodes.Call, onFieldRead),
                };
                break;
            }
            case Code.Stfld:
            {
                // [obj, value] -> stash value, dup obj, hook, restore value.
                var onFieldWrite = redirections.FindHelper(typeof(MemoryHooks), nameof(MemoryHooks.OnFieldWrite), module);
                var temporary = new VariableDefinition(module.ImportReference(fieldReference.FieldType));
                body.Variables.Add(temporary);
                body.InitLocals = true;
                hook = new List<Instruction>
                {
                    il.Create(OpCodes.Stloc, temporary),
                    il.Create(OpCodes.Dup),
                    il.Create(OpCodes.Ldc_I4, fieldId),
                    il.Create(OpCodes.Call, onFieldWrite),
                    il.Create(OpCodes.Ldloc, temporary),
                };
                break;
            }
            case Code.Ldsfld:
            {
                var onStaticRead = redirections.FindHelper(typeof(MemoryHooks), nameof(MemoryHooks.OnStaticFieldRead), module);
                hook = new List<Instruction>
                {
                    il.Create(OpCodes.Ldc_I4, fieldId),
                    il.Create(OpCodes.Call, onStaticRead),
                };
                break;
            }
            default:
            {
                var onStaticWrite = redirections.FindHelper(typeof(MemoryHooks), nameof(MemoryHooks.OnStaticFieldWrite), module);
                hook = new List<Instruction>
                {
                    il.Create(OpCodes.Ldc_I4, fieldId),
                    il.Create(OpCodes.Call, onStaticWrite),
                };
                break;
            }
        }

        InsertBeforeWithRetarget(body, il, FirstPrefixOf(instruction), hook);
        return true;
    }

    /// <summary>
    /// Inserts <paramref name="hook"/> before <paramref name="anchor"/> and
    /// retargets branches and exception-handler boundaries that pointed at the
    /// anchor, so the hook executes as part of the anchored operation (and
    /// exclusive region ends keep excluding it).
    /// </summary>
    private static void InsertBeforeWithRetarget(MethodBody body, ILProcessor il, Instruction anchor,
        IReadOnlyList<Instruction> hook)
    {
        var first = hook[0];
        foreach (var instruction in hook)
        {
            il.InsertBefore(anchor, instruction);
        }
        foreach (var instruction in body.Instructions)
        {
            if (ReferenceEquals(instruction.Operand, anchor))
            {
                instruction.Operand = first;
            }
            else if (instruction.Operand is Instruction[] targets)
            {
                for (var i = 0; i < targets.Length; i++)
                {
                    if (ReferenceEquals(targets[i], anchor))
                    {
                        targets[i] = first;
                    }
                }
            }
        }
        foreach (var handler in body.ExceptionHandlers)
        {
            if (handler.TryStart == anchor)
            {
                handler.TryStart = first;
            }
            if (handler.TryEnd == anchor)
            {
                handler.TryEnd = first;
            }
            if (handler.HandlerStart == anchor)
            {
                handler.HandlerStart = first;
            }
            if (handler.HandlerEnd == anchor)
            {
                handler.HandlerEnd = first;
            }
            if (handler.FilterStart == anchor)
            {
                handler.FilterStart = first;
            }
        }
    }
}
