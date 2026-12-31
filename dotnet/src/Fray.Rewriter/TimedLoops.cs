using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fray.Interception;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Fray.Rewriter;

/// <summary>
/// Finds loops that end as soon as a clock shows that it is late enough, such as
/// <c>while (stopwatch.Elapsed &lt; duration)</c>. In a test that Fray controls, time only passes if the
/// loop needs it, so it has to know them (see <see cref="TimedLoopHooks"/>).
/// </summary>
internal sealed class TimedLoops
{
    private readonly ModuleDefinition _module;
    private readonly ChangingFields _changingFields;
    private readonly Dictionary<MethodDefinition, List<TimedLook>> _looks = new();

    /// <summary>
    /// What is known about the results of methods. Null while a method is being looked at, or if it does not depend on a clock.
    /// </summary>
    private readonly Dictionary<MethodDefinition, ClockResult?> _results = new();

    /// <summary>A place in a loop where the code looks at a clock, or calls a method that does.</summary>
    /// <param name="Call">The call.</param>
    /// <param name="IsCertain">Whether this is a clock for sure.</param>
    /// <param name="EndsOtherwise">Whether the loop can also end earlier.</param>
    /// <param name="Ends">Where the code goes on after the loop.</param>
    private sealed record TimedLook(Instruction Call, bool IsCertain, bool EndsOtherwise, List<Instruction> Ends);

    /// <param name="module">Must not have been rewritten yet.</param>
    public TimedLoops(ModuleDefinition module)
    {
        _module = module;
        _changingFields = new ChangingFields(module);
        foreach (var method in module.GetTypes().SelectMany(type => type.Methods).Where(CanContainTimedLoop))
        {
            if (Find(method) is { Count: > 0 } looks)
            {
                _looks[method] = looks;
            }
        }
    }

    // -----------------------------------------------------------------
    // Hooks
    // -----------------------------------------------------------------

    /// <summary>Inserts the calls to <see cref="TimedLoopHooks"/>.</summary>
    public void Instrument(MethodDefinition method, Redirections redirections)
    {
        if (!_looks.TryGetValue(method, out var looks))
        {
            return;
        }
        var body = method.Body;
        var inserter = new CodeInserter(body);
        var il = inserter.Il;
        Instruction CallTo(string hook) =>
            il.Create(OpCodes.Call, redirections.FindHelper(typeof(TimedLoopHooks), hook, _module));

        foreach (var look in looks)
        {
            // An async method begins anew whenever it continues.
            var field = method.DeclaringType.IsAsyncMethod() ? AddField(method.DeclaringType) : null;
            var variable = field == null ? new VariableDefinition(_module.TypeSystem.Int32) : null;
            if (variable != null)
            {
                body.Variables.Add(variable);
                body.InitLocals = true;
            }
            var hook = look.EndsOtherwise ? nameof(TimedLoopHooks.EnterRoundOfWait) : nameof(TimedLoopHooks.EnterRound);
            inserter.InsertBefore(look.Call, field == null
                ? new[] { il.Create(OpCodes.Ldloca, variable), CallTo(hook) }
                : new[] { il.Create(OpCodes.Ldarg, body.ThisParameter), il.Create(OpCodes.Ldflda, field), CallTo(hook) });
            if (!look.IsCertain)
            {
                inserter.InsertAfter(look.Call, CallTo(nameof(TimedLoopHooks.LeaveRound)));
            }
            // The code can get to the loop again, and in many ways.
            foreach (var next in look.Ends)
            {
                var zero = il.Create(OpCodes.Ldc_I4_0);
                inserter.InsertBefore(next, field == null
                    ? new[] { zero, il.Create(OpCodes.Stloc, variable) }
                    : new[] { il.Create(OpCodes.Ldarg, body.ThisParameter), zero, il.Create(OpCodes.Stfld, field) });
            }
        }
        inserter.Complete();
    }

    private FieldReference AddField(TypeDefinition stateMachine)
    {
        var name = $"<>fray__round{stateMachine.Fields.Count}";
        var field = new FieldDefinition(name, FieldAttributes.Public, _module.TypeSystem.Int32);
        stateMachine.Fields.Add(field);
        foreach (var method in stateMachine.DeclaringType.Methods.Where(method => method.HasCode() &&
            method.Body.Variables.Any(variable => variable.VariableType.GetElementType() == stateMachine)))
        {
            // The method that starts the other one may have [SkipLocalsInit]. It sets all other fields.
            method.Body.InitLocals = true;
        }
        if (!stateMachine.HasGenericParameters)
        {
            return field;
        }
        var instance = new GenericInstanceType(stateMachine);
        foreach (var parameter in stateMachine.GenericParameters)
        {
            instance.GenericArguments.Add(parameter);
        }
        return new FieldReference(field.Name, field.FieldType, instance);
    }

    // -----------------------------------------------------------------
    // Clocks
    // -----------------------------------------------------------------

    private static bool CanContainTimedLoop(MethodDefinition method)
    {
        if (!method.HasCode())
        {
            return false;
        }
        var position = 0;
        var positions = new Dictionary<Instruction, int>();
        var goesBack = false;
        var calls = false;
        foreach (var instruction in method.Body.Instructions)
        {
            positions[instruction] = position++;
            calls |= instruction.OpCode.Code is Code.Call or Code.Callvirt &&
                instruction.Operand is MethodReference { ReturnType: var type } &&
                type.MetadataType is not (MetadataType.Void or MetadataType.String);
            goesBack |= ControlFlow.TargetsOf(instruction).Any(positions.ContainsKey);
        }
        return goesBack && calls;
    }

    /// <summary>Whether .NET looks at a clock in the method, and the result depends on nothing else that changes.</summary>
    private static bool IsClock(MethodReference method) => (method.DeclaringType.FullName, method.Name) switch
    {
        ("System.DateTime" or "System.DateTimeOffset", "get_UtcNow" or "get_Now") => true,
        ("System.Environment", "get_TickCount" or "get_TickCount64") => true,
        ("System.Diagnostics.Stopwatch", "GetTimestamp" or
            "get_Elapsed" or "get_ElapsedMilliseconds" or "get_ElapsedTicks") => true,
        ("System.Diagnostics.Stopwatch", "GetElapsedTime") => method.Parameters.Count == 1,
        _ => false,
    };

    /// <summary>
    /// The same for a method that others can have implemented. It returns more later, unless it is no clock at all.
    /// </summary>
    private static bool IsProbablyClock(MethodReference method)
    {
        if (method.DeclaringType.FullName == typeof(TimeProvider).FullName)
        {
            return method.Name is "GetUtcNow" or "GetLocalNow" or "GetTimestamp" ||
                (method.Name == "GetElapsedTime" && method.Parameters.Count == 1);
        }
        return method.Parameters.Count == 0 &&
            method.ReturnType.In(method).FullName is "System.DateTime" or "System.DateTimeOffset" &&
            (!method.DeclaringType.IsPartOfNet() || method.DeclaringType.GetElementType().FullName == typeof(Func<>).FullName);
    }

    /// <summary>What the call tells about the time. Null if it probably has nothing to do with it.</summary>
    private ClockResult? ResultOf(Instruction call)
    {
        if (call.OpCode.Code is not (Code.Call or Code.Callvirt) || call.Operand is not MethodReference method)
        {
            return null;
        }
        if (IsClock(method))
        {
            return new ClockResult(IsCertain: true, IsMoreLater: true, IsTruthValue: false, DependsOnMore: false);
        }
        // A derived class or another assembly can do something else.
        if (method.DeclaringType.Scope == _module && method.TryResolve() is { } definition && definition.HasCode())
        {
            return ResultOf(definition);
        }
        return IsProbablyClock(method)
            ? new ClockResult(IsCertain: false, IsMoreLater: true, IsTruthValue: false, DependsOnMore: false)
            : null;
    }

    private ClockResult? ResultOf(MethodDefinition method)
    {
        if (!_results.TryGetValue(method, out var result))
        {
            _results[method] = null;
            if (method.ReturnType.MetadataType is not (MetadataType.Void or MetadataType.String))
            {
                _results[method] = result = FlowOf(method)?.Result;
            }
        }
        return result;
    }

    /// <summary>Null if the method does not look at any clock.</summary>
    private ClockFlow? FlowOf(MethodDefinition method)
    {
        if (!method.Body.Instructions.Any(instruction => ResultOf(instruction) != null))
        {
            return null;
        }
        method.Body.SimplifyMacros();
        return new ClockFlow(method.Body, ResultOf, _changingFields);
    }

    // -----------------------------------------------------------------
    // Loops
    // -----------------------------------------------------------------

    private List<TimedLook> Find(MethodDefinition method)
    {
        var found = new List<TimedLook>();
        if (FlowOf(method) is not { } flow)
        {
            return found;
        }
        foreach (var (call, result) in flow.Looks)
        {
            if (flow.Control.InnermostLoopAround(call) is not { } loop)
            {
                continue;
            }
            // Where the loop ends because it is late enough
            var exits = flow.Control.ExitsOf(loop);
            bool IsLate(ControlFlow.Exit exit, ClockFlow.Decision decision) =>
                exit.From == decision.Branch && exit.To == decision.LaterTarget;
            var lateExits = exits.FindAll(exit => flow.DecisionsOf(call).Any(decision => IsLate(exit, decision)));
            if (lateExits.Count == 0)
            {
                continue;
            }
            // Two clocks can end the same loop.
            var timeDecisions = flow.Looks
                .Where(look => look.Call == call || look.Result.IsCertain && loop.Code.Contains(look.Call))
                .SelectMany(look => flow.DecisionsOf(look.Call)).Where(decision => !decision.DependsOnMore).ToList();
            var endsOtherwise = lateExits.TrueForAll(exit => exit.IsFailure) || loop.Code.Any(EndsIfCanceled) ||
                exits.Exists(exit => !exit.IsFailure && !timeDecisions.Exists(decision => IsLate(exit, decision)));
            var ends = exits.Select(exit => exit.To).Concat(flow.Control.HandlersOf(loop)).Distinct().ToList();
            found.Add(new TimedLook(call, IsClock((MethodReference)call.Operand), endsOtherwise, ends));
        }
        return found;
    }

    /// <summary>Other exceptions are failures. But this one is just another way to tell a loop to end.</summary>
    private static bool EndsIfCanceled(Instruction instruction) => instruction.Operand is MethodReference
    {
        Name: nameof(CancellationToken.ThrowIfCancellationRequested),
        DeclaringType.FullName: "System.Threading.CancellationToken",
    };
}
