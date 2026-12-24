using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fray.Core.Operations;
using Fray.Interception;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// Knows what the methods of .NET do with the collections and arrays that they get:
/// with the object they are called on, and with their arguments.
/// </summary>
internal static class CollectionCalls
{
    /// <summary>For how long a method uses an object.</summary>
    public enum Lifetime
    {
        /// <summary>It might keep it.</summary>
        Unknown,

        /// <summary>Until it returns.</summary>
        Call,

        /// <summary>As long as somebody uses its result, such as an enumerator or a LINQ query.</summary>
        Result,
    }

    private const string Namespace = "System.Collections";
    private const string Linq = "System.Linq";

    /// <summary>Parts of the names of types in the same namespaces that are no collections.</summary>
    private static readonly string[] Others =
    {
        "Async", "BlockingCollection", "CollectionExtensions", "Comparer", "Comparisons", "DictionaryEntry", "Event", "Exception",
        "KeyValuePair", "Partitioner",
    };

    /// <summary>Methods that change a collection begin like this.</summary>
    private static readonly string[] Changes =
    {
        "Add", "And", "BaseAdd", "BaseClear", "BaseRemove", "BaseSet", "CancelNew", "ChangeItemKey", "Clear", "Dequeue",
        "Drain", "EndNew", "Enqueue", "EnsureCapacity", "ExceptWith", "GetOrAdd", "Insert", "IntersectWith", "LeftShift",
        "Move", "Not", "Or", "Pop", "Push", "Remove", "RightShift", "Set", "Sort", "SymmetricExceptWith", "Trim", "TryAdd",
        "TryDequeue", "TryPop", "TryRemove", "TryTake", "TryUpdate", "UnionWith", "Xor", "set_",
    };

    /// <summary>They create new collections, unlike others that return an enumerator, for example.</summary>
    private static readonly string[] Copies =
    {
        "Clone", "ConvertAll", "FindAll", "GetBytes", "GetRange", "ReadAll", "Slice", "Split", "To",
    };

    /// <summary>Where all methods are done with their arguments as soon as they return, unless the result shows otherwise.</summary>
    private static readonly HashSet<string> Readers = new()
    {
        "System.Array", "System.Buffer", "System.Console", "System.Convert", "System.String", "System.IO.File", "System.IO.Path",
        "System.Linq.Enumerable", "System.Text.StringBuilder", typeof(RuntimeHelpers).FullName!,
    };

    /// <summary>
    /// What the call does with an operand, where 0 is the one that was pushed first. Null
    /// means that it does not matter when: it may only return the comparer, for example.
    /// </summary>
    public static CollectionUse? UseOf(Instruction call, int operand) => Find(call, operand).Use;

    /// <summary>What a delegate that calls the method does with the object the method belongs to.</summary>
    public static CollectionUse? UseOf(MethodReference method) => FindForInstance(method).Use;

    public static Lifetime LifetimeOf(Instruction call, int operand) => Find(call, operand).Lifetime;

    /// <summary>Whether the call creates an array or a collection that does not depend on others.</summary>
    public static bool CreatesCollection(Instruction instruction)
    {
        if (instruction.OpCode.Code is not (Code.Newobj or Code.Call or Code.Callvirt) ||
            instruction.Operand is not MethodReference method)
        {
            return false;
        }
        if (method.DeclaringType is ArrayType)
        {
            return instruction.OpCode.Code == Code.Newobj;
        }
        return IsPartOfNet(method.DeclaringType) && (instruction.OpCode.Code == Code.Newobj
            ? IsCollection(method.DeclaringType) && !IsWrapper(method)
            : StartsWithOneOf(method.Name, Copies) && (method.ReturnType is ArrayType || IsCollection(method.ReturnType)));
    }

    /// <summary>Whether the type is a collection, or belongs to one like its enumerator.</summary>
    public static bool IsCollection(TypeReference type)
    {
        type = type.WithoutModifiers();
        return type is not GenericParameter && type is GenericInstanceType or not TypeSpecification &&
            NamespaceOf(type) is var space &&
            (space.StartsWith(Namespace, StringComparison.Ordinal) || (space == Linq && type.Name.StartsWith('I'))) &&
            !Others.Any(type.GetElementType().Name.Contains);
    }

    /// <summary>
    /// Whether the method leaves the work to protected methods that a derived class can
    /// override. Whoever calls those of the base class directly does the work.
    /// </summary>
    public static bool CallsVirtualMethods(MethodReference method) =>
        NamespaceOf(method.DeclaringType) is Namespace + ".ObjectModel" &&
        method.Name is not ("ClearItems" or "InsertItem" or "MoveItem" or "RemoveItem" or "SetItem");

    /// <summary>Whether it is the indexer of a dictionary, whose first argument is the key.</summary>
    public static bool AssignsValueOfKey(MethodReference method) =>
        method.Name == "set_Item" && method.Parameters.Count == 2 &&
        // The position in a list
        method.Parameters[0].ParameterType.MetadataType != MetadataType.Int32 &&
        // Its keys can be spans, which cannot be passed on.
        !method.DeclaringType.Name.StartsWith("AlternateLookup", StringComparison.Ordinal);

    public static bool IsConcurrent(MethodReference method) => NamespaceOf(method.DeclaringType) == "System.Collections.Concurrent";

    private static (CollectionUse? Use, Lifetime Lifetime) Find(Instruction call, int operand)
    {
        var method = (MethodReference)call.Operand;
        if (method.DeclaringType is ArrayType)
        {
            // Gets or sets an element.
            return (null, operand == 0 ? Lifetime.Call : Lifetime.Unknown);
        }
        if (method.HasThis && call.OpCode.Code != Code.Newobj)
        {
            if (operand == 0)
            {
                return FindForInstance(method);
            }
            operand--;
        }
        return FindForArgument(method, method.Parameters[operand].ParameterType.WithoutModifiers());
    }

    private static (CollectionUse? Use, Lifetime Lifetime) FindForInstance(MethodReference method)
    {
        var type = method.DeclaringType.GetElementType();
        if (type.FullName == typeof(IDisposable).FullName)
        {
            return (null, Lifetime.Call); // The end of foreach if the enumerator is a struct
        }
        if (type.FullName == typeof(Array).FullName)
        {
            return method.Name switch
            {
                "Clone" or "CopyTo" or "GetValue" => (CollectionUse.Read, Lifetime.Call),
                "Initialize" or "SetValue" => (CollectionUse.Write, Lifetime.Call),
                "GetEnumerator" => (null, Lifetime.Result),
                "get_SyncRoot" => (null, Lifetime.Unknown),
                _ => (null, Lifetime.Call), // Such as its length, which never changes
            };
        }
        // An event passes the object on.
        if (!IsPartOfNet(type) || !IsCollection(type) || StartsWithOneOf(method.Name, "add_", "remove_"))
        {
            return (null, Lifetime.Unknown);
        }
        if (NamespaceOf(type) is Namespace + ".Immutable" or Namespace + ".Frozen" or Linq && type.Name != "Builder")
        {
            return (null, Lifetime.Result); // It never changes.
        }
        if (type.Name.Contains("Enumerator"))
        {
            return (method.Name == nameof(IEnumerator<int>.MoveNext) ? CollectionUse.Read : null, Lifetime.Call);
        }
        return (UseByName(method), LeadsBack(method) ? Lifetime.Result : Lifetime.Call);
    }

    private static CollectionUse? UseByName(MethodReference method)
    {
        switch (method.Name)
        {
            case "get_Capacity" or "get_Count" or "get_First" or "get_IsEmpty" or "get_Keys" or "get_Length" or "get_Values":
                return CollectionUse.Peek;
            case "set_Item" or "SetItem" or "set_Value":
                return CollectionUse.SetItem;
            case "SetEquals" or "PopCount":
                return CollectionUse.Read;
            case "Reverse":
                // Of a sorted set, it only returns an enumerator.
                return method.ReturnType.MetadataType == MetadataType.Void ? CollectionUse.Write : CollectionUse.Read;
            case ".ctor" or "AsReadOnly" or "BlockReentrancy" or "CheckReentrancy" or "Dispose" or "Equals" or "GetAlternateLookup" or
                "GetHashCode" or "GetObjectData" or "GetType" or "ToString" or "TryGetAlternateLookup" or "get_Comparer" or
                "get_Dictionary" or "get_InnerHashtable" or "get_InnerList" or "get_IsFixedSize" or "get_IsReadOnly" or
                "get_IsSynchronized" or "get_Items" or "get_KeyComparer" or "get_List" or "get_Set" or "get_SyncRoot" or
                "get_UnorderedItems" or "get_Value" or "get_ValueComparer" or "get_ValueRef":
                return null;
            default:
                return StartsWithOneOf(method.Name, Changes) ? CollectionUse.Write
                    : StartsWithOneOf(method.Name, "On") ? null
                    : CollectionUse.Read;
        }
    }

    private static (CollectionUse? Use, Lifetime Lifetime) FindForArgument(MethodReference method, TypeReference parameter)
    {
        var type = method.DeclaringType.GetElementType();
        var isArray = parameter is ArrayType || parameter.FullName == typeof(Array).FullName;
        if (type.FullName == "System.Text.Json.JsonSerializer" && method.Name.StartsWith("Serialize", StringComparison.Ordinal) &&
            !method.Name.EndsWith("Async", StringComparison.Ordinal) && method is GenericInstanceMethod generic &&
            parameter is GenericParameter { Type: GenericParameterType.Method, Position: 0 } &&
            generic.GenericArguments[0] is { IsValueType: false } value && (value is ArrayType || IsCollection(value)))
        {
            return (CollectionUse.Read, Lifetime.Call);
        }
        if (type.FullName == typeof(ControlledDisposable).FullName)
        {
            return (null, Lifetime.Call); // The end of foreach over an interface
        }
        if (!isArray && (!IsCollection(parameter) || parameter.IsValueType))
        {
            return (null, Lifetime.Unknown);
        }
        if (type.FullName == typeof(ControlledConcurrentDictionary).FullName ||
            (type.FullName == typeof(ControlledParallel).FullName && method.Name == nameof(ControlledParallel.ForEach)))
        {
            return (null, Lifetime.Call); // They have hooks of their own.
        }
        if (type.FullName == typeof(CollectionsMarshal).FullName || type.Name == "CollectionExtensions")
        {
            return method.Name switch
            {
                "AsReadOnly" => (null, Lifetime.Result),
                "AddRange" or "GetValueRefOrAddDefault" or "InsertRange" or "Remove" or "SetCount" or "TryAdd" =>
                    (CollectionUse.Write, Lifetime.Call),
                // Whoever uses the span cannot change the number of elements.
                _ => (CollectionUse.Read, Lifetime.Call),
            };
        }
        var isReader = Readers.Contains(type.FullName) || type.Namespace == "Fray.Interception" ||
            (IsPartOfNet(type) && NamespaceOf(type).StartsWith(Namespace, StringComparison.Ordinal));
        if (!isReader || method.Name.EndsWith("Async", StringComparison.Ordinal))
        {
            // Such as the buffer for a file: anything can happen to it.
            return (isArray && !IsPartOfArray(method) ? CollectionUse.Write : null, Lifetime.Unknown);
        }
        if (IsWrapper(method) || LeadsBack(method))
        {
            return (null, Lifetime.Result);
        }
        return (method.Name switch
        {
            // The number of elements is known already, unless it is a query.
            "Any" or "Count" or "TryGetNonEnumeratedCount" when method.Parameters.Count == 1 || method.Name[0] == 'T' => CollectionUse.Peek,
            "BlockCopy" or "Clear" or "ConstrainedCopy" or "Copy" or "CopyTo" or "Fill" or "Reverse" or "Sort" when isArray => CollectionUse.Write,
            _ => CollectionUse.Read,
        }, Lifetime.Call);
    }

    /// <summary>Whether the result refers to a collection the method has got.</summary>
    private static bool LeadsBack(MethodReference method)
    {
        var result = method.ReturnType.WithoutModifiers();
        return method.Name == "get_SyncRoot" ||
            (!StartsWithOneOf(method.Name, Copies) &&
             (IsCollection(result) || IsPartOfArray(method)));
    }

    /// <summary>Whether the method creates an object that uses a collection it gets instead of copying it.</summary>
    private static bool IsWrapper(MethodReference method) =>
        method.DeclaringType.GetElementType().Name is var type &&
        (method.Name == ".ctor"
            ? method.Parameters.Any(p => IsCollection(p.ParameterType)) &&
              (type.StartsWith("ReadOnly", StringComparison.Ordinal) || type is "BindingList`1" or "BlockingCollection`1" or "Collection`1")
            // Such as ArrayList.Synchronized
            : type is "ArrayList" or nameof(ControlledPartitioner) && !method.HasThis);

    /// <summary>Whether the method only returns a view of an array: what that is used for counts instead.</summary>
    private static bool IsPartOfArray(MethodReference method) =>
        (method.Name == ".ctor" ? method.DeclaringType : method.ReturnType).WithoutModifiers().GetElementType().Name is
            "ArraySegment`1" or "Memory`1" or "ReadOnlyMemory`1" or "ReadOnlySpan`1" or "Span`1";

    private static bool IsPartOfNet(TypeReference type) =>
        type.GetElementType().Scope.Name is var scope &&
        (scope.StartsWith("System.", StringComparison.Ordinal) || scope is "mscorlib" or "netstandard");

    private static string NamespaceOf(TypeReference type)
    {
        type = type.GetElementType();
        while (type.DeclaringType != null)
        {
            type = type.DeclaringType;
        }
        return type.Namespace;
    }

    private static bool StartsWithOneOf(string name, params string[] beginnings) =>
        beginnings.Any(beginning => name.StartsWith(beginning, StringComparison.Ordinal));
}
