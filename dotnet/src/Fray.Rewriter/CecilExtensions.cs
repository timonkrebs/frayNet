using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace Fray.Rewriter;

internal static class CecilExtensions
{
    /// <summary>The type without additions like those for <c>volatile</c>, <c>in</c> and <c>fixed</c>.</summary>
    public static TypeReference WithoutModifiers(this TypeReference type)
    {
        while (type is IModifierType or PinnedType)
        {
            type = ((TypeSpecification)type).ElementType;
        }
        return type;
    }

    /// <summary>
    /// The type of a field or parameter from the outside: the <c>T</c> of a <c>List&lt;T&gt;</c>
    /// is an int for a <c>List&lt;int&gt;</c>.
    /// </summary>
    public static TypeReference In(this TypeReference type, MemberReference member)
    {
        var owner = member.DeclaringType as IGenericInstance;
        var method = member as IGenericInstance;
        return owner == null && method == null ? type : Replace(type);

        TypeReference Replace(TypeReference type)
        {
            switch (type.WithoutModifiers())
            {
                case GenericParameter parameter:
                    var arguments = parameter.Type == GenericParameterType.Type ? owner : method;
                    return arguments == null ? parameter : arguments.GenericArguments[parameter.Position];
                case GenericInstanceType generic:
                    var instance = new GenericInstanceType(generic.ElementType);
                    foreach (var argument in generic.GenericArguments)
                    {
                        instance.GenericArguments.Add(Replace(argument));
                    }
                    return instance;
                case ArrayType array:
                    var result = new ArrayType(Replace(array.ElementType));
                    result.Dimensions.Clear();
                    foreach (var dimension in array.Dimensions)
                    {
                        result.Dimensions.Add(dimension);
                    }
                    return result;
                case ByReferenceType reference:
                    return new ByReferenceType(Replace(reference.ElementType));
                case PointerType pointer:
                    return new PointerType(Replace(pointer.ElementType));
                default:
                    return type;
            }
        }
    }

    /// <summary>
    /// Whether there is anything to rewrite. An <c>extern</c> method with an <c>[UnsafeAccessor]</c>
    /// looks as if it had a body, but the runtime creates its code.
    /// </summary>
    public static bool HasCode(this MethodDefinition method) => method.HasBody && method.Body.Instructions.Count > 0;

    /// <summary>Returns null if the assembly that declares the field is not available.</summary>
    public static FieldDefinition? TryResolve(this FieldReference field) => TryResolve(field.Resolve);

    /// <inheritdoc cref="TryResolve(FieldReference)"/>
    public static MethodDefinition? TryResolve(this MethodReference method) => TryResolve(method.Resolve);

    /// <inheritdoc cref="TryResolve(FieldReference)"/>
    public static TypeDefinition? TryResolve(this TypeReference type) => TryResolve(type.Resolve);

    private static T? TryResolve<T>(Func<T?> resolve) where T : class
    {
        try
        {
            return resolve();
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }
    }

    public static bool IsCompilerGenerated(this TypeDefinition type) =>
        type.CustomAttributes.Any(a => a.AttributeType.FullName == typeof(CompilerGeneratedAttribute).FullName) ||
        // Only the outermost type is marked: not that of an async lambda, which is within that of all lambdas.
        type.DeclaringType?.IsCompilerGenerated() == true;

    /// <summary>Whether it is what the compiler makes out of an async method or iterator.</summary>
    public static bool IsAsyncMethod(this TypeDefinition type) => type.IsCompilerGenerated() &&
        type.Interfaces.Any(i => i.InterfaceType.FullName == typeof(IAsyncStateMachine).FullName);

    /// <summary>Whether it comes from the shared framework, or a package of it.</summary>
    public static bool IsPartOfNet(this TypeReference type) =>
        type.GetElementType().Scope.Name is var scope &&
        (scope.StartsWith("System.", StringComparison.Ordinal) || scope is "mscorlib" or "netstandard");

    /// <summary>Whether both belong to the same application, unlike the assemblies of .NET.</summary>
    public static bool IsNextTo(this ModuleDefinition module, ModuleDefinition other) =>
        module == other || DirectoryOf(module) == DirectoryOf(other);

    private static string? DirectoryOf(ModuleDefinition module) => Path.GetDirectoryName(Path.GetFullPath(module.FileName));

    public static bool StartsWithOneOf(this string name, params string[] beginnings) =>
        beginnings.Any(beginning => name.StartsWith(beginning, StringComparison.Ordinal));
}
