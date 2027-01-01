using System.Collections;
using System.Collections.Concurrent;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that passes items on with a <see cref="BlockingCollection{T}"/>.</summary>
public static class BlockingCollectionTargets
{
    private static readonly CancellationToken Canceled = new(canceled: true);

    /// <summary>Its lock belongs to the test, so that threads can be interrupted in there.</summary>
    private sealed class LockedStack : IProducerConsumerCollection<int>
    {
        private readonly object _lock = new();
        private readonly List<int> _items = new();

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _items.Count;
                }
            }
        }

        public bool TryAdd(int item)
        {
            lock (_lock)
            {
                if (item < 0)
                {
                    throw new ArgumentException("It must not be negative.");
                }
                _items.Add(item);
                return true;
            }
        }

        public bool TryTake(out int item)
        {
            lock (_lock)
            {
                item = _items.Count > 0 ? _items[^1] : 0;
                if (_items.Count == 0)
                {
                    return false;
                }
                _items.RemoveAt(_items.Count - 1);
                return true;
            }
        }

        public int[] ToArray()
        {
            lock (_lock)
            {
                return _items.ToArray();
            }
        }

        public void CopyTo(int[] array, int index) => ToArray().CopyTo(array, index);

        public IEnumerator<int> GetEnumerator() => ((IEnumerable<int>)ToArray()).GetEnumerator();

        bool ICollection.IsSynchronized => false;

        object ICollection.SyncRoot => _lock;

        void ICollection.CopyTo(Array array, int index) => ToArray().CopyTo(array, index);

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // -----------------------------------------------------------------
    // Producers and consumers
    // -----------------------------------------------------------------

    public static void EveryItemArrivesOnce() => PassOn(new BlockingCollection<int>());

    public static void EveryItemArrivesOnceThroughABottleneck() => PassOn(new BlockingCollection<int>(1));

    public static void EveryItemArrivesOnceThroughOwnCode() => PassOn(new BlockingCollection<int>(new LockedStack(), 1));

    private static void PassOn(BlockingCollection<int> items)
    {
        int produced = 0, sum = 0;
        void Produce(int first)
        {
            items.Add(first);
            Expect(items.TryAdd(first + 1, Timeout.Infinite), "Gave up.");
            if (Interlocked.Increment(ref produced) == 2)
            {
                items.CompleteAdding();
            }
        }

        Run(
            () => Produce(1),
            () => Produce(10),
            () =>
            {
                foreach (var item in items.GetConsumingEnumerable())
                {
                    Interlocked.Add(ref sum, item);
                }
            },
            () =>
            {
                while (items.TryTake(out var item, Timeout.Infinite))
                {
                    Interlocked.Add(ref sum, item);
                }
            });
        Expect(sum == 24, $"Wrong sum: {sum}.");
        Expect(items is { IsCompleted: true, IsAddingCompleted: true, Count: 0 }, "It is not completed.");
        Expect(!items.GetConsumingEnumerable().Any(), "There is still an item.");
    }

    public static void KeepsTheOrder()
    {
        using var queue = new BlockingCollection<int>(2);
        using var stack = new BlockingCollection<int>(new ConcurrentStack<int>());
        Run(
            () =>
            {
                for (var i = 0; i < 4; i++)
                {
                    queue.Add(i);
                }
                queue.CompleteAdding();
            },
            () =>
            {
                Expect(queue.Take() == 0, "This is not the first one.");
                Expect(queue.GetConsumingEnumerable().SequenceEqual(new[] { 1, 2, 3 }), "Wrong order.");
            });
        stack.Add(1);
        stack.Add(2);
        Expect(stack.ToArray().SequenceEqual(new[] { 2, 1 }) && stack.SequenceEqual(new[] { 2, 1 }), "Wrong order.");
        var copy = new int[3];
        stack.CopyTo(copy, 1);
        Expect(copy.SequenceEqual(new[] { 0, 2, 1 }) && stack.Take() == 2, "Wrong order.");
    }

    // -----------------------------------------------------------------
    // Waiting
    // -----------------------------------------------------------------

    public static void EveryKindOfWaitEnds()
    {
        using var source = new CancellationTokenSource();
        using var empty = new BlockingCollection<int>();
        using var full = new BlockingCollection<int>(1) { 1 };
        var soon = TimeSpan.FromMilliseconds(5);
        Expect(!empty.TryTake(out _) && !empty.TryTake(out _, 5) && !empty.TryTake(out _, soon) &&
            !empty.TryTake(out _, 5, source.Token), "There is nothing to take.");
        Expect(!full.TryAdd(2) && !full.TryAdd(2, 5) && !full.TryAdd(2, soon) && !full.TryAdd(2, 5, source.Token),
            "There is no room.");
        Run(
            () => Throws<OperationCanceledException>(() => empty.Take(source.Token)),
            () => Throws<OperationCanceledException>(() => full.Add(2, source.Token)),
            () => Throws<OperationCanceledException>(() => empty.GetConsumingEnumerable(source.Token).Count()),
            () => Throws<OperationCanceledException>(() => BlockingCollection<int>.TakeFromAny(new[] { empty }, out _, source.Token)),
            source.Cancel);
        Run(
            () => Throws<InvalidOperationException>(() => empty.Take()),
            () => Expect(!empty.TryTake(out _, 60_000), "There is nothing to take."),
            () => Expect(!empty.GetConsumingEnumerable().Any(), "There is nothing to take."),
            empty.CompleteAdding);
        Run(
            () => Throws<InvalidOperationException>(() => full.Add(2)),
            () => Throws<ArgumentException>(() => BlockingCollection<int>.AddToAny(new[] { full }, 2)),
            full.CompleteAdding);
        Expect(full.Take() == 1 && full.IsCompleted, "It was not completed.");
    }

    public static void AWaitingThreadHearsOfTheEnd()
    {
        using var full = new BlockingCollection<int>(1) { 1 };
        Run(
            () =>
            {
                var failure = Throws<InvalidOperationException>(() => full.Add(2));
                Expect(failure.Message.StartsWith("CompleteAdding may not be used concurrently"), failure.Message);
            },
            () =>
            {
                Thread.Sleep(1000);
                full.CompleteAdding();
            });
        var failure = Throws<InvalidOperationException>(() => full.Add(2));
        Expect(failure.Message.StartsWith("The collection has been marked as complete"), failure.Message);

        // If the thread has been canceled before, this is what matters.
        using var other = new BlockingCollection<int>(1) { 1 };
        using var source = new CancellationTokenSource();
        Run(
            () => Throws<OperationCanceledException>(() => other.Add(2, source.Token)),
            () =>
            {
                source.Cancel();
                other.CompleteAdding();
            });
    }

    public static void TakesWhateverComesFirst()
    {
        var both = new[] { new BlockingCollection<string>(1), new BlockingCollection<string>(1) };
        Run(
            () => Expect(BlockingCollection<string>.AddToAny(both, "a") is 0 or 1, "Wrong index."),
            () => Expect(BlockingCollection<string>.TryAddToAny(both, "b", 60_000) is 0 or 1, "Wrong index."),
            () => Expect(BlockingCollection<string>.TryAddToAny(both, "c", TimeSpan.FromMinutes(1)) is 0 or 1, "Wrong index."),
            () =>
            {
                var taken = new HashSet<string>();
                var index = BlockingCollection<string>.TakeFromAny(both, out var item);
                Expect(index is 0 or 1 && taken.Add(item!), "Wrong item.");
                index = BlockingCollection<string>.TryTakeFromAny(both, out item, Timeout.Infinite);
                Expect(index is 0 or 1 && taken.Add(item!), "Wrong item.");
                index = BlockingCollection<string>.TryTakeFromAny(both, out item, TimeSpan.FromMinutes(1));
                Expect(index is 0 or 1 && taken.Add(item!), "Wrong item.");
            });
        Expect(BlockingCollection<string>.TryTakeFromAny(both, out _) == -1, "There is nothing left.");
        Expect(BlockingCollection<string>.TryAddToAny(both, "d") == 0 && BlockingCollection<string>.TryAddToAny(both, "e") == 1 &&
            BlockingCollection<string>.TryAddToAny(both, "f") == -1 && BlockingCollection<string>.TryAddToAny(both, "f", 5) == -1,
            "Each has room for one.");
        both[0].CompleteAdding();
        Throws<ArgumentException>(() => BlockingCollection<string>.TryAddToAny(both, "f"));
        both[1].CompleteAdding();
        Expect(BlockingCollection<string>.TryTakeFromAny(both, out var last, 5) == 0 && last == "d", "Wrong item.");
        Expect(BlockingCollection<string>.TakeFromAny(both, out last) == 1 && last == "e", "Wrong item.");
        Expect(BlockingCollection<string>.TryTakeFromAny(both, out _, Timeout.Infinite) == -1, "There is nothing left.");
        Throws<ArgumentException>(() => BlockingCollection<string>.TakeFromAny(both, out _));

        // One of them is enough.
        both[1] = new BlockingCollection<string>();
        Run(
            () => Expect(BlockingCollection<string>.TakeFromAny(both, out var item) == 1 && item == "g", "Wrong item."),
            () => both[1].Add("g"));

        // But they must all be there to begin with.
        both[1].Add("h");
        both[0].Dispose();
        Throws<ObjectDisposedException>(() => BlockingCollection<string>.AddToAny(both, "i"));
        Throws<ObjectDisposedException>(() => BlockingCollection<string>.TakeFromAny(both, out _));
        Array.Reverse(both);
        Throws<ObjectDisposedException>(() => BlockingCollection<string>.TakeFromAny(both, out _));
        Expect(both[0].Take() == "h" && both[0].Count == 0, "Nothing has happened to the other one.");
    }

    /// <summary>Returns what happens to an item that one thread wants to add.</summary>
    private static string AddWhile(ThreadStart somebodyElse, params BlockingCollection<int>[] collections)
    {
        var result = "";
        Run(
            () =>
            {
                try
                {
                    result = $"added to {BlockingCollection<int>.AddToAny(collections, 2)}";
                }
                catch (Exception e) when (IsDisposed(e))
                {
                    result = nameof(ObjectDisposedException);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException)
                {
                    result = e.GetType().Name;
                }
            },
            somebodyElse);
        return result;
    }

    /// <summary>
    /// Once in some ten thousand times, .NET only notices that when it has already got null from the semaphore of the
    /// collection instead of a handle to wait for.
    /// </summary>
    private static bool IsDisposed(Exception exception) =>
        exception is ObjectDisposedException or ArgumentNullException { ParamName: "waitHandles[0]" or "waitHandles[1]" };

    public static string SomebodyCompletesTheCollection()
    {
        using var items = new BlockingCollection<int>(1) { 1 };
        return AddWhile(() =>
        {
            items.Take();
            items.CompleteAdding();
        }, items);
    }

    public static string SomebodyCompletesACollectionWithoutALimit()
    {
        using var items = new BlockingCollection<int>();
        return AddWhile(items.CompleteAdding, items);
    }

    public static string SomebodyUsesOneAndCompletesTheOther()
    {
        using var used = new BlockingCollection<int>(1);
        using var completed = new BlockingCollection<int>(1);
        return AddWhile(() =>
        {
            used.TryAdd(1);
            completed.CompleteAdding();
        }, used, completed);
    }

    /// <summary>That is not allowed. But .NET only notices it before a thread waits.</summary>
    public static string SomebodyDisposesOfOneAndMakesRoomInTheOther()
    {
        using var full = new BlockingCollection<int>(1) { 1 };
        using var disposed = new BlockingCollection<int>(1) { 1 };
        return AddWhile(() =>
        {
            disposed.Dispose();
            full.Take();
        }, disposed, full);
    }

    public static string SomebodyDisposesOfOneAndCompletesTheOther()
    {
        using var completed = new BlockingCollection<int>(1) { 1 };
        using var disposed = new BlockingCollection<int>(1) { 1 };
        return AddWhile(() =>
        {
            disposed.Dispose();
            completed.CompleteAdding();
        }, disposed, completed);
    }

    /// <summary>Returns why the thread cannot add an item. It looks at the collection several times.</summary>
    public static string SomebodyDisposesOfTheCollection()
    {
        var items = new BlockingCollection<int>(1);
        var result = "added";
        Run(
            () =>
            {
                try
                {
                    BlockingCollection<int>.AddToAny(new[] { items }, 1);
                }
                catch (Exception e) when (IsDisposed(e))
                {
                    // Without the type of the items. .NET can also name the handle of the semaphore that it is about
                    // to wait for.
                    var name = (e as ObjectDisposedException)?.ObjectName;
                    result = name is null or "Microsoft.Win32.SafeHandles.SafeWaitHandle"
                        ? typeof(SemaphoreSlim).FullName!
                        : name.Split('`')[0];
                }
            },
            items.Dispose);
        return result;
    }

    /// <summary>Returns what a thread gets that wants to take an item.</summary>
    private static string TakeWhile(ThreadStart somebodyElse, CancellationToken cancellationToken,
        params BlockingCollection<int>[] collections)
    {
        var result = "";
        Run(
            () =>
            {
                try
                {
                    BlockingCollection<int>.TakeFromAny(collections, out var item, cancellationToken);
                    result = $"took {item}";
                }
                catch (OperationCanceledException)
                {
                    result = "canceled";
                }
                catch (Exception e) when (IsDisposed(e))
                {
                    result = nameof(ObjectDisposedException);
                }
            },
            somebodyElse);
        return result;
    }

    public static string SomebodyAddsAnItemAndCancels()
    {
        using var items = new BlockingCollection<int>();
        using var source = new CancellationTokenSource();
        return TakeWhile(() =>
        {
            items.Add(1);
            source.Cancel();
        }, source.Token, items);
    }

    /// <summary>Whoever looks at one after the other can miss that the first one got its item earlier.</summary>
    public static string SomebodyUsesOneAfterTheOther()
    {
        using var first = new BlockingCollection<int>();
        using var second = new BlockingCollection<int>();
        return TakeWhile(() =>
        {
            first.Add(1);
            second.Add(2);
        }, CancellationToken.None, first, second);
    }

    /// <summary>Whoever already waits prefers this to everything else that happens afterwards.</summary>
    /// <param name="patience">The time in milliseconds after which a thread certainly waits.</param>
    public static void ACancellationComesFirst(int patience)
    {
        foreach (var takes in new[] { true, false })
        {
            using var source = new CancellationTokenSource();
            using var one = new BlockingCollection<int>(1);
            using var other = new BlockingCollection<int>(1);
            var both = new[] { one, other };
            if (!takes)
            {
                one.Add(1);
                other.Add(2);
            }
            var result = "nothing";
            var waiting = new Thread(() =>
            {
                try
                {
                    var index = takes ? BlockingCollection<int>.TakeFromAny(both, out _, source.Token)
                        : BlockingCollection<int>.AddToAny(both, 3, source.Token);
                    result = $"used {index}";
                }
                catch (Exception e)
                {
                    result = e.GetType().Name;
                }
            });
            waiting.Start();
            Thread.Sleep(patience);
            source.Cancel();
            one.CompleteAdding();
            other.CompleteAdding();
            waiting.Join();
            Expect(result == nameof(OperationCanceledException), $"The thread got {result}.");
        }
    }

    public static string SomebodyDisposesOfOneAndUsesTheOther()
    {
        using var items = new BlockingCollection<int>();
        using var disposed = new BlockingCollection<int>();
        return TakeWhile(() =>
        {
            disposed.Dispose();
            items.Add(1);
        }, CancellationToken.None, disposed, items);
    }

    /// <summary>Whoever completes a collection waits for threads that are just adding something.</summary>
    public static void CompletingWaitsForOwnCode()
    {
        using var items = new BlockingCollection<int>(new LockedStack());
        var added = 0;
        ThreadStart Adding(Action add) => () =>
        {
            try
            {
                add();
                Interlocked.Increment(ref added);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                // It was too late, or it does not accept this.
            }
        };
        Run(
            Adding(() => items.Add(1)),
            Adding(() => items.Add(-1)),
            Adding(() => BlockingCollection<int>.AddToAny(new[] { items }, 2)),
            () =>
            {
                items.CompleteAdding();
                var count = items.Count;
                Thread.Sleep(10);
                Expect(items.Count == count, "Somebody was still adding something.");
            });
        Expect(items.Count == added, "The item is lost.");
    }

    public static void RejectsWhatDotNetRejects()
    {
        var items = new BlockingCollection<int>(3);
        var others = new[] { items, null! };
        Throws<ArgumentOutOfRangeException>(() => items.TryTake(out _, -2));
        Throws<ArgumentOutOfRangeException>(() => items.TryAdd(1, TimeSpan.FromDays(100)));
        Throws<OperationCanceledException>(() => items.Add(1, Canceled));
        Throws<OperationCanceledException>(() => items.TryTake(out _, 0, Canceled));
        Throws<OperationCanceledException>(() => items.GetConsumingEnumerable(Canceled).Any());
        Throws<ArgumentException>(() => BlockingCollection<int>.AddToAny(others, 1));
        Throws<OperationCanceledException>(() => BlockingCollection<int>.AddToAny(new[] { items }, 1, Canceled));
        Throws<ArgumentException>(() => BlockingCollection<int>.TakeFromAny(Array.Empty<BlockingCollection<int>>(), out _));
        // It could not wait for that many.
        Throws<ArgumentOutOfRangeException>(() => BlockingCollection<int>.AddToAny(Enumerable.Repeat(items, 64).ToArray(), 1));
        Expect(BlockingCollection<int>.AddToAny(Enumerable.Repeat(items, 62).ToArray(), 1) == 0, "There is room.");
        // Until .NET 11, a canceled token only matters to somebody who has to wait.
        var tookIt = false;
        try
        {
            tookIt = BlockingCollection<int>.TakeFromAny(new[] { items }, out _, Canceled) == 0;
        }
        catch (OperationCanceledException)
        {
        }
        Expect(tookIt == Environment.Version.Major < 11 && items.TryTake(out _) != tookIt, "It looks at the token too early.");
        Throws<OperationCanceledException>(() => BlockingCollection<int>.TakeFromAny(
            new[] { new BlockingCollection<int>() }, out _, Canceled));
        Throws<ArgumentNullException>(() => BlockingCollection<int>.TryTakeFromAny(null!, out _));
        items.CompleteAdding();
        items.CompleteAdding();
        Throws<InvalidOperationException>(() => items.TryAdd(1));
        Expect(!items.GetConsumingEnumerable(Canceled).Any(), "It does not have to wait.");
        items.Dispose();
        Throws<ObjectDisposedException>(() => items.TryTake(out _));
        Throws<ObjectDisposedException>(() => items.CompleteAdding());
        var failure = Throws<ObjectDisposedException>(() => BlockingCollection<int>.AddToAny(new[] { items }, 1));
        Expect(failure.ObjectName == "collections", failure.Message);
        Throws<ObjectDisposedException>(() => _ = items.Count);
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>A bug: the other thread can take the item in between.</summary>
    public static void ChecksBeforeTaking()
    {
        using var items = new BlockingCollection<int> { 1 };
        Both(() =>
        {
            if (items.Count > 0)
            {
                items.Take();
            }
        });
    }

    /// <summary>A bug: the second producer may still be at it.</summary>
    public static void TheFirstProducerCompletes()
    {
        using var items = new BlockingCollection<int>();
        Both(() =>
        {
            items.Add(1);
            items.CompleteAdding();
        });
    }
}
