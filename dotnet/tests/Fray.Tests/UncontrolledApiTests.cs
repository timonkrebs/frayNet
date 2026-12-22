using System.Runtime.CompilerServices;
using Fray.Rewriter;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Fray.Tests;

/// <summary>What the rewriter says about concurrency APIs that Fray does not control.</summary>
public class UncontrolledApiTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public UncontrolledApiTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    /// <summary>
    /// The whole list for the target code: nothing is missing, and none of the
    /// APIs the other targets use is reported by mistake.
    /// </summary>
    [Fact]
    public void ListsExactlyWhatFrayDoesNotControl()
    {
        Assert.Equal(new[]
        {
            "Unsupported Fray.TargetCode.UncontrolledTargets/CustomAwaitable: await",
            "Unsupported GetAwaiter().GetResult(): UncontrolledTargets.WaitsForAnAwaiter, " +
                "UncontrolledTargets.WaitsForAnAwaiterWithinAsync",
            "Unsupported System.Lazy: Value",
#if NET11_0_OR_GREATER
            "Unsupported System.Runtime.CompilerServices.AsyncHelpers: Await",
#endif
            "Unsupported System.Threading.CancellationTokenSource: constructor",
            "Unsupported System.Threading.Monitor: Wait(object, int, bool)",
            "Unsupported System.Threading.Mutex: ReleaseMutex",
            "Unsupported System.Threading.SemaphoreSlim: Wait(TimeSpan)",
            "Unsupported System.Threading.Tasks.Task: Run(Func<Task>)",
            "Unsupported System.Threading.ThreadPool: QueueUserWorkItem",
            "Unsupported System.Threading.Timer: constructor",
            "Unsupported System.Threading.WaitHandle: WaitOne",
            "Unsupported [MethodImpl(MethodImplOptions.Synchronized)]: UncontrolledTargets.LocksTheType",
            "Unsupported await in an async iterator: UncontrolledTargets.Iterator",
            "Unsupported await in an async void method: HardeningTargets.EventHandlingThreadOutlivesTheTest, " +
                "SlimTargets.AsyncVoidUsage",
            "NoSchedulingPoint System.Collections.Concurrent.ConcurrentDictionary: TryAdd",
#if NET9_0_OR_GREATER
            "NoSchedulingPoint System.Collections.Concurrent.ConcurrentDictionary/AlternateLookup: TryAdd",
#endif
            "NoSchedulingPoint System.Threading.CancellationToken: ThrowIfCancellationRequested",
            "NoSchedulingPoint System.Threading.Interlocked: CompareExchange(ref T, T, T)",
            "NoSchedulingPoint System.Threading.Volatile: Read",
        }, _fixture.Result.UncontrolledApis.Select(Describe));
    }

    private static string Describe(UncontrolledApi api) =>
        $"{api.Kind} {api.Name}: {string.Join(", ", api.Members)}";

    [Fact]
    public void SaysWhereAndHowOften()
    {
        var apis = _fixture.Result.UncontrolledApis.ToDictionary(api => api.Name);
        Assert.Matches(@"UncontrolledTargets\.cs\(\d+\)$", apis["System.Threading.Mutex"].Location);
        Assert.Equal("UncontrolledTargets.BlocksForReal", apis["System.Threading.Mutex"].Caller);
        Assert.Equal(2, apis["GetAwaiter().GetResult()"].Count);
        // Not counting the event, which the compiler implements in the same way.
        Assert.Equal(1, apis["System.Threading.Interlocked"].Count);
    }

    [Fact]
    public void ListsTheSameForAnAssemblyRewrittenEarlier()
    {
        var copy = Path.Combine(Path.GetDirectoryName(_fixture.Result.OutputPath)!, "again.dll");
        var again = AssemblyRewriter.Rewrite(new RewriterOptions
        {
            InputPath = _fixture.Result.OutputPath,
            OutputPath = copy,
        });
        Assert.True(again.AlreadyRewritten);
        Assert.Equal(_fixture.Result.UncontrolledApis.Select(Describe), again.UncontrolledApis.Select(Describe));
    }

    /// <summary>The compiler wraps an async Main in a method of its own, which waits for it.</summary>
    [Theory]
    [InlineData("Main", 1)]
    [InlineData("<Main>", 0)]
    public void OnlyTheGeneratedEntryPointMayWait(string name, int expected)
    {
        var path = Path.Combine(Path.GetDirectoryName(_fixture.Result.OutputPath)!, $"Program{expected}.dll");
        using (var program = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("Program", new Version(1, 0)), "Program", ModuleKind.Console))
        {
            var module = program.MainModule;
            var main = new MethodDefinition(name, MethodAttributes.Static, module.TypeSystem.Void);
            var il = main.Body.GetILProcessor();
            main.Body.Variables.Add(new VariableDefinition(module.ImportReference(typeof(TaskAwaiter))));
            il.Emit(OpCodes.Ldloca, main.Body.Variables[0]);
            il.Emit(OpCodes.Call, module.ImportReference(typeof(TaskAwaiter).GetMethod("GetResult")));
            il.Emit(OpCodes.Ret);
            module.GetType("<Module>").Methods.Add(main);
            module.EntryPoint = main;
            program.Write(path);
        }

        var result = AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = path, OutputPath = path });
        Assert.Equal(expected, result.UncontrolledApis.Count);
    }
}
