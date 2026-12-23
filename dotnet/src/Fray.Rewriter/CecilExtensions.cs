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

    /// <summary>Returns null if the assembly that declares the field is not available.</summary>
    public static FieldDefinition? TryResolve(this FieldReference field) => TryResolve(field.Resolve);

    /// <inheritdoc cref="TryResolve(FieldReference)"/>
    public static MethodDefinition? TryResolve(this MethodReference method) => TryResolve(method.Resolve);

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

    /// <summary>Whether both belong to the same application, unlike the assemblies of .NET.</summary>
    public static bool IsNextTo(this ModuleDefinition module, ModuleDefinition other) =>
        module == other || DirectoryOf(module) == DirectoryOf(other);

    private static string? DirectoryOf(ModuleDefinition module) => Path.GetDirectoryName(Path.GetFullPath(module.FileName));
}
