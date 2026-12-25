using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// Knows for every instruction of a method which other ones have pushed the
/// operands that it takes from the stack. A <c>dup</c> does not count: both
/// copies come from where the original does.
/// </summary>
internal sealed class Operands
{
    private readonly MethodDefinition _method;
    private readonly Dictionary<Instruction, Value?> _stackBefore = new();
    private readonly Dictionary<Instruction, List<(Instruction User, int Operand)>> _uses = new();
    private readonly HashSet<Instruction> _merged = new();

    /// <summary>More are of no use, but take a lot of time in methods with a huge <c>switch</c>.</summary>
    private const int MaxOrigins = 8;

    /// <summary>
    /// A value on the stack and what lies below it. It has several origins if that
    /// depends on the path taken, and none if they are not known.
    /// </summary>
    private sealed record Value(IReadOnlyList<Instruction> Origins, Value? Below, int Position);

    public Operands(MethodDefinition method)
    {
        _method = method;
        FollowAllPaths();
        foreach (var (instruction, stack) in _stackBefore)
        {
            var value = stack;
            for (var operand = Pops(instruction) - 1; operand >= 0 && value != null; operand--, value = value.Below)
            {
                if (value.Origins.Count == 1 && instruction.OpCode.Code != Code.Dup)
                {
                    if (!_uses.TryGetValue(value.Origins[0], out var uses))
                    {
                        _uses[value.Origins[0]] = uses = new List<(Instruction, int)>();
                    }
                    uses.Add((instruction, operand));
                }
            }
        }
    }

    /// <summary>
    /// What has pushed the operand (0 is the one that was pushed first), or null
    /// if there is more than one possibility.
    /// </summary>
    public Instruction? OriginOf(Instruction user, int operand) =>
        OriginsOf(user, operand) is { Count: 1 } origins ? origins[0] : null;

    /// <summary>How many operands the instruction takes.</summary>
    public int CountOf(Instruction user) => Pops(user);

    /// <summary>All that may have pushed the operand, or nothing if that is not known.</summary>
    public IReadOnlyList<Instruction> OriginsOf(Instruction user, int operand) =>
        Find(user, operand)?.Origins ?? Array.Empty<Instruction>();

    /// <summary>How many values lie below what the instruction pushes.</summary>
    public int PositionOfResult(Instruction instruction) =>
        PositionAbove(RemoveOperands(instruction, _stackBefore.GetValueOrDefault(instruction)));

    /// <summary>The declared type of the object that the instruction pushes. Null if it is not known.</summary>
    public TypeReference? TypeOfResult(Instruction instruction)
    {
        switch (instruction.Operand)
        {
            case VariableDefinition variable:
                return variable.VariableType;
            case ParameterDefinition parameter:
                return parameter.ParameterType;
            case FieldReference field:
                return field.FieldType.In(field);
            case MethodReference method when instruction.OpCode.FlowControl == FlowControl.Call:
                return instruction.OpCode.Code == Code.Newobj ? method.DeclaringType : method.ReturnType.In(method);
            case TypeReference type when instruction.OpCode.Code == Code.Newarr:
                return new ArrayType(type);
            // Such as a cast, or a conversion of a type parameter to an object
            case TypeReference type when instruction.OpCode.Code is
                Code.Box or Code.Castclass or Code.Isinst or Code.Ldelem_Any or Code.Ldobj:
                return type;
            // An element of an array, or what a reference leads to
            default:
                return instruction.OpCode.Code is Code.Ldelem_Ref or Code.Ldind_Ref && OriginOf(instruction, 0) is { } container &&
                    TypeOfResult(container)?.WithoutModifiers() is TypeSpecification { ElementType: var element } and
                        (ArrayType or ByReferenceType)
                    ? element
                    : null;
        }
    }

    /// <summary>
    /// Which instructions take the result, as which operand. Those that may also get
    /// the result of another instruction instead are missing (see <see cref="IsMerged"/>).
    /// </summary>
    public IReadOnlyList<(Instruction User, int Operand)> UsesOf(Instruction origin) =>
        _uses.TryGetValue(origin, out var uses) ? uses : Array.Empty<(Instruction, int)>();

    /// <summary>Whether some instruction may either get the result of this one or that of another.</summary>
    public bool IsMerged(Instruction origin) => _merged.Contains(origin);

    private Value? Find(Instruction user, int operand)
    {
        var value = _stackBefore.GetValueOrDefault(user);
        for (var above = Pops(user) - 1 - operand; above > 0; above--)
        {
            value = value?.Below;
        }
        return value;
    }

    private void FollowAllPaths()
    {
        var body = _method.Body;
        var pending = new Stack<(Instruction Instruction, Value? Stack)>();
        pending.Push((body.Instructions[0], null));
        foreach (var handler in body.ExceptionHandlers)
        {
            // Catch blocks and filters start with the exception.
            var exception = new Value(Array.Empty<Instruction>(), null, 0);
            pending.Push((handler.HandlerStart,
                handler.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter ? exception : null));
            if (handler.FilterStart != null)
            {
                pending.Push((handler.FilterStart, exception));
            }
        }
        while (pending.TryPop(out var next))
        {
            var (instruction, stack) = next;
            while (instruction != null)
            {
                if (_stackBefore.TryGetValue(instruction, out var known))
                {
                    stack = Merge(known, stack);
                    if (ReferenceEquals(stack, known))
                    {
                        break;
                    }
                }
                _stackBefore[instruction] = stack;
                stack = Execute(instruction, stack);
                foreach (var target in instruction.Operand as Instruction[] ??
                    (instruction.Operand is Instruction single ? new[] { single } : Array.Empty<Instruction>()))
                {
                    pending.Push((target, stack));
                }
                instruction = instruction.OpCode.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw
                    ? null
                    : instruction.Next;
            }
        }
    }

    /// <summary>Returns <paramref name="known"/> itself if there is nothing new.</summary>
    private Value? Merge(Value? known, Value? other)
    {
        if (ReferenceEquals(known, other) || known == null || other == null)
        {
            return known;
        }
        var below = Merge(known.Below, other.Below);
        var origins = Merge(known.Origins, other.Origins);
        return ReferenceEquals(below, known.Below) && ReferenceEquals(origins, known.Origins)
            ? known
            : new Value(origins, below, known.Position);
    }

    private IReadOnlyList<Instruction> Merge(IReadOnlyList<Instruction> known, IReadOnlyList<Instruction> other)
    {
        if (known.SequenceEqual(other))
        {
            return known;
        }
        _merged.UnionWith(known);
        _merged.UnionWith(other);
        if (known.Count == 0)
        {
            return known;
        }
        var all = known.Union(other).ToArray();
        return other.Count == 0 || all.Length > MaxOrigins ? Array.Empty<Instruction>()
            : all.Length == known.Count ? known
            : all;
    }

    private Value? Execute(Instruction instruction, Value? stack)
    {
        if (instruction.OpCode.Code == Code.Dup)
        {
            return new Value(stack?.Origins ?? Array.Empty<Instruction>(), stack, PositionAbove(stack));
        }
        if (instruction.OpCode.StackBehaviourPop == StackBehaviour.PopAll)
        {
            return null;
        }
        stack = RemoveOperands(instruction, stack);
        return Pushes(instruction) ? new Value(new[] { instruction }, stack, PositionAbove(stack)) : stack;
    }

    private Value? RemoveOperands(Instruction instruction, Value? stack)
    {
        for (var i = Pops(instruction); i > 0; i--)
        {
            stack = stack?.Below;
        }
        return stack;
    }

    private static int PositionAbove(Value? value) => value == null ? 0 : value.Position + 1;

    private int Pops(Instruction instruction)
    {
        switch (instruction.OpCode.StackBehaviourPop)
        {
            case StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref:
                return 1;
            case StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or
                StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or
                StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi:
                return 2;
            case StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or
                StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref:
                return 3;
            case StackBehaviour.Varpop when instruction.Operand is IMethodSignature called:
                var hasInstance = called.HasThis && !called.ExplicitThis && instruction.OpCode.Code != Code.Newobj;
                return called.Parameters.Count + (hasInstance ? 1 : 0) + (instruction.OpCode.Code == Code.Calli ? 1 : 0);
            case StackBehaviour.Varpop: // ret
                return IsVoid(_method.ReturnType) ? 0 : 1;
            default:
                return 0;
        }
    }

    private static bool Pushes(Instruction instruction) => instruction.OpCode.StackBehaviourPush switch
    {
        StackBehaviour.Push0 => false,
        StackBehaviour.Varpush => !IsVoid(((IMethodSignature)instruction.Operand).ReturnType),
        _ => true,
    };

    private static bool IsVoid(TypeReference type) => type.WithoutModifiers().MetadataType == MetadataType.Void;
}
