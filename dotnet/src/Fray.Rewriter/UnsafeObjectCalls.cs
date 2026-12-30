using Fray.Interception;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// Knows what the methods of .NET do with a <c>StringBuilder</c>, a <c>Random</c>, a stream, or a
/// reader or writer: with the object they are called on, and with their arguments.
/// </summary>
internal static class UnsafeObjectCalls
{
    private const string StringBuilder = "System.Text.StringBuilder";

    /// <summary>An interpolated string that is appended to a <c>StringBuilder</c>.</summary>
    private const string InterpolatedString = StringBuilder + "/AppendInterpolatedStringHandler";

    private const string ChunkEnumerator = StringBuilder + "/ChunkEnumerator";
    private const string RuneEnumerator = "System.Text.StringBuilderRuneEnumerator"; // New in .NET 11

    /// <summary>
    /// Methods of a stream, a reader or a writer that matter to others begin like this. The
    /// others only return something that never changes, for example.
    /// </summary>
    private static readonly string[] MethodsOfStreams =
    {
        "BeginRead", "BeginWrite", "Clear", "Close", "CopyTo", "DiscardBufferedData", "Dispose", "Flush", "GetBuffer",
        "OutputTabs", "Peek", "Read", "Seek", "SetLength", "SetSourceLength", "ToArray", "ToString", "TryGetBuffer", "Write",
        "get_Capacity", "get_DataAvailable", "get_EndOfStream", "get_Handle", "get_Length", "get_Position",
        "get_SafeFileHandle", "set_AutoFlush", "set_Capacity", "set_Position",
    };

    /// <summary>Methods of other classes that read from a stream or a reader begin like this.</summary>
    private static readonly string[] Readers =
    {
        "ComputeHash", "Deserialize", "ExtractToDirectory", "HashData", "HmacData", "InferXmlSchema", "Load", "Parse", "Read",
        "SignData", "TryWriteBytes", "Verify", "WriteBytes",
    };

    /// <summary>The same for those that write.</summary>
    private static readonly string[] Writers =
    {
        "CopyTo", "CreateFromDirectory", "Encode", "HtmlAttributeEncode", "HtmlDecode", "HtmlEncode", "Save", "Serialize",
        "Transform", "Write",
    };

    /// <summary>Classes whose methods call <see cref="object.ToString"/> if they get any object.</summary>
    private static readonly HashSet<string> Printers = new()
    {
        "System.Console", "System.Convert", "System.Diagnostics.Debug", "System.Diagnostics.Trace", "System.IO.TextWriter",
        "System.String", StringBuilder,
    };

    /// <summary>
    /// The method of an operand (0 is the one that was pushed first) that has the same effect
    /// on it as the call. Null means that it does not matter when the call happens.
    /// </summary>
    public static string? UseOf(Instruction call, int operand, Operands operands) => Find(call, operand, operands).Use;

    /// <summary>What a delegate that calls the method does with the object the method belongs to.</summary>
    public static string? UseOf(MethodReference method) =>
        IsUnsafeObject(method.DeclaringType) ? FindForInstance(method).Use : null;

    public static Lifetime LifetimeOf(Instruction call, int operand, Operands operands) => Find(call, operand, operands).Lifetime;

    /// <summary>Whether the call creates such an object that does not depend on another one.</summary>
    public static bool CreatesObject(Instruction instruction)
    {
        if (instruction.OpCode.Code is not (Code.Newobj or Code.Call or Code.Callvirt) ||
            instruction.Operand is not MethodReference method)
        {
            return false;
        }
        if (!method.DeclaringType.IsPartOfNet())
        {
            return method.Name == nameof(ControlledSystemRandom.Create) &&
                method.DeclaringType.FullName == typeof(ControlledSystemRandom).FullName;
        }
        return instruction.OpCode.Code == Code.Newobj
            ? IsUnsafeObject(method.DeclaringType) && !method.Parameters.Any(p => IsUnsafeObject(p.ParameterType))
            : method.DeclaringType.FullName is "System.IO.File" or "System.IO.FileInfo" && IsUnsafeObject(method.ReturnType);
    }

    /// <summary>
    /// Whether the call starts an interpolated string for a <c>StringBuilder</c>, which is its last
    /// operand. The first one is the address of the variable where the string goes.
    /// </summary>
    public static bool StartsInterpolatedString(Instruction call) =>
        call.Operand is MethodReference { Name: ".ctor", DeclaringType.FullName: InterpolatedString };

    /// <summary>
    /// Whether the call only stands for a method of its argument: at the end of a using block,
    /// or where an interpolated string contains the object.
    /// </summary>
    public static bool CallsMethodOfArgument(MethodReference method) =>
        IsReplacementForDispose(method) || method.Name == "AppendFormatted";

    private static bool IsReplacementForDispose(MethodReference method) =>
        method.DeclaringType.FullName == typeof(ControlledDisposable).FullName ||
        method.DeclaringType.FullName == typeof(ControlledAsyncDisposable).FullName;

    /// <summary>Whether the call uses <see cref="Console.Out"/> or <see cref="Console.In"/>, which the test may have replaced.</summary>
    public static bool UsesConsole(MethodReference method) =>
        method.DeclaringType.FullName == "System.Console" &&
        (method.Name.StartsWith("Write", StringComparison.Ordinal) || method.Name is "Read" or "ReadLine");

    /// <summary>Whether objects of the type are not thread-safe, or it is a struct that belongs to one of them.</summary>
    public static bool IsUnsafeObject(TypeReference type)
    {
        for (var ancestor = type.WithoutModifiers(); ancestor != null;)
        {
            if (ancestor is GenericParameter parameter)
            {
                return parameter.Constraints.Any(constraint => IsUnsafeObject(constraint.ConstraintType));
            }
            if (ancestor is TypeSpecification and not GenericInstanceType)
            {
                return false;
            }
            if (ancestor.IsPartOfNet())
            {
                return ancestor.FullName switch
                {
                    StringBuilder or InterpolatedString or ChunkEnumerator or RuneEnumerator or "System.Random" => true,
                    "System.IO.BinaryReader" or "System.IO.BinaryWriter" or "System.CodeDom.Compiler.IndentedTextWriter" => true,
                    _ => ancestor.Name.EndsWith("Stream", StringComparison.Ordinal) ||
                        (ancestor.Namespace == "System.IO" && ancestor.Name is
                            "TextReader" or "TextWriter" or "StreamReader" or "StreamWriter" or "StringReader" or "StringWriter"),
                };
            }
            ancestor = ancestor.TryResolve()?.BaseType;
        }
        return false;
    }

    private static (string? Use, Lifetime Lifetime) Find(Instruction call, int operand, Operands operands)
    {
        var method = (MethodReference)call.Operand;
        if (method.DeclaringType is ArrayType)
        {
            return (null, Lifetime.Unknown);
        }
        if (method.HasThis && call.OpCode.Code != Code.Newobj)
        {
            if (operand > 0)
            {
                return FindForArgument(call, operand, operand - 1, operands);
            }
            // It belongs to object.
            return IsUnsafeObject(method.DeclaringType) || (method.Name == nameof(ToString) && IsUnsafeObject(call, operand, operands))
                ? FindForInstance(method)
                : (null, Lifetime.Unknown);
        }
        // The interface does not tell what the object is.
        return IsReplacementForDispose(method)
            ? (IsUnsafeObject(call, operand, operands) ? method.Name : null, Lifetime.Call)
            : FindForArgument(call, operand, operand, operands);
    }

    private static bool IsUnsafeObject(Instruction call, int operand, Operands operands) =>
        operands.OriginsOf(call, operand).Any(origin => operands.TypeOfResult(origin) is { } type && IsUnsafeObject(type));

    private static (string? Use, Lifetime Lifetime) FindForInstance(MethodReference method)
    {
        var type = method.DeclaringType;
        var isIrrelevant = method.Name is ".ctor" or nameof(Equals) or nameof(GetHashCode) or nameof(GetType);
        switch (type.FullName)
        {
            case StringBuilder:
                return method.Name switch
                {
                    // The parts of an interpolated string have been appended already.
                    "Append" when method.Parameters.Any(p => p.ParameterType.IsByReference) => (null, Lifetime.Result),
                    nameof(Equals) when method.Parameters[0].ParameterType.FullName == StringBuilder => (method.Name, Lifetime.Call),
                    "get_MaxCapacity" => (null, Lifetime.Call),
                    _ when isIrrelevant => (null, Lifetime.Call),
                    _ => (method.Name, IsUnsafeObject(method.ReturnType) ? Lifetime.Result : Lifetime.Call),
                };
            case InterpolatedString:
                return (isIrrelevant ? null : method.Name, Lifetime.Call);
            case ChunkEnumerator or RuneEnumerator:
                return method.Name == "MoveNext" ? (method.Name, Lifetime.Call) : (null, Lifetime.Result);
            case "System.Random":
                return (isIrrelevant ? null : method.Name, Lifetime.Call);
            default:
                var isUse = method.Name.StartsWithOneOf(MethodsOfStreams) ||
                    // This one writes to the stream what it still has.
                    (method.Name == "get_BaseStream" && type.Name == nameof(BinaryWriter));
                return (isUse ? method.Name : null,
                    method.Name == nameof(MemoryStream.TryGetBuffer) ? Lifetime.Unknown
                    : method.Name == nameof(MemoryStream.GetBuffer) || IsUnsafeObject(method.ReturnType) ? Lifetime.Result
                    : Lifetime.Call);
        }
    }

    private static (string? Use, Lifetime Lifetime) FindForArgument(Instruction call, int operand, int index, Operands operands)
    {
        var method = (MethodReference)call.Operand;
        var type = method.DeclaringType;
        var parameter = method.Parameters[index].ParameterType.WithoutModifiers();
        if (method.Name == "AppendFormatted")
        {
            parameter = parameter.In(method); // Another interpolated string that contains the text
        }
        if (parameter.MetadataType == MetadataType.Object && Printers.Contains(type.FullName))
        {
            return IsUnsafeObject(call, operand, operands) ? (nameof(ToString), Lifetime.Call) : (null, Lifetime.Unknown);
        }
        if (parameter is ByReferenceType { ElementType.FullName: InterpolatedString } ||
            (type.FullName == InterpolatedString && call.OpCode.Code == Code.Call && method.Name == ".ctor"))
        {
            return (null, Lifetime.Call); // The interpolated string does not outlive the statement.
        }
        if (!type.IsPartOfNet() || !IsUnsafeObject(parameter))
        {
            return (null, Lifetime.Unknown);
        }
        if (method.Name is ".ctor" or "Synchronized")
        {
            return (null, IsUnsafeObject(type) ? Lifetime.Result : Lifetime.Unknown);
        }
        // It keeps the object for later.
        if (method.Name == "Create" || method.ReturnType.Name.StartsWith("IAsyncEnumerable", StringComparison.Ordinal))
        {
            return (null, Lifetime.Unknown);
        }
        if (parameter.FullName == StringBuilder)
        {
            return (method.Name is "AppendKeyValuePair" or "MoveChunks" ? method.Name : nameof(ToString), Lifetime.Call);
        }
        // The other way round: extension methods that copy a stream to something else.
        var isRead = method.Name.StartsWithOneOf(Readers) || (!method.HasThis && method.Name.StartsWithOneOf("CopyTo"));
        return isRead ? (nameof(Stream.Read), Lifetime.Call)
            : method.Name.StartsWithOneOf(Writers) ? (nameof(Stream.Write), Lifetime.Call)
            : (null, Lifetime.Unknown);
    }
}
