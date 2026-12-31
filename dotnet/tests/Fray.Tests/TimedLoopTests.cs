using System.Reflection;
using System.Runtime.CompilerServices;
using Fray.Interception;
using Fray.TargetCode;
using Mono.Cecil;
using Xunit;

namespace Fray.Tests;

/// <summary>
/// Whether the rewriter finds the loops that end because of a clock. How they behave is up to <see cref="TimeTests"/>.
/// </summary>
public class TimedLoopTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public TimedLoopTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    public static TheoryData<string> Loops
    {
        get
        {
            var loops = new TheoryData<string>();
            foreach (var method in typeof(TimedLoopTargets).GetMethods().Where(m => m.IsDefined(typeof(EndsWithAttribute))))
            {
                loops.Add(method.Name);
            }
            return loops;
        }
    }

    [Theory]
    [MemberData(nameof(Loops))]
    public void KnowsWhatEndsTheLoops(string method)
    {
        using var module = ModuleDefinition.ReadModule(_fixture.Result.OutputPath);
        var hooks = CodeOf(module, method).Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Where(m => m.DeclaringType.Name == nameof(TimedLoopHooks)).Select(m => m.Name);
        var ends = hooks.Where(name => name != nameof(TimedLoopHooks.LeaveRound)).Select(name => name switch
        {
            nameof(TimedLoopHooks.EnterRound) => LoopEnd.Time,
            nameof(TimedLoopHooks.EnterRoundOfWait) => LoopEnd.TimeOrMore,
            _ => throw new InvalidOperationException(name),
        });

        var expected = typeof(TimedLoopTargets).GetMethod(method)!.GetCustomAttribute<EndsWithAttribute>()!;
        Assert.Equal(expected.Ends, ends);
    }

    [Fact]
    public void EveryHookBelongsToTheNextLook()
    {
        using var module = ModuleDefinition.ReadModule(_fixture.Result.OutputPath);
        foreach (var method in Loops.Select(row => (string)row[0]))
        {
            foreach (var hook in CodeOf(module, method).Instructions.Where(i =>
                i.Operand is MethodReference { DeclaringType.Name: nameof(TimedLoopHooks), Name: not nameof(TimedLoopHooks.LeaveRound) }))
            {
                var look = (MethodReference)hook.Next.Operand;
                // The others may do something else instead.
                var isClock = look.DeclaringType.Namespace == typeof(ControlledStopwatch).Namespace && look.DeclaringType.Name is
                    nameof(ControlledStopwatch) or nameof(ControlledDateTime) or nameof(ControlledDateTimeOffset) or nameof(ControlledEnvironment);
                var leaves = hook.Next.Next.Operand is MethodReference { Name: nameof(TimedLoopHooks.LeaveRound) };
                Assert.True(isClock != leaves, $"{method}: {look.FullName}, {hook.Next.Next}");
            }
        }
    }

    /// <summary>Otherwise, any amount of time could pass with the first round.</summary>
    [Theory]
    [InlineData(nameof(TimedLoopTargets.WithoutInit))]
    [InlineData(nameof(TimedLoopTargets.AsyncWithoutInit))]
    public void CountsTheRoundsFromZero(string method)
    {
        Assert.False(typeof(TimedLoopTargets).GetMethod(method)!.GetMethodBody()!.InitLocals);
        using var module = ModuleDefinition.ReadModule(_fixture.Result.OutputPath);
        Assert.True(module.GetType(typeof(TimedLoopTargets).FullName).Methods.Single(m => m.Name == method).Body.InitLocals);
    }

    /// <summary>The runtime does not insist on it, but nothing else would be valid.</summary>
    [Fact]
    public void FieldsOfGenericTypesHaveTypeArguments()
    {
        using var module = ModuleDefinition.ReadModule(_fixture.Result.OutputPath);
        var code = module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody)
            .SelectMany(method => method.Body.Instructions).ToList();
        Assert.Contains(code, i => i.Operand is FieldReference { DeclaringType: GenericInstanceType } field && field.Name.StartsWith("<>fray", StringComparison.Ordinal));
        Assert.DoesNotContain(code, i => i.Operand is FieldDefinition { DeclaringType.HasGenericParameters: true });
    }

    /// <summary>The code of an async method is somewhere else.</summary>
    private static Mono.Cecil.Cil.MethodBody CodeOf(ModuleDefinition module, string name)
    {
        var method = module.GetType(typeof(TimedLoopTargets).FullName).Methods.Single(m => m.Name == name);
        var stateMachine = method.CustomAttributes.SingleOrDefault(a => a.AttributeType.Name is
            nameof(AsyncStateMachineAttribute) or nameof(IteratorStateMachineAttribute) or nameof(AsyncIteratorStateMachineAttribute));
        return stateMachine == null
            ? method.Body
            : ((TypeReference)stateMachine.ConstructorArguments[0].Value).Resolve().Methods.Single(m => m.Name == "MoveNext").Body;
    }
}
