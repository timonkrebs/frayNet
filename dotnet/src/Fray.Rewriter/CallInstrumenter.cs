using Fray.Core.Operations;
using Fray.Interception;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// Inserts calls to <see cref="CollectionHooks"/> and <see cref="UnsafeObjectHooks"/> before
/// the calls of a method that use a collection of .NET, a whole array, or something like a
/// <c>StringBuilder</c> or a stream. Such a call is not interrupted, because .NET is not
/// rewritten.
/// </summary>
internal sealed class CallInstrumenter
{
    private readonly InstrumentedMethod _method;

    public CallInstrumenter(InstrumentedMethod method) => _method = method;

    public bool TryInstrument(Instruction call)
    {
        var method = (MethodReference)call.Operand;
        if (method.DeclaringType.GetElementType().Scope == _method.Module)
        {
            return false;
        }
        var parameters = method.Parameters.Select(p => p.ParameterType.In(method)).ToArray();
        var isStatic = !method.HasThis || call.OpCode.Code == Code.Newobj;
        var firstArgument = isStatic ? 0 : 1;
        var instrumented = false;
        // The object itself comes last, right before the call.
        for (var operand = firstArgument + parameters.Length - 1; operand >= 0; operand--)
        {
            if (FindHook(call, operand, isArgument: operand >= firstArgument) is { } hook &&
                !_method.PrivateData.IsPrivate(call, operand))
            {
                _method.InsertBelow(call, parameters[(operand - firstArgument + 1)..], hook);
                instrumented = true;
            }
        }
        if (UnsafeObjectCalls.UsesConsole(method))
        {
            _method.InsertBelow(call, Array.Empty<TypeReference>(), _ => new[]
            {
                _method.Il.Create(OpCodes.Ldstr, method.Name),
                _method.CallTo(typeof(UnsafeObjectHooks), nameof(UnsafeObjectHooks.OnConsoleCall)),
            });
            instrumented = true;
        }
        return instrumented;
    }

    /// <summary>The code gets the variables with the arguments that follow the operand.</summary>
    private Func<VariableDefinition[], IEnumerable<Instruction>>? FindHook(Instruction call, int operand, bool isArgument)
    {
        if (CollectionCalls.UseOf(call, operand) is { } use)
        {
            return above => HookFor(call, use, isArgument, above);
        }
        return UnsafeObjectCalls.UseOf(call, operand, _method.Operands) is { } method
            ? _ => HookFor(call, method, isArgument)
            : null;
    }

    /// <param name="call">The call that gets the hook.</param>
    /// <param name="use">What it does with the collection.</param>
    /// <param name="isArgument">Whether it gets the collection as an argument.</param>
    /// <param name="above">Variables with the arguments that follow the collection.</param>
    private IEnumerable<Instruction> HookFor(Instruction call, CollectionUse use, bool isArgument, VariableDefinition[] above)
    {
        var il = _method.Il;
        var method = (MethodReference)call.Operand;
        foreach (var instruction in LoadOperand(call, isArgument))
        {
            yield return instruction;
        }
        if (!isArgument && method.Name == nameof(IEnumerator<int>.MoveNext))
        {
            yield return _method.CallTo(typeof(CollectionHooks), nameof(CollectionHooks.OnMoveNext));
            yield break;
        }
        var assignsValue = !isArgument && CollectionCalls.AssignsValueOfKey(method);
        if (assignsValue)
        {
            yield return il.Create(OpCodes.Ldloc, above[0]);
            yield return il.Create(OpCodes.Box, above[0].VariableType);
        }
        else
        {
            yield return il.Create(OpCodes.Ldc_I4, (int)use);
        }
        yield return il.Create(OpCodes.Ldstr, isArgument ? NameOf(method) : $".{method.Name}");
        var isBaseCall = !isArgument && IsBaseCall(call) && !CollectionCalls.CallsVirtualMethods(method);
        yield return il.Create(OpCodes.Ldc_I4, isBaseCall ? 0 : 1);
        yield return _method.CallTo(typeof(CollectionHooks),
            assignsValue ? nameof(CollectionHooks.OnSetValue) : nameof(CollectionHooks.OnCall));
    }

    /// <param name="call">The call that gets the hook.</param>
    /// <param name="method">The method of the object that has the same effect on it.</param>
    /// <param name="isArgument">Whether the call gets the object as an argument.</param>
    private IEnumerable<Instruction> HookFor(Instruction call, string method, bool isArgument)
    {
        var called = (MethodReference)call.Operand;
        foreach (var instruction in LoadOperand(call, isArgument))
        {
            yield return instruction;
        }
        yield return _method.Il.Create(OpCodes.Ldstr, method);
        if (isArgument && !UnsafeObjectCalls.CallsMethodOfArgument(called))
        {
            yield return _method.Il.Create(OpCodes.Ldstr, NameOf(called));
            yield return _method.CallTo(typeof(UnsafeObjectHooks), nameof(UnsafeObjectHooks.OnArgument));
            yield break;
        }
        yield return _method.Il.Create(OpCodes.Ldc_I4, IsBaseCall(call) ? 0 : 1);
        yield return _method.CallTo(typeof(UnsafeObjectHooks), nameof(UnsafeObjectHooks.OnCall));
    }

    private IEnumerable<Instruction> LoadOperand(Instruction call, bool isArgument)
    {
        yield return _method.Il.Create(OpCodes.Dup);
        // Methods of a struct, such as most enumerators, get its address.
        if (!isArgument && StructOf(call) is { } type)
        {
            yield return _method.Il.Create(OpCodes.Ldobj, type);
            yield return _method.Il.Create(OpCodes.Box, type);
        }
    }

    /// <summary>Only a derived class calls methods of its base class directly.</summary>
    private static bool IsBaseCall(Instruction call) =>
        call.OpCode.Code == Code.Call && ((MethodReference)call.Operand).HasThis;

    /// <summary>For reports: what gets the object as an argument.</summary>
    private string NameOf(MethodReference method)
    {
        var type = _method.Redirections.NameOfReplaced(method.DeclaringType).Split('.')[^1].Split('`')[0];
        return method.Name == ".ctor" ? $"new {type}" : $"{type}.{method.Name}";
    }

    /// <summary>The type of the instance if its address is on the stack. It can depend on a type parameter.</summary>
    private static TypeReference? StructOf(Instruction call)
    {
        if (call.Previous is { OpCode.Code: Code.Constrained } prefix)
        {
            return (TypeReference)prefix.Operand;
        }
        var type = ((MethodReference)call.Operand).DeclaringType;
        return type.IsValueType ? type : null;
    }
}
