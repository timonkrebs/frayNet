using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// What Fray knows about the class of an object that a test uses as a collection. It
/// may only lead to another one, like <c>Dictionary.Keys</c>, an enumerator or a
/// LINQ query: whoever uses that uses the collection behind it.
/// </summary>
internal sealed class CollectionType
{
    private enum Role
    {
        /// <summary>It never changes, or it was rewritten and has hooks of its own.</summary>
        Irrelevant,

        /// <summary>Several threads may use it at the same time, or nothing is known about that.</summary>
        ThreadSafe,

        /// <summary>It contains the elements and is not thread-safe.</summary>
        Collection,

        View,
    }

    private const BindingFlags OwnMembers =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary>Others that use the same namespaces may well be thread-safe.</summary>
    private static readonly HashSet<string> Assemblies = new()
    {
        "System.Private.CoreLib", "System.Collections", "System.Collections.Concurrent", "System.Collections.Immutable",
        "System.Collections.NonGeneric", "System.Collections.Specialized", "System.ComponentModel.TypeConverter",
        "System.Linq", "System.Linq.Queryable", "System.ObjectModel",
    };

    private static readonly HashSet<string> Collections = new()
    {
        "System.Collections.Generic.Dictionary`2", "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.LinkedList`1", "System.Collections.Generic.List`1",
        "System.Collections.Generic.OrderedDictionary`2", "System.Collections.Generic.PriorityQueue`2",
        "System.Collections.Generic.Queue`1", "System.Collections.Generic.SortedList`2",
        "System.Collections.Generic.SortedSet`1", "System.Collections.Generic.Stack`1",
        "System.Collections.ArrayList", "System.Collections.BitArray", "System.Collections.Hashtable",
        "System.Collections.ListDictionaryInternal", "System.Collections.Queue", "System.Collections.SortedList",
        "System.Collections.Stack",
        "System.Collections.Specialized.HybridDictionary", "System.Collections.Specialized.ListDictionary",
        "System.Collections.Specialized.NameObjectCollectionBase", "System.Collections.Specialized.OrderedDictionary",
        "System.Collections.Immutable.ImmutableArray`1+Builder", "System.Collections.Immutable.ImmutableDictionary`2+Builder",
        "System.Collections.Immutable.ImmutableHashSet`1+Builder", "System.Collections.Immutable.ImmutableList`1+Builder",
        "System.Collections.Immutable.ImmutableSortedDictionary`2+Builder",
        "System.Collections.Immutable.ImmutableSortedSet`1+Builder",
    };

    /// <summary>Those whose elements are independent of each other as long as their number stays the same.</summary>
    private static readonly HashSet<string> Lists = new()
    {
        "System.Collections.ArrayList", "System.Collections.Generic.LinkedList`1", "System.Collections.Generic.List`1",
        "System.Collections.Immutable.ImmutableArray`1+Builder",
    };

    /// <summary>
    /// Those where the values of existing keys are just as independent. The others can lose
    /// them: a <c>Hashtable</c>, for example, may take the opportunity to grow.
    /// </summary>
    private static readonly HashSet<string> Dictionaries = new()
    {
        "System.Collections.Generic.Dictionary`2", "System.Collections.Generic.OrderedDictionary`2",
        "System.Collections.Generic.SortedList`2", "System.Collections.Generic.SortedSet`1", // The latter is in a SortedDictionary.
        "System.Collections.ListDictionaryInternal", "System.Collections.SortedList",
        "System.Collections.Specialized.ListDictionary",
    };

    private static readonly ConditionalWeakTable<Type, CollectionType> Types = new();

    private readonly Role _role;

    /// <summary>Whether it takes a lock to use another collection, like the result of <see cref="Hashtable.Synchronized"/>.</summary>
    private readonly bool _isSynchronized;

    // Only for classes of the test that are derived from one of .NET:

    private readonly bool _implementsInterface;
    private readonly bool _overridesReads;
    private readonly bool _overridesChanges;

    // Only for views:

    private readonly FieldInfo[] _sources = Array.Empty<FieldInfo>();

    /// <summary>Where an enumeration of the sources goes on.</summary>
    private readonly FieldInfo[] _enumerators = Array.Empty<FieldInfo>();

    /// <summary>What replaces the source once the enumeration has started, as in <c>OrderBy</c>.</summary>
    private readonly FieldInfo[] _copies = Array.Empty<FieldInfo>();

    private CollectionType(Type type)
    {
        foreach (var ancestor in AncestorsOf(type))
        {
            var space = ancestor.Namespace;
            if (!IsPartOfNet(ancestor) || !(IsOfCollections(ancestor) || space == "System.Linq"))
            {
                continue; // Classes of a test can be derived from those of .NET.
            }
            var name = NameOf(ancestor);
            var isEnumerator = typeof(IEnumerator).IsAssignableFrom(ancestor);
            if (Collections.Contains(name))
            {
                _role = Role.Collection;
                IsList = Lists.Contains(name);
                IsDictionary = Dictionaries.Contains(name);
            }
            else if (ancestor.IsNested && ancestor.Name.StartsWith("Sync", StringComparison.Ordinal))
            {
                _role = Role.ThreadSafe;
                _isSynchronized = true;
            }
            else if (space == "System.Collections.Concurrent" && !isEnumerator && !ancestor.IsValueType)
            {
                _role = Role.ThreadSafe;
            }
            // Its own dictionary only helps to find an element of the list that it is derived from.
            else if (name != "System.Collections.ObjectModel.KeyedCollection`2")
            {
                if (space == "System.Linq")
                {
                    var fields = AncestorsOf(ancestor).SelectMany(FieldsOf).ToArray();
                    _enumerators = fields.Where(f => IsEnumerator(f.FieldType)).ToArray();
                    _copies = fields.Where(IsCopy).ToArray();
                    _sources = fields.Except(_enumerators).Except(_copies).ToArray();
                }
                else
                {
                    // The first one is the collection. Others may help to find the next element.
                    _sources = FieldsOf(ancestor).Where(f => !f.FieldType.IsArray).Take(1).ToArray();
                }
                _role = _sources.Length + _enumerators.Length > 0 ? Role.View : Role.Irrelevant;
                IsQuery = space == "System.Linq";
            }
            if (_role != Role.Irrelevant)
            {
                if (type != ancestor)
                {
                    _implementsInterface = ImplementsInterface(type);
                    _overridesChanges = OverridesMethod(type, ancestor);
                    // Classes like Collection<T> only let others override what changes them.
                    _overridesReads = _overridesChanges && space != "System.Collections.ObjectModel";
                }
                return;
            }
        }
        _role = type == typeof(string) || CallbackHooks.IsRewritten(type.Assembly) ||
                (IsPartOfNet(type) && type.Namespace is "System.Collections.Immutable" or "System.Collections.Frozen" or "System.Linq")
            ? Role.Irrelevant
            : Role.ThreadSafe;
    }

    public bool IsThreadSafe => _role == Role.ThreadSafe;

    /// <summary>Whether threads can assign different elements at the same time, as in an array.</summary>
    public bool IsList { get; }

    /// <summary>Whether threads can assign the values of different keys at the same time if it contains those already.</summary>
    public bool IsDictionary { get; }

    /// <summary>Whether it has to read all elements even to count them.</summary>
    public bool IsQuery { get; }

    /// <summary>
    /// Whether methods that use it like this may run code of the test, because it derives the
    /// class from the one of .NET. That code might use a lock, for example.
    /// </summary>
    public bool HasOwnCodeFor(CollectionUse use) => _implementsInterface ||
        (use is CollectionUse.SetItem or CollectionUse.Write ? _overridesChanges : _overridesReads);

    /// <summary>The locks that .NET takes to use the collection. The test can use them as well.</summary>
    public IEnumerable<object> LocksFor(object collection, CollectionUse use)
    {
        // Those who read a Hashtable do not need the lock.
        if (!_isSynchronized || (collection is Hashtable && use is not (CollectionUse.SetItem or CollectionUse.Write)))
        {
            return Array.Empty<object>();
        }
        using var engineScope = FrayRuntime.EnterEngine();
        return new[] { ((ICollection)collection).SyncRoot };
    }

    public static CollectionType Of(object obj) => Types.GetValue(obj.GetType(), static type => new CollectionType(type));

    /// <summary>
    /// Returns the collections that somebody uses with the object: usually itself, but a
    /// LINQ query can have several sources.
    /// </summary>
    /// <param name="goesOn">Whether it is an enumerator, which need not start from the beginning.</param>
    public static object[] Behind(object obj, bool goesOn = false)
    {
        var type = Of(obj);
        if (type is { _role: Role.View, _sources.Length: 1, _enumerators.Length: 0, _copies.Length: 0 } &&
            type._sources[0].GetValue(obj) is { } source && Of(source) is { _role: not Role.View } sourceType)
        {
            // Such as the enumerator of a list. This saves time, because loops do it for each element.
            (obj, type) = (source, sourceType);
        }
        switch (type._role)
        {
            case Role.Irrelevant:
                return Array.Empty<object>();
            // Classes like DictionaryBase only create the collection behind them as soon as they need it.
            case Role.View when !type.IsQuery && !IsEnumerator(obj.GetType()) && type._sources[0].GetValue(obj) == null:
                return new[] { obj };
            case Role.View:
                var found = new List<object>();
                Find(obj, goesOn, new HashSet<object>(ReferenceEqualityComparer.Instance), found);
                return found.ToArray();
            default:
                return new[] { obj };
        }
    }

    private static void Find(object? obj, bool goesOn, HashSet<object> visited, List<object> found)
    {
        if (obj == null || Of(obj) is not { _role: not Role.Irrelevant } type || !visited.Add(obj))
        {
            return;
        }
        if (type._role != Role.View)
        {
            found.Add(obj);
            return;
        }
        var count = found.Count;
        if (goesOn || type._sources.Length == 0)
        {
            FindIn(type._enumerators, goesOn: true);
        }
        if (found.Count == count && !(goesOn && type._copies.Any(copy => copy.GetValue(obj) != null)))
        {
            FindIn(type._sources, goesOn: IsEnumerator(obj.GetType()) && goesOn);
        }

        void FindIn(FieldInfo[] fields, bool goesOn)
        {
            foreach (var field in fields)
            {
                Find(field.GetValue(obj), goesOn, visited, found);
            }
        }
    }

    private static IEnumerable<Type> AncestorsOf(Type? type)
    {
        for (; type != null; type = type.BaseType)
        {
            yield return type;
        }
    }

    /// <summary>The fields of the class itself that may contain a collection or an enumerator.</summary>
    private static IEnumerable<FieldInfo> FieldsOf(Type type) =>
        type.GetFields(OwnMembers).Where(field => IsSequence(field.FieldType) && !LeadsBack(field.FieldType, type));

    private static bool IsSequence(Type type) =>
        type != typeof(string) && (typeof(IEnumerable).IsAssignableFrom(type) || typeof(IEnumerator).IsAssignableFrom(type) ||
            Collections.Contains(NameOf(type)));

    private static bool IsEnumerator(Type type) =>
        typeof(IEnumerator).IsAssignableFrom(type) && !typeof(IEnumerable).IsAssignableFrom(type);

    private static bool IsCopy(FieldInfo field) =>
        (field.FieldType.IsArray && !field.Name.Contains("source", StringComparison.OrdinalIgnoreCase)) ||
        NameOf(field.FieldType) == "System.Linq.Lookup`2";

    /// <summary>Such as the keys that a dictionary creates only once, or the next node of a linked list.</summary>
    private static bool LeadsBack(Type type, Type owner) =>
        NameOf(type) == NameOf(owner) || (type.IsNested && NameOf(type.DeclaringType!) == NameOf(owner));

    private static string NameOf(Type type) => (type.IsGenericType ? type.GetGenericTypeDefinition() : type).FullName ?? "";

    private static bool IsPartOfNet(Type type) => Assemblies.Contains(type.Assembly.GetName().Name ?? "");

    private static bool OverridesMethod(Type type, Type collection) =>
        AncestorsOf(type).TakeWhile(ancestor => ancestor != collection).Where(ancestor => !IsPartOfNet(ancestor))
            .SelectMany(ancestor => ancestor.GetMethods(OwnMembers)).Where(method => method.IsVirtual)
            .Select(method => method.GetBaseDefinition()).Any(method =>
                method.DeclaringType is { } definer && definer != typeof(object) && IsPartOfNet(definer) &&
                // Those only answer a question or get a notification.
                !method.IsAbstract && !method.Name.StartsWith("On", StringComparison.Ordinal));

    /// <summary>The class of .NET does as well, so it does that anew.</summary>
    private static bool ImplementsInterface(Type type) =>
        type.GetInterfaces().Where(contract => IsPartOfNet(contract) && IsOfCollections(contract)).Any(contract =>
            type.GetInterfaceMap(contract).TargetMethods.Any(method => !IsPartOfNet(method.DeclaringType!)));

    private static bool IsOfCollections(Type type) =>
        type.Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) == true;
}
