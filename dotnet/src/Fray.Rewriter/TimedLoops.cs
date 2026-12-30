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
    private readonly Dictionary<MethodDefinition, List<TimedLook>> _looks = new();

    /// <summary>What is known about the results of methods. Null while a method is being looked at, or if it does not depend on a clock.</summary>
    private readonly Dictionary<MethodDefinition, ClockResult?> _results = new();

    /// <summary>A place in a loop where the code looks at a clock, or calls a method that does.</summary>
    /// <param name="Call">The call.</param>
    /// <param name="IsCertain">Whether this is a clock for sure.</param>
    /// <param name="EndsOtherwise">Whether the loop can also end earlier.</param>
    /// <param name="Loop">The loop.</param>
    private sealed record TimedLook(Instruction Call, bool IsCertain, bool EndsOtherwise, ControlFlow.Loop Loop);

    /// <param name="module">Must not have been rewritten yet.</param>
    public TimedLoops(ModuleDefinition module)
    {
        _module = module;
        foreach (var method in module.GetTypes().SelectMany(type => type.Methods).Where(CanContainTimedLoop))
        {
            method.Body.SimplifyMacros();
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
            var reset = field == null
                ? new[] { il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Stloc, variable) }
                : new[] { il.Create(OpCodes.Ldarg, body.ThisParameter), il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Stfld, field) };
            if (look.Loop.JumpIntoIt is { } jump)
            {
                inserter.InsertBefore(jump, reset);
            }
            else if (look.Loop.LastBefore is { } last)
            {
                inserter.InsertAfter(last, reset);
            }
        }
        inserter.Complete();
    }

    private FieldReference AddField(TypeDefinition stateMachine)
    {
        var field = new FieldDefinition($"<>fray__round{stateMachine.Fields.Count}", FieldAttributes.Public, _module.TypeSystem.Int32);
        stateMachine.Fields.Add(field);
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
            calls |= instruction.OpCode.Code is Code.Call or Code.Callvirt && instruction.Operand is MethodReference { ReturnType: var type } &&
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
        ("System.Diagnostics.Stopwatch", "get_Elapsed" or "get_ElapsedMilliseconds" or "get_ElapsedTicks" or "GetTimestamp") => true,
        ("System.Diagnostics.Stopwatch", "GetElapsedTime") => method.Parameters.Count == 1,
        _ => false,
    };

    /// <summary>The same for a method that others can have implemented. It returns more later, unless it is no clock at all.</summary>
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
            if (method.ReturnType.MetadataType is not (MetadataType.Void or MetadataType.String) &&
                method.Body.Instructions.Any(i => i.OpCode.Code is Code.Call or Code.Callvirt))
            {
                method.Body.SimplifyMacros();
                _results[method] = result = new ClockFlow(method.Body, ResultOf).Result;
            }
        }
        return result;
    }

    // -----------------------------------------------------------------
    // Loops
    // -----------------------------------------------------------------

    private List<TimedLook> Find(MethodDefinition method)
    {
        var found = new List<TimedLook>();
        if (!method.Body.Instructions.Any(instruction => ResultOf(instruction) != null))
        {
            return found;
        }
        var flow = new ClockFlow(method.Body, ResultOf);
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
            var timeDecisions = flow.Looks.Where(look => look.Call == call || look.Result.IsCertain)
                .SelectMany(look => flow.DecisionsOf(look.Call)).Where(decision => !decision.DependsOnMore).ToList();
            var endsOtherwise = lateExits.TrueForAll(exit => exit.IsFailure) ||
                exits.Exists(exit => !exit.IsFailure && !timeDecisions.Exists(decision => IsLate(exit, decision)));
            found.Add(new TimedLook(call, IsClock((MethodReference)call.Operand), endsOtherwise, loop));
        }
        return found;
    }
}

/// <summary>What the result of a method tells about the time.</summary>
/// <param name="IsCertain">Whether it depends on a clock for sure.</param>
/// <param name="IsMoreLater">Whether it grows with the time, or becomes true, and not the other way around.</param>
/// <param name="IsTruthValue">Whether it is an answer, and not an amount of time.</param>
/// <param name="DependsOnMore">Whether something else can also change the answer.</param>
internal sealed record ClockResult(bool IsCertain, bool IsMoreLater, bool IsTruthValue, bool DependsOnMore);

/// <summary>Knows where the code of a method can go on, and which parts of it are repeated.</summary>
internal sealed class ControlFlow
{
    private readonly Instruction[] _instructions;

    /// <summary>Where the method begins, and what it does after an exception.</summary>
    private readonly List<Instruction> _starts;
    private readonly Dictionary<Instruction, int> _positions = new();
    private readonly List<Loop> _loops = new();

    /// <summary>
    /// The instructions between the start of the loop and the last one that goes back there, as far as they belong to
    /// it: compilers do not mix them with others.
    /// </summary>
    /// <param name="JumpIntoIt">The instruction right before the loop, if it leads to another place in there.</param>
    /// <param name="LastBefore">The same if the loop simply follows.</param>
    public sealed record Loop(HashSet<Instruction> Code, int Length, Instruction? JumpIntoIt, Instruction? LastBefore);

    /// <summary>A way out of a loop.</summary>
    /// <param name="IsFailure">Whether there is an exception at the end of it.</param>
    public sealed record Exit(Instruction From, Instruction To, bool IsFailure);

    public ControlFlow(MethodBody body)
    {
        _instructions = body.Instructions.ToArray();
        _starts = body.ExceptionHandlers.SelectMany(handler => new[] { handler.HandlerStart, handler.FilterStart })
            .Where(start => start != null).Append(_instructions[0]).ToList();
        for (var i = 0; i < _instructions.Length; i++)
        {
            _positions[_instructions[i]] = i;
        }
        var lastJumps = new Dictionary<int, List<int>>();
        for (var i = 0; i < _instructions.Length; i++)
        {
            foreach (var target in TargetsOf(_instructions[i]).Select(target => _positions[target]).Where(target => target <= i).Distinct())
            {
                if (!lastJumps.TryGetValue(target, out var jumps))
                {
                    lastJumps[target] = jumps = new List<int>();
                }
                jumps.Add(i);
            }
        }
        foreach (var (start, jumps) in lastJumps)
        {
            var end = jumps[^1];
            bool IsInside(Instruction instruction) => _positions[instruction] >= start && _positions[instruction] <= end;
            var code = Reach(new[] { _instructions[start] }, i => Successors(i).Where(IsInside));
            var predecessors = code.SelectMany(from => Successors(from).Where(code.Contains).Select(to => (from, to))).ToLookup(edge => edge.to, edge => edge.from);
            code.IntersectWith(Reach(jumps.Select(jump => _instructions[jump]).Where(code.Contains), i => predecessors[i]));
            if (code.Count > 0)
            {
                var before = start == 0 ? null : _instructions[start - 1];
                var isJump = before is { OpCode.FlowControl: FlowControl.Branch };
                _loops.Add(new Loop(code, end - start,
                    isJump && IsInside((Instruction)before!.Operand) ? before : null,
                    isJump || before?.OpCode.FlowControl is FlowControl.Return or FlowControl.Throw ? null : before));
            }
        }
        _loops.Sort((one, other) => one.Length.CompareTo(other.Length));
    }

    public Loop? InnermostLoopAround(Instruction instruction) => _loops.Find(loop => loop.Code.Contains(instruction));

    public List<Exit> ExitsOf(Loop loop) => loop.Code
        .SelectMany(from => Successors(from).Where(to => !loop.Code.Contains(to)).Select(to => (from, to)))
        .Where(edge => !IsAwait(edge.to))
        .Select(edge => new Exit(edge.from, edge.to, IsFailure(edge.to)))
        .ToList();

    /// <summary>All places that the code can reach after the instruction, unless it passes a barrier before.</summary>
    public HashSet<Instruction> ReachableAfter(Instruction instruction, Func<Instruction, bool> isBarrier) =>
        ReachableFrom(Successors(instruction), isBarrier);

    /// <summary>The same including the instructions themselves.</summary>
    public HashSet<Instruction> ReachableFrom(IEnumerable<Instruction> instructions, Func<Instruction, bool> isBarrier) =>
        Reach(instructions, next => isBarrier(next) ? Enumerable.Empty<Instruction>() : Successors(next));

    /// <summary>All places that the method can reach although it never gets directly from one instruction to the other.</summary>
    public HashSet<Instruction> ReachableWithout(Instruction from, Instruction to) =>
        Reach(_starts, next => next == from ? Successors(next).Where(target => target != to) : Successors(next));

    /// <summary>The method only returns there until the task that it waits for has completed.</summary>
    private bool IsAwait(Instruction start) => Reach(new[] { start }, i => IsSuspension(i) ? Enumerable.Empty<Instruction>() : Successors(i).Take(1))
        .Any(IsSuspension);

    private static bool IsSuspension(Instruction instruction) =>
        instruction is { OpCode.FlowControl: FlowControl.Call, Operand: MethodReference { Name: "AwaitUnsafeOnCompleted" or "AwaitOnCompleted" } };

    private bool IsFailure(Instruction start)
    {
        var code = Reach(new[] { start }, Successors);
        var ends = code.Where(i => !Successors(i).Any()).ToList();
        return ends.Count > 0 && ends.TrueForAll(i => i.OpCode.FlowControl == FlowControl.Throw) &&
            // It must not begin anew somewhere else, either.
            !code.Any(i => TargetsOf(i).Any(target => _positions[target] <= _positions[i]));
    }

    private static HashSet<Instruction> Reach(IEnumerable<Instruction> starts, Func<Instruction, IEnumerable<Instruction>> next)
    {
        var reached = new HashSet<Instruction>();
        var pending = new Stack<Instruction>(starts);
        while (pending.TryPop(out var instruction))
        {
            if (reached.Add(instruction))
            {
                foreach (var successor in next(instruction))
                {
                    pending.Push(successor);
                }
            }
        }
        return reached;
    }

    /// <summary>Where the code can go on, unless there is an exception.</summary>
    private static IEnumerable<Instruction> Successors(Instruction instruction)
    {
        if (instruction.OpCode.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw) && instruction.Next != null)
        {
            yield return instruction.Next;
        }
        foreach (var target in TargetsOf(instruction))
        {
            yield return target;
        }
    }

    public static IEnumerable<Instruction> TargetsOf(Instruction instruction) => instruction.Operand switch
    {
        Instruction target => new[] { target },
        Instruction[] targets => targets,
        _ => Array.Empty<Instruction>(),
    };
}

/// <summary>Follows what a method learns from the clocks to where it decides something.</summary>
internal sealed class ClockFlow
{
    private readonly MethodBody _body;
    private readonly Operands _operands;
    private readonly ILookup<Instruction, (Instruction User, int Operand)> _uses;
    private readonly Dictionary<Instruction, List<Decision>> _decisions = new();
    private readonly List<ClockResult> _returned = new();

    /// <summary>All instructions that push or store something that depends on a clock.</summary>
    private readonly HashSet<Instruction> _dependent = new();

    /// <summary>A branch that depends on what a clock shows.</summary>
    /// <param name="IsTakenLater">Whether the code jumps when it is late, and not when it is early.</param>
    /// <param name="DependsOnMore">Whether something else can also decide it.</param>
    public sealed record Decision(Instruction Branch, bool IsTakenLater, bool DependsOnMore)
    {
        /// <summary>Where the code goes on when it is late.</summary>
        public Instruction? LaterTarget => Branch.Operand == Branch.Next ? null : IsTakenLater ? (Instruction)Branch.Operand : Branch.Next;
    }

    /// <param name="resultOf">What a call tells about the time, or null.</param>
    public ClockFlow(MethodBody body, Func<Instruction, ClockResult?> resultOf)
    {
        _body = body;
        _operands = new Operands(body.Method);
        Control = new ControlFlow(body);
        _uses = body.Instructions
            .SelectMany(user => Enumerable.Range(0, _operands.CountOf(user))
                .SelectMany(operand => _operands.OriginsOf(user, operand).Select(origin => (origin, use: (user, operand)))))
            .Where(entry => entry.use.user.OpCode.Code != Code.Dup)
            .ToLookup(entry => entry.origin, entry => entry.use);
        Looks = body.Instructions.Select(call => (Call: call, Result: resultOf(call)!)).Where(look => look.Result != null).ToList();
        // Only the second time is it known whether all that comes together somewhere depends on clocks.
        for (var i = 0; i < 2; i++)
        {
            _decisions.Clear();
            _returned.Clear();
            foreach (var (call, result) in Looks)
            {
                _decisions[call] = new List<Decision>();
                var known = new HashSet<(Instruction, bool)>();
                Follow(call, call, result, known);
                foreach (var (constant, isCertain) in FindLateConstants(call))
                {
                    Follow(call, constant, new ClockResult(result.IsCertain, IsMoreLater: (int)constant.Operand != 0,
                        IsTruthValue: true, DependsOnMore: !isCertain), known);
                }
            }
        }
    }

    /// <summary>
    /// The constants that the code only gets to when it is late, as in <c>if (isLate) { isDone = true; }</c>. The compiler
    /// does something like that itself if a condition has several parts.
    /// </summary>
    private List<(Instruction Constant, bool IsCertain)> FindLateConstants(Instruction look)
    {
        var constants = new List<(Instruction Constant, bool IsCertain)>();
        foreach (var decision in _decisions[look])
        {
            if (decision.LaterTarget is { } target)
            {
                var early = Control.ReachableWithout(decision.Branch, target);
                constants.AddRange(_body.Instructions.Where(i => i.OpCode.Code == Code.Ldc_I4 && !early.Contains(i))
                    // Whether it always gets there then, instead of looking again
                    .Select(i => (i, !decision.DependsOnMore && !Control.ReachableFrom(new[] { target }, next => next == i).Contains(look))));
            }
        }
        return constants.OrderByDescending(constant => constant.IsCertain).ToList();
    }

    public ControlFlow Control { get; }

    public IReadOnlyList<(Instruction Call, ClockResult Result)> Looks { get; }

    public IReadOnlyList<Decision> DecisionsOf(Instruction look) => _decisions[look];

    /// <summary>What the method itself returns. Null if that does not depend on a clock in a way that is known.</summary>
    public ClockResult? Result => _returned.Count == 0 || _returned.Exists(r => r.IsMoreLater != _returned[0].IsMoreLater)
        ? null
        : new ClockResult(_returned.TrueForAll(r => r.IsCertain), _returned[0].IsMoreLater, _returned[0].IsTruthValue,
            _returned.Exists(r => r.DependsOnMore) || _body.Instructions.Any(i => i.OpCode.Code == Code.Ret && !IsDependent(i, 0)));

    /// <param name="look">Where the code looks at the clock.</param>
    /// <param name="source">What has pushed the value.</param>
    /// <param name="value">What it tells about the time.</param>
    private void Follow(Instruction look, Instruction source, ClockResult value, HashSet<(Instruction, bool)> known)
    {
        if (!known.Add((source, value.IsMoreLater)))
        {
            return;
        }
        _dependent.Add(source);
        foreach (var (user, operand) in _uses[source])
        {
            var used = IsDependent(user, operand) ? value : value with { DependsOnMore = true };
            switch (user.OpCode.Code)
            {
                case Code.Stloc:
                    FollowStored(look, user, used, i => i.Operand == user.Operand, known);
                    break;
                case Code.Stfld when IsVariable(user):
                    FollowStored(look, user, used, i => i.Operand is FieldReference field &&
                        field.FullName == ((FieldReference)user.Operand).FullName, known);
                    break;
                case Code.Brtrue or Code.Brfalse when used.IsTruthValue:
                    Decide(look, user, used.IsMoreLater == (user.OpCode.Code == Code.Brtrue), used);
                    break;
                case Code.Beq or Code.Bne_Un when !used.IsTruthValue:
                    Decide(look, user, user.OpCode.Code == Code.Bne_Un, used);
                    break;
                case Code.Bgt or Code.Bgt_Un or Code.Bge or Code.Bge_Un:
                    Decide(look, user, used.IsMoreLater == (operand == 0), used);
                    break;
                case Code.Blt or Code.Blt_Un or Code.Ble or Code.Ble_Un:
                    Decide(look, user, used.IsMoreLater == (operand == 1), used);
                    break;
                case Code.Ret:
                    _returned.Add(used);
                    break;
                default:
                    if (Change(user, operand, used) is { } result)
                    {
                        Follow(look, user, result, known);
                    }
                    break;
            }
        }
    }

    /// <summary>Whether the operand always comes from a clock.</summary>
    private bool IsDependent(Instruction user, int operand) =>
        _operands.OriginsOf(user, operand) is { Count: > 0 } origins && origins.All(_dependent.Contains);

    private void Decide(Instruction look, Instruction branch, bool isTakenLater, ClockResult value) =>
        _decisions[look].Add(new Decision(branch, isTakenLater, value.DependsOnMore));

    /// <summary>The compiler turns the variables of an async method into fields.</summary>
    private bool IsVariable(Instruction access) => _body.Method.DeclaringType.IsAsyncMethod() &&
        _operands.OriginOf(access, 0) is { OpCode.Code: Code.Ldarg } instance && instance.Operand == _body.ThisParameter;

    /// <param name="isSamePlace">Whether an instruction stores a value there, too, or loads it from there.</param>
    private void FollowStored(Instruction look, Instruction store, ClockResult value, Func<Instruction, bool> isSamePlace,
        HashSet<(Instruction, bool)> known)
    {
        bool IsStore(Instruction i) => i.OpCode.Code == store.OpCode.Code && isSamePlace(i);
        bool IsLoad(Instruction i) => i.OpCode.Code is Code.Ldloc or Code.Ldloca or Code.Ldfld or Code.Ldflda && isSamePlace(i);
        if (IsMadeFrom(store, IsLoad))
        {
            // As in i++, where it also matters what it was in the beginning.
            value = value with { DependsOnMore = true };
        }
        else
        {
            _dependent.Add(store);
        }
        // What it contains before the loop does not matter for long.
        var others = (Control.InnermostLoopAround(look)?.Code ?? _body.Instructions.AsEnumerable())
            .Where(i => i != store && IsStore(i) && !_dependent.Contains(i))
            .Select(other => Control.ReachableAfter(other, IsStore)).ToList();
        foreach (var load in Control.ReachableAfter(store, IsStore).Where(IsLoad))
        {
            Follow(look, load, others.Exists(reached => reached.Contains(load)) ? value with { DependsOnMore = true } : value, known);
        }
    }

    /// <summary>Whether one of the instructions has pushed a part of what the instruction uses.</summary>
    private bool IsMadeFrom(Instruction user, Func<Instruction, bool> isSource)
    {
        var sources = new HashSet<Instruction>();
        var pending = new Stack<Instruction>(new[] { user });
        while (pending.TryPop(out var instruction))
        {
            foreach (var origin in Enumerable.Range(0, _operands.CountOf(instruction))
                .SelectMany(operand => _operands.OriginsOf(instruction, operand)).Where(sources.Add))
            {
                if (isSource(origin))
                {
                    return true;
                }
                pending.Push(origin);
            }
        }
        return false;
    }

    /// <summary>What the result of an instruction tells about the time if one of its operands is <paramref name="value"/>.</summary>
    private ClockResult? Change(Instruction user, int operand, ClockResult value)
    {
        var opposite = value with { IsMoreLater = !value.IsMoreLater };
        var answer = value with { IsTruthValue = true };
        var oppositeAnswer = opposite with { IsTruthValue = true };
        switch (user.OpCode.Code)
        {
            case Code.Add or Code.Add_Ovf or Code.Add_Ovf_Un or Code.Mul or Code.Mul_Ovf or Code.Mul_Ovf_Un:
            case Code.Div or Code.Div_Un or Code.Shl or Code.Shr or Code.Shr_Un when operand == 0:
                return value;
            case Code.Sub or Code.Sub_Ovf or Code.Sub_Ovf_Un:
                return operand == 0 ? value : opposite;
            case Code.Neg:
                return opposite;
            case Code.Ceq when value.IsTruthValue:
                // This is how the compiler negates something.
                return _operands.OriginOf(user, 1 - operand) switch
                {
                    { OpCode.Code: Code.Ldc_I4, Operand: 0 } => opposite,
                    { OpCode.Code: Code.Ldc_I4, Operand: 1 } => value,
                    _ => null,
                };
            case Code.Ceq:
                // It is the same until it changes.
                return answer with { IsMoreLater = false };
            case Code.Cgt or Code.Cgt_Un:
                return operand == 0 ? answer : oppositeAnswer;
            case Code.Clt or Code.Clt_Un:
                return operand == 0 ? oppositeAnswer : answer;
            case Code.And or Code.Or when value.IsTruthValue:
                return value with { DependsOnMore = true };
            case Code.Call or Code.Callvirt or Code.Newobj:
                break;
            default:
                return user.OpCode.Name.StartsWith("conv.", StringComparison.Ordinal) ? value : null;
        }
        var method = (MethodReference)user.Operand;
        switch (method.DeclaringType.FullName)
        {
            case "System.DateTime" or "System.DateTimeOffset" or "System.TimeSpan":
                switch (method.Name)
                {
                    case "op_Subtraction" or "Subtract" or "Compare" or "CompareTo":
                        return operand == 0 ? value : opposite;
                    case "op_LessThan" or "op_LessThanOrEqual":
                        return operand == 0 ? oppositeAnswer : answer;
                    case "op_GreaterThan" or "op_GreaterThanOrEqual":
                        return operand == 0 ? answer : oppositeAnswer;
                    case "op_Equality" or "Equals":
                        return answer with { IsMoreLater = false };
                    case "op_Inequality":
                        return answer with { IsMoreLater = true };
                    case "Negate" or "op_UnaryNegation":
                        return opposite;
                    case "op_Addition" or "op_Multiply" or "Multiply":
                        return value;
                    // These begin anew after some time.
                    case "get_Hour" or "get_Minute" or "get_Second" or "get_Millisecond" or "get_Microsecond" or "get_Nanosecond" or
                        "get_Day" or "get_Month" or "get_DayOfWeek" or "get_DayOfYear" or "get_TimeOfDay" or "get_Offset" or "get_Kind":
                        return null;
                    default:
                        return operand == 0 && method.ReturnType.MetadataType is not (MetadataType.Boolean or MetadataType.String or MetadataType.Void) ||
                            method.Name.StartsWith("Add", StringComparison.Ordinal)
                            ? value
                            : null;
                }
            case "System.Diagnostics.Stopwatch" or "System.TimeProvider" when method.Name == "GetElapsedTime":
                // It is between the first timestamp and the second one, or now.
                return operand == (method.HasThis ? 1 : 0) ? opposite : value;
            case "System.Math" when method.Name is "Max" or "Min":
            case "System.Math" when operand == 0 && method.Name is "Abs" or "Floor" or "Ceiling" or "Round" or "Truncate":
            case "System.Convert" when operand == 0 && method.Name.StartsWith("ToInt", StringComparison.Ordinal) || method.Name == "ToDouble":
                return value;
            default:
                return null;
        }
    }
}
