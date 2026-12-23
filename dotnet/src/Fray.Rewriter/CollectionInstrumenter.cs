using Fray.Core.Operations;
using Fray.Interception;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// Inserts calls to <see cref="CollectionHooks"/> before the calls of a method that use a
/// collection of .NET or a whole array. Such a call is not interrupted, because .NET is
/// not rewritten.
/// </summary>
internal sealed class CollectionInstrumenter
{
    private readonly InstrumentedMethod _method;

    public CollectionInstrumenter(InstrumentedMethod method) => _method = method;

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
            if (CollectionCalls.UseOf(call, operand) is { } use && !_method.PrivateData.IsPrivate(call, operand))
            {
                var above = parameters[(operand - firstArgument + 1)..];
                _method.InsertBelow(call, above, stored => HookFor(call, use, isArgument: operand >= firstArgument, stored));
                instrumented = true;
            }
        }
        return instrumented;
    }

    /// <param name="call">The call that gets the hook.</param>
    /// <param name="use">What it does with the collection.</param>
    /// <param name="isArgument">Whether it gets the collection as an argument.</param>
    /// <param name="above">Variables with the arguments that follow the collection.</param>
    private IEnumerable<Instruction> HookFor(Instruction call, CollectionUse use, bool isArgument, VariableDefinition[] above)
    {
        var il = _method.Il;
        var method = (MethodReference)call.Operand;
        yield return il.Create(OpCodes.Dup);
        // Methods of a struct, such as most enumerators, get its address.
        if (!isArgument && StructOf(call) is { } type)
        {
            yield return il.Create(OpCodes.Ldobj, type);
            yield return il.Create(OpCodes.Box, type);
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
        // Only a derived class calls methods of its base class directly.
        var isBaseCall = !isArgument && call.OpCode.Code == Code.Call && !CollectionCalls.CallsVirtualMethods(method);
        yield return il.Create(OpCodes.Ldc_I4, isBaseCall ? 0 : 1);
        yield return _method.CallTo(typeof(CollectionHooks),
            assignsValue ? nameof(CollectionHooks.OnSetValue) : nameof(CollectionHooks.OnCall));
    }

    /// <summary>For reports: what gets the collection as an argument.</summary>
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
