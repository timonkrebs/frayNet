using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// A delegate like the one in <c>items.ForEach(queue.Enqueue)</c> calls a method of .NET
/// without any code of the assembly in between that could get a hook. This adds a method
/// that does nothing but call it, and lets the delegate refer to that one.
/// </summary>
internal sealed class MethodGroups
{
    private readonly ModuleDefinition _module;
    private readonly Dictionary<string, MethodDefinition> _callers = new();
    private TypeDefinition? _container;

    private MethodGroups(ModuleDefinition module) => _module = module;

    /// <param name="module">Its new methods are not instrumented yet.</param>
    public static void Unfold(ModuleDefinition module)
    {
        var groups = new MethodGroups(module);
        foreach (var method in module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody).ToList())
        {
            foreach (var instruction in method.Body.Instructions.ToList())
            {
                groups.TryUnfold(method.Body, instruction);
            }
        }
    }

    private void TryUnfold(MethodBody body, Instruction instruction)
    {
        if (instruction.OpCode.Code is not (Code.Ldftn or Code.Ldvirtftn) ||
            instruction.Operand is not MethodReference { HasThis: true } target ||
            // A delegate can only be bound to an object, not to a struct.
            target.DeclaringType.IsValueType ||
            (CollectionCalls.UseOf(target) == null && UnsafeObjectCalls.UseOf(target) == null))
        {
            return;
        }
        if (instruction.OpCode.Code == Code.Ldvirtftn)
        {
            // The new method is static, so there is no override to look up in the instance.
            var il = body.GetILProcessor();
            var pop = il.Create(OpCodes.Pop);
            il.InsertAfter(instruction, il.Create(OpCodes.Ldftn, CallerOf(target)));
            il.Replace(instruction, pop);
            return;
        }
        instruction.Operand = CallerOf(target);
    }

    private MethodReference CallerOf(MethodReference target)
    {
        var arguments = new[] { target.DeclaringType as IGenericInstance, target as IGenericInstance }
            .SelectMany(generic => generic?.GenericArguments.ToArray() ?? Array.Empty<TypeReference>()).ToList();
        var method = target.GetElementMethod();
        if (!_callers.TryGetValue(method.FullName, out var caller))
        {
            _callers[method.FullName] = caller = CreateCaller(target, method, arguments.Count);
        }
        if (arguments.Count == 0)
        {
            return caller;
        }
        var instance = new GenericInstanceMethod(caller);
        arguments.ForEach(instance.GenericArguments.Add);
        return instance;
    }

    /// <summary>All type parameters, those of the type and those of the method, become type parameters of the new method.</summary>
    private MethodDefinition CreateCaller(MethodReference target, MethodReference method, int typeParameters)
    {
        // The type of the first parameter is another one for each type that has such a method.
        var caller = new MethodDefinition(method.Name,
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, _module.TypeSystem.Void);
        for (var i = 0; i < typeParameters; i++)
        {
            caller.GenericParameters.Add(new GenericParameter($"T{i}", caller));
        }
        var type = target.DeclaringType;
        var ofType = 0;
        if (type is GenericInstanceType generic)
        {
            ofType = generic.GenericArguments.Count;
            type = Instantiate(new GenericInstanceType(generic.ElementType), caller.GenericParameters.Take(ofType));
        }
        var called = new MethodReference(method.Name, method.ReturnType, type)
        {
            HasThis = true,
            CallingConvention = method.CallingConvention,
        };
        foreach (var parameter in method.Parameters)
        {
            called.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
        }
        if (target is GenericInstanceMethod)
        {
            foreach (var parameter in method.GenericParameters)
            {
                called.GenericParameters.Add(new GenericParameter(parameter.Name, called));
            }
            called = Instantiate(new GenericInstanceMethod(called), caller.GenericParameters.Skip(ofType));
        }

        caller.ReturnType = method.ReturnType.In(called);
        caller.Parameters.Add(new ParameterDefinition(type));
        foreach (var parameter in method.Parameters)
        {
            caller.Parameters.Add(new ParameterDefinition(parameter.ParameterType.In(called)));
        }
        var il = caller.Body.GetILProcessor();
        foreach (var parameter in caller.Parameters)
        {
            il.Emit(OpCodes.Ldarg, parameter);
        }
        il.Emit(OpCodes.Callvirt, called);
        il.Emit(OpCodes.Ret);
        Container.Methods.Add(caller);
        CopyConstraints(target, called, caller);
        return caller;
    }

    /// <summary>Without them, the runtime refuses to compile the new method.</summary>
    private void CopyConstraints(MethodReference target, MethodReference called, MethodDefinition caller)
    {
        var originals = target.DeclaringType.Resolve().GenericParameters.Concat(target.Resolve().GenericParameters);
        foreach (var (parameter, original) in caller.GenericParameters.Zip(originals))
        {
            // Only a type can be covariant or contravariant.
            parameter.Attributes = original.Attributes & ~GenericParameterAttributes.VarianceMask;
            foreach (var constraint in original.Constraints)
            {
                parameter.Constraints.Add(new GenericParameterConstraint(
                    _module.ImportReference(constraint.ConstraintType.In(called), caller)));
            }
        }
    }

    private TypeDefinition Container
    {
        get
        {
            if (_container == null)
            {
                _container = new TypeDefinition("Fray.Generated", "MethodGroups",
                    TypeAttributes.Class | TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed,
                    _module.TypeSystem.Object);
                _module.Types.Add(_container);
            }
            return _container;
        }
    }

    private static T Instantiate<T>(T instance, IEnumerable<GenericParameter> arguments) where T : IGenericInstance
    {
        foreach (var argument in arguments)
        {
            instance.GenericArguments.Add(argument);
        }
        return instance;
    }
}
