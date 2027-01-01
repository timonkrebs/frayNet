using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Fray.TargetLibrary;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Threads that share collections of .NET.</summary>
public static class CollectionTargets
{
    private static void Run(Action first, Action second)
    {
        var threads = new[] { new Thread(new ThreadStart(first)), new Thread(new ThreadStart(second)) };
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }
    }

    // -----------------------------------------------------------------
    // Simultaneous calls
    // -----------------------------------------------------------------

    /// <summary>Two threads call methods that must not run at the same time.</summary>
    /// <param name="calls">What the report says, and possibly a remark in parentheses.</param>
    public static void CallsAtTheSameTime(string calls)
    {
        var (first, second) = CallsOfLists(calls) ?? CallsOfDictionaries(calls) ?? CallsOfOthers(calls) ??
            CallsOfReaders(calls) ?? throw new ArgumentOutOfRangeException(nameof(calls), calls, null);
        Run(first, second);
    }

    /// <summary>For a call that fails if the other one is already over.</summary>
    private static void InAnyOrder(Action call)
    {
        try
        {
            call();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentOutOfRangeException)
        {
        }
    }

    private static (Action, Action)? CallsOfLists(string calls)
    {
        var list = new List<int> { 1, 2 };
        var enumerator = list.GetEnumerator();
        var words = new List<string>();
        var arrayList = new ArrayList { 1 };
        var linkedList = new LinkedList<int>(new[] { 1, 2 });
        var first = linkedList.First!;
        var collection = new Collection<int>(list);
        var observable = new ObservableCollection<int>();
        var readOnly = list.AsReadOnly();
        var strings = new StringCollection();
        var builder = ImmutableList.CreateBuilder<int>();
        var names = new Names();
        var keyed = new Words();
        var observed = new Observed();
        var positives = new Positives();
        return calls switch
        {
            "List<int>.Add and List<int>.Add" => (() => list.Add(3), () => list.Add(4)),
            "List<int>.Add and List<int>.Contains" => (() => list.Add(3), () => list.Contains(2)),
            "List<int>.Insert and List<int>.get_Item" => (() => list.Insert(0, 3), () => _ = list[0]),
            "List<int>.Clear and List<int>.set_Item" => (list.Clear, () => InAnyOrder(() => list[0] = 3)),
            "List<int>.Sort and List<int>.GetEnumerator" => (list.Sort, () => list.GetEnumerator()),
            "List<int>.Reverse and List<int>.Enumerator.MoveNext" =>
                (list.Reverse, () => InAnyOrder(() => enumerator.MoveNext())),
            "List<int>.Add and List<int>.Add (through an interface)" =>
                (() => ((IList<int>)list).Add(3), () => ((IList)list).Add(4)),
            "List<string>.Add and List<string>.Add (in a generic method)" =>
                (() => AddTo(words, "x"), () => AddTo(words, "y")),
            "List<int>.Add and List<int>.Add (of a type parameter)" => (() => AddOne(list), () => AddOne(list)),
            "List<int>.Add and List<int>.Add (as a delegate)" =>
                (() => new List<int> { 3 }.ForEach(list.Add), () => new List<int> { 4 }.ForEach(list.Add)),
            "List<int>.Add and List<int>.Add (as a delegate of an interface)" =>
                (() => new List<int> { 3 }.ForEach(((ICollection<int>)list).Add), () => list.Add(4)),
            "List<int>.Clear and List<int>.Clear (as the start of a thread)" => (list.Clear, list.Clear),
            "ArrayList.Add and ArrayList.get_Item" => (() => arrayList.Add(2), () => _ = arrayList[0]),
            "LinkedList<int>.RemoveFirst and LinkedList<int>.get_Last" =>
                (linkedList.RemoveFirst, () => _ = linkedList.Last),
            "LinkedList<int>.RemoveFirst and LinkedListNode<int>.get_Next" =>
                (linkedList.RemoveFirst, () => _ = first.Next),
            "Collection<int>.Add and List<int>.Add" => (() => collection.Add(3), () => list.Add(4)),
            "ObservableCollection<int>.Add and ObservableCollection<int>.Contains" =>
                (() => observable.Add(1), () => observable.Contains(1)),
            "List<int>.Add and ReadOnlyCollection<int>.get_Item" => (() => list.Add(3), () => _ = readOnly[0]),
            "StringCollection.Add and StringCollection.Contains" =>
                (() => strings.Add("x"), () => strings.Contains("x")),
            "ImmutableList<int>.Builder.Add and ImmutableList<int>.Builder.Add" =>
                (() => builder.Add(1), () => builder.Add(2)),
            "CollectionTargets.Names.Add and CollectionTargets.Names.Add" => (() => names.Add("x"), () => names.Add("y")),
            "CollectionTargets.Words.Add and CollectionTargets.Words.Contains" =>
                (() => keyed.Add("x"), () => keyed.Contains('y')),
            "CollectionTargets.Observed.Add and CollectionTargets.Observed.Clear" =>
                (() => observed.Add(1), observed.Clear),
            "CollectionTargets.Positives.InsertItem and CollectionTargets.Positives.InsertItem" =>
                (() => positives.Add(1), () => positives.Add(2)),
            "CollectionTargets.Positives.InsertItem and CollectionTargets.Positives.Contains" =>
                (() => positives.Add(1), () => positives.Contains(2)),
            _ => null,
        };
    }

    private static (Action, Action)? CallsOfDictionaries(string calls)
    {
        var dictionary = new Dictionary<int, int> { [1] = 10 };
        var readOnly = new ReadOnlyDictionary<int, int>(dictionary);
        var sorted = new SortedDictionary<int, int> { [1] = 10 };
        var sortedList = new SortedList<int, int> { [1] = 10 };
        var table = new Hashtable { [1] = 10, [2] = 20 };
        var values = new NameValueCollection();
        var strings = new StringDictionary();
        var ordered = new OrderedDictionary();
        var hybrid = new HybridDictionary();
        var builder = ImmutableDictionary.CreateBuilder<int, int>();
        (builder[1], builder[2]) = (10, 20);
        var registry = new Registry();
        var ages = new Ages();
#if NET10_0_OR_GREATER
        var orderedNumbers = new OrderedDictionary<int, int>();
        var numbers = new Dictionary<string, int>();
#endif
        return calls switch
        {
            "Dictionary<int, int>.TryAdd and Dictionary<int, int>.TryGetValue" =>
                (() => dictionary.TryAdd(2, 20), () => dictionary.TryGetValue(1, out _)),
            "Dictionary<int, int>.set_Item and Dictionary<int, int>.set_Item" =>
                (() => dictionary[1] = 11, () => dictionary[2] = 20),
            "Dictionary<int, int>.set_Item and Dictionary<int, int>.Remove" =>
                (() => dictionary[1] = 11, () => dictionary.Remove(1)),
            "Dictionary<int, int>.set_Item and Dictionary<int, int>.ContainsKey (through interfaces)" =>
                (() => ((IDictionary)dictionary)[2] = 20, () => ((IDictionary<int, int>)dictionary).ContainsKey(2)),
            "Dictionary<int, int>.Remove and Dictionary<int, int>.KeyCollection.GetEnumerator" =>
                (() => dictionary.Remove(1), () => dictionary.Keys.GetEnumerator()),
            "Dictionary<int, int>.Remove and Enumerable.Sum" =>
                (() => dictionary.Remove(1), () => dictionary.Values.Sum()),
            "Dictionary<int, int>.Clear and CollectionExtensions.GetValueOrDefault" =>
                (dictionary.Clear, () => dictionary.GetValueOrDefault(1)),
            "Dictionary<int, int>.Add and ReadOnlyDictionary<int, int>.ContainsKey" =>
                (() => dictionary.Add(2, 20), () => readOnly.ContainsKey(1)),
            "SortedDictionary<int, int>.Add and SortedDictionary<int, int>.KeyCollection.GetEnumerator" =>
                (() => sorted.Add(2, 20), () => sorted.Keys.GetEnumerator()),
            "SortedList<int, int>.Add and SortedList<int, int>.IndexOfKey" =>
                (() => sortedList.Add(2, 20), () => sortedList.IndexOfKey(1)),
            "Hashtable.set_Item and Hashtable.set_Item" => (() => table[1] = 11, () => table[2] = 21),
            "NameValueCollection.set_Item and NameValueCollection.get_Item" =>
                (() => values["x"] = "1", () => _ = values["y"]),
            "StringDictionary.Add and StringDictionary.Remove" =>
                (() => strings.Add("x", "1"), () => strings.Remove("y")),
            "OrderedDictionary.Add and OrderedDictionary.Contains" =>
                (() => ordered.Add("x", 1), () => ordered.Contains("y")),
            "HybridDictionary.Add and HybridDictionary.get_Item" => (() => hybrid.Add("x", 1), () => _ = hybrid["y"]),
            "ImmutableDictionary<int, int>.Builder.set_Item and ImmutableDictionary<int, int>.Builder.set_Item" =>
                (() => builder[1] = 11, () => builder[2] = 21),
            "CollectionTargets.Registry.set_Item and CollectionTargets.Registry.set_Item" =>
                (() => registry.Register(1), () => registry.Register(2)),
            "CollectionTargets.Ages.Add and CollectionTargets.Ages.Add" =>
                (() => ages.Set("x", 1), () => ages.Set("y", 2)),
#if NET10_0_OR_GREATER
            "OrderedDictionary<int, int>.Add and OrderedDictionary<int, int>.IndexOf" =>
                (() => orderedNumbers.Add(1, 10), () => orderedNumbers.IndexOf(1)),
            "Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>>.set_Item and Dictionary<string, int>.ContainsKey" =>
                (() => numbers.GetAlternateLookup<ReadOnlySpan<char>>()["one"] = 1, () => numbers.ContainsKey("two")),
#endif
            _ => null,
        };
    }

    private static (Action, Action)? CallsOfOthers(string calls)
    {
        var set = new HashSet<int>();
        var otherSet = new HashSet<int>();
        var sorted = new SortedSet<int> { 1, 5 };
        var view = sorted.GetViewBetween(1, 9);
        var queue = new Queue<int>();
        var stack = new Stack<int>(new[] { 1 });
        var priorities = new PriorityQueue<string, int>();
        var oldQueue = new Queue();
        var bits = new BitArray(8);
        return calls switch
        {
            "HashSet<int>.Add and HashSet<int>.Contains" => (() => set.Add(1), () => set.Contains(2)),
            "HashSet<int>.Add and HashSet.UnionWith" => (() => set.Add(1), () => otherSet.UnionWith(set)),
            "SortedSet<int>.Add and SortedSet<int>.TreeSubSet.Contains" => (() => sorted.Add(3), () => view.Contains(5)),
            "Queue<int>.Enqueue and Queue<int>.TryDequeue" => (() => queue.Enqueue(1), () => queue.TryDequeue(out _)),
            "Stack<int>.Push and Stack<int>.Pop" => (() => stack.Push(2), () => stack.Pop()),
            "PriorityQueue<string, int>.Enqueue and PriorityQueue<string, int>.UnorderedItemsCollection.GetEnumerator" =>
                (() => priorities.Enqueue("x", 1), () => priorities.UnorderedItems.GetEnumerator()),
            "Queue.Enqueue and Queue.Contains" => (() => oldQueue.Enqueue(1), () => oldQueue.Contains(2)),
            "BitArray.set_Item and BitArray.Set" => (() => bits[1] = true, () => bits.Set(2, true)),
            _ => null,
        };
    }

    /// <summary>One thread adds to a list while the other one passes it to a method of .NET.</summary>
    private static (Action, Action)? CallsOfReaders(string calls)
    {
        var list = new List<int> { 1, 2 };
        var tasks = new List<Task> { Task.CompletedTask };
        var query = list.Where(number => number > 1);
        var enumerator = query.GetEnumerator();
        if (calls == "List<Task>.Add and Task.WhenAll")
        {
            return (() => tasks.Add(Task.CompletedTask), () => Task.WhenAll(tasks).Wait());
        }
        Action? read = calls switch
        {
            "List<int>.Add and Enumerable.ToList" => () => list.Select(number => number + 1).ToList(),
            "List<int>.Add and Enumerable.Count" => () => list.Count(number => number > 1),
            "List<int>.Add and Enumerable.Any" => () => query.Any(),
            "List<int>.Add and Enumerable.ToArray" => () => query.OrderBy(number => number).ToArray(),
            "List<int>.Add and IEnumerable<int>.GetEnumerator" => () => query.GetEnumerator(),
            "List<int>.Add and IEnumerator<int>.MoveNext" => () => enumerator.MoveNext(),
            "List<int>.Add and String.Join" => () => string.Join(", ", list),
            "List<int>.Add and String.Join (while .NET holds a lock)" =>
                () => TextWriter.Synchronized(new StringWriter()).WriteLine(new Order(list)),
            "List<int>.Add and new List" => () => new List<int>(list),
            "List<int>.Add and List.AddRange" => () => new List<int>().AddRange(list),
            "List<int>.Add and JsonSerializer.Serialize" => () => JsonSerializer.Serialize(list),
            "List<int>.Add and CollectionsMarshal.AsSpan" => () => CollectionsMarshal.AsSpan(list).Clear(),
            _ => null,
        };
        return read == null ? null : (() => list.Add(3), read);
    }

    /// <summary>One thread reads a collection while the other one changes it.</summary>
    /// <param name="number">Of the method that does so.</param>
    /// <returns>Whether there is such a method.</returns>
    public static bool ReadsWhatOthersChange(int number)
    {
        var list = new List<int> { 1, 2 };
        var dictionary = new Dictionary<int, int> { [1] = 10 };
        IDictionary<int, int> contract = dictionary;
        var set = new HashSet<int> { 1, 2 };
        var sorted = new SortedSet<int> { 1, 2 };
        var queue = new Queue<int>(list);
        var stack = new Stack<int>(list);
        var linked = new LinkedList<int>(list);
        var node = linked.First!;
        var priorities = new PriorityQueue<int, int>(new[] { (1, 1), (2, 2) });
        var arrayList = new ArrayList { 1, 2 };
        var (more, pairs) = (new[] { 1, 3 }, new[] { (3, 3) });
        var calls = new (Action Read, Action[] Changes)[]
        {
            (() => list.Contains(1), new Action[]
            {
                () => list.AddRange(more), () => CollectionExtensions.AddRange(list, more), list.Clear,
                () => list.EnsureCapacity(10), () => list.Insert(0, 3), () => list.InsertRange(0, more),
                () => list.Remove(1), () => list.RemoveAll(item => item == 1), () => list.RemoveAt(0),
                () => list.RemoveRange(0, 1), list.Reverse, list.Sort, list.TrimExcess, () => list.Capacity = 10,
                () => CollectionsMarshal.SetCount(list, 1),
            }),
            (() => dictionary.ContainsKey(1), new Action[]
            {
                () => dictionary.Add(2, 20), dictionary.Clear, () => dictionary.EnsureCapacity(10),
                () => dictionary.Remove(1), dictionary.TrimExcess, () => dictionary.TryAdd(2, 20),
                () => contract.TryAdd(2, 20), () => contract.Remove(1, out _),
                () => CollectionsMarshal.GetValueRefOrAddDefault(dictionary, 2, out _) = 20,
            }),
            (() => set.Contains(1), new Action[]
            {
                () => set.Add(3), set.Clear, () => set.EnsureCapacity(10), () => set.ExceptWith(more),
                () => set.IntersectWith(more), () => set.Remove(1), () => set.RemoveWhere(item => item == 1),
                () => set.SymmetricExceptWith(more), set.TrimExcess, () => set.UnionWith(more),
            }),
            (() => sorted.Contains(1), new Action[]
            {
                () => sorted.Add(3), sorted.Clear, () => sorted.ExceptWith(more), () => sorted.IntersectWith(more),
                () => sorted.Remove(1), () => sorted.RemoveWhere(item => item == 1),
                () => sorted.SymmetricExceptWith(more), () => sorted.UnionWith(more),
            }),
            (() => queue.Contains(1), new Action[]
            {
                queue.Clear, () => queue.Dequeue(), () => queue.Enqueue(3), () => queue.EnsureCapacity(10),
                queue.TrimExcess, () => queue.TryDequeue(out _),
            }),
            (() => stack.Contains(1), new Action[]
            {
                stack.Clear, () => stack.EnsureCapacity(10), () => stack.Pop(), () => stack.Push(3),
                stack.TrimExcess, () => stack.TryPop(out _),
            }),
            (() => linked.Contains(1), new Action[]
            {
                () => linked.AddAfter(node, 3), () => linked.AddBefore(node, 3), () => linked.AddFirst(3),
                () => linked.AddLast(3), linked.Clear, () => linked.Remove(1), linked.RemoveFirst, linked.RemoveLast,
            }),
            (() => priorities.TryPeek(out _, out _), new Action[]
            {
                priorities.Clear, () => priorities.Dequeue(), () => priorities.DequeueEnqueue(3, 3),
                () => priorities.Enqueue(3, 3), () => priorities.EnqueueDequeue(3, 3),
                () => priorities.EnqueueRange(pairs), () => priorities.EnsureCapacity(10), priorities.TrimExcess,
                () => priorities.TryDequeue(out _, out _),
            }),
            (() => arrayList.Contains(1), new Action[]
            {
                () => arrayList.Add(3), () => arrayList.AddRange(more), arrayList.Clear, () => arrayList.Insert(0, 3),
                () => arrayList.InsertRange(0, more), () => arrayList.Remove(1), () => arrayList.RemoveAt(0),
                () => arrayList.RemoveRange(0, 1), arrayList.Reverse, () => arrayList.SetRange(0, more), arrayList.Sort,
                arrayList.TrimToSize,
            }),
        };
        var pair = calls.SelectMany(type => type.Changes.Select(change => (type.Read, Change: change))).ElementAtOrDefault(number);
        if (pair.Change == null)
        {
            return false;
        }
        Run(pair.Read, pair.Change);
        return true;
    }

    private sealed record Order(List<int> Items)
    {
        public override string ToString() => string.Join(", ", Items);
    }

    private static void AddTo<T>(List<T> list, T item) => list.Add(item);

    private static void AddOne<TList>(TList list) where TList : IList<int> => list.Add(1);

    /// <summary>What it adds has nothing to do with the elements.</summary>
    private sealed class Names : List<string>, IEquatable<Names>
    {
        public override string ToString() => "names";

        public bool Equals(Names? other) => other == this;
    }

    private sealed class Words : KeyedCollection<char, string>
    {
        protected override char GetKeyForItem(string item) => item[0];
    }

    private sealed class Observed : ObservableCollection<int>
    {
        private int _changes;

        protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e) => _changes++;
    }

    /// <summary>Does the same as its base class for these numbers.</summary>
    private sealed class Positives : Collection<int>
    {
        protected override void InsertItem(int index, int item)
        {
            if (item > 0)
            {
                base.InsertItem(index, item);
            }
        }
    }

    /// <summary>Its base class creates a Hashtable as soon as it is needed.</summary>
    private sealed class Ages : DictionaryBase
    {
        public void Set(string name, int age) => Dictionary.Add(name, age);
    }

    private sealed class Registry : Dictionary<int, string>
    {
        public void Register(int id) => base[id] = "x";
    }

    // -----------------------------------------------------------------
    // The report
    // -----------------------------------------------------------------

    /// <summary>The threads also catch all exceptions. One of them has a list of its own.</summary>
    public static void ForgetsTheLock()
    {
        var names = new List<string> { "x" };
        var writer = new Thread(() => Write(names)) { Name = "writer" };
        var bystander = new Thread(() => Write(new List<string>())) { Name = "bystander" };
        bystander.Start();
        writer.Start();
        Read(names);
        writer.Join();
        bystander.Join();
    }

    private static void Write(List<string> names)
    {
        try
        {
            names.Add("y");
        }
        catch (Exception)
        {
            // It is not important.
        }
    }

    private static void Read(List<string> names)
    {
        try
        {
            foreach (var name in names)
            {
                Expect(name != null, "name");
            }
        }
        catch (Exception)
        {
            // It is not important.
        }
    }

    /// <summary>The list also gets a delegate for its own method.</summary>
    public static void AddsAsADelegate() => CallsAtTheSameTime("List<int>.Add and List<int>.Add (as a delegate)");

    /// <summary>Two of the other threads still clean up, possibly while the third one is about to add something.</summary>
    public static void FailsWhileOthersWait()
    {
        var list = new List<int>();
        var isDone = new ManualResetEventSlim();
        new Thread(() => list.Add(1)).Start();
        for (var i = 0; i < 2; i++)
        {
            new Thread(() =>
            {
                try
                {
                    isDone.Wait();
                }
                finally
                {
                    list.Clear();
                }
            }).Start();
        }
        throw new InvalidOperationException("The first bug");
    }

    /// <summary>It runs only once in the whole process, at least for each type argument.</summary>
    public static void AddsInAStaticConstructor(Type argument)
    {
        lock (Defaults)
        {
            Defaults.Clear();
        }
        Run(() => RuntimeHelpers.RunClassConstructor(typeof(Settings<>).MakeGenericType(argument).TypeHandle),
            () => Defaults.Add(2));
        Expect(Defaults.Count == 2, $"{Defaults.Count}");
    }

    private static readonly List<int> Defaults = new();

    private static class Settings<T>
    {
        static Settings() => AddOne(Defaults);
    }

    public static void AddsTwice()
    {
        var list = new List<int>();
        Both(() => list.Add(1));
        Expect(list.Count == 2, $"{list.Count}");
    }

    // -----------------------------------------------------------------
    // Sharing that works
    // -----------------------------------------------------------------

    /// <summary>Two threads use the same collection without getting in each other's way.</summary>
    public static void SharesACollection(string how)
    {
        var list = new List<int> { 1, 2 };
        var dictionary = new Dictionary<int, int> { [1] = 10, [2] = 20 };
        switch (how)
        {
            case "with a lock":
                Both(() =>
                {
                    lock (list)
                    {
                        list.Add(list.Count);
                    }
                });
                Expect(list.SequenceEqual(new[] { 1, 2, 2, 3 }), string.Join(", ", list));
                break;
            case "one after the other":
                using (var isAdded = new ManualResetEventSlim())
                {
                    Run(() =>
                    {
                        list.Add(3);
                        isAdded.Set();
                    }, () =>
                    {
                        isAdded.Wait();
                        list.Add(4);
                    });
                }
                Expect(list.SequenceEqual(new[] { 1, 2, 3, 4 }), string.Join(", ", list));
                break;
            case "through a queue":
                var lists = new ConcurrentQueue<List<int>>();
                Run(() =>
                {
                    var next = new List<int> { 1 };
                    next.Add(2);
                    lists.Enqueue(next);
                }, () =>
                {
                    List<int>? next;
                    while (!lists.TryDequeue(out next))
                    {
                        Thread.Yield();
                    }
                    next.Add(3);
                    Expect(next.Count == 3, $"{next.Count}");
                });
                break;
            case "counting while another one adds":
                Run(() => list.Add(3), () => Expect(list.Count >= 2 && list.Count() >= 2 && list.Any(), "count"));
                break;
            case "different elements of a list":
                Run(() => list[0] = 3, () => Expect((list[1] = 4) == list[1] && list.Contains(4), "contains"));
                Expect(list.SequenceEqual(new[] { 3, 4 }), string.Join(", ", list));
                break;
            case "different elements of a linked list":
                var linked = new LinkedList<int>(list);
                Run(() => linked.First!.Value = 3, () => linked.Last!.Value = 4);
                Expect(linked.SequenceEqual(new[] { 3, 4 }), string.Join(", ", linked));
                break;
            case "different keys of a dictionary":
                Run(() => dictionary[1] = 11, () =>
                {
                    dictionary[2] = 21;
                    Expect(dictionary[1] is 10 or 11 && dictionary.Values.Sum() is 31 or 32, "values");
                });
                Expect(dictionary[1] + dictionary[2] == 32, "Lost update");
                break;
            case "different keys of a sorted dictionary":
                var sorted = new SortedDictionary<int, int>(dictionary);
                Run(() => sorted[1] = 11, () => sorted[2] = 21);
                Expect(sorted[1] + sorted[2] == 32, "Lost update");
                break;
            case "different keys of a sorted list":
                var sortedList = new SortedList<int, int>(dictionary);
                Run(() => sortedList[1] = 11, () => sortedList[2] = 21);
                Expect(sortedList[1] + sortedList[2] == 32, "Lost update");
                break;
            case "different keys with a comparer of the test":
                var words = new Dictionary<string, int>(new FirstLetter()) { ["a"] = 1, ["b"] = 2 };
                Run(() => words["alpha"] = 3, () => words["beta"] = 4);
                Expect(words["a"] + words["b"] == 7, "Lost update");
                break;
            case "readers":
                Both(() => Expect(list.Contains(2) && list.Where(n => n > 1).ToList().Count == 1 &&
                    dictionary.TryGetValue(1, out _) && string.Join("", list) == "12", "read"));
                break;
            case "a hashtable with one writer":
                var table = new Hashtable { [1] = 10 };
                Run(() => table[2] = 20, () => Expect(table[1] is 10 && !table.Contains(3), "table"));
                break;
            case "bits with one writer":
                var bits = new BitArray(8);
                Run(() => bits[1] = true, () => Expect(!bits[2] && !bits.Get(3), "bits"));
                break;
            case "the first node while another one adds":
                var nodes = new LinkedList<int>(list);
                Run(() => nodes.AddLast(3), () => Expect(nodes.First!.Value == 1, "first"));
                break;
            case "synchronized collections":
                var (map, items, queue) = (Hashtable.Synchronized(new Hashtable()),
                    ArrayList.Synchronized(new ArrayList()), Queue.Synchronized(new Queue()));
                Both(() =>
                {
                    map[Environment.CurrentManagedThreadId] = 1;
                    items.Add(1);
                    queue.Enqueue(1);
                });
                Expect(map.Count == 2 && items.Count == 2 && queue.Count == 2, "Lost element");
                break;
            case "several calls with the lock of a synchronized collection":
                map = Hashtable.Synchronized(new Hashtable { [1] = 1, [2] = 2 });
                items = ArrayList.Synchronized(new ArrayList());
                var pair = Stack.Synchronized(new Stack());
                Run(() =>
                {
                    lock (map.SyncRoot)
                    {
                        foreach (DictionaryEntry entry in map)
                        {
                            Expect(entry.Key is 1 or 2 or 3 or 4, "key");
                        }
                    }
                    lock (items.SyncRoot)
                    {
                        items.Add(1);
                        items.Add(2);
                    }
                    lock (pair.SyncRoot)
                    {
                        pair.Push(1);
                        pair.Push(2);
                    }
                }, () =>
                {
                    map.Add(3, 3);
                    map[4] = 4;
                    items.Add(3);
                    Expect(pair.Count != 1, "Somebody was in between");
                });
                Expect(items[1] is not 3, "Somebody was in between");
                break;
            case "concurrent collections":
                var (counts, bag) = (new ConcurrentDictionary<string, int>(), new ConcurrentBag<int>());
                Both(() =>
                {
                    counts.AddOrUpdate("x", 1, (_, count) => count + 1);
                    counts.AddOrUpdate("y", _ => 1, (_, count) => count + 1);
                    counts.AddOrUpdate("z", (_, one) => one, (_, count, one) => count + one, 1);
                    bag.Add(1);
                    Expect(bag.Count > 0 && counts.Any() && bag.Contains(1), "empty");
                });
                Expect(counts["x"] == 2 && counts["y"] == 2 && counts["z"] == 2 && bag.Count == 2, "Lost update");
                break;
            case "a query that has read the first list":
                var other = new List<int> { 3 };
                using (var isRead = new ManualResetEventSlim())
                using (var isChanged = new ManualResetEventSlim())
                {
                    Run(() =>
                    {
                        foreach (var number in list.Concat(other))
                        {
                            if (number == 3)
                            {
                                isRead.Set();
                                isChanged.Wait();
                            }
                        }
                    }, () =>
                    {
                        isRead.Wait();
                        list.Add(4);
                        isChanged.Set();
                        list.Add(5);
                    });
                }
                break;
            case "an ordered copy":
                using (var isOrdered = new ManualResetEventSlim())
                using (var isChanged = new ManualResetEventSlim())
                {
                    Run(() =>
                    {
                        foreach (var number in list.OrderByDescending(number => number))
                        {
                            isOrdered.Set();
                            isChanged.Wait();
                            Expect(number is 1 or 2, "number");
                        }
                    }, () =>
                    {
                        isOrdered.Wait();
                        list.Add(3);
                        isChanged.Set();
                        list.Add(4);
                    });
                }
                break;
            case "immutable collections":
                var immutable = ImmutableList<int>.Empty;
                var frozen = dictionary.ToFrozenDictionary();
                Both(() => ImmutableInterlocked.Update(ref immutable, (numbers, one) => numbers.Add(frozen[one]), 1));
                Expect(immutable.Count == 2, "Lost element");
                break;
            case "a class with a lock":
                var locked = new LockedItems();
                Both(() => locked.AddTwice(1));
                Expect(locked.Count == 4, "Lost element");
                break;
            case "a class that also reads with a lock":
                var values = new LockedValues();
                Run(() => values.Add("x", "1"), () => Expect(values.Get("y") == null, "value"));
                Expect(values.Get("x") == "1", "Lost element");
                break;
            case "a class of another project":
                ICollection<int> unknown = new LockedNumbers();
                Both(() => unknown.Add(1));
                Expect(unknown.Count == 2, "Lost element");
                break;
            case "a class that implements an interface again":
                ICollection<int> again = new LockedList();
                Both(() => again.Add(1));
                Expect(again.Count == 2, "Lost element");
                break;
            case "a class with a collection":
                var history = new History();
                Run(() => history.Add(1), () =>
                {
                    history.Add(2);
                    foreach (var number in history)
                    {
                        Expect(number > 0, "number");
                    }
                });
                Expect(history.Count == 2, "Lost element");
                break;
            case "one collection per thread":
                Both(() =>
                {
                    _numbers = new List<int>();
                    _numbers.Add(1);
                    Expect(_numbers.Count == 1, "shared");
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    [ThreadStatic]
    private static List<int>? _numbers;

    private sealed class FirstLetter : IEqualityComparer<string>
    {
        private int _comparisons;

        public bool Equals(string? x, string? y)
        {
            _comparisons++;
            return x![0] == y![0];
        }

        public int GetHashCode(string text) => text[0];
    }

    private sealed class LockedItems : Collection<int>
    {
        public void AddTwice(int item)
        {
            Add(item);
            Add(item);
        }

        protected override void InsertItem(int index, int item)
        {
            lock (Items)
            {
                base.InsertItem(Items.Count, item);
            }
        }
    }

    private sealed class LockedValues : NameValueCollection
    {
        public override void Add(string? name, string? value)
        {
            lock (this)
            {
                base.Add(name, value);
            }
        }

        public override string? Get(string? name)
        {
            lock (this)
            {
                return base.Get(name);
            }
        }
    }

    private sealed class LockedList : List<int>, ICollection<int>
    {
        void ICollection<int>.Add(int item)
        {
            lock (this)
            {
                Add(item);
            }
        }
    }

    private sealed class History : IReadOnlyCollection<int>
    {
        private readonly List<int> _items = new();

        public int Count => _items.Count;

        public void Add(int item)
        {
            lock (_items)
            {
                _items.Add(item);
            }
        }

        public IEnumerator<int> GetEnumerator()
        {
            lock (_items)
            {
                return _items.ToList().GetEnumerator();
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // -----------------------------------------------------------------
    // Between two calls
    // -----------------------------------------------------------------

    /// <summary>Every call is safe, but another thread can get in between two of them.</summary>
    public static void ChecksBeforeItActs(string what)
    {
        const string late = "Somebody else was faster.";
        switch (what)
        {
            case "ConcurrentDictionary":
                var dictionary = new ConcurrentDictionary<int, int>();
                Both(() => Expect(dictionary.ContainsKey(1) || dictionary.TryAdd(1, 10), late));
                break;
            case "ConcurrentQueue":
                var queue = new ConcurrentQueue<int>(new[] { 1 });
                Both(() => Expect(queue.IsEmpty || queue.TryDequeue(out _), late));
                break;
            case "ConcurrentStack":
                var stack = new ConcurrentStack<int>(new[] { 1 });
                Both(() => Expect(stack.Count == 0 || stack.TryPop(out _), late));
                break;
            case "ConcurrentBag":
                var bag = new ConcurrentBag<int> { 1 };
                Both(() => Expect(!bag.TryPeek(out _) || bag.TryTake(out _), late));
                break;
            case "IProducerConsumerCollection":
                IProducerConsumerCollection<int> items = new ConcurrentQueue<int>(new[] { 1 });
                Both(() => Expect(items.Count == 0 || items.TryTake(out _), late));
                break;
            case "Hashtable.Synchronized":
                var table = Hashtable.Synchronized(new Hashtable());
                Both(() =>
                {
                    var count = table.Count;
                    table[Environment.CurrentManagedThreadId] = 1;
                    Expect(table.Count == count + 1, late);
                });
                break;
            case "a Hashtable.Synchronized without its lock":
                table = Hashtable.Synchronized(new Hashtable { [1] = 1 });
                Run(() =>
                {
                    lock (table.SyncRoot)
                    {
                        table.Remove(1);
                        table.Add(1, 2);
                    }
                }, () => Expect(table.ContainsKey(1), late)); // Reading does not take the lock.
                break;
            case "a list with a lock for each call":
                var list = new List<int>();
                Both(() =>
                {
                    bool isEmpty;
                    lock (list)
                    {
                        isEmpty = list.Count == 0;
                    }
                    if (isEmpty)
                    {
                        lock (list)
                        {
                            list.Add(1);
                        }
                    }
                });
                Expect(list.Count == 1, late);
                break;
            case "a whole array":
                var numbers = new int[2];
                Both(() =>
                {
                    if (Array.IndexOf(numbers, 1) < 0)
                    {
                        Expect(Array.IndexOf(numbers, 1) < 0, late);
                        Array.Fill(numbers, 1);
                    }
                });
                break;
            case "the factory of GetOrAdd":
                var created = 0;
                var objects = new ConcurrentDictionary<int, object>();
                Both(() => objects.GetOrAdd(1, _ => Interlocked.Increment(ref created)));
                Expect(created == 1, late);
                break;
            case "the factory of AddOrUpdate":
                var updated = 0;
                var counts = new ConcurrentDictionary<int, int> { [1] = 0 };
                Both(() => counts.AddOrUpdate(1, 1, (_, count) =>
                {
                    Interlocked.Increment(ref updated);
                    return count + 1;
                }));
                Expect(counts[1] == 2, "Lost update");
                Expect(updated == 2, late);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
    }

    /// <summary>Two threads call one method each.</summary>
    public static void SharesAConcurrentDictionary(string calls)
    {
        var (dictionary, other) = (new ConcurrentDictionary<int, int>(), new ConcurrentDictionary<int, int>());
        var enumerator = dictionary.GetEnumerator();
        switch (calls)
        {
            case "two writes": Run(() => dictionary.TryAdd(1, 10), () => dictionary.TryRemove(1, out _)); break;
            case "a write and a read": Run(() => dictionary.TryAdd(1, 10), () => dictionary.ContainsKey(1)); break;
            case "a write and an enumerator": Run(() => dictionary.TryAdd(1, 10), () => enumerator.MoveNext()); break;
#if NET10_0_OR_GREATER
            case "a write through a lookup and a read":
                var names = new ConcurrentDictionary<string, int>();
                Run(() => names.GetAlternateLookup<ReadOnlySpan<char>>().TryAdd("x", 1), () => names.ContainsKey("x"));
                break;
#endif
            case "two reads": Run(() => dictionary.ContainsKey(1), () => dictionary.TryGetValue(1, out _)); break;
            case "different dictionaries": Run(() => dictionary.TryAdd(1, 10), () => other.TryAdd(1, 10)); break;
            default: throw new ArgumentOutOfRangeException(nameof(calls), calls, null);
        }
    }

    /// <summary>The replacements of these methods do the same as those of .NET.</summary>
    public static void CallsFactories()
    {
        var names = new ConcurrentDictionary<string, string>();
        Expect(names.GetOrAdd("a", key => key + 1) == "a1", "GetOrAdd");
        Expect(names.GetOrAdd("a", _ => throw new InvalidOperationException()) == "a1", "GetOrAdd without a call");
        Expect(names.GetOrAdd("b", (key, number) => key + number, 2) == "b2", "GetOrAdd with an argument");
        Expect(names.AddOrUpdate("b", "x", (key, old) => old + key) == "b2b", "AddOrUpdate that updates");
        Expect(names.AddOrUpdate("c", "x", (_, _) => throw new InvalidOperationException()) == "x", "AddOrUpdate that adds");
        Expect(names.AddOrUpdate("d", key => key + 4, (_, old) => old) == "d4", "AddOrUpdate with two factories");
        Expect(names.AddOrUpdate("d", (key, _) => key, (_, old, number) => old + number, 5) == "d45",
            "AddOrUpdate with an argument");
        Expect(string.Join(" ", names.OrderBy(name => name.Key).Select(name => name.Value)) == "a1 b2b x d45", "content");

        Throws<InvalidOperationException>(() => names.GetOrAdd("e", _ => throw new InvalidOperationException()));
        Expect(!names.ContainsKey("e"), "A factory that fails adds nothing.");
        // It may add the key itself.
        Expect(names.GetOrAdd("e", key => names.GetOrAdd(key, "first") + "second") == "first", "recursive");
        Throws<ArgumentNullException>(() => names.GetOrAdd(null!, key => key));
        Throws<ArgumentNullException>(() => names.GetOrAdd("a", (Func<string, string>)null!));
        Throws<ArgumentNullException>(() => names.AddOrUpdate("a", (Func<string, string>)null!, (_, old) => old));
        Throws<ArgumentNullException>(() => names.AddOrUpdate("a", "x", null!));
        Throws<NullReferenceException>(() => ((ConcurrentDictionary<string, string>)null!).GetOrAdd("a", key => key));
    }

    // -----------------------------------------------------------------
    // Scheduling points
    // -----------------------------------------------------------------

    /// <summary>Whoever gets the object might share it with others.</summary>
    private static T Share<T>(T value) => value;

    public static void UsesASharedCollection(string how)
    {
        var list = Share(new List<int> { 1, 2, 3 });
        var other = Share(new List<int> { 4 });
        var dictionary = Share(new ConcurrentDictionary<int, int> { [1] = 10 });
        var numbers = Share(new[] { 1, 2, 3 });
        switch (how)
        {
            case "Add": list.Add(4); break;
            case "Count": Expect(list.Count == 3, how); break;
            case "elements": list[0] = list[1]; break;
            case "foreach":
                foreach (var number in list)
                {
                    Expect(number > 0, how);
                }
                break;
            case "foreach over an interface": ReadAll(list); break;
            case "foreach over a query": ReadAll(list.Where(number => number > 0)); break;
            case "foreach over an ordered query": ReadAll(list.OrderBy(number => number)); break;
            case "foreach over a query of an array": ReadAll(numbers.Where(number => number > 0)); break;
            case "foreach over groups":
                foreach (var group in list.GroupBy(number => number % 2))
                {
                    Expect(group.Any(), how);
                }
                break;
            case "query": Expect(list.Where(n => n > 1).Select(n => n + 1).ToList().Count == 2, how); break;
            case "query that nobody reads": Expect(list.Where(number => number > 1) != null, how); break;
            case "query over two lists": Expect(list.Concat(other).Count() == 4, how); break;
            case "query over the same list twice": Expect(list.Concat(list).Sum() == 12, how); break;
            case "query over a shared query": Expect(Share(list.Skip(1)).Zip(other).First() == (2, 4), how); break;
            case "argument": other.AddRange(list); break;
            case "argument of a constructor": Expect(new HashSet<int>(list).Count == 3, how); break;
            case "argument of a method of .NET": Expect(string.Join("", list) == "123", how); break;
            case "argument of another project": Expect(Statistics.Sum(list) == 6, how); break;
            case "part of a list": Expect(list.GetRange(1, 2).Sum() == 5, how); break;
            case "wrapper": Expect(new ReadOnlyCollection<int>(list)[0] == 1, how); break;
            case "copy": Expect(new Dictionary<int, int>(dictionary).Keys.Count == 1, how); break;
            case "GetOrAdd": Expect(dictionary.GetOrAdd(2, 20) == 20, how); break;
            case "GetOrAdd with a factory": Expect(dictionary.GetOrAdd(2, key => key * 10) == 20, how); break;
            case "GetOrAdd with a factory it does not need": Expect(dictionary.GetOrAdd(1, key => key) == 10, how); break;
            case "AddOrUpdate": Expect(dictionary.AddOrUpdate(1, 0, (_, old) => old + 1) == 11, how); break;
            case "delegate":
                new List<int> { 4, 5 }.ForEach(list.Add);
                Expect((Action<int>)list.Add == list.Add, "Whoever removes a handler from an event relies on this.");
                break;
            case "delegate of an interface":
                Action<int> add = Share<ICollection<int>>(list).Add;
                add(4);
                break;
            case "delegate of a covariant interface":
                Func<IEnumerator<int>> enumerate = Share<IEnumerable<int>>(list).GetEnumerator;
                Expect(enumerate() != null, how);
                break;
            case "delegate of a generic method":
                Func<Converter<int, string>, List<string>> convert = list.ConvertAll;
                Expect(string.Join("", convert(number => $"{number}")) == "123", how);
                break;
            case "delegate of a method with a constraint":
                var objects = Share(ImmutableArray.CreateBuilder<object>());
                Action<string[]> addStrings = objects.AddRange;
                addStrings(new[] { "a", "b" });
                Expect(objects.Count == 2, how);
                break;
            case "delegate of a struct": // Fray does not notice what it does.
                Func<bool> next = list.GetEnumerator().MoveNext;
                Expect(next() && next() && next() && !next(), how);
                break;
            case "whole array": Expect(Array.IndexOf(numbers, 2) == 1, how); break;
            case "array as an argument": Expect(string.Join("", numbers) == "123", how); break;
            case "array as an argument of the test": Expect(LengthOf(numbers) == 3, how); break;
            case "array as an argument of another project": Expect(Statistics.Sum(numbers) == 6, how); break;
            case "length of an array": Expect(numbers.Length == 3 && numbers.GetLength(0) == 3, how); break;
            case "span of an array": Expect(numbers.AsSpan().Length == 3, how); break;
            case "comparer": Expect(Share(new Dictionary<int, int>()).Comparer != null, how); break;
            case "immutable list":
                var immutable = Share(ImmutableList.Create(1));
                Expect(immutable.Add(2).Contains(2) && string.Join("", immutable) == "1", how);
                break;
            case "frozen set": Expect(string.Join("", Share(new[] { 1 }.ToFrozenSet())) == "1", how); break;
            case "text": Expect(Share("text").Contains('x') && string.Concat(Share("a").Append('b')) == "ab", how); break;
            case "class of the test": Expect(Share<IReadOnlyCollection<int>>(new Nothing()).Count == 0, how); break;
            case "class of another project": Share<ICollection<int>>(new LockedNumbers()).Add(1); break;
            case "null":
                Throws<NullReferenceException>(() => Share<List<int>>(null!).Add(1));
                Throws<ArgumentNullException>(() => new List<int>(Share<List<int>>(null!)));
                break;
#if NET10_0_OR_GREATER
            case "lookup":
                var ids = Share(new ConcurrentDictionary<string, int>());
                Expect(ids.GetAlternateLookup<ReadOnlySpan<char>>().TryAdd("x", 1), how);
                break;
            case "delegate with a span":
                GetOrAddLength getOrAdd = Share(new ConcurrentDictionary<string, int>()).GetOrAdd;
                Expect(getOrAdd("a", (_, text) => text.Length, "abc") == 3, how);
                break;
#endif
            default: throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

#if NET10_0_OR_GREATER
    private delegate int GetOrAddLength(string key, Func<string, ReadOnlySpan<char>, int> factory, ReadOnlySpan<char> text);
#endif

    private static int LengthOf(int[] numbers) => numbers.Length;

    private static void ReadAll(IEnumerable<int> numbers)
    {
        foreach (var number in numbers)
        {
            Expect(number > 0, "number");
        }
    }

    private sealed class Nothing : IReadOnlyCollection<int>
    {
        public int Count => 0;

        public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Nobody else knows the collections.</summary>
    public static void UsesItsOwnCollection(string kind)
    {
        switch (kind)
        {
            case "list":
                var list = new List<int> { 5 };
                for (var i = 0; i < 50; i++)
                {
                    list.Add(i);
                    list[i] += 1;
                }
                list.Sort();
                foreach (var number in list)
                {
                    Expect(number >= 0, "number");
                }
                Expect(list.Count == 51 && list.ToArray().Length == 51 && list.Contains(6), "list");
                break;
            case "dictionary":
                var dictionary = new Dictionary<string, int> { ["a"] = 1 };
                dictionary["b"] = 2;
                foreach (var (key, value) in dictionary)
                {
                    Expect(key.Length == 1 && value > 0, "pair");
                }
                foreach (var key in dictionary.Keys)
                {
                    Expect(dictionary.TryGetValue(key, out var value) && value > 0, "key");
                }
                Expect(dictionary.Values.Sum() == 3, "dictionary");
                break;
            case "queries":
                var numbers = Enumerable.Range(1, 10).ToList();
                var even = numbers.Where(number => number % 2 == 0);
                foreach (var number in even.Select(number => number / 2))
                {
                    Expect(number <= 5, "number");
                }
                Expect(even.Count() == 5 && numbers.GetRange(0, 2).Sum() == 3, "queries");
                break;
            case "enumerator":
                using (var enumerator = new List<int> { 1, 2 }.GetEnumerator())
                {
                    Expect(enumerator.MoveNext() && enumerator.MoveNext() && enumerator.Current == 2, "enumerator");
                }
                break;
            case "enumerator of an array":
                var elements = new[] { 1, 2 }.GetEnumerator();
                Expect(elements.MoveNext() && elements.MoveNext() && !elements.MoveNext(), "elements");
                break;
            case "wrapper":
                var inner = new List<int> { 1 };
                var wrapper = new ReadOnlyCollection<int>(inner);
                inner.Add(2);
                Expect(wrapper.Count == 2 && wrapper[1] == 2 && inner.AsReadOnly().Contains(2), "wrapper");
                break;
            case "result":
                Create();
                break;
            case "field of a new object":
                _ = new Filled();
                break;
            case "null at first":
                List<int>? late = null;
                late ??= new List<int>();
                late.Add(1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private sealed class Filled
    {
        private readonly List<int> _items = new();

        public Filled()
        {
            _items.Add(1);
            foreach (var item in _items)
            {
                Expect(item == 1, "item");
            }
        }
    }

    /// <summary>
    /// Adds an element to its own list, which others might know by then: they could have given
    /// it to another thread. Every lambda is a method of its own.
    /// </summary>
    public static void AddsToAListThatItPassedOn(string how)
    {
        Action add = how switch
        {
            "to a method" => () =>
            {
                var list = new List<int>();
                Share(list);
                list.Add(1);
            },
            "to a method if it is empty" => () =>
            {
                var list = new List<int>();
                Share(list.Count == 0 ? list : new List<int>());
                list.Add(1);
            },
            "through another variable" => () =>
            {
                List<int>? last = null;
                var list = new List<int>();
                Share(list);
                for (var i = 0; i < 2; i++)
                {
                    last?.Add(1);
                    last = list;
                }
            },
            "by reference" => () =>
            {
                var list = new List<int>();
                Replace(ref list);
                list.Add(1);
            },
            "in another list" => () =>
            {
                var list = new List<int>();
                Share(new List<List<int>> { list });
                list.Add(1);
            },
            "in an array" => () =>
            {
                var list = new List<int>();
                Share(new[] { list });
                list.Add(1);
            },
            "in a tuple" => () =>
            {
                var list = new List<int>();
                Share((list, 1));
                list.Add(1);
            },
            "in a wrapper" => () =>
            {
                var list = new List<int>();
                Share(list.AsReadOnly());
                list.Add(1);
            },
            "in a query" => () =>
            {
                var list = new List<int>();
                Share(list.Where(number => number > 0));
                list.Add(1);
            },
            "with an enumerator" => () =>
            {
                var list = new List<int>();
                try
                {
                    Share<IEnumerator>(list.GetEnumerator());
                }
                finally
                {
                    list.Add(1);
                }
            },
            "with one of its methods" => () =>
            {
                var list = new List<int>();
                Share<Action<int>>(list.Add);
                list.Add(1);
            },
            "from a method" => () =>
            {
                var list = Create();
                list.Add(1);
            },
            "from a method or new" => () =>
            {
                var list = Environment.ProcessorCount < 0 ? new List<int>() : Create();
                list.Add(1);
            },
            "not at all" => () =>
            {
                var list = new List<int>();
                list.Add(1);
            },
            _ => throw new ArgumentOutOfRangeException(nameof(how), how, null),
        };
        add();
    }

    private static List<int> Create()
    {
        var list = new List<int>();
        list.Add(1);
        return list;
    }

    private static void Replace<T>(ref T value) => value = Share(value);
}
