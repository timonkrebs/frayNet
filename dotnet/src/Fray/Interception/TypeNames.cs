namespace Fray.Interception;

/// <summary>Names types in reports like C# does: <c>List&lt;int&gt;</c> instead of <c>List`1</c>.</summary>
internal static class TypeNames
{
    private static readonly Dictionary<Type, string> Keywords = new()
    {
        [typeof(bool)] = "bool", [typeof(byte)] = "byte", [typeof(char)] = "char", [typeof(decimal)] = "decimal",
        [typeof(double)] = "double", [typeof(float)] = "float", [typeof(int)] = "int", [typeof(long)] = "long",
        [typeof(object)] = "object", [typeof(sbyte)] = "sbyte", [typeof(short)] = "short", [typeof(string)] = "string",
        [typeof(uint)] = "uint", [typeof(ulong)] = "ulong", [typeof(ushort)] = "ushort",
    };

    public static string Of(Type type)
    {
        if (Keywords.TryGetValue(type, out var keyword))
        {
            return keyword;
        }
        if (type == typeof(UnseededRandom))
        {
            return nameof(Random); // The test only knows that one.
        }
        if (type.IsArray)
        {
            return $"{Of(type.GetElementType()!)}[{new string(',', type.GetArrayRank() - 1)}]";
        }
        if (Nullable.GetUnderlyingType(type) is { } value)
        {
            return Of(value) + "?";
        }
        // A nested type repeats the arguments of those around it.
        var arguments = type.GetGenericArguments();
        var outer = type.IsNested && !type.IsGenericParameter ? type.DeclaringType!.GetGenericArguments().Length : 0;
        var name = type.Name.Split('`')[0];
        if (arguments.Length > outer)
        {
            name += $"<{string.Join(", ", arguments.Skip(outer).Select(Of))}>";
        }
        if (!type.IsNested || type.IsGenericParameter)
        {
            return name;
        }
        var container = type.DeclaringType!;
        return $"{Of(outer > 0 ? container.MakeGenericType(arguments[..outer]) : container)}.{name}";
    }

    /// <summary>
    /// The name of the method that the compiler has turned into <paramref name="stateMachine"/>:
    /// <c>Class.Method</c> for <c>Class.&lt;Method&gt;d__1</c>, and the same for a lambda or a local
    /// function in there, such as <c>Class.&lt;&gt;c.&lt;&lt;Method&gt;b__0&gt;d</c>. Null if it is not such a type.
    /// </summary>
    public static string? OfMethod(Type stateMachine)
    {
        var name = stateMachine.Name.TrimStart('<');
        var type = stateMachine.DeclaringType;
        if (type == null || name.Length == stateMachine.Name.Length || name.IndexOf('>') is not (> 0 and var end))
        {
            return null;
        }
        while (type.Name.StartsWith('<') && type.DeclaringType is { } outer)
        {
            type = outer;
        }
        return $"{Of(type)}.{name[..end]}";
    }
}
