using System.Runtime.CompilerServices;
using System.Threading.Channels;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code with async iterators and <c>await foreach</c>.</summary>
public static class AsyncStreamTargets
{
    private static async Task<string> TextOf<T>(IAsyncEnumerable<T> stream)
    {
        var text = "";
        await foreach (var item in stream)
        {
            text += item;
        }
        return text;
    }

    private static async IAsyncEnumerable<int> Count(int end, [EnumeratorCancellation] CancellationToken token = default)
    {
        for (var i = 1; i <= end; i++)
        {
            await Task.Delay(1, token);
            yield return i;
        }
    }

    private static async IAsyncEnumerable<int> CountAtOnce(int end)
    {
        for (var i = 1; i <= end; i++)
        {
            await Task.CompletedTask;
            yield return i;
        }
    }

    // -----------------------------------------------------------------
    // Items
    // -----------------------------------------------------------------

    public static void EveryItemArrivesInOrder()
    {
        async IAsyncEnumerable<char> Letters()
        {
            yield return 'a';
            await Task.Yield();
            yield return 'b';
            yield return await Task.Run(() => 'c');
            await Task.Delay(1).ConfigureAwait(false);
            yield return await new ValueTask<char>(Task.Run(() => 'd')).ConfigureAwait(false);
            await foreach (var number in Count(2))
            {
                yield return (char)('0' + number);
            }
            await Task.Yield();
        }

        static async Task<string> Configured(IAsyncEnumerable<char> letters)
        {
            var text = "";
            await foreach (var letter in letters.WithCancellation(new CancellationTokenSource().Token).ConfigureAwait(false))
            {
                text += letter;
            }
            return text;
        }

        Expect(TextOf(Letters()).Result == "abcd12", "Something is wrong.");
        Expect(Configured(Letters()).Result == "abcd12", "Something is wrong without a context.");
        Expect(TextOf(CountAtOnce(3)).Result == "123", "Something is wrong if it never waits.");
        Expect(TextOf(Count(0)).Result == "", "There are no items.");
    }

    /// <summary>The iterator and its caller take turns.</summary>
    public static void RunsWhenSomebodyWantsAnItem()
    {
        var steps = "";
        async IAsyncEnumerable<int> Items(bool waits)
        {
            steps += "a";
            if (waits)
            {
                await Task.Yield();
            }
            steps += "b";
            yield return 1;
            steps += "c";
            yield return 2;
            if (waits)
            {
                await Task.Yield();
            }
            steps += "d";
        }

        foreach (var waits in new[] { false, true })
        {
            steps = "";
            var items = Items(waits);
            steps += "-";
            Use(items).Wait();
            Expect(steps == "-ab1c2d.", $"The steps are {steps}.");
        }

        async Task Use(IAsyncEnumerable<int> items)
        {
            await foreach (var item in items)
            {
                steps += item;
            }
            steps += ".";
        }
    }

    private sealed class Tree<T>
    {
        private readonly T _value;
        private readonly Tree<T>[] _children;

        public Tree(T value, params Tree<T>[] children)
        {
            _value = value;
            _children = children;
        }

        public async IAsyncEnumerable<TResult> All<TResult>(Func<T, Task<TResult>> convert)
        {
            yield return await convert(_value);
            foreach (var child in _children)
            {
                await foreach (var item in child.All(convert))
                {
                    yield return item;
                }
            }
        }
    }

    public static void StreamsContainStreams()
    {
        var tree = new Tree<int>(1, new Tree<int>(2, new Tree<int>(3)), new Tree<int>(4));
        Expect(TextOf(tree.All(async number =>
        {
            await Task.Yield();
            return $"{number},";
        })).Result == "1,2,3,4,", "The order is wrong.");
        Expect(TextOf(tree.All(number => Task.FromResult(10L * number))).Result == "10203040", "It is wrong at once.");
    }

    public static void EveryLoopStartsAnew()
    {
        var starts = 0;
        async IAsyncEnumerable<int> Items(int end)
        {
            Interlocked.Increment(ref starts);
            for (var i = 0; i < end; i++)
            {
                await Task.Yield();
                yield return i;
            }
        }

        var items = Items(3);
        Expect(TextOf(items).Result == "012" && TextOf(items).Result == "012", "It cannot be used twice.");
        var both = new[] { Task.Run(() => TextOf(items)), Task.Run(() => TextOf(items)) };
        Expect(Task.WhenAll(both).Result.All(text => text == "012"), "The loops get in each other's way.");
        Expect(starts == 4, $"There were {starts} starts.");
    }

    /// <summary>
    /// A bug: the second loop uses the same object if the first one is just about to end. The compiler
    /// only makes sure of that for other threads than the one that has created the stream.
    /// </summary>
    public static void OneThreadStartsTwoLoops(bool leaveEarly) =>
        Expect(SumOfTwoLoops(leaveEarly, ignoreExceptions: false) == 2, "A loop has missed the item.");

    /// <summary>The same bug: a loop can miss the item without any exception.</summary>
    public static void AssumesThatBothLoopsGetTheItem() =>
        Expect(SumOfTwoLoops(leaveEarly: true, ignoreExceptions: true) == 2, "A loop has missed the item.");

    /// <summary>And the same bug again: a loop can also wait forever.</summary>
    public static void AssumesThatBothLoopsEnd() => SumOfTwoLoops(leaveEarly: false, ignoreExceptions: true);

    private static int SumOfTwoLoops(bool leaveEarly, bool ignoreExceptions)
    {
        async IAsyncEnumerable<int> Items()
        {
            await Task.Yield();
            yield return 1;
        }
        async Task<int> Sum(IAsyncEnumerable<int> stream)
        {
            var sum = 0;
            try
            {
                await foreach (var item in stream)
                {
                    sum += item;
                    if (leaveEarly)
                    {
                        break;
                    }
                }
            }
            catch (Exception e) when (ignoreExceptions && e is InvalidOperationException or NotSupportedException)
            {
                return 1;
            }
            return sum;
        }

        var items = Items();
        return Task.WhenAll(Sum(items), Sum(items)).Result.Sum();
    }

    // -----------------------------------------------------------------
    // The end
    // -----------------------------------------------------------------

    public static void CleansUp()
    {
        var steps = "";
        async IAsyncEnumerable<int> Items()
        {
            try
            {
                steps += "a";
                yield return 1;
                await Task.Yield();
                yield return 2;
                steps += "b";
            }
            finally
            {
                steps += "c";
                await Task.Delay(1);
                steps += "d";
            }
        }

        async Task Use(int last)
        {
            await using var after = new Cleanup(() => steps += "z");
            await foreach (var item in Items())
            {
                steps += item;
                if (item == last)
                {
                    break;
                }
            }
            steps += ".";
        }

        Use(1).Wait();
        Expect(steps == "a1cd.z", $"After the first item: {steps}.");
        steps = "";
        Use(2).Wait();
        Expect(steps == "a12cd.z", $"After the second item: {steps}.");
        steps = "";
        Use(0).Wait();
        Expect(steps == "a12bcd.z", $"After all items: {steps}.");
    }

    private sealed class Cleanup : IAsyncDisposable
    {
        private readonly Action _action;

        public Cleanup(Action action) => _action = action;

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            _action();
        }
    }

    public static void PassesExceptionsOn()
    {
        static async IAsyncEnumerable<int> Fail(int place, Exception exception)
        {
            if (place == 0)
            {
                throw exception;
            }
            await Task.Yield();
            if (place == 1)
            {
                throw exception;
            }
            try
            {
                yield return 1;
            }
            finally
            {
                if (place == 2)
                {
                    throw exception;
                }
            }
            throw new NotSupportedException("It should have ended before.");
        }

        async Task Use(IAsyncEnumerable<int> items)
        {
            await foreach (var item in items)
            {
                Expect(item == 1, "Another item.");
                break;
            }
        }

        for (var place = 0; place <= 2; place++)
        {
            Expect(Throws<TimeoutException>(() =>
                Use(Fail(place, new TimeoutException($"{place}"))).GetAwaiter().GetResult()).Message == $"{place}",
                "Another message.");
            var canceled = Use(Fail(place, new OperationCanceledException()));
            Throws<AggregateException>(() => canceled.Wait());
            Expect(canceled.IsCanceled, "It is not canceled.");
        }
    }

    public static void CanBeCanceled()
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        async Task<int> Use(IAsyncEnumerable<int> items)
        {
            var sum = 0;
            try
            {
                await foreach (var item in items.WithCancellation(second.Token))
                {
                    sum += item;
                    (item == 2 ? second : null)?.Cancel();
                }
            }
            catch (OperationCanceledException)
            {
                return sum;
            }
            throw new InvalidOperationException("It was not canceled.");
        }

        Expect(Use(Count(1000)).Result == 3, "Not by the token of the loop.");
        Expect(Use(Count(1000, first.Token)).Result == 0, "Not by one of two tokens.");
        using var third = new CancellationTokenSource(5);
        Throws<TaskCanceledException>(() => TextOf(Count(int.MaxValue, third.Token)).GetAwaiter().GetResult());
    }

    // -----------------------------------------------------------------
    // Without await foreach
    // -----------------------------------------------------------------

    public static void EveryWayToWaitForAnItem()
    {
        static async IAsyncEnumerable<int> Items(Task gate)
        {
            await gate;
            yield return 1;
        }

        void Check(Func<ValueTask<bool>, bool> wait)
        {
            var gate = new TaskCompletionSource();
            var items = Items(gate.Task).GetAsyncEnumerator();
            var next = items.MoveNextAsync();
            Expect(!next.IsCompleted, "The gate is still closed.");
            Task.Run(gate.SetResult);
            Expect(wait(next) && items.Current == 1, "There is no item.");
            var end = items.MoveNextAsync();
            Expect(end.IsCompletedSuccessfully && !end.Result, "There is another item.");
            Expect(items.DisposeAsync().IsCompletedSuccessfully, "It does not end.");
        }

        Check(next => next.AsTask().Result);
        Check(next => next.Preserve().AsTask().GetAwaiter().GetResult());
        Check(next => Task.WhenAll(next.AsTask()).Result[0]);
        Check(next => Task.Run(async () => await next).Result);
        Check(next => Task.Run(async () => await next.ConfigureAwait(false)).Result);
        Check(next =>
        {
            while (!next.IsCompleted)
            {
                Thread.Sleep(1);
            }
            return next.Result;
        });
        Check(next =>
        {
            using var signal = new ManualResetEventSlim();
            next.GetAwaiter().OnCompleted(signal.Set);
            signal.Wait();
            return next.Result;
        });
    }

    public static void OnlyAnAwaitWaits()
    {
        var gate = new TaskCompletionSource();
        async IAsyncEnumerable<int> Items()
        {
            await gate.Task;
            yield return 1;
        }

        var items = Items().GetAsyncEnumerator();
        var next = items.MoveNextAsync();
        Throws<InvalidOperationException>(() => _ = next.Result);
        Throws<InvalidOperationException>(() => next.GetAwaiter().GetResult());
        Throws<NotSupportedException>(() => items.DisposeAsync());
        gate.SetResult();
        Expect(next.AsTask().Result, "There is no item.");
        Throws<InvalidOperationException>(() => _ = items.MoveNextAsync().IsCompleted && next.Result);
    }

    public static void WaitsLikeAnyOtherCollection()
    {
        Expect(string.Concat(Count(3).ToBlockingEnumerable()) == "123", "The items are wrong.");
        Expect(string.Concat(CountAtOnce(3).ToBlockingEnumerable()) == "123", "The items are wrong at once.");
        Expect(Count(1000).ToBlockingEnumerable().First() == 1, "It does not end early.");

        var hasEnded = false;
        async IAsyncEnumerable<int> Fail()
        {
            try
            {
                yield return 1;
                await Task.Yield();
                throw new TimeoutException();
            }
            finally
            {
                await Task.Delay(1);
                hasEnded = true;
            }
        }

        var items = Fail().ToBlockingEnumerable();
        Throws<TimeoutException>(() => items.Count());
        Expect(hasEnded, "It has not cleaned up.");
        hasEnded = false;
        Expect(items.First() == 1 && hasEnded, "It has not cleaned up in time.");

        using var source = new CancellationTokenSource(5);
        Throws<TaskCanceledException>(() => Count(int.MaxValue).ToBlockingEnumerable(source.Token).Count());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Throws<TaskCanceledException>(() => Count(1).ToBlockingEnumerable(canceled.Token).Count());
    }

#if NET10_0_OR_GREATER
    /// <summary>.NET itself waits for the items here, and for what the test does with them.</summary>
    public static void LinqGoesThroughAStream()
    {
        async ValueTask<int> Double(int number, CancellationToken token)
        {
            await Task.Yield();
            return 2 * number;
        }

        async ValueTask<bool> IsOdd(int number, CancellationToken token)
        {
            await Task.Delay(1, token);
            return number % 2 == 1;
        }

        Expect(Count(4).CountAsync().AsTask().Result == 4, "The count is wrong.");
        Expect(CountAtOnce(4).SumAsync().Result == 10, "The sum is wrong at once.");
        Expect(Count(4).Select(Double).Where(number => number > 2).SumAsync().AsTask().Result == 18, "The sum is wrong.");
        Expect(TextOf(Count(5).Where(IsOdd).Reverse()).Result == "531", "The order is wrong.");
        Expect(TextOf(Count(3).Zip(Count(9).Skip(1), (a, b) => a * b)).Result == "2612", "The products are wrong.");
        // Some of the streams are no iterators in .NET 11.
        Expect(TextOf(Count(2).Concat(Count(1)).Append(7).Prepend(8)).Result == "81217", "The items are wrong.");
        Func<IAsyncEnumerable<int>, CancellationToken, ValueTask<int>> last = AsyncEnumerable.LastAsync;
        Expect(last(Count(3), default).AsTask().Result == 3, "The last item is wrong.");

        var channel = Channel.CreateBounded<int>(1);
        var writing = Task.Run(async () =>
        {
            for (var i = 1; i <= 3; i++)
            {
                await channel.Writer.WriteAsync(i);
            }
            channel.Writer.Complete();
        });
        Expect(channel.Reader.ReadAllAsync().Where(IsOdd).SumAsync().AsTask().Result == 4, "An item got lost.");
        writing.Wait();

        async Task<string> Use()
        {
            var first = await Count(1000).FirstAsync(IsOdd);
            var all = await Count(3).Concat(Enumerable.Range(4, 2).ToAsyncEnumerable()).ToListAsync().ConfigureAwait(false);
            return $"{first} {string.Join(",", all)}";
        }

        Expect(Use().Result == "1 1,2,3,4,5", "The items are wrong.");
        Throws<InvalidOperationException>(() => Count(0).MaxAsync().GetAwaiter().GetResult());
        using var source = new CancellationTokenSource(3);
        Throws<TaskCanceledException>(() => Count(1000).CountAsync(source.Token).GetAwaiter().GetResult());
    }
#endif

    public static void AParallelLoopGoesThroughAStream()
    {
        var sum = 0;
        Parallel.ForEachAsync(Count(4), new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (item, _) =>
        {
            await Task.Yield();
            Interlocked.Add(ref sum, item);
        }).Wait();
        Expect(sum == 10, $"The sum is {sum}.");
    }

    // -----------------------------------------------------------------
    // Contexts
    // -----------------------------------------------------------------

    /// <summary>Unlike an async method, an iterator forgets what it has set when it returns an item.</summary>
    public static void EachItemStartsWithTheLocalsOfTheCaller()
    {
        var local = new AsyncLocal<string>();
        var seen = "";
        async IAsyncEnumerable<int> Items()
        {
            seen += local.Value;
            local.Value = "b";
            await Task.Yield();
            seen += local.Value;
            yield return 1;
            seen += local.Value;
            await Task.Yield();
            seen += local.Value;
        }

        async Task Use()
        {
            local.Value = "a";
            await foreach (var _ in Items())
            {
                seen += local.Value;
                local.Value = "c";
            }
            seen += local.Value;
        }

        Use().Wait();
        Expect(seen == "abaccc", $"It has seen {seen}.");
    }

    /// <summary>One task at a time.</summary>
    public static void StaysOnItsScheduler()
    {
        var scheduler = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
        var count = 0;
        async IAsyncEnumerable<int> Items()
        {
            for (var i = 0; i < 2; i++)
            {
                await Task.Yield();
                count++;
                Expect(TaskScheduler.Current == scheduler, "The iterator is elsewhere.");
                yield return i;
                count++;
            }
        }

        async Task Use()
        {
            await foreach (var _ in Items())
            {
                count++;
                Expect(TaskScheduler.Current == scheduler, "The loop is elsewhere.");
            }
        }

        var factory = new TaskFactory(scheduler);
        Task.WaitAll(factory.StartNew(Use).Unwrap(), factory.StartNew(Use).Unwrap());
        Expect(count == 12, $"Lost update: {count} instead of 12.");
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>A bug: both loops run the code of the iterator at the same time.</summary>
    public static void LoopsShareAVariable()
    {
        var number = 0;
        async IAsyncEnumerable<int> Numbers()
        {
            for (var i = 0; i < 2; i++)
            {
                await Task.Yield();
                yield return ++number;
            }
        }

        var numbers = Numbers();
        var both = Task.WhenAll(TextOf(numbers), TextOf(numbers)).Result;
        Expect(string.Concat(both).Distinct().Count() == 4, $"Not every number is unique: {string.Join(", ", both)}.");
    }

    /// <summary>A bug: it does not wait for the first item before it asks for the second one.</summary>
    public static void TwoWantTheNextItem()
    {
        async IAsyncEnumerable<int> Items()
        {
            for (var i = 0; i < 4; i++)
            {
                await Task.Yield();
                yield return i;
            }
        }

        var items = Items().GetAsyncEnumerator();
        async Task<int> Take() => await items.MoveNextAsync() ? items.Current : -1;
        var both = Task.WhenAll(Task.Run(Take), Task.Run(Take)).Result;
        Expect(both.Sum() == 1, $"The items are {string.Join(", ", both)}.");
    }

    /// <summary>A bug: another thread can ask for the next item before this one reads its own.</summary>
    public static void TwoReadTheSameItem()
    {
        var items = CountAtOnce(4).GetAsyncEnumerator();
        async Task<int> Take()
        {
            await items.MoveNextAsync();
            return items.Current;
        }

        var both = Task.WhenAll(Task.Run(Take), Task.Run(Take)).Result;
        Expect(both.Sum() == 3, $"The items are {string.Join(", ", both)}.");
    }

    /// <summary>A bug: the item only arrives after the last operation of the iterator.</summary>
    public static void AssumesThatTheItemIsThere()
    {
        var isReady = false;
        async IAsyncEnumerable<int> Items()
        {
            await Task.Yield();
            Volatile.Write(ref isReady, true);
            yield return 1;
        }

        var next = Items().GetAsyncEnumerator().MoveNextAsync();
        while (!Volatile.Read(ref isReady))
        {
            Thread.Yield();
        }
        Expect(next.IsCompleted, "The item is not there yet.");
    }

    /// <summary>A bug: the end comes later as well, no matter how it ends.</summary>
    public static void AssumesThatTheStreamHasEnded(bool fails)
    {
        var isReady = false;
        async IAsyncEnumerable<int> Items()
        {
            await Task.Yield();
            Volatile.Write(ref isReady, true);
            if (fails)
            {
                throw new TimeoutException();
            }
            yield break;
        }

        var next = Items().GetAsyncEnumerator().MoveNextAsync();
        while (!Volatile.Read(ref isReady))
        {
            Thread.Yield();
        }
        Expect(next.IsCompleted, "The stream has not ended yet.");
    }

    /// <summary>A bug: another item can arrive between the check and the answer.</summary>
    public static void AssumesThatNothingIsMissing()
    {
        var received = 0;
        async Task Receive()
        {
            await foreach (var _ in Count(2))
            {
                received++;
            }
        }

        var receiver = Receive();
        Thread.Sleep(2);
        Expect(received == 2 || !receiver.IsCompleted, "Unlikely.");
        Expect(received == 2, "An item is missing.");
    }

    /// <summary>A deadlock: the loop only ends once the iterator does, which waits for the opposite.</summary>
    public static void WaitsForTheEndOfTheLoop()
    {
        var end = new TaskCompletionSource();
        async IAsyncEnumerable<int> Items()
        {
            yield return 1;
            await end.Task;
        }

        async Task Use()
        {
            await foreach (var _ in Items())
            {
            }
            end.SetResult();
        }

        Use().Wait();
    }
}
