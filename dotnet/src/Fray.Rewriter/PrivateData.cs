using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Fray.Rewriter;

/// <summary>
/// Finds data that no other thread can access: arrays and collections that a method
/// creates and keeps to itself, such as the threads that a test starts and joins, and
/// the object that a constructor initializes.
/// </summary>
internal sealed class PrivateData
{
    private readonly MethodBody _body;
    private readonly Operands _operands;
    private readonly Dictionary<Instruction, int> _indices = new();

    /// <summary>Variables, and names of fields of the new object, that only contain what this method has created.</summary>
    private readonly HashSet<object> _places;

    /// <summary>The index of the first instruction for which the new object might be known to others.</summary>
    private readonly int _newObjectUntil;

    /// <summary>
    /// Whether the constructor stores all that the fields of its class ever contain while it runs:
    /// the object stays private, and no other constructor has set them before.
    /// </summary>
    private readonly bool _knowsFields;

    public PrivateData(MethodBody body, Operands operands)
    {
        _body = body;
        _operands = operands;
        foreach (var instruction in body.Instructions)
        {
            _indices[instruction] = _indices.Count;
        }
        _newObjectUntil = FindEndOfPrivacy();
        _knowsFields = _newObjectUntil == int.MaxValue && !body.Instructions.Any(i =>
            i is { OpCode.Code: Code.Call, Operand: MethodReference { Name: ".ctor" } other } && IsOwnClass(other.DeclaringType));

        var accesses = body.Instructions.Where(i => PlaceOf(i) != null).ToLookup(i => PlaceOf(i)!);
        _places = accesses.Select(place => place.Key).ToHashSet();
        // A place can depend on others, such as the enumerator of a collection.
        while (_places.RemoveWhere(place => !accesses[place].All(KeepsPrivate)) > 0)
        {
        }
    }

    /// <summary>Whether the instruction pushes the object under construction, which nobody else knows yet.</summary>
    public bool IsNewObject(Instruction? origin) => IsThis(origin) && _indices[origin!] < _newObjectUntil;

    /// <summary>
    /// Whether the operand is an array or a collection that no other thread can know, at
    /// least until <paramref name="user"/> gets it. It can also be the new object itself.
    /// </summary>
    public bool IsPrivate(Instruction user, int operand) => _operands.OriginOf(user, operand) is { } origin &&
        (IsNewObject(origin) ||
         (PlaceOf(origin) is { } place
             ? _places.Contains(place)
             // Its elements are initialized before it is assigned, returned or passed on.
             : IsNew(origin) &&
               _operands.UsesOf(origin).All(use => _indices[use.User] >= _indices[user] || IsHarmless(use))));

    // -----------------------------------------------------------------
    // Objects
    // -----------------------------------------------------------------

    private int FindEndOfPrivacy()
    {
        if (!_body.Method.IsConstructor || !_body.Method.HasThis)
        {
            return 0;
        }
        if (KeepsNewObject(_body, _operands))
        {
            return int.MaxValue;
        }
        // Before the constructor of the base class, all it can do is to initialize fields.
        return _body.Instructions.Where(i => IsThis(i) && _operands.UsesOf(i).Any(IsConstructorCall))
            .Select(i => _indices[i] + 1).FirstOrDefault();
    }

    private bool IsThis(Instruction? instruction) => IsThis(instruction, _body);

    private static bool IsThis(Instruction? instruction, MethodBody body) =>
        instruction?.OpCode.Code == Code.Ldarg && instruction.Operand == body.ThisParameter;

    /// <summary>The hooks make no difference: an object that stays private gets none.</summary>
    private static bool KeepsNewObject(MethodBody constructor, Operands operands) =>
        constructor.Instructions.Where(i => IsThis(i, constructor)).All(newObject =>
            !operands.IsMerged(newObject) &&
            operands.UsesOf(newObject).All(use => use.User.OpCode.Code is Code.Ldfld or Code.Stfld or Code.Ldflda
                ? use.Operand == 0
                : IsConstructorCall(use) && KeepsNewObject((MethodReference)use.User.Operand, constructor.Method.Module)));

    /// <summary>Such as the constructor of a base class, which could start a thread that uses the object.</summary>
    private static bool KeepsNewObject(MethodReference constructor, ModuleDefinition module)
    {
        if (constructor.TryResolve() is not { HasBody: true } definition || !definition.Module.IsNextTo(module))
        {
            return true; // .NET does not do such things.
        }
        definition.Body.SimplifyMacros();
        var keeps = KeepsNewObject(definition.Body, new Operands(definition));
        definition.Body.OptimizeMacros();
        return keeps;
    }

    private static bool IsConstructorCall((Instruction User, int Operand) use) =>
        use is { Operand: 0, User: { OpCode.Code: Code.Call, Operand: MethodReference { Name: ".ctor" } } };

    // -----------------------------------------------------------------
    // Arrays and collections
    // -----------------------------------------------------------------

    /// <summary>What the instruction loads from or stores to: a variable, or a field of an object that stays private.</summary>
    private object? PlaceOf(Instruction instruction)
    {
        switch (instruction.OpCode.Code)
        {
            case Code.Ldloc or Code.Stloc or Code.Ldloca:
                var variable = (VariableDefinition)instruction.Operand;
                return CanBePrivate(variable.VariableType) ? variable : null;
            case Code.Ldfld or Code.Stfld or Code.Ldflda when _knowsFields:
                var field = (FieldReference)instruction.Operand;
                return CanBePrivate(field.FieldType) && IsOwnClass(field.DeclaringType) &&
                    IsThis(_operands.OriginOf(instruction, 0))
                        ? field.FullName
                        : null;
            default:
                return null;
        }
    }

    /// <summary>Also an enumerator, for example. It is as private as the collection that it belongs to.</summary>
    private static bool CanBePrivate(TypeReference type) =>
        type.WithoutModifiers() is ArrayType || CollectionCalls.IsCollection(type);

    private bool IsOwnClass(TypeReference type) => type.GetElementType().FullName == _body.Method.DeclaringType.FullName;

    private bool KeepsPrivate(Instruction access)
    {
        switch (access.OpCode.Code)
        {
            // The methods of a struct, such as most enumerators, get a reference to the variable.
            case Code.Ldloc or Code.Ldfld or Code.Ldloca:
                return IsUsedHarmlessly(access);
            case Code.Stloc or Code.Stfld:
                var value = _operands.OriginOf(access, access.OpCode.Code == Code.Stloc ? 0 : 1);
                return value != null &&
                    (value.OpCode.Code == Code.Ldnull ||
                     (PlaceOf(value) is { } place ? _places.Contains(place) : IsNew(value) && IsUsedHarmlessly(value)));
            default:
                return false; // A reference to the field
        }
    }

    /// <summary>Whether the instruction creates an array or a collection, or something that only refers to private ones.</summary>
    private bool IsNew(Instruction instruction)
    {
        if (instruction.OpCode.Code == Code.Newarr || CollectionCalls.CreatesCollection(instruction))
        {
            return true;
        }
        if (instruction.Operand is not MethodReference || instruction.OpCode.FlowControl != FlowControl.Call)
        {
            return false;
        }
        var sources = Enumerable.Range(0, _operands.CountOf(instruction))
            .Where(operand => CollectionCalls.LifetimeOf(instruction, operand) == CollectionCalls.Lifetime.Result).ToList();
        return sources.Count > 0 && sources.All(operand => IsPrivate(instruction, operand));
    }

    private bool IsUsedHarmlessly(Instruction origin) =>
        !_operands.IsMerged(origin) && _operands.UsesOf(origin).All(IsHarmless);

    private bool IsHarmless((Instruction User, int Operand) use) => use.User.OpCode.Code switch
    {
        >= Code.Ldelema and <= Code.Stelem_Any or Code.Ldlen or Code.Initobj => use.Operand == 0,
        Code.Call or Code.Callvirt or Code.Newobj => IsHarmlessCall(use.User, use.Operand),
        Code.Stloc or Code.Stfld => PlaceOf(use.User) is { } place && _places.Contains(place),
        Code.Pop or Code.Brtrue or Code.Brfalse or Code.Beq or Code.Bne_Un or Code.Ceq or Code.Cgt_Un => true,
        // The method is done with it.
        Code.Ret => true,
        _ => false,
    };

    private bool IsHarmlessCall(Instruction call, int operand) => CollectionCalls.LifetimeOf(call, operand) switch
    {
        CollectionCalls.Lifetime.Call => true,
        CollectionCalls.Lifetime.Result => IsUsedHarmlessly(call),
        _ => false,
    };
}
