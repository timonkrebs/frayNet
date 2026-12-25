using Fray.Interception;
using Mono.Cecil;

namespace Fray.Rewriter;

/// <summary>
/// The methods in Fray.dll that stand in for .NET methods, found through
/// <see cref="ReplacesAttribute"/>. They are read from the metadata of the
/// Fray.dll the tests will use, not by reflection: it may be a build for a newer
/// version of .NET than the one this tool runs on, with replacements for types
/// that do not exist here. For the same reason the rewritten assembly must not
/// refer to anything of the runtime that happens to execute this tool.
/// </summary>
internal sealed class Redirections : IDisposable
{
    private static readonly string FrayName = typeof(FrayRuntime).Assembly.GetName().Name!;

    private readonly AssemblyDefinition _fray;
    private readonly Dictionary<string, MethodDefinition> _replacements = new();
    private readonly HashSet<string> _replacedTypes = new();

    /// <summary>The name of the first type for which a type contains replacements.</summary>
    private readonly Dictionary<string, string> _namesOfReplaced = new();

    /// <summary>The replacements for <paramref name="assembly"/>, which was read from <paramref name="path"/>.</summary>
    /// <exception cref="RewriteException">The Fray.dll next to it is from another version.</exception>
    public static Redirections For(AssemblyDefinition assembly, string path) =>
        new(AssemblyFile.Read(FindFray(path) ?? BuildFor(assembly)));

    /// <summary>The build of Fray that the assembly at <paramref name="path"/> will use, if it is already there.</summary>
    public static string? FindFray(string path)
    {
        var used = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $"{FrayName}.dll");
        return File.Exists(used) ? used : null;
    }

    /// <summary>The tool brings a build of Fray for .NET 8 along, and one for .NET 10 that replaces more.</summary>
    private static string BuildFor(AssemblyDefinition assembly)
    {
        var own = typeof(FrayRuntime).Assembly.Location;
        var newer = Path.Combine(Path.GetDirectoryName(own)!, "net10.0", Path.GetFileName(own));
        var needsNet10 = assembly.MainModule.AssemblyReferences
            .Any(reference => reference.Name == "System.Runtime" && reference.Version.Major >= 10);
        // Whoever uses the rewriter as a library may only have one build.
        return needsNet10 && File.Exists(newer) ? newer : own;
    }

    private Redirections(AssemblyDefinition fray)
    {
        _fray = fray;
        foreach (var type in fray.MainModule.Types)
        {
            var attribute = type.CustomAttributes
                .FirstOrDefault(a => a.AttributeType.FullName == typeof(ReplacesAttribute).FullName);
            if (attribute == null)
            {
                continue;
            }
            var replaced = ((CustomAttributeArgument[])attribute.ConstructorArguments[0].Value)
                .Select(argument => ((TypeReference)argument.Value).FullName).ToArray();
            _replacedTypes.UnionWith(replaced);
            _namesOfReplaced[type.FullName] = replaced[0];
            foreach (var method in type.Methods.Where(m => m.IsPublic))
            {
                _replacements.Add(KeyOfReplacement(method, replaced), method);
            }
        }
        if (_replacements.Count == 0)
        {
            Dispose();
            throw DoesNotFit();
        }
    }

    public void Dispose() => _fray.Dispose();

    /// <summary>Changes whenever other code would be written for the same input.</summary>
    public Guid Id => _fray.MainModule.Mvid;

    /// <summary>What <paramref name="target"/> has to be replaced with in <paramref name="module"/>, if anything.</summary>
    /// <param name="isVirtualCall">
    /// Whether an override of the method would be called. A derived class calls the method
    /// of its base class like one that has no overrides.
    /// </param>
    public MethodReference? Find(MethodReference target, ModuleDefinition module, bool isVirtualCall)
    {
        // The module may declare such a type itself, to have it on older versions of .NET, too.
        if (!_replacedTypes.Contains(NameOf(target.DeclaringType)) || target.DeclaringType.Scope == module)
        {
            return null;
        }
        return (!isVirtualCall && _replacements.TryGetValue(KeyOf(target, prefix: "Base"), out var replacement)) ||
            _replacements.TryGetValue(KeyOf(target), out replacement)
                ? Refer(replacement, target, module)
                : null;
    }

    /// <summary>
    /// What replaces <paramref name="target"/>, usually a method of an interface,
    /// where it is called on an instance of the struct <paramref name="type"/>.
    /// </summary>
    public MethodReference? Find(MethodReference target, ModuleDefinition module, TypeReference type) =>
        target.HasThis && !target.HasGenericParameters && type is not GenericInstanceType && type.Scope != module &&
        _replacements.TryGetValue(KeyOf(target, type), out var replacement) &&
        replacement.Parameters[0].ParameterType.IsByReference
            ? Refer(replacement, target, module)
            : null;

    private static MethodReference Refer(MethodDefinition replacement, MethodReference target, ModuleDefinition module)
    {
        var reference = module.ImportReference(replacement);
        if (!replacement.HasGenericParameters)
        {
            return reference;
        }
        var instance = new GenericInstanceMethod(reference);
        foreach (var generic in new[] { target.DeclaringType as IGenericInstance, target as IGenericInstance })
        {
            foreach (var argument in generic?.GenericArguments ?? Enumerable.Empty<TypeReference>())
            {
                instance.GenericArguments.Add(argument);
            }
        }
        return instance;
    }

    /// <summary>The full name of the type as the test knows it: Fray may stand in for that one here.</summary>
    public string NameOfReplaced(TypeReference type) =>
        _namesOfReplaced.GetValueOrDefault(type.GetElementType().FullName, type.GetElementType().FullName);

    /// <summary>Whether at least one overload of the method is replaced.</summary>
    public bool ReplacesAnOverloadOf(MethodReference method)
    {
        var key = KeyOf(method);
        return _replacements.Keys.Any(k => k.StartsWith(key[..(key.IndexOf('(') + 1)], StringComparison.Ordinal));
    }

    /// <summary>A method of Fray itself for the rewritten code to call.</summary>
    public MethodReference FindHelper(Type type, string name, ModuleDefinition module)
    {
        var method = _fray.MainModule.GetType(type.FullName)?.Methods.SingleOrDefault(m => m.Name == name);
        return module.ImportReference(method ?? throw DoesNotFit());
    }

    private RewriteException DoesNotFit() => new(
        $"{_fray.MainModule.FileName} does not fit this version of fray-rewrite. Use the same version of all Fray packages.");

    private static readonly string[] Accessors = { "get", "set", "add", "remove" };

    // A key consists of the declaring type and the signature of the replacement:
    // Namespace.Type`1::Name(Namespace.Type`1<!!0>,System.Func`2<!!0,!!1>)

    private static string KeyOf(MethodReference method, string prefix = "") =>
        KeyOf(method.GetElementMethod(), method.DeclaringType, prefix);

    private static string KeyOf(MethodReference method, TypeReference type, string prefix = "")
    {
        var typeArguments = (type as GenericInstanceType)?.GenericArguments.Count ?? type.GenericParameters.Count;
        var parameters = method.Parameters.Select(p => Describe(p.ParameterType, typeArguments));
        var name = method.Name;
        if (name == ".ctor")
        {
            name = "Create";
        }
        else if (method.HasThis)
        {
            var instance = NameOf(type);
            parameters = parameters.Prepend(typeArguments == 0 ? instance
                : $"{instance}<{string.Join(",", Enumerable.Range(0, typeArguments).Select(i => $"!!{i}"))}>");
        }
        foreach (var accessor in Accessors.Where(accessor => name.StartsWith(accessor + "_", StringComparison.Ordinal)))
        {
            name = char.ToUpperInvariant(accessor[0]) + name[1..accessor.Length] + name[(accessor.Length + 1)..];
        }
        return Key(NameOf(type), prefix + name, parameters);
    }

    /// <summary>The key of the .NET method that <paramref name="replacement"/> stands in for.</summary>
    private static string KeyOfReplacement(MethodDefinition replacement, string[] replacedTypes)
    {
        var parameters = replacement.Parameters.Select(p => Describe(p.ParameterType, 0)).ToList();
        var type = replacedTypes[0];
        if (parameters.Count > 0)
        {
            // Methods of a struct take the instance by reference.
            var first = replacement.Parameters[0].ParameterType;
            first = (first as ByReferenceType)?.ElementType ?? first;
            if (replacedTypes.Contains(NameOf(first)))
            {
                type = NameOf(first);
                parameters[0] = Describe(first, 0);
            }
        }
        return Key(type, replacement.Name, parameters);
    }

    private static string NameOf(TypeReference type) => (type as GenericInstanceType)?.ElementType.FullName ?? type.FullName;

    private static string Key(string type, string name, IEnumerable<string> parameters) =>
        $"{type}::{name}({string.Join(",", parameters)})";

    /// <summary>Counts the type parameters of the declaring type and of the method in one row, like a replacement does.</summary>
    private static string Describe(TypeReference type, int typeArguments) => type switch
    {
        GenericParameter { Type: GenericParameterType.Type } parameter => $"!!{parameter.Position}",
        GenericParameter parameter => $"!!{typeArguments + parameter.Position}",
        ByReferenceType reference => Describe(reference.ElementType, typeArguments) + "&",
        ArrayType { Rank: 1 } array => Describe(array.ElementType, typeArguments) + "[]",
        GenericInstanceType generic => $"{generic.ElementType.FullName}<" +
            $"{string.Join(",", generic.GenericArguments.Select(a => Describe(a, typeArguments)))}>",
        _ => type.FullName,
    };
}
