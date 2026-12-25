using System.CodeDom.Compiler;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Fray.Interception;
using Fray.Rewriter;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace Fray.Tests;

/// <summary>Which calls the rewriter redirects, and where to.</summary>
public sealed class RedirectionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("fray-redirections-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static bool IsReplacement(CustomAttributeData attribute) =>
        attribute.AttributeType.FullName == "Fray.Interception.ReplacesAttribute";

    /// <summary>
    /// A replacement that does not match any .NET method is never used, and
    /// nobody would notice.
    /// </summary>
    [Fact]
    public void EveryReplacementIsUsed()
    {
        var replacements = typeof(FrayRuntime).Assembly.GetTypes()
            .Where(type => type.GetCustomAttributesData().Any(IsReplacement)).ToArray();
        var replaced = replacements
            .Select(type => type.GetCustomAttributesData().Single(IsReplacement).ConstructorArguments[0].Value)
            .SelectMany(types => (IEnumerable<CustomAttributeTypedArgument>)types!)
            .Select(type => (Type)type.Value!);

        var result = Rewrite((module, il) =>
        {
            foreach (var type in replaced)
            {
                var closed = type.IsGenericTypeDefinition
                    ? type.MakeGenericType(type.GetGenericArguments().Select(_ => typeof(string)).ToArray())
                    : type;
                foreach (var member in closed.GetMembers(BindingFlags.Public | BindingFlags.Static |
                    BindingFlags.Instance | BindingFlags.DeclaredOnly).OfType<MethodBase>())
                {
                    var reference = Import(module, member);
                    il.Emit(member.IsConstructor ? OpCodes.Newobj :
                        member.IsStatic || type.IsValueType ? OpCodes.Call : OpCodes.Callvirt, reference);
                    if (member.IsVirtual)
                    {
                        // As in base.Method().
                        il.Emit(OpCodes.Call, reference);
                    }
                }
            }
        });

        using var fray = AssemblyDefinition.ReadAssembly(typeof(FrayRuntime).Assembly.Location);
        var used = CallsOf(result).Where(call => call.DeclaringType.Namespace == "Fray.Interception")
            .Select(call => fray.MainModule.MetadataResolver.Resolve(call).FullName).ToHashSet();
        var unused = replacements.SelectMany(type => fray.MainModule.GetType(type.FullName).Methods)
            .Where(method => method.IsPublic && !used.Contains(method.FullName))
#if !NET9_0_OR_GREATER
            // .NET 9 has more overloads and uses the same build of Fray.
            .Where(method => !method.Parameters.Any(parameter => parameter.ParameterType.Name == "ReadOnlySpan`1") &&
                !(method.Name == "WaitAll" && method.Parameters[0].ParameterType.Name == "IEnumerable`1"))
#endif
            .Select(method => method.FullName);
        Assert.Equal(Array.Empty<string>(), unused);
    }

    /// <summary>
    /// The others do not matter to other threads: they only return something that never changes,
    /// for example. This also tells when a new version of .NET has more of them.
    /// </summary>
    [Fact]
    public void KnowsAllMethodsOfObjectsThatAreNotThreadSafe()
    {
        var types = new[]
        {
            typeof(StringBuilder), typeof(StringBuilder.AppendInterpolatedStringHandler), typeof(StringBuilder.ChunkEnumerator),
            typeof(Random), typeof(Stream), typeof(MemoryStream), typeof(UnmanagedMemoryStream), typeof(FileStream),
            typeof(BufferedStream), typeof(CryptoStream), typeof(DeflateStream), typeof(GZipStream), typeof(ZLibStream),
            typeof(BrotliStream), typeof(PipeStream), typeof(NetworkStream), typeof(TextReader), typeof(StreamReader),
            typeof(StringReader), typeof(TextWriter), typeof(StreamWriter), typeof(StringWriter), typeof(IndentedTextWriter),
            typeof(BinaryReader), typeof(BinaryWriter),
        };

        var result = Rewrite((module, il) =>
        {
            foreach (var type in types)
            {
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    il.Emit(type.IsValueType ? OpCodes.Call : OpCodes.Callvirt, Import(module, method));
                }
            }
        });

        var others = new SortedSet<string>(StringComparer.Ordinal);
        var known = new HashSet<string>();
        MethodReference? previous = null;
        foreach (var call in CallsOf(result))
        {
            if (call.DeclaringType.Namespace != "Fray.Interception")
            {
                (previous?.DeclaringType.Name == nameof(UnsafeObjectHooks) ? known : (ISet<string>)others).Add(call.Name);
            }
            previous = call;
        }
        Assert.Equal(new[]
        {
            "EndRead", "EndWrite", "GetEnumerator", "GetStringBuilder", "Lock", "Unlock", "WaitForPipeDrain", "get_AutoFlush",
            "get_BufferSize", "get_CanRead", "get_CanSeek", "get_CanTimeout", "get_CanWrite", "get_Current", "get_CurrentEncoding",
            "get_Encoding", "get_FormatProvider", "get_HasFlushedFinalBlock", "get_InBufferSize", "get_Indent", "get_InnerWriter",
            "get_IsAsync", "get_IsConnected", "get_IsMessageComplete", "get_MaxCapacity", "get_Name", "get_NewLine",
            "get_OutBufferSize", "get_ReadMode", "get_ReadTimeout", "get_SafePipeHandle", "get_Socket", "get_TransmissionMode",
            "get_UnderlyingStream", "get_WriteTimeout", "set_Indent", "set_NewLine", "set_ReadMode", "set_ReadTimeout",
            "set_WriteTimeout",
        }, others.Except(known));
    }

    /// <summary>The compiler calls the interfaces of a struct like this, for example at the end of a using block.</summary>
    [Fact]
    public void ReplacesMethodsOfAStructThatAreCalledThroughAnInterface()
    {
        var result = Rewrite((module, il) =>
        {
            foreach (var (type, name) in new[]
            {
                (typeof(CancellationTokenRegistration), typeof(IDisposable)),
                (typeof(CancellationTokenRegistration), typeof(IAsyncDisposable)),
                // Not replaced: another struct, and a class, of which there is a pointer to the reference.
                (typeof(AsyncFlowControl), typeof(IDisposable)),
                (typeof(CancellationTokenSource), typeof(IDisposable)),
            })
            {
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Constrained, module.ImportReference(type));
                il.Emit(OpCodes.Callvirt, module.ImportReference(name.GetMethods().Single()));
            }
        });

        Assert.Equal(new[]
        {
            "Fray.Interception.ControlledCancellationTokenRegistration::Dispose",
            "Fray.Interception.ControlledCancellationTokenRegistration::DisposeAsync",
            "System.IDisposable::Dispose",
            "System.IDisposable::Dispose",
        }, CallsOf(result).Select(call => $"{call.DeclaringType.FullName}::{call.Name}"));
    }

    /// <summary>
    /// Libraries for several versions of .NET bring types of newer versions
    /// along, under the original name.
    /// </summary>
    [Fact]
    public void LeavesTypesAloneThatTheAssemblyDeclaresItself()
    {
        var result = Rewrite((module, il) =>
        {
            var monitor = new TypeDefinition("System.Threading", "Monitor", TypeAttributes.Class,
                module.TypeSystem.Object);
            var exit = new MethodDefinition("Exit", MethodAttributes.Public | MethodAttributes.Static,
                module.TypeSystem.Void);
            exit.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            exit.Body.GetILProcessor().Emit(OpCodes.Ret);
            monitor.Methods.Add(exit);
            module.Types.Add(monitor);

            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, exit);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, module.ImportReference(typeof(Monitor).GetMethod("Exit")));
        });

        Assert.Equal(new[] { "System.Threading.Monitor", "Fray.Interception.ControlledMonitor" },
            CallsOf(result).Select(call => call.DeclaringType.FullName));
    }

    /// <summary>
    /// The tool may run on a newer version of .NET than the tests, where
    /// typeof(Thread) is a type that the tests do not have.
    /// </summary>
    [Fact]
    public void TheResultDoesNotDependOnTheRuntimeOfTheTool()
    {
        var input = Path.Combine(AppContext.BaseDirectory, "Fray.TargetCode.dll");
        var output = Path.Combine(_directory, "Rewritten.dll");
        AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = input, OutputPath = output });

        using var assembly = AssemblyDefinition.ReadAssembly(output);
        Assert.DoesNotContain(typeof(object).Assembly.GetName().Name,
            assembly.MainModule.AssemblyReferences.Select(reference => reference.Name));
    }

    /// <summary>That is the one the tests use. It can support more types than the one of the tool.</summary>
    [Fact]
    public void UsesTheReplacementsInTheFrayNextToTheAssembly()
    {
        var input = Path.Combine(_directory, "Fray.TargetCode.dll");
        var output = Path.Combine(_directory, "Rewritten.dll");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fray.TargetCode.dll"), input);
        IEnumerable<string> UncontrolledMembers() => AssemblyRewriter
            .Rewrite(new RewriterOptions { InputPath = input, OutputPath = output })
            .UncontrolledApis.SelectMany(api => api.Members);
        Guid IdOfResult()
        {
            using var result = AssemblyDefinition.ReadAssembly(output);
            return result.MainModule.Mvid;
        }
        void WriteFray(Action<ModuleDefinition> change)
        {
            using var fray = AssemblyDefinition.ReadAssembly(typeof(FrayRuntime).Assembly.Location);
            change(fray.MainModule);
            fray.MainModule.Mvid = Guid.NewGuid(); // Like a new build.
            fray.Write(Path.Combine(_directory, "Fray.dll"));
        }

        Assert.DoesNotContain("Increment", UncontrolledMembers());
        var id = IdOfResult();

        WriteFray(module => module.GetType("Fray.Interception.ControlledInterlocked").CustomAttributes.Clear());
        Assert.Contains("Increment", UncontrolledMembers());
        // The runtime takes files with the same id for the same assembly.
        Assert.NotEqual(id, IdOfResult());

        WriteFray(module =>
        {
            foreach (var type in module.Types)
            {
                type.CustomAttributes.Clear();
            }
        });
        Assert.Contains("Use the same version of all Fray packages",
            Assert.Throws<RewriteException>(UncontrolledMembers).Message);
    }

    /// <summary>
    /// The tool has two builds of Fray, for assemblies without one next to them. The one
    /// for .NET 10 replaces more, but .NET 8 could not load an assembly that refers to it.
    /// </summary>
    [Theory]
#if !NET9_0_OR_GREATER // The tests for newer versions only have the other build.
    [InlineData(8, "Thread", "Join")]
#endif
    [InlineData(10, "Lock", "Enter")]
    public void UsesTheReplacementsForTheVersionOfTheAssembly(int version, string type, string method)
    {
        var result = Rewrite((module, il) =>
        {
            var runtime = new AssemblyNameReference("System.Runtime", new Version(version, 0));
            module.AssemblyReferences.Add(runtime);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, new MethodReference(method, module.TypeSystem.Void,
                new TypeReference("System.Threading", type, module, runtime)) { HasThis = true });
        });

        Assert.Equal($"Fray.Interception.Controlled{type}", CallsOf(result).Single().DeclaringType.FullName);
        using var assembly = AssemblyDefinition.ReadAssembly(result);
        Assert.DoesNotContain(assembly.MainModule.AssemblyReferences, reference => reference.Version.Major > version);
    }

    /// <summary>
    /// Such a call takes the place of the method, as in F#. Afterwards, Fray looks at the task that
    /// it has returned.
    /// </summary>
    [Fact]
    public void LooksAtWhatTheLastCallReturns()
    {
        var result = Rewrite((module, il) =>
        {
            il.Body.Method.ReturnType = module.ImportReference(typeof(Task));
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Tail);
            il.Emit(OpCodes.Callvirt, module.ImportReference(typeof(Stream).GetMethod("FlushAsync", Type.EmptyTypes)));
        });

        using var assembly = AssemblyDefinition.ReadAssembly(result);
        var body = assembly.MainModule.GetType("Type").Methods.Single().Body;
        Assert.DoesNotContain(body.Instructions, instruction => instruction.OpCode.Code == Code.Tail);
        Assert.Equal(new[] { "OnCall", "FlushAsync", "OnTask" }, CallsOf(result).Select(call => call.Name));
    }

    private static MethodReference Import(ModuleDefinition module, MethodBase member)
    {
        var reference = module.ImportReference(member);
        if (!member.IsGenericMethodDefinition)
        {
            return reference;
        }
        var instance = new GenericInstanceMethod(reference);
        for (var i = 0; i < reference.GenericParameters.Count; i++)
        {
            instance.GenericArguments.Add(module.TypeSystem.String);
        }
        return instance;
    }

    /// <summary>Creates an assembly with a single method and rewrites it.</summary>
    private string Rewrite(Action<ModuleDefinition, ILProcessor> writeBody)
    {
        var input = Path.Combine(_directory, "Input.dll");
        using (var assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("Input", new Version(1, 0)), "Input", ModuleKind.Dll))
        {
            var module = assembly.MainModule;
            var type = new TypeDefinition("", "Type", TypeAttributes.Public, module.TypeSystem.Object);
            module.Types.Add(type);
            var method = new MethodDefinition("Method", MethodAttributes.Public | MethodAttributes.Static,
                module.TypeSystem.Void);
            type.Methods.Add(method);
            var il = method.Body.GetILProcessor();
            writeBody(module, il);
            il.Emit(OpCodes.Ret);
            assembly.Write(input);
        }
        var output = Path.Combine(_directory, "Output.dll");
        AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = input, OutputPath = output });
        return output;
    }

    private static MethodReference[] CallsOf(string path)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(path);
        return assembly.MainModule.GetType("Type").Methods.Single().Body.Instructions
            .Select(instruction => instruction.Operand).OfType<MethodReference>().ToArray();
    }
}
