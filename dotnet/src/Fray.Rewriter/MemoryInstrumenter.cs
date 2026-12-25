using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fray.Interception;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// Inserts calls to <see cref="MemoryHooks"/> before the accesses of a method to
/// data that threads can share: fields, elements of arrays, and whatever else is
/// behind a reference.
/// </summary>
internal sealed class MemoryInstrumenter
{
    private readonly InstrumentedMethod _method;
    private readonly CodeInserter _inserter;
    private readonly ILProcessor _il;
    private readonly ModuleDefinition _module;
    private readonly Operands _operands;
    private readonly PrivateData _privateData;
    private readonly HashSet<Instruction> _saved = new();
    private int _merges;

    public MemoryInstrumenter(InstrumentedMethod method)
    {
        _method = method;
        _inserter = method.Inserter;
        _il = method.Il;
        _module = method.Module;
        _operands = method.Operands;
        _privateData = method.PrivateData;
    }

    public bool TryInstrument(Instruction instruction)
    {
        var types = _module.TypeSystem;
        switch (instruction.OpCode.Code)
        {
            case Code.Ldsfld or Code.Stsfld:
                return TryInstrumentField(instruction);

            case Code.Ldfld or Code.Stfld:
                if (!IsInStruct(instruction))
                {
                    return TryInstrumentField(instruction);
                }
                var field = (FieldReference)instruction.Operand;
                if (IsOfAsyncMethod(field))
                {
                    return false;
                }
                return instruction.OpCode.Code == Code.Stfld
                    ? TryInstrumentReference(instruction, isWrite: true, field.FieldType.In(field))
                    // Otherwise, the whole struct is on the stack, which is a copy.
                    : _operands.OriginsOf(instruction, 0).Any(IsAddress) && TryInstrumentReference(instruction, isWrite: false);

            case >= Code.Ldind_I1 and <= Code.Ldind_Ref or Code.Ldobj:
                return TryInstrumentReference(instruction, isWrite: false);
            case Code.Stind_I1 or Code.Stind_I2 or Code.Stind_I4:
                return TryInstrumentReference(instruction, isWrite: true, types.Int32);
            case Code.Stind_I8:
                return TryInstrumentReference(instruction, isWrite: true, types.Int64);
            case Code.Stind_R4:
                return TryInstrumentReference(instruction, isWrite: true, types.Single);
            case Code.Stind_R8:
                return TryInstrumentReference(instruction, isWrite: true, types.Double);
            case Code.Stind_I:
                return TryInstrumentReference(instruction, isWrite: true, types.IntPtr);
            case Code.Stind_Ref:
                return TryInstrumentReference(instruction, isWrite: true, types.Object);
            case Code.Stobj:
                return TryInstrumentReference(instruction, isWrite: true, (TypeReference)instruction.Operand);
            case Code.Initobj:
                return TryInstrumentReference(instruction, isWrite: true);

            case >= Code.Ldelem_I1 and <= Code.Ldelem_Ref or Code.Ldelem_Any:
                return TryInstrumentElement(instruction, isWrite: false, types.IntPtr);
            case Code.Stelem_I1 or Code.Stelem_I2 or Code.Stelem_I4:
                return TryInstrumentElement(instruction, isWrite: true, types.IntPtr, types.Int32);
            case Code.Stelem_I8:
                return TryInstrumentElement(instruction, isWrite: true, types.IntPtr, types.Int64);
            case Code.Stelem_R4:
                return TryInstrumentElement(instruction, isWrite: true, types.IntPtr, types.Single);
            case Code.Stelem_R8:
                return TryInstrumentElement(instruction, isWrite: true, types.IntPtr, types.Double);
            case Code.Stelem_I:
                return TryInstrumentElement(instruction, isWrite: true, types.IntPtr, types.IntPtr);
            case Code.Stelem_Ref:
                return TryInstrumentElement(instruction, isWrite: true, types.IntPtr, types.Object);
            case Code.Stelem_Any:
                return TryInstrumentElement(instruction, isWrite: true, types.IntPtr, (TypeReference)instruction.Operand);

            case Code.Call or Code.Callvirt:
                var method = (MethodReference)instruction.Operand;
                if (method.DeclaringType is ArrayType array)
                {
                    // An array with several dimensions.
                    var indices = Enumerable.Repeat(types.Int32, array.Rank);
                    return method.Name switch
                    {
                        "Get" => TryInstrumentElement(instruction, isWrite: false, indices.ToArray()),
                        "Set" => TryInstrumentElement(instruction, isWrite: true, indices.Append(array.ElementType).ToArray()),
                        _ => false,
                    };
                }
                if (IsVolatileAccess(method))
                {
                    return method.Parameters.Count == 1
                        ? TryInstrumentReference(instruction, isWrite: false)
                        : TryInstrumentReference(instruction, isWrite: true, TypeOfWritten(method));
                }
                return TryInstrumentArguments(instruction, method);

            default:
                return false;
        }
    }

    // -----------------------------------------------------------------
    // Fields of classes
    // -----------------------------------------------------------------

    private bool TryInstrumentField(Instruction access)
    {
        var field = (FieldReference)access.Operand;
        if (field.TryResolve() is not { } definition || IsCompilerCache(definition) || IsConstantOfLibrary(definition) ||
            IsOfAsyncMethod(field) || (!definition.IsStatic && _privateData.IsNewObject(_operands.OriginOf(access, 0))))
        {
            return false;
        }
        var id = _il.Create(OpCodes.Ldc_I4, IdOf(field));
        switch (access.OpCode.Code)
        {
            case Code.Ldsfld:
                _inserter.InsertBefore(access, id, CallTo(nameof(MemoryHooks.OnStaticFieldRead)));
                return true;
            case Code.Stsfld:
                _inserter.InsertBefore(access, id, CallTo(nameof(MemoryHooks.OnStaticFieldWrite)));
                return true;
            case Code.Ldfld:
                _inserter.InsertBefore(access, _il.Create(OpCodes.Dup), id, CallTo(nameof(MemoryHooks.OnFieldRead)));
                return true;
            default:
                _method.InsertBelow(access, new[] { field.FieldType.In(field) },
                    _ => new[] { _il.Create(OpCodes.Dup), id, CallTo(nameof(MemoryHooks.OnFieldWrite)) });
                return true;
        }
    }

    /// <summary>
    /// Such as <c>string.Empty</c>. The <c>readonly</c> fields of the user's assemblies never
    /// change either. But reading one may be all that a thread does between two calls of the
    /// same <c>StringBuilder</c>, and other threads need the opportunity to use it there.
    /// </summary>
    private bool IsConstantOfLibrary(FieldDefinition field) => field.IsInitOnly && !field.Module.IsNextTo(_module);

    /// <summary>
    /// Where the compiler keeps what it creates only once, such as the delegate for a
    /// lambda that captures nothing. It does not matter which thread does so. But with a
    /// scheduling point, a schedule would depend on whether the code has run before.
    /// </summary>
    private static bool IsCompilerCache(FieldDefinition field) =>
        field.IsStatic && field.DeclaringType.Name.StartsWith('<') &&
        // Unlike a type of the test that is only visible in its file.
        field.DeclaringType.IsCompilerGenerated();

    /// <summary>
    /// Whether it is a variable of an async method or iterator, which only one thread at a
    /// time continues. Whoever else goes through the same iterator gets a copy, with an exception
    /// that <see cref="AsyncIteratorHooks"/> takes care of.
    /// </summary>
    private bool IsOfAsyncMethod(FieldReference field) =>
        field.DeclaringType.GetElementType().Scope == _module && field.DeclaringType.Resolve().IsAsyncMethod() &&
        // The item that everybody sees who uses the same enumerator.
        field.Name != "<>2__current";

    private static int IdOf(FieldReference field) =>
        MemoryHooks.StableHash($"{field.DeclaringType.GetElementType().FullName}::{field.Name}");

    // -----------------------------------------------------------------
    // Elements of arrays
    // -----------------------------------------------------------------

    /// <param name="above">The types of the operands after the array: the index or the indices, and the value if it is written.</param>
    private bool TryInstrumentElement(Instruction access, bool isWrite, params TypeReference[] above)
    {
        if (_privateData.IsPrivate(access, 0))
        {
            return false;
        }
        _method.InsertBelow(access, above, stored => IndexIn(stored.Take(isWrite ? above.Length - 1 : above.Length))
            .Prepend(_il.Create(OpCodes.Dup))
            .Append(CallTo(isWrite ? nameof(MemoryHooks.OnElementWrite) : nameof(MemoryHooks.OnElementRead))));
        return true;
    }

    /// <summary>Puts all indices of an element into a single number.</summary>
    private IEnumerable<Instruction> IndexIn(IEnumerable<VariableDefinition> indices) => indices
        .SelectMany((index, i) => i == 0
            ? new[] { _il.Create(OpCodes.Ldloc, index) }
            : new[]
            {
                _il.Create(OpCodes.Ldc_I4, 31), _il.Create(OpCodes.Mul),
                _il.Create(OpCodes.Ldloc, index), _il.Create(OpCodes.Add),
            })
        .Append(_il.Create(OpCodes.Conv_I));

    // -----------------------------------------------------------------
    // References
    // -----------------------------------------------------------------

    /// <param name="value">The type of what is written, if that is on the stack as well.</param>
    private bool TryInstrumentReference(Instruction access, bool isWrite, TypeReference? value = null)
    {
        var (isPrivate, target) = FindTarget(_operands.OriginOf(access, 0));
        if (isPrivate)
        {
            return false;
        }
        if (target != null)
        {
            _inserter.InsertBefore(access, HookFor(target, isWrite));
            return true;
        }
        // Whether other threads know this place can only be found out at run time.
        _method.InsertBelow(access, value == null ? Array.Empty<TypeReference>() : new[] { value }, _ => new[]
        {
            _il.Create(OpCodes.Dup),
            CallTo(isWrite ? nameof(MemoryHooks.OnReferenceWrite) : nameof(MemoryHooks.OnReferenceRead)),
        });
        return true;
    }

    /// <summary>Such as <c>Volatile.Read(ref _stop)</c>, which is a plain access apart from the order that it guarantees.</summary>
    public static bool IsVolatileAccess(MethodReference method) =>
        (method.DeclaringType.FullName == typeof(Volatile).FullName && method.Name is "Read" or "Write") ||
        (method.DeclaringType.FullName == typeof(Thread).FullName && method.Name is "VolatileRead" or "VolatileWrite");

    private static TypeReference TypeOfWritten(MethodReference volatileWrite) =>
        volatileWrite is GenericInstanceMethod generic
            ? generic.GenericArguments[0]
            : volatileWrite.Parameters[1].ParameterType;

    /// <summary>
    /// A method that is not rewritten can use what it gets a reference to, as in
    /// <c>_result.HasValue</c>, whose instance is a struct, or <c>int.TryParse(text, out _number)</c>.
    /// </summary>
    private bool TryInstrumentArguments(Instruction call, MethodReference method)
    {
        var scope = method.DeclaringType.GetElementType().Scope;
        if (scope == _module || OnlyFindsAddress(method) ||
            // Fray's own scheduling points come from the methods that stand in for others, except for this one.
            (scope.Name == typeof(MemoryHooks).Assembly.GetName().Name &&
                method.DeclaringType.FullName != typeof(ControlledManualResetValueTaskSourceCore).FullName))
        {
            return false;
        }
        var hooks = new List<Instruction>();
        var instances = method.HasThis ? 1 : 0;
        for (var i = 0; i < instances + method.Parameters.Count; i++)
        {
            var origins = _operands.OriginsOf(call, i);
            if (!origins.Any(IsAddress))
            {
                continue;
            }
            var isWrite = i >= instances || !method.Name.StartsWith("get_", StringComparison.Ordinal);
            if (origins.Count > 1)
            {
                hooks.AddRange(HookForOneOf(origins, isWrite));
            }
            else if (FindTarget(origins[0]) is { IsPrivate: false, Target: var target })
            {
                hooks.AddRange(HookFor(target ?? origins[0], isWrite));
            }
        }
        if (hooks.Count == 0)
        {
            return false;
        }
        _inserter.InsertBefore(call, hooks.ToArray());
        return true;
    }

    /// <summary>Such as the indexer of a <c>Span&lt;T&gt;</c>. What the result is used for counts instead.</summary>
    private static bool OnlyFindsAddress(MethodReference method) =>
        method.ReturnType.WithoutModifiers() is ByReferenceType ||
        (method.DeclaringType.FullName == typeof(MemoryMarshal).FullName && method.Name.StartsWith("Create"));

    /// <summary>
    /// Finds out what an address belongs to: the instruction that has taken the address
    /// of a field or of an element, or null if that happened elsewhere.
    /// </summary>
    private (bool IsPrivate, Instruction? Target) FindTarget(Instruction? address)
    {
        while (true)
        {
            switch (address?.OpCode.Code)
            {
                case Code.Ldloca or Code.Ldarga or Code.Localloc:
                case Code.Ldarg when _privateData.IsNewObject(address):
                    return (true, null);
                case Code.Ldflda or Code.Ldsflda:
                    var field = (FieldReference)address.Operand;
                    if (IsOfAsyncMethod(field))
                    {
                        return (true, null);
                    }
                    var owner = address.OpCode.Code == Code.Ldflda ? _operands.OriginOf(address, 0) : null;
                    if (owner != null && _privateData.IsNewObject(owner))
                    {
                        return (true, null);
                    }
                    if (address.OpCode.Code == Code.Ldflda && IsInStruct(address))
                    {
                        address = owner;
                        continue;
                    }
                    // What is in a readonly field never changes.
                    return field.TryResolve() is { IsInitOnly: false } ? (false, address) : (true, null);
                case Code.Ldelema:
                    return _privateData.IsPrivate(address, 0) ? (true, null) : (false, address);
                case Code.Call when address.Operand is MethodReference { DeclaringType: ArrayType, Name: "Address" }:
                    return _privateData.IsPrivate(address, 0) ? (true, null) : (false, address);
                case Code.Call when IsCharacterOfText((MethodReference)address.Operand):
                    return (true, null);
                default:
                    return (false, null);
            }
        }
    }

    /// <summary>Whether it is the indexer of a <c>ReadOnlySpan&lt;char&gt;</c>, nearly always a part of a string.</summary>
    private static bool IsCharacterOfText(MethodReference method) =>
        method.Name == "get_Item" && method.DeclaringType is GenericInstanceType type &&
        type.ElementType.FullName == typeof(ReadOnlySpan<>).FullName &&
        type.GenericArguments[0].MetadataType == MetadataType.Char;

    /// <summary>
    /// The hook for an access to the address that <paramref name="origin"/> pushes. It needs
    /// what is no longer on the stack by then, or not at the top: that is saved beforehand.
    /// </summary>
    private Instruction[] HookFor(Instruction origin, bool isWrite)
    {
        // Addresses at the same place of the stack are never needed at the same time.
        var number = -1 - _operands.PositionOfResult(origin);
        var isSaved = !_saved.Add(origin);
        VariableDefinition owner;
        switch (origin.OpCode.Code)
        {
            case Code.Ldsflda:
                return new[]
                {
                    _il.Create(OpCodes.Ldc_I4, IdOf((FieldReference)origin.Operand)),
                    CallTo(isWrite ? nameof(MemoryHooks.OnStaticFieldWrite) : nameof(MemoryHooks.OnStaticFieldRead)),
                };

            case Code.Ldflda when !IsInStruct(origin):
                owner = _method.GetVariable(_module.TypeSystem.Object, number);
                if (!isSaved)
                {
                    _inserter.InsertBefore(origin, _il.Create(OpCodes.Dup), _il.Create(OpCodes.Stloc, owner));
                }
                return new[]
                {
                    _il.Create(OpCodes.Ldloc, owner), _il.Create(OpCodes.Ldc_I4, IdOf((FieldReference)origin.Operand)),
                    CallTo(isWrite ? nameof(MemoryHooks.OnFieldWrite) : nameof(MemoryHooks.OnFieldRead)),
                };

            case Code.Ldelema:
            case Code.Call when origin.Operand is MethodReference { DeclaringType: ArrayType }:
                owner = _method.GetVariable(_module.TypeSystem.Object, number);
                var index = _method.GetVariable(_module.TypeSystem.IntPtr, number);
                if (!isSaved)
                {
                    var indices = origin.Operand is MethodReference { DeclaringType: ArrayType array }
                        ? Enumerable.Repeat(_module.TypeSystem.Int32, array.Rank).ToArray()
                        : new[] { _module.TypeSystem.IntPtr };
                    _method.InsertBelow(origin, indices, stored => IndexIn(stored)
                        .Prepend(_il.Create(OpCodes.Stloc, owner)).Prepend(_il.Create(OpCodes.Dup))
                        .Append(_il.Create(OpCodes.Stloc, index)));
                }
                return new[]
                {
                    _il.Create(OpCodes.Ldloc, owner), _il.Create(OpCodes.Ldloc, index),
                    CallTo(isWrite ? nameof(MemoryHooks.OnElementWrite) : nameof(MemoryHooks.OnElementRead)),
                };

            default:
                var address = _method.GetVariable(new ByReferenceType(_module.TypeSystem.Byte), number);
                if (!isSaved)
                {
                    _inserter.InsertAfter(origin, _il.Create(OpCodes.Dup), _il.Create(OpCodes.Stloc, address));
                }
                return new[]
                {
                    _il.Create(OpCodes.Ldloc, address),
                    CallTo(isWrite ? nameof(MemoryHooks.OnReferenceWrite) : nameof(MemoryHooks.OnReferenceRead)),
                };
        }
    }

    /// <summary>
    /// The hook for an access to an address that depends on the path taken: in
    /// <c>_value?.ToString()</c>, for example, that of a copy if the generic type is a class.
    /// </summary>
    private Instruction[] HookForOneOf(IReadOnlyList<Instruction> origins, bool isWrite)
    {
        // Positive numbers and those next to zero are taken.
        var address = _method.GetVariable(new ByReferenceType(_module.TypeSystem.Byte), int.MinValue + _merges++);
        foreach (var origin in origins)
        {
            _inserter.InsertAfter(origin, _il.Create(OpCodes.Dup), _il.Create(OpCodes.Stloc, address));
        }
        return new[]
        {
            _il.Create(OpCodes.Ldloc, address),
            CallTo(isWrite ? nameof(MemoryHooks.OnReferenceWrite) : nameof(MemoryHooks.OnReferenceRead)),
        };
    }

    /// <summary>Whether the field belongs to a struct instead of an object.</summary>
    private bool IsInStruct(Instruction fieldAccess)
    {
        var field = (FieldReference)fieldAccess.Operand;
        return field.TryResolve()?.DeclaringType.IsValueType ??
            // Not always known without the other assembly.
            (field.DeclaringType.IsValueType || _operands.OriginsOf(fieldAccess, 0).Any(IsAddress));
    }

    /// <summary>Whether the instruction pushes an address, possibly after some arithmetic.</summary>
    private bool IsAddress(Instruction instruction)
    {
        var visited = new HashSet<Instruction>();
        var pending = new Stack<Instruction>();
        pending.Push(instruction);
        while (pending.TryPop(out var next))
        {
            if (PushesAddress(next))
            {
                return true;
            }
            if (next.OpCode.Code is Code.Add or Code.Sub or Code.Conv_I or Code.Conv_U && visited.Add(next))
            {
                for (var operand = _operands.CountOf(next) - 1; operand >= 0; operand--)
                {
                    foreach (var origin in _operands.OriginsOf(next, operand))
                    {
                        pending.Push(origin);
                    }
                }
            }
        }
        return false;
    }

    private static bool PushesAddress(Instruction instruction)
    {
        var type = instruction.OpCode.Code switch
        {
            Code.Ldarg => ((ParameterDefinition)instruction.Operand).ParameterType,
            Code.Ldloc => ((VariableDefinition)instruction.Operand).VariableType,
            Code.Ldfld or Code.Ldsfld => ((FieldReference)instruction.Operand).FieldType,
            Code.Call or Code.Callvirt or Code.Calli => ((IMethodSignature)instruction.Operand).ReturnType,
            _ => null,
        };
        return type?.WithoutModifiers() is ByReferenceType or PointerType ||
            instruction.OpCode.Code is Code.Ldloca or Code.Ldarga or Code.Ldflda or Code.Ldsflda or Code.Ldelema or
                Code.Unbox or Code.Localloc or Code.Ldind_I or Code.Ldelem_I;
    }

    private Instruction CallTo(string hook) => _method.CallTo(typeof(MemoryHooks), hook);
}
