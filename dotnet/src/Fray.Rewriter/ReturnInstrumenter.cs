using Fray.Interception;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// Inserts calls to <see cref="TaskHooks"/> and <see cref="CancellationTokenHooks"/> after the calls
/// of a method that may return a task or a token of code which was not rewritten.
/// </summary>
internal sealed class ReturnInstrumenter
{
    private readonly InstrumentedMethod _method;

    public ReturnInstrumenter(InstrumentedMethod method) => _method = method;

    public void Instrument(Instruction call)
    {
        var target = (MethodReference)call.Operand;
        if (StaysInModule(call, target) || FindHook(target) is not { } hook)
        {
            return;
        }
        if (call.Previous is { OpCode.Code: Code.Tail } prefix)
        {
            // It is not the last call anymore.
            prefix.OpCode = OpCodes.Nop;
        }
        _method.Inserter.InsertAfter(call, hook);
    }

    private Instruction? FindHook(MethodReference method)
    {
        var type = method.ReturnType.In(method).WithoutModifiers();
        var name = type is GenericInstanceType { ElementType: var generic } ? generic.FullName : type.FullName;
        return name switch
        {
            "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task`1" when StartsSomething(method) =>
                CallTo(nameof(TaskHooks.OnTask), type),
            "System.Threading.Tasks.ValueTask" when StartsSomething(method) =>
                _method.CallTo(typeof(TaskHooks), nameof(TaskHooks.OnValueTask)),
            "System.Threading.Tasks.ValueTask`1" when StartsSomething(method) =>
                CallTo(nameof(TaskHooks.OnValueTaskWithResult), ((GenericInstanceType)type).GenericArguments[0]),
            "System.Threading.CancellationToken" when CanBeForeign(method) =>
                _method.CallTo(typeof(CancellationTokenHooks), nameof(CancellationTokenHooks.OnToken)),
            "System.Threading.CancellationTokenSource" when CanBeForeign(method) =>
                _method.CallTo(typeof(CancellationTokenHooks), nameof(CancellationTokenHooks.OnSource)),
            _ => null,
        };
    }

    private Instruction CallTo(string hook, TypeReference typeArgument)
    {
        var call = _method.CallTo(typeof(TaskHooks), hook);
        var instance = new GenericInstanceMethod((MethodReference)call.Operand);
        instance.GenericArguments.Add(typeArgument);
        call.Operand = instance;
        return call;
    }

    /// <summary>
    /// Whether a task that the method returns belongs to something that has only begun. A property
    /// or a collection can also return one that has completed long ago.
    /// </summary>
    private static bool StartsSomething(MethodReference method) =>
        !method.Name.StartsWith("get_", StringComparison.Ordinal) &&
        // Such as the Invoke method of a Func<Task>.
        (method.Name == nameof(Action.Invoke) || method.ReturnType.WithoutModifiers() is not GenericParameter) &&
        // Fray stands in for the others, except for those that return tasks which have already completed.
        method.DeclaringType.GetElementType() is { Scope.Name: not "Fray", Namespace: not "System.Threading.Tasks" };

    /// <summary>Whether a source of a token can belong to other code. Fray creates those of the test.</summary>
    private static bool CanBeForeign(MethodReference method) => method.DeclaringType.GetElementType() is
    {
        Scope.Name: not "Fray",
        FullName: not ("System.Threading.CancellationToken" or "System.Threading.CancellationTokenSource"),
    };

    /// <summary>Whether only code that is rewritten together with this can be called.</summary>
    private bool StaysInModule(Instruction call, MethodReference method) =>
        method.DeclaringType.GetElementType().Scope == _method.Module &&
        (call.OpCode.Code == Code.Call || method.TryResolve() is { IsVirtual: false } or { IsFinal: true });
}
