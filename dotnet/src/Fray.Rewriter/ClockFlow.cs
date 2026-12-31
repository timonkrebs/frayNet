using System.Diagnostics;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>Follows what a method learns from the clocks to where it decides something.</summary>
internal sealed class ClockFlow
{
    private readonly MethodBody _body;
    private readonly ChangingFields _changingFields;
    private readonly Operands _operands;
    private readonly ILookup<Instruction, (Instruction User, int Operand)> _uses;
    private readonly Dictionary<Instruction, List<Decision>> _decisions = new();
    private readonly Dictionary<(Instruction, Instruction, Instruction), List<(Instruction, bool)>> _lateConstants = new();
    private readonly List<ClockResult> _returned = new();

    /// <summary>
    /// For every look, all instructions that push or store something that depends on nothing but this clock and those that
    /// are clocks for sure. Only the looks in the same loop belong together: behind that, everything depends on when it ended.
    /// </summary>
    private readonly Dictionary<Instruction, HashSet<Instruction>[]> _dependent = new();

    /// <summary>A branch that depends on what a clock shows.</summary>
    /// <param name="IsTakenLater">Whether the code jumps when it is late, and not when it is early.</param>
    /// <param name="DependsOnMore">Whether something else can also decide it.</param>
    public sealed record Decision(Instruction Branch, bool IsTakenLater, bool DependsOnMore)
    {
        /// <summary>Where the code goes on when it is late.</summary>
        public Instruction? LaterTarget =>
            Branch.Operand == Branch.Next ? null : IsTakenLater ? (Instruction)Branch.Operand : Branch.Next;
    }

    /// <param name="resultOf">What a call tells about the time, or null.</param>
    /// <param name="changingFields">Which fields others may change while a loop runs.</param>
    public ClockFlow(MethodBody body, Func<Instruction, ClockResult?> resultOf, ChangingFields changingFields)
    {
        _body = body;
        _changingFields = changingFields;
        _operands = new Operands(body.Method);
        Control = new ControlFlow(body);
        _uses = body.Instructions
            .SelectMany(user => Enumerable.Range(0, _operands.CountOf(user))
                .SelectMany(operand => _operands.OriginsOf(user, operand).Select(origin => (origin, use: (user, operand)))))
            .Where(entry => entry.use.user.OpCode.Code != Code.Dup)
            .ToLookup(entry => entry.origin, entry => entry.use);
        Looks = body.Instructions.Select(call => (Call: call, Result: resultOf(call)!))
            .Where(look => look.Result != null).ToList();
        foreach (var looks in Looks.GroupBy(look => Control.InnermostLoopAround(look.Call)))
        {
            var certain = new HashSet<Instruction>();
            foreach (var (call, result) in looks)
            {
                _dependent[call] = result.IsCertain ? new[] { certain } : new[] { new HashSet<Instruction>(), certain };
            }
        }
        // If several things come together somewhere, it may only turn out later that all of them depend on clocks.
        int count;
        do
        {
            count = CountDependent();
            FollowAll();
        }
        while (CountDependent() > count);
    }

    private int CountDependent() => _dependent.Values.Sum(sets => sets.Sum(set => set.Count));

    private void FollowAll()
    {
        _decisions.Clear();
        _returned.Clear();
        foreach (var (call, result) in Looks)
        {
            _decisions[call] = new List<Decision>();
            var known = new Dictionary<(Instruction, bool), bool>();
            Follow(call, call, CanChange(call, call) ? result with { DependsOnMore = true } : result, known);
            foreach (var (constant, isCertain) in FindLateConstants(call))
            {
                Follow(call, constant, new ClockResult(result.IsCertain, IsMoreLater: (int)constant.Operand != 0,
                    IsTruthValue: true, DependsOnMore: !isCertain), known);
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
                if (!_lateConstants.TryGetValue((look, decision.Branch, target), out var found))
                {
                    _lateConstants[(look, decision.Branch, target)] = found = FindLateConstants(look, decision.Branch, target);
                }
                constants.AddRange(found.Select(late => (late.Item1, late.Item2 && !decision.DependsOnMore)));
            }
        }
        return constants;
    }

    /// <summary>All constants behind the branch, and whether the code gets to them before it looks at the clock again.</summary>
    private List<(Instruction, bool)> FindLateConstants(Instruction look, Instruction branch, Instruction target)
    {
        var early = Control.ReachableWithout(branch, target);
        bool CanLookAgainWithout(Instruction constant) =>
            Control.ReachableFrom(new[] { target }, isBarrier: i => i == constant).Contains(look);
        return _body.Instructions.Where(i => i.OpCode.Code == Code.Ldc_I4 && !early.Contains(i))
            .Select(i => (i, !CanLookAgainWithout(i))).ToList();
    }

    public ControlFlow Control { get; }

    public IReadOnlyList<(Instruction Call, ClockResult Result)> Looks { get; }

    public IReadOnlyList<Decision> DecisionsOf(Instruction look) => _decisions[look];

    /// <summary>What the method itself returns. Null if that does not depend on a clock in a way that is known.</summary>
    public ClockResult? Result => _returned.Count == 0 || _returned.Exists(r => r.IsMoreLater != _returned[0].IsMoreLater)
        ? null
        : new ClockResult(_returned.TrueForAll(r => r.IsCertain), _returned[0].IsMoreLater, _returned[0].IsTruthValue,
            _returned.Exists(r => r.DependsOnMore) || _body.Instructions.Any(i => i.OpCode.Code == Code.Ret &&
                !(_operands.OriginsOf(i, 0) is { Count: > 0 } origins && origins.All(IsDependentOnAnyLook))));

    private bool IsDependentOnAnyLook(Instruction instruction) => _dependent.Keys.Any(look => IsDependent(look, instruction));

    /// <param name="look">Where the code looks at the clock.</param>
    /// <param name="source">What has pushed the value.</param>
    /// <param name="value">What it tells about the time.</param>
    /// <param name="known">What has been followed so far, and whether that depended on more.</param>
    private void Follow(Instruction look, Instruction source, ClockResult value, Dictionary<(Instruction, bool), bool> known)
    {
        var key = (source, value.IsMoreLater);
        if (known.TryGetValue(key, out var dependedOnMore) && (value.DependsOnMore || !dependedOnMore))
        {
            return;
        }
        known[key] = value.DependsOnMore;
        AddDependent(look, source, value);
        foreach (var (user, operand) in _uses[source])
        {
            var isCertain = !value.DependsOnMore && IsDependent(look, user, operand) && !CanChange(look, user, except: operand);
            var used = isCertain ? value : value with { DependsOnMore = true };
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
                case Code.Bgt or Code.Bgt_Un or Code.Bge or Code.Bge_Un when !used.IsTruthValue:
                    Decide(look, user, used.IsMoreLater == (operand == 0), used);
                    break;
                case Code.Blt or Code.Blt_Un or Code.Ble or Code.Ble_Un when !used.IsTruthValue:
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

    private void AddDependent(Instruction look, Instruction instruction, ClockResult value)
    {
        if (!value.DependsOnMore)
        {
            _dependent[look][0].Add(instruction);
        }
    }

    private bool IsDependent(Instruction look, Instruction instruction) =>
        Array.Exists(_dependent[look], set => set.Contains(instruction));

    /// <summary>Whether the operand always comes from a clock.</summary>
    private bool IsDependent(Instruction look, Instruction user, int operand) =>
        _operands.OriginsOf(user, operand) is { Count: > 0 } origins && origins.All(origin => IsDependent(look, origin));

    private void Decide(Instruction look, Instruction branch, bool isTakenLater, ClockResult value) =>
        _decisions[look].Add(new Decision(branch, isTakenLater, value.DependsOnMore));

    /// <summary>The compiler turns the variables of an async method into fields.</summary>
    private bool IsVariable(Instruction access) =>
        access.OpCode.Code is Code.Ldfld or Code.Ldflda or Code.Stfld && _body.Method.DeclaringType.IsAsyncMethod() &&
        _operands.OriginOf(access, 0) is { OpCode.Code: Code.Ldarg } instance && instance.Operand == _body.ThisParameter;

    /// <param name="isSamePlace">Whether an instruction stores a value there, too, or loads it from there.</param>
    private void FollowStored(Instruction look, Instruction store, ClockResult value, Func<Instruction, bool> isSamePlace,
        Dictionary<(Instruction, bool), bool> known)
    {
        bool IsStore(Instruction i) => i.OpCode.Code == store.OpCode.Code && isSamePlace(i);
        bool IsLoad(Instruction i) => i.OpCode.Code is Code.Ldloc or Code.Ldloca or Code.Ldfld or Code.Ldflda && isSamePlace(i);
        if (IsMadeFrom(store, IsLoad))
        {
            // As in i++, where it also matters what it was in the beginning.
            value = value with { DependsOnMore = true };
        }
        AddDependent(look, store, value);
        var loop = Control.InnermostLoopAround(look);
        var loads = Control.ReachableAfter(store, IsStore).Where(IsLoad)
            .ToLookup(load => loop == null || loop.Code.Contains(load));
        // What it contains before the loop does not matter for long.
        FollowLoads(loads[true], Control.RegionOf(loop));
        FollowLoads(loads[false], Control.ReachableAfter(look, isBarrier: _ => false));

        void FollowLoads(IEnumerable<Instruction> loads, IEnumerable<Instruction> code)
        {
            // Where the method can get after something else has changed it, or null if that is not known.
            var others = code.Where(i => i != store && !IsDependent(look, i) && (IsStore(i) || IsLoad(i) && IsHandedOver(i)))
                .Select(i => Control.IsInCleanupWithout(i, look) ? null : Control.ReachableAfter(i, IsStore)).ToList();
            foreach (var load in loads)
            {
                var canBeAnother = others.Exists(reached => reached == null || reached.Contains(load));
                Follow(look, load, canBeAnother ? value with { DependsOnMore = true } : value, known);
            }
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

    // -----------------------------------------------------------------
    // What others can change
    // -----------------------------------------------------------------

    /// <summary>
    /// Whether one of the operands can be another one in the next round of the loop around the look, as in
    /// <c>while (DateTime.UtcNow - latestProgress &lt; timeout)</c>. Then it does not only depend on the clock when that ends.
    /// </summary>
    /// <param name="user">What has the operands.</param>
    /// <param name="except">The one that comes from the clock.</param>
    private bool CanChange(Instruction look, Instruction user, int except = -1) =>
        CanChange(user, except, Control.RegionOf(Control.InnermostLoopAround(look)), new HashSet<Instruction>());

    private bool CanChange(Instruction user, int except, ArraySegment<Instruction> loop, HashSet<Instruction> known) =>
        Enumerable.Range(0, _operands.CountOf(user)).Where(operand => operand != except)
            .SelectMany(operand => _operands.OriginsOf(user, operand))
            .Any(origin => known.Add(origin) && IsAnotherOne(origin, loop, known));

    /// <summary>Whether the instruction can push something else in the next round.</summary>
    private bool IsAnotherOne(Instruction origin, ArraySegment<Instruction> loop, HashSet<Instruction> known) =>
        _dependent.ContainsKey(origin) || IsNewStopwatch(origin) ||
        !IsVariable(origin) && _changingFields.DecideOn(origin) ||
        loop.Any(i => IsStoreFor(i, origin)
            ? IsMadeFrom(i, source => IsSamePlace(source, origin)) || CanChange(i, except: -1, loop, known)
            : IsSamePlace(i, origin) && IsHandedOver(i) || Restarts(i, origin)) ||
        CanChange(origin, except: -1, loop, known);

    private static bool IsNewStopwatch(Instruction instruction) =>
        instruction.Operand is MethodReference { Name: ".ctor" or nameof(Stopwatch.StartNew) } method &&
        method.DeclaringType.FullName == typeof(Stopwatch).FullName;

    /// <summary>Whether the instruction stores what the other one loads.</summary>
    private static bool IsStoreFor(Instruction instruction, Instruction load) =>
        instruction.OpCode.Code is Code.Stloc or Code.Starg or Code.Stfld or Code.Stsfld && IsSamePlace(instruction, load);

    /// <summary>Whether both use the same variable or field.</summary>
    private static bool IsSamePlace(Instruction one, Instruction other) => one.Operand is FieldReference field
        ? other.Operand is FieldReference otherField && field.FullName == otherField.FullName
        : one.Operand is VariableReference or ParameterReference && one.Operand == other.Operand;

    /// <summary>Whether another method gets the address of a variable or a field, so that it can change it.</summary>
    private bool IsHandedOver(Instruction load) =>
        load.OpCode.Code is Code.Ldloca or Code.Ldarga or Code.Ldflda or Code.Ldsflda &&
        // Local functions get the variables that they use this way.
        !(load.Operand is VariableReference { VariableType: var type } && type.TryResolve()?.IsCompilerGenerated() == true) &&
        _uses[load].Any(use => use.User.OpCode.Code == Code.Initobj ||
            use.User.Operand is MethodReference method && !ChangingFields.IsRead(use.User) &&
            // It is not the object itself.
            !(use.Operand == 0 && method.HasThis && use.User.OpCode.Code != Code.Newobj));

    /// <summary>Whether the call starts the stopwatch from the same place anew, or lets it go on.</summary>
    private bool Restarts(Instruction call, Instruction load) => ChangingFields.StartsStopwatch(call) &&
        _operands.OriginsOf(call, 0).Any(stopwatch => IsSamePlace(stopwatch, load));

    // -----------------------------------------------------------------
    // Operations
    // -----------------------------------------------------------------

    /// <summary>What the result of an instruction tells about the time if one of its operands is <paramref name="value"/>.</summary>
    private ClockResult? Change(Instruction user, int operand, ClockResult value)
    {
        var opposite = value with { IsMoreLater = !value.IsMoreLater };
        var answer = value with { IsTruthValue = true };
        var oppositeAnswer = opposite with { IsTruthValue = true };
        if (value.IsTruthValue && user.OpCode.Code is not (Code.Ceq or Code.And or Code.Or))
        {
            // A constant may also be a number that has nothing to do with the time.
            return null;
        }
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
                    case "get_Hour" or "get_Minute" or "get_Second" or
                        "get_Millisecond" or "get_Microsecond" or "get_Nanosecond" or
                        "get_Day" or "get_Month" or "get_DayOfWeek" or "get_DayOfYear" or "get_TimeOfDay":
                    case "get_Offset" or "get_Kind":
                        return null;
                    default:
                        var isAmount = method.ReturnType.MetadataType is
                            not (MetadataType.Boolean or MetadataType.String or MetadataType.Void);
                        return operand == 0 && isAmount || method.Name.StartsWith("Add", StringComparison.Ordinal) ? value : null;
                }
            case "System.Diagnostics.Stopwatch" or "System.TimeProvider" when method.Name == "GetElapsedTime":
                // It is between the first timestamp and the second one, or now.
                return operand == (method.HasThis ? 1 : 0) ? opposite : value;
            case "System.Math" when method.Name is "Max" or "Min":
            case "System.Math" when operand == 0 && method.Name is "Abs" or "Floor" or "Ceiling" or "Round" or "Truncate":
            case "System.Convert" when operand == 0 &&
                (method.Name == "ToDouble" || method.Name.StartsWith("ToInt", StringComparison.Ordinal)):
                return value;
            default:
                return null;
        }
    }
}

/// <summary>What the result of a method tells about the time.</summary>
/// <param name="IsCertain">Whether it depends on a clock for sure.</param>
/// <param name="IsMoreLater">Whether it grows with the time, or becomes true, and not the other way around.</param>
/// <param name="IsTruthValue">Whether it is an answer, and not an amount of time.</param>
/// <param name="DependsOnMore">Whether something else can also change the answer.</param>
internal sealed record ClockResult(bool IsCertain, bool IsMoreLater, bool IsTruthValue, bool DependsOnMore);
