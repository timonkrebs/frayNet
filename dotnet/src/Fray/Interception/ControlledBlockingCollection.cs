using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="BlockingCollection{T}"/>, used by the
/// IL rewriter. The real collection contains the items, but it never blocks: the
/// threads wait in the model until they can try again.
/// </summary>
[Replaces(typeof(BlockingCollection<>))]
public static class ControlledBlockingCollection
{
    private sealed class Model
    {
        /// <summary>The threads that wait for an item or for room, or have been woken but have not tried again yet.</summary>
        public readonly List<ThreadContext> Waiting = new();

        /// <summary>
        /// How many threads are just adding something. The code for that can belong to the
        /// test. Nobody can complete the collection meanwhile.
        /// </summary>
        public int Adding;
    }

    private static Model GetModel(RunContext runContext, object collection) =>
        runContext.StateOf(collection, () => new Model());

    /// <summary>Repeats the attempt whenever one of the collections has changed.</summary>
    private static bool WaitUntil(RunContext runContext, IReadOnlyList<object> collections, Func<bool> attempt,
        long blockedUntil, CancellationToken cancellationToken = default)
    {
        var thread = FrayRuntime.CurrentThreadContext!;
        List<Model> models;
        using (RunContext.BeginCall())
        {
            models = collections.Select(collection => GetModel(runContext, collection)).ToList();
            models.ForEach(model => model.Waiting.Add(thread));
        }
        try
        {
            // The code of the collections can belong to the test.
            return runContext.WaitUntil(collections[0], ResourceType.BlockingCollection, attempt, blockedUntil,
                cancellationToken, callsTest: true);
        }
        finally
        {
            using var call = RunContext.BeginCall();
            models.ForEach(model => model.Waiting.Remove(thread));
        }
    }

    private static void WakeWaiting(RunContext runContext, object collection)
    {
        using var call = RunContext.BeginCall();
        foreach (var thread in GetModel(runContext, collection).Waiting)
        {
            runContext.Wake(thread);
        }
    }

    // -----------------------------------------------------------------
    // Add
    // -----------------------------------------------------------------

    public static void Add<T>(BlockingCollection<T> collection, T item) =>
        TryAdd(collection, item, Timeout.Infinite, CancellationToken.None);

    public static void Add<T>(BlockingCollection<T> collection, T item, CancellationToken cancellationToken) =>
        TryAdd(collection, item, Timeout.Infinite, cancellationToken);

    public static bool TryAdd<T>(BlockingCollection<T> collection, T item) =>
        TryAdd(collection, item, 0, CancellationToken.None);

    public static bool TryAdd<T>(BlockingCollection<T> collection, T item, TimeSpan timeout) =>
        TryAdd(collection, item, timeout.ToMilliseconds(), CancellationToken.None);

    public static bool TryAdd<T>(BlockingCollection<T> collection, T item, int millisecondsTimeout) =>
        TryAdd(collection, item, millisecondsTimeout, CancellationToken.None);

    public static bool TryAdd<T>(BlockingCollection<T> collection, T item, int millisecondsTimeout,
        CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return UncontrolledCode.Signal(() => collection.TryAdd(item, millisecondsTimeout, cancellationToken));
        }
        using var limit = runContext.LimitWait(millisecondsTimeout);
        runContext.BeforeObjectOperation(collection, MemoryOpType.MemoryWrite);
        var waits = false;
        var collections = new[] { collection };
        return TryAddToAny(runContext, collections, () =>
        {
            if (waits && !cancellationToken.IsCancellationRequested && collection.IsAddingCompleted)
            {
                throw new InvalidOperationException(
                    "CompleteAdding may not be used concurrently with additions to the collection.");
            }
            waits = true;
            return Add(runContext, collections, () => collection.TryAdd(item, 0, cancellationToken) ? 0 : -1);
        }, limit.Deadline, cancellationToken) == 0;
    }

    public static int AddToAny<T>(BlockingCollection<T>[] collections, T item) =>
        TryAddToAny(collections, item, Timeout.Infinite, CancellationToken.None);

    public static int AddToAny<T>(BlockingCollection<T>[] collections, T item, CancellationToken cancellationToken) =>
        TryAddToAny(collections, item, Timeout.Infinite, cancellationToken);

    public static int TryAddToAny<T>(BlockingCollection<T>[] collections, T item) =>
        TryAddToAny(collections, item, 0, CancellationToken.None);

    public static int TryAddToAny<T>(BlockingCollection<T>[] collections, T item, TimeSpan timeout) =>
        TryAddToAny(collections, item, timeout.ToMilliseconds(), CancellationToken.None);

    public static int TryAddToAny<T>(BlockingCollection<T>[] collections, T item, int millisecondsTimeout) =>
        TryAddToAny(collections, item, millisecondsTimeout, CancellationToken.None);

    public static int TryAddToAny<T>(BlockingCollection<T>[] collections, T item, int millisecondsTimeout,
        CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || !AreValid(collections))
        {
            return UncontrolledCode.Signal(() =>
                BlockingCollection<T>.TryAddToAny(collections, item, millisecondsTimeout, cancellationToken));
        }
        using var limit = runContext.LimitWait(millisecondsTimeout);
        BeforeOperation(runContext, collections);
        var waits = false;
        return TryAddToAny(runContext, collections, () =>
        {
            var usable = waits ? WithoutDisposed(collections) : collections;
            if (!waits && !collections.Any(IsDisposed) &&
                collections.All(collection => !collection.IsAddingCompleted && collection.BoundedCapacity >= 0))
            {
                // Now that .NET has checked all of them, it asks each one how to wait for room. That fails if somebody
                // has disposed of it by then.
                BeforeOperation(runContext, collections);
                if (collections.Any(IsDisposed))
                {
                    throw new ObjectDisposedException(typeof(SemaphoreSlim).FullName);
                }
                waits = true;
            }
            if (waits)
            {
                // From now on, .NET prefers this to everything else.
                cancellationToken.ThrowIfCancellationRequested();
            }
            while (FindRoom(usable) is { } index)
            {
                // .NET only adds the item now. Others may already have used the room, or completed the collection.
                BeforeOperation(runContext, collections);
                if (Add(runContext, new[] { usable[index] }, () => usable[index].TryAdd(item) ? index : -1) >= 0)
                {
                    return Array.IndexOf(collections, usable[index]);
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
            // If one of the others is completed, that is what matters.
            var decisive = usable.Any(IsAddingCompleted) ? usable : collections;
            return Add(runContext, collections,
                () => BlockingCollection<T>.TryAddToAny(decisive, item, 0, cancellationToken));
        }, limit.Deadline, cancellationToken);
    }

    /// <summary>
    /// Returns the index of the collection that gets the next item. Null if there is no room, or if .NET rejects
    /// the item.
    /// </summary>
    private static int? FindRoom<T>(BlockingCollection<T>[] collections)
    {
        if (collections.Any(collection => IsDisposed(collection) || collection.IsAddingCompleted))
        {
            return null;
        }
        var index = Array.FindIndex(collections, collection => collection.BoundedCapacity < 0);
        index = index >= 0 ? index
            : Array.FindIndex(collections, collection => collection.Count < collection.BoundedCapacity);
        return index >= 0 ? index : null;
    }

    /// <param name="add">Returns the index of the collection that has got the item, or -1.</param>
    private static int TryAddToAny<T>(RunContext runContext, BlockingCollection<T>[] collections, Func<int> add,
        long blockedUntil, CancellationToken cancellationToken)
    {
        var index = -1;
        WaitUntil(runContext, collections, () => (index = add()) >= 0, blockedUntil, cancellationToken);
        if (index >= 0)
        {
            WakeWaiting(runContext, collections[index]);
        }
        return index;
    }

    private static int Add<T>(RunContext runContext, BlockingCollection<T>[] collections, Func<int> add)
    {
        using (RunContext.BeginCall())
        {
            foreach (var collection in collections)
            {
                GetModel(runContext, collection).Adding++;
            }
        }
        try
        {
            return add();
        }
        finally
        {
            using var call = RunContext.BeginCall();
            foreach (var collection in collections)
            {
                var model = GetModel(runContext, collection);
                if (--model.Adding == 0)
                {
                    runContext.Wake(model);
                }
            }
        }
    }

    public static void CompleteAdding<T>(BlockingCollection<T> collection)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            UncontrolledCode.Signal(() =>
            {
                collection.CompleteAdding();
                return true;
            });
            return;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(collection, MemoryOpType.MemoryWrite);
        var model = GetModel(runContext, collection);
        runContext.WaitUntil(model, ResourceType.BlockingCollection, () => model.Adding == 0);
        collection.CompleteAdding();
        WakeWaiting(runContext, collection);
    }

    // -----------------------------------------------------------------
    // Take
    // -----------------------------------------------------------------

    public static T Take<T>(BlockingCollection<T> collection) => Take(collection, CancellationToken.None);

    public static T Take<T>(BlockingCollection<T> collection, CancellationToken cancellationToken) =>
        FrayRuntime.ControlledContext() != null &&
        TryTake(collection, out var item, Timeout.Infinite, cancellationToken)
            ? item
            // Throws under Fray, because the collection is completed.
            : collection.Take(cancellationToken);

    public static bool TryTake<T>(BlockingCollection<T> collection, [MaybeNullWhen(false)] out T item) =>
        TryTake(collection, out item, 0, CancellationToken.None);

    public static bool TryTake<T>(BlockingCollection<T> collection, [MaybeNullWhen(false)] out T item,
        TimeSpan timeout) =>
        TryTake(collection, out item, timeout.ToMilliseconds(), CancellationToken.None);

    public static bool TryTake<T>(BlockingCollection<T> collection, [MaybeNullWhen(false)] out T item,
        int millisecondsTimeout) =>
        TryTake(collection, out item, millisecondsTimeout, CancellationToken.None);

    public static bool TryTake<T>(BlockingCollection<T> collection, [MaybeNullWhen(false)] out T item,
        int millisecondsTimeout, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return collection.TryTake(out item, millisecondsTimeout, cancellationToken);
        }
        using var limit = runContext.LimitWait(millisecondsTimeout);
        runContext.BeforeObjectOperation(collection, MemoryOpType.MemoryWrite);
        return TryTakeFromAny(runContext, new[] { collection },
            () => (collection.TryTake(out var taken, 0, cancellationToken) ? 0 : -1, taken), out item, limit.Deadline,
            cancellationToken) == 0;
    }

    public static int TakeFromAny<T>(BlockingCollection<T>[] collections, out T? item) =>
        TakeFromAny(collections, out item, CancellationToken.None);

    public static int TakeFromAny<T>(BlockingCollection<T>[] collections, out T? item,
        CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() != null &&
            TryTakeFromAny(collections, out item, Timeout.Infinite, cancellationToken) is >= 0 and var index)
        {
            return index;
        }
        // Throws under Fray, because all of the collections are completed.
        return BlockingCollection<T>.TakeFromAny(collections, out item, cancellationToken);
    }

    public static int TryTakeFromAny<T>(BlockingCollection<T>[] collections, out T? item) =>
        TryTakeFromAny(collections, out item, 0, CancellationToken.None);

    public static int TryTakeFromAny<T>(BlockingCollection<T>[] collections, out T? item, TimeSpan timeout) =>
        TryTakeFromAny(collections, out item, timeout.ToMilliseconds(), CancellationToken.None);

    public static int TryTakeFromAny<T>(BlockingCollection<T>[] collections, out T? item, int millisecondsTimeout) =>
        TryTakeFromAny(collections, out item, millisecondsTimeout, CancellationToken.None);

    public static int TryTakeFromAny<T>(BlockingCollection<T>[] collections, out T? item, int millisecondsTimeout,
        CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || !AreValid(collections))
        {
            return BlockingCollection<T>.TryTakeFromAny(collections, out item, millisecondsTimeout, cancellationToken);
        }
        using var limit = runContext.LimitWait(millisecondsTimeout);
        runContext.BeforeObjectOperation(collections[0], MemoryOpType.MemoryWrite);
        var waits = false;
        return TryTakeFromAny(runContext, collections, () =>
        {
            var usable = WithoutDisposed(collections);
            if (waits)
            {
                // Now .NET prefers this to everything else.
                cancellationToken.ThrowIfCancellationRequested();
            }
            else if (usable.Length < collections.Length ||
                (Environment.Version.Major >= 11 && cancellationToken.IsCancellationRequested))
            {
                // Throws, because .NET checks this first.
                return (BlockingCollection<T>.TryTakeFromAny(collections, out var none, 0, cancellationToken), none);
            }
            else
            {
                waits = true;
                // .NET looks at one after the other. Meanwhile, an earlier one can get an item.
                for (var i = 0; i < collections.Length; i++)
                {
                    if (i > 0)
                    {
                        runContext.BeforeObjectOperation(collections[i], MemoryOpType.MemoryWrite);
                    }
                    if (collections[i].TryTake(out var first))
                    {
                        return (i, first);
                    }
                }
                ThrowIfDisposed(collections);
            }
            while (Array.Find(usable, collection => collection.Count > 0) is { } found)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // .NET only takes the item now. Others may be faster.
                runContext.BeforeObjectOperation(found, MemoryOpType.MemoryWrite);
                if (found.TryTake(out var next))
                {
                    return (Array.IndexOf(collections, found), next);
                }
                ThrowIfDisposed(collections);
                usable = collections;
            }
            ThrowIfDisposed(collections);
            return (-1, default);
        }, out item, limit.Deadline, cancellationToken);
    }

    /// <param name="take">Returns the index of the collection that contained the item, or -1.</param>
    private static int TryTakeFromAny<T>(RunContext runContext, BlockingCollection<T>[] collections,
        Func<(int Index, T? Item)> take, [MaybeNull] out T item, long blockedUntil, CancellationToken cancellationToken)
    {
        (int Index, T? Item) taken = (-1, default);
        WaitUntil(runContext, collections,
            () => (taken = take()).Index >= 0 || collections.All(collection => collection.IsCompleted), blockedUntil,
            cancellationToken);
        if (taken.Index >= 0)
        {
            // There is room for another one now, or this was the last one.
            WakeWaiting(runContext, collections[taken.Index]);
        }
        item = taken.Item;
        return taken.Index;
    }

    public static IEnumerable<T> GetConsumingEnumerable<T>(BlockingCollection<T> collection) =>
        GetConsumingEnumerable(collection, CancellationToken.None);

    public static IEnumerable<T> GetConsumingEnumerable<T>(BlockingCollection<T> collection,
        CancellationToken cancellationToken)
    {
        if (IsCompletedAlready(collection))
        {
            yield break;
        }
        while (TryTake(collection, out var item, Timeout.Infinite, cancellationToken))
        {
            yield return item;
        }
    }

    private static bool IsCompletedAlready<T>(BlockingCollection<T> collection)
    {
        using var call = RunContext.BeginCall();
        return collection.IsCompleted;
    }

    // -----------------------------------------------------------------
    // Several collections
    // -----------------------------------------------------------------

    /// <summary>
    /// .NET rejects the others at once. It waits for a handle of each collection and one more, but not for more than
    /// 64 handles, or 63 in a single-threaded apartment.
    /// </summary>
    private static bool AreValid<T>(BlockingCollection<T>[] collections) =>
        collections is { Length: > 0 } && Array.IndexOf(collections, null) < 0 &&
        collections.Length <= (ControlledWaitHandle.IsInSingleThreadedApartment ? 62 : 63);

    /// <summary>
    /// Nobody may dispose of a collection while others use it. But once a thread waits for several of
    /// them, .NET only notices that if none of the others is of any use.
    /// </summary>
    private static BlockingCollection<T>[] WithoutDisposed<T>(BlockingCollection<T>[] collections) =>
        Array.FindAll(collections, collection => !IsDisposed(collection));

    private static bool IsDisposed<T>(BlockingCollection<T> collection)
    {
        try
        {
            _ = collection.IsAddingCompleted;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static void ThrowIfDisposed<T>(BlockingCollection<T>[] collections)
    {
        foreach (var collection in collections)
        {
            _ = collection.IsCompleted;
        }
    }

    private static bool IsAddingCompleted<T>(BlockingCollection<T> collection) =>
        !IsDisposed(collection) && collection.IsAddingCompleted;

    private static void BeforeOperation<T>(RunContext runContext, BlockingCollection<T>[] collections) =>
        runContext.BeforeObjectOperation(collections[0], MemoryOpType.MemoryWrite, collections[1..]);

    // -----------------------------------------------------------------
    // State
    // -----------------------------------------------------------------

    public static bool GetIsCompleted<T>(BlockingCollection<T> collection) =>
        Read(collection, () => collection.IsCompleted);

    public static bool GetIsAddingCompleted<T>(BlockingCollection<T> collection) =>
        Read(collection, () => collection.IsAddingCompleted);

    public static int GetCount<T>(BlockingCollection<T> collection) => Read(collection, () => collection.Count);

    public static T[] ToArray<T>(BlockingCollection<T> collection) => Read(collection, collection.ToArray);

    public static void CopyTo<T>(BlockingCollection<T> collection, T[] array, int index) => Read(collection, () =>
    {
        collection.CopyTo(array, index);
        return true;
    });

    private static TResult Read<T, TResult>(BlockingCollection<T> collection, Func<TResult> read)
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.BeforeObjectOperation(collection, MemoryOpType.MemoryRead);
            // A loop may wait for something else.
            runContext.Polled(false);
        }
        return read();
    }
}
