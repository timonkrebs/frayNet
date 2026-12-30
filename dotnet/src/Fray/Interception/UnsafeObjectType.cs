using System.CodeDom.Compiler;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// What Fray knows about the class of a <see cref="StringBuilder"/>, a <see cref="Random"/>, a
/// stream, or a reader or writer: what its methods do with it, and which of them .NET does
/// not support at the same time.
/// </summary>
internal sealed class UnsafeObjectType
{
    private enum Kind
    {
        /// <summary>Its methods do nothing, or it was rewritten and has hooks of its own.</summary>
        Irrelevant,

        /// <summary>Several threads may use it at the same time, or nothing is known about that.</summary>
        ThreadSafe,

        /// <summary>Every method changes it.</summary>
        Exclusive,

        Text,

        /// <summary>A stream whose data is in memory.</summary>
        Memory,

        /// <summary>A stream with a buffer. Its async methods wait for each other.</summary>
        Buffered,

        /// <summary>A stream whose data goes elsewhere. One thread may read while another one writes.</summary>
        Connection,

        /// <summary>It only leads to another object, like a <see cref="BinaryReader"/>.</summary>
        View,

        /// <summary>It lets one thread after the other use another object, like the result of <see cref="TextWriter.Synchronized"/>.</summary>
        Synchronized,
    }

    private const BindingFlags OwnMembers =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<string, Kind> Kinds = new()
    {
        ["System.Text.StringBuilder"] = Kind.Text,
        ["System.Text.StringBuilder+AppendInterpolatedStringHandler"] = Kind.View,
        ["System.Text.StringBuilder+ChunkEnumerator"] = Kind.View,
        ["System.Text.StringBuilderRuneEnumerator"] = Kind.View,
        ["System.Random"] = Kind.Exclusive,
        ["System.Random+ThreadSafeRandom"] = Kind.Irrelevant, // Random.Shared
        [typeof(SharedRandom).FullName!] = Kind.Irrelevant,
        ["System.IO.MemoryStream"] = Kind.Memory,
        ["System.IO.UnmanagedMemoryStream"] = Kind.Memory,
        ["System.IO.ReadOnlyMemoryStream"] = Kind.Memory,
        ["System.IO.WritableMemoryStream"] = Kind.Memory,
        ["System.IO.StringStream"] = Kind.Memory,
        ["System.Buffers.ReadOnlySequenceStream"] = Kind.Memory,
        ["System.IO.FileStream"] = Kind.Buffered,
        ["System.IO.BufferedStream"] = Kind.Buffered,
        ["System.Security.Cryptography.CryptoStream"] = Kind.Buffered,
        ["System.IO.Compression.BrotliStream"] = Kind.Exclusive,
        ["System.IO.Compression.DeflateStream"] = Kind.Exclusive,
        ["System.IO.Compression.GZipStream"] = Kind.Exclusive,
        ["System.IO.Compression.ZLibStream"] = Kind.Exclusive,
        ["System.IO.Compression.ZstandardStream"] = Kind.Exclusive,
        ["System.IO.Pipes.PipeStream"] = Kind.Connection,
        ["System.Net.Quic.QuicStream"] = Kind.Connection,
        ["System.Net.Security.AuthenticatedStream"] = Kind.Connection,
        ["System.Net.Sockets.NetworkStream"] = Kind.Connection,
        ["System.Net.WebSockets.WebSocketStream"] = Kind.Connection,
        ["System.IO.StreamReader"] = Kind.Exclusive,
        ["System.IO.StringReader"] = Kind.Exclusive,
        ["System.IO.StreamWriter"] = Kind.Exclusive,
        ["System.CodeDom.Compiler.IndentedTextWriter"] = Kind.Exclusive,
        ["System.IO.StringWriter"] = Kind.View,
        ["System.IO.BinaryReader"] = Kind.View,
        ["System.IO.BinaryWriter"] = Kind.View,
        ["System.IO.SyncTextReader"] = Kind.Synchronized, // Console.In
    };

    private static readonly ConditionalWeakTable<Type, UnsafeObjectType> Types = new();

    private readonly Kind _kind;

    /// <summary>Where it refers to another object that it uses, such as the stream behind a <see cref="StreamWriter"/>.</summary>
    private readonly FieldInfo? _inner;

    /// <summary>Which methods a class of the test, or of a library, has replaced. See <see cref="GroupOf"/>.</summary>
    private readonly HashSet<string> _overridden = new();

    private UnsafeObjectType(Type type)
    {
        var isRewritten = !IsPartOfNet(type);
        for (var ancestor = type; ancestor != null; ancestor = ancestor.BaseType)
        {
            if (!IsPartOfNet(ancestor))
            {
                isRewritten &= CallbackHooks.IsRewritten(ancestor.Assembly);
                _overridden.UnionWith(ancestor.GetMethods(OwnMembers)
                    .Where(method => method.IsVirtual && method.GetBaseDefinition().DeclaringType != ancestor)
                    .Select(method => GroupOf(method.Name)));
                continue;
            }
            if (!TryGetKind(ancestor, out _kind))
            {
                continue;
            }
            if (_kind is Kind.View or Kind.Synchronized ||
                ancestor == typeof(StreamReader) || ancestor == typeof(StreamWriter) || ancestor == typeof(IndentedTextWriter))
            {
                _inner = ancestor.GetFields(OwnMembers).First(field =>
                    field.FieldType == typeof(StringBuilder) || field.FieldType == typeof(Stream) ||
                    field.FieldType == typeof(TextReader) || field.FieldType == typeof(TextWriter));
            }
            return;
        }
        // It is derived from an abstract class. The hooks in the code of the test find out what that does.
        _kind = isRewritten ? Kind.Irrelevant : Kind.ThreadSafe;
    }

    private static bool TryGetKind(Type type, out Kind kind)
    {
        if (type.IsNested && type.Name.StartsWith("Null", StringComparison.Ordinal))
        {
            kind = Kind.Irrelevant; // Such as Stream.Null
            return true;
        }
        if (type.IsNested && type.Name.StartsWith("Sync", StringComparison.Ordinal))
        {
            kind = Kind.Synchronized;
            return true;
        }
        return Kinds.TryGetValue(type.FullName ?? "", out kind);
    }

    /// <summary>For reports.</summary>
    public static string ConsequencesOf(object obj) => obj switch
    {
        Random => "both can get the same numbers, and a Random with a seed may only return 0 from then on",
        StringBuilder => "text can get lost or mixed up, and this call or a later one can fail or never return",
        _ => "data can get lost or mixed up, and this call or a later one can fail",
    };

    /// <summary>
    /// Whether the method, or one that does the work for it, belongs to a class of the test that
    /// is derived from the one of .NET. That code might use a lock, for example.
    /// </summary>
    private bool HasOwnCodeFor(string method) => _overridden.Count > 0 && _overridden.Contains(GroupOf(method));

    private static UnsafeObjectType Of(object obj) => Types.GetValue(obj.GetType(), static type => new UnsafeObjectType(type));

    /// <summary>
    /// Finds the objects that a call uses, and what it does with them. A <see cref="BinaryWriter"/>,
    /// for example, only writes to the stream behind it. Also finds the locks that .NET takes for that.
    /// </summary>
    /// <param name="obj">The object that the method is called on.</param>
    /// <param name="method">The name of the method.</param>
    /// <param name="isVirtual">Whether it can be the one of a derived class.</param>
    public static (List<object> Locks, List<(object Object, ObjectUse Use)> Uses) FindUses(object obj, string method, bool isVirtual)
    {
        var locks = new List<object>();
        var uses = new List<(object, ObjectUse)>(capacity: 1);
        // The test may have classes of its own with other properties.
        using var engineScope = FrayRuntime.EnterEngine();
        FindUses(obj, method, runsOwnCode: isVirtual && Of(obj).HasOwnCodeFor(method), locks, uses);
        return (locks, uses);
    }

    private static void FindUses(object obj, string method, bool runsOwnCode, List<object> locks,
        List<(object, ObjectUse)> uses)
    {
        var type = Of(obj);
        if (UseOf(type._kind, obj, method) is { } use)
        {
            // The hooks in a class of the test find out what that does.
            uses.Add((obj, runsOwnCode ? new ObjectUse(use.IsWrite) : use));
        }
        if (type._inner?.GetValue(obj) is { } inner && !IsConsole(obj) && MethodForInner(obj, method) is { } innerMethod)
        {
            if (type._kind == Kind.Synchronized)
            {
                locks.Add(obj is Stream ? inner : obj);
            }
            FindUses(inner, innerMethod, runsOwnCode || Of(inner).HasOwnCodeFor(innerMethod), locks, uses);
        }
    }

    /// <summary>The object and what it leads to, such as the stream behind a <see cref="StreamWriter"/>.</summary>
    public static IEnumerable<object> ChainOf(object obj)
    {
        for (object? next = obj; next != null; next = Of(next)._inner?.GetValue(next))
        {
            yield return next;
        }
    }

    /// <summary>
    /// A call of a struct that belongs to a <see cref="StringBuilder"/> is one of that: the struct
    /// is an interpolated string that the test appends, or an enumerator.
    /// </summary>
    public static (object? Object, string Method) OwnerOf(ValueType part, string method) => (Of(part)._inner?.GetValue(part),
        method == nameof(IEnumerator<int>.MoveNext) ? nameof(StringBuilder.GetChunks) : nameof(StringBuilder.Append));

    /// <summary>
    /// Whether it is the real console, or one that shows the output of a test. The order in which threads
    /// write there does not matter to the test.
    /// </summary>
    private static bool IsConsole(object obj) =>
        obj is TextWriter && Of(obj)._kind == Kind.Synchronized && (obj == Console.Out || obj == Console.Error) &&
        Of(ChainOf(obj).Last())._kind == Kind.ThreadSafe;

    /// <summary>What the call means for the other object, or null if it does not concern that.</summary>
    private static string? MethodForInner(object obj, string method)
    {
        var group = GroupOf(method);
        switch (obj)
        {
            case StringWriter:
                return group switch
                {
                    "Write" => nameof(StringBuilder.Append),
                    "Flush" => null,
                    _ => method,
                };
            case BinaryReader reader:
                return group switch
                {
                    "Peek" => nameof(Stream.Read), // It goes back afterwards.
                    "Dispose" when LeavesOpen(reader) => null,
                    _ => method,
                };
            case BinaryWriter writer:
                return method == "get_BaseStream" || (group == "Dispose" && LeavesOpen(writer)) ? nameof(Stream.Flush) : method;
            case StreamReader reader:
                if (group is "Peek" or "Read" or "get_EndOfStream" &&
                    // Otherwise, it still has something from the last time, which can be enough.
                    (IndexOfNextChar(reader) == CountOfBufferedChars(reader) || method.StartsWith("ReadToEnd", StringComparison.Ordinal)))
                {
                    return IsAsync(method) ? nameof(Stream.ReadAsync) : nameof(Stream.Read);
                }
                return group == "Dispose" && ClosesStream(reader) ? method : null;
            case StreamWriter writer:
                if (group == "Write" ? writer.AutoFlush : CountOfBufferedChars(writer) > 0)
                {
                    return IsAsync(method) ? nameof(Stream.WriteAsync) : nameof(Stream.Write);
                }
                return group switch
                {
                    "Flush" => method,
                    "Dispose" => ClosesStream(writer) ? method : nameof(Stream.Flush),
                    _ => null,
                };
            default:
                return method == nameof(ToString) ? null : method;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_leaveOpen")]
    private static extern ref bool LeavesOpen(BinaryReader reader);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_leaveOpen")]
    private static extern ref bool LeavesOpen(BinaryWriter writer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_closable")]
    private static extern ref bool ClosesStream(StreamReader reader);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_charPos")]
    private static extern ref int IndexOfNextChar(StreamReader reader);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_charLen")]
    private static extern ref int CountOfBufferedChars(StreamReader reader);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_closable")]
    private static extern ref bool ClosesStream(StreamWriter writer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_charPos")]
    private static extern ref int CountOfBufferedChars(StreamWriter writer);

    private static ObjectUse? UseOf(Kind kind, object obj, string method)
    {
        const ObjectParts content = ObjectParts.Content;
        const ObjectParts position = ObjectParts.Position;
        const ObjectParts memory = ObjectParts.Memory;
        var group = GroupOf(method);
        if (method == nameof(ToString) && kind != Kind.Text)
        {
            return null; // It only returns the name of the class.
        }
        switch (kind)
        {
            case Kind.Text:
                return method switch
                {
                    // Replaces a single character.
                    "set_Chars" => new ObjectUse(IsWrite: true, Needs: content | memory),
                    "EnsureCapacity" or "set_Capacity" => new ObjectUse(IsWrite: true, Needs: content, Changes: memory),
                    _ when group is "Append" or "Clear" or "Insert" or "MoveChunks" or "Remove" or "Replace" or "set_Length" =>
                        new ObjectUse(IsWrite: true, Changes: content),
                    _ when group == "Dispose" => new ObjectUse(IsWrite: true), // Of a StringWriter
                    _ => new ObjectUse(IsWrite: false, Needs: content),
                };

            case Kind.Exclusive when obj is IndentedTextWriter && group is "Flush" or "Dispose":
                return null; // That only concerns the other writer.
            case Kind.Exclusive:
                return obj is StringReader && group == "Peek"
                    ? new ObjectUse(IsWrite: false)
                    : new ObjectUse(IsWrite: true, Changes: ObjectParts.All);

            case Kind.Memory:
                return group switch
                {
                    "Flush" => null,
                    "Read" => new ObjectUse(IsWrite: true, Needs: content, Changes: position),
                    "Write" => new ObjectUse(IsWrite: true, Changes: ObjectParts.All),
                    "Seek" => new ObjectUse(IsWrite: true, Changes: position),
                    "set_Position" or "set_PositionPointer" => new ObjectUse(IsWrite: true, Needs: position),
                    "SetLength" => new ObjectUse(IsWrite: true, Needs: position, Changes: memory),
                    "set_Capacity" => new ObjectUse(IsWrite: true, Changes: memory),
                    "Dispose" => new ObjectUse(IsWrite: true, Needs: memory),
                    "ToArray" or "TryGetBuffer" or "WriteTo" => new ObjectUse(IsWrite: false, Needs: content),
                    _ => new ObjectUse(IsWrite: false), // Such as its length
                };

            case Kind.Buffered:
                return group switch
                {
                    "Flush" when obj is CryptoStream => null, // Only the last block could still be missing.
                    "Read" => new ObjectUse(IsWrite: true, Needs: content, Changes: position, TakesTurns: IsAsync(method)),
                    "Flush" or "Write" => new ObjectUse(IsWrite: true, Changes: content | position, TakesTurns: IsAsync(method)),
                    "get_Position" => new ObjectUse(IsWrite: false, Needs: position),
                    "get_Length" when !((Stream)obj).CanWrite => new ObjectUse(IsWrite: false),
                    // What is in the buffer counts as well. A BufferedStream even writes that to the other stream.
                    "get_Length" when obj is not BufferedStream => new ObjectUse(IsWrite: false, Needs: content),
                    _ => new ObjectUse(IsWrite: true, Changes: content | position),
                };

            case Kind.Connection:
                return group switch
                {
                    "Flush" => null,
                    "Read" => new ObjectUse(IsWrite: true, Changes: position),
                    "Write" => new ObjectUse(IsWrite: true, Changes: content),
                    _ => new ObjectUse(IsWrite: group == "Dispose"),
                };

            case Kind.ThreadSafe:
                return new ObjectUse(IsWrite: !(group == "Peek" || method.StartsWith("get_", StringComparison.Ordinal)));

            default:
                return null;
        }
    }

    /// <summary>
    /// The same for methods that do the same in several ways. One of them often does the
    /// work for the others, so a class of the test that replaces that one changes them all.
    /// </summary>
    private static string GroupOf(string method)
    {
        if (method is "WriteTo" or "ToString")
        {
            return method;
        }
        if (IsWrite(method))
        {
            return "Write";
        }
        if (method.StartsWith("Read", StringComparison.Ordinal) || method.StartsWith("CopyTo", StringComparison.Ordinal) ||
            method == "BeginRead")
        {
            return "Read";
        }
        foreach (var group in new[] { "Append", "Dispose", "Flush", "Peek", "Next" })
        {
            if (method.StartsWith(group, StringComparison.Ordinal) && method != "FlushFinalBlock" && method != "FlushFinalBlockAsync")
            {
                return group;
            }
        }
        return method switch
        {
            "Close" => "Dispose",
            "GetItems" or "GetHexString" or "GetString" or "Sample" or "Shuffle" => "Next",
            _ => method,
        };
    }

    private static bool IsWrite(string method) =>
        method == "BeginWrite" || (method.StartsWith("Write", StringComparison.Ordinal) && method != "WriteTo");

    private static bool IsAsync(string method) =>
        method.EndsWith("Async", StringComparison.Ordinal) || method.StartsWith("Begin", StringComparison.Ordinal);

    /// <summary>Also whether Fray has put it in the place of a class of .NET.</summary>
    private static bool IsPartOfNet(Type type) =>
        type.Assembly == typeof(UnsafeObjectType).Assembly ||
        type.Assembly.GetName().Name?.StartsWith("System.", StringComparison.Ordinal) == true;
}
