using System.Collections;
using System.Collections.Concurrent;
using System.Numerics;
using System.Threading.Channels;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code with the loops of <see cref="Parallel"/>.</summary>
public static class ParallelTargets
{
    private const int Count = 5;

    private static readonly CancellationToken Canceled = new(canceled: true);

    private static ParallelOptions Threads(int count) => new() { MaxDegreeOfParallelism = count };

    /// <summary>Goes through the numbers up to <see cref="Length"/> in an own way.</summary>
    private sealed class Source : IEnumerable<int>
    {
        public int Length = Count;
        public int Read;
        public bool IsDisposed;
        public Exception? Failure;

        public IEnumerator<int> GetEnumerator()
        {
            try
            {
                for (var i = 0; i < Length; i++)
                {
                    Read++;
                    yield return i;
                }
                if (Failure != null)
                {
                    throw Failure;
                }
            }
            finally
            {
                IsDisposed = true;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Runs a loop, which gets what to do with each number, and checks that it does not leave out any.</summary>
    private static void ExpectEachOnce(Func<Action<int>, ParallelLoopResult> loop)
    {
        var calls = new int[Count];
        var result = loop(i => Interlocked.Increment(ref calls[i]));
        Expect(calls.All(count => count == 1), $"The loop has made {string.Join(", ", calls)} calls.");
        Expect(result is { IsCompleted: true, LowestBreakIteration: null }, "The loop has not completed.");
    }

    // -----------------------------------------------------------------
    // For and ForEach
    // -----------------------------------------------------------------

    public static void ForCallsTheBodyOnceEach()
    {
        var options = Threads(2);
        static int Init() => 0;
        static void End(int _)
        {
        }

        ExpectEachOnce(body => Parallel.For(0, Count, body));
        ExpectEachOnce(body => Parallel.For(0L, Count, i => body((int)i)));
        ExpectEachOnce(body => Parallel.For(0, Count, options, body));
        ExpectEachOnce(body => Parallel.For(0L, Count, options, i => body((int)i)));
        ExpectEachOnce(body => Parallel.For(0, Count, (i, _) => body(i)));
        ExpectEachOnce(body => Parallel.For(0L, Count, (i, _) => body((int)i)));
        ExpectEachOnce(body => Parallel.For(0, Count, options, (i, _) => body(i)));
        ExpectEachOnce(body => Parallel.For(0L, Count, options, (i, _) => body((int)i)));
        ExpectEachOnce(body => Parallel.For(0, Count, Init, (i, _, local) => Do(body, i, local), End));
        ExpectEachOnce(body => Parallel.For(0L, Count, Init, (i, _, local) => Do(body, (int)i, local), End));
        ExpectEachOnce(body => Parallel.For(0, Count, options, Init, (i, _, local) => Do(body, i, local), End));
        ExpectEachOnce(body => Parallel.For(0L, Count, options, Init, (i, _, local) => Do(body, (int)i, local), End));

        ExpectEachOnce(body => Parallel.For(-Count, 0, i => body(-i - 1)));
        ExpectEachOnce(body => Parallel.For(long.MaxValue - Count, long.MaxValue, i => body((int)(long.MaxValue - 1 - i))));
        ExpectEachOnce(body => Parallel.For(0, Count, Threads(int.MaxValue), body));
        Expect(Parallel.For(1, 0, Threads(1), _ => throw new InvalidOperationException()).IsCompleted, "Has not completed.");
    }

    private static int Do(Action<int> body, int i, int local)
    {
        body(i);
        return local;
    }

    public static void ForEachCallsTheBodyOnceEach()
    {
        var options = Threads(2);
        var source = new Source();
        static int Init() => 0;
        static void End(int _)
        {
        }

        ExpectEachOnce(body => Parallel.ForEach(source, body));
        ExpectEachOnce(body => Parallel.ForEach(source, options, body));
        ExpectEachOnce(body => Parallel.ForEach(source, (i, _) => body(i)));
        ExpectEachOnce(body => Parallel.ForEach(source, options, (i, _) => body(i)));
        ExpectEachOnce(body => Parallel.ForEach(source, (i, _, index) => Do(body, i, index)));
        ExpectEachOnce(body => Parallel.ForEach(source, options, (i, _, index) => Do(body, i, index)));
        ExpectEachOnce(body => Parallel.ForEach(source, Init, (i, _, local) => Do(body, i, local), End));
        ExpectEachOnce(body => Parallel.ForEach(source, options, Init, (i, _, local) => Do(body, i, local), End));
        ExpectEachOnce(body => Parallel.ForEach(source, Init, (i, _, index, local) => Do(body, i, index, local), End));
        ExpectEachOnce(body => Parallel.ForEach(source, options, Init, (i, _, index, local) => Do(body, i, index, local), End));
        Expect(source.IsDisposed, "The source is still open.");

        ExpectEachOnce(body => Parallel.ForEach(source.ToArray(), (i, _, index) => Do(body, i, index)));
        ExpectEachOnce(body => Parallel.ForEach(source.ToList(), (i, _, index) => Do(body, i, index)));
        ExpectEachOnce(body => Parallel.ForEach(source.ToHashSet(), body));
        ExpectEachOnce(body => Parallel.ForEach(source.Select(i => i), body));
    }

    private static void Do(Action<int> body, int i, long index)
    {
        Expect(i == index, $"The index of {i} is {index}.");
        body(i);
    }

    private static int Do(Action<int> body, int i, long index, int local)
    {
        Do(body, i, index);
        return local;
    }

    /// <summary>Lets the threads share an enumerator, and does not know any indexes.</summary>
    private sealed class OwnPartitioner : Partitioner<int>
    {
        public bool IsDynamic = true;
        public IEnumerable<int>? Partitions = new Shared();

        public override bool SupportsDynamicPartitions => IsDynamic;

        public override IList<IEnumerator<int>> GetPartitions(int partitionCount) => throw new NotSupportedException();

        public override IEnumerable<int> GetDynamicPartitions() => Partitions!;

        private sealed class Shared : IEnumerable<int>
        {
            private int _next = -1;

            public IEnumerator<int> GetEnumerator()
            {
                for (var i = Interlocked.Increment(ref _next); i < Count; i = Interlocked.Increment(ref _next))
                {
                    yield return i;
                }
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }

    private sealed class WithoutEnumerator : IEnumerable<int>
    {
        public IEnumerator<int> GetEnumerator() => null!;

        IEnumerator IEnumerable.GetEnumerator() => null!;
    }

    public static void PartitionersCallTheBodyOnceEach()
    {
        var options = Threads(2);
        static int Init() => 0;
        static void End(int _)
        {
        }

        ExpectEachOnce(body => Parallel.ForEach(new OwnPartitioner(), body));
        ExpectEachOnce(body => Parallel.ForEach(new OwnPartitioner(), options, body));
        ExpectEachOnce(body => Parallel.ForEach(new OwnPartitioner(), (i, _) => body(i)));
        ExpectEachOnce(body => Parallel.ForEach(new OwnPartitioner(), options, (i, _) => body(i)));
        ExpectEachOnce(body => Parallel.ForEach(new OwnPartitioner(), Init, (i, _, local) => Do(body, i, local), End));
        ExpectEachOnce(body => Parallel.ForEach(new OwnPartitioner(), options, Init, (i, _, local) => Do(body, i, local), End));

        var items = Partitioner.Create(new Source());
        ExpectEachOnce(body => Parallel.ForEach(items, (i, _, index) => Do(body, i, index)));
        ExpectEachOnce(body => Parallel.ForEach(items, options, (i, _, index) => Do(body, i, index)));
        ExpectEachOnce(body => Parallel.ForEach(items, Init, (i, _, index, local) => Do(body, i, index, local), End));
        ExpectEachOnce(body => Parallel.ForEach(items, options, Init, (i, _, index, local) => Do(body, i, index, local), End));

        ExpectEachOnce(body => Parallel.ForEach(
            Partitioner.Create(new Source(), EnumerablePartitionerOptions.NoBuffering), body));
        ExpectEachOnce(body => Parallel.ForEach(Partitioner.Create(new Source().ToList(), loadBalance: true), body));
        ExpectEachOnce(body => Parallel.ForEach(Partitioner.Create(new Source().ToArray(), loadBalance: true), body));
        ExpectEachOnce(body => Parallel.ForEach(Partitioner.Create(0, Count), range =>
        {
            for (var i = range.Item1; i < range.Item2; i++)
            {
                body(i);
            }
        }));
        ExpectEachOnce(body => Parallel.ForEach(Partitioner.Create(0L, Count, 2), range =>
        {
            Expect(range.Item2 == Math.Min(range.Item1 + 2, Count), $"A range is {range}.");
            for (var i = range.Item1; i < range.Item2; i++)
            {
                body((int)i);
            }
        }));
    }

    public static void PartitionsShareTheirSource()
    {
        var source = new Source();
        var partitioner = Partitioner.Create(source);
        Expect(partitioner is
        {
            KeysNormalized: true, KeysOrderedInEachPartition: true, KeysOrderedAcrossPartitions: false,
            SupportsDynamicPartitions: true,
        }, "The partitioner has other properties.");

        // A thread gets more and more at once.
        var partitions = partitioner.GetOrderableDynamicPartitions();
        using (var first = partitions.GetEnumerator())
        {
            Expect(Throws<InvalidOperationException>(() => _ = first.Current).Message ==
                "MoveNext must be called at least once before calling Current.", "Another message.");
            Expect(first.MoveNext() && first.Current is { Key: 0, Value: 0 } && source.Read == 1, "Not the first item.");
            using var second = partitions.GetEnumerator();
            Expect(second.MoveNext() && second.Current is { Key: 1, Value: 1 } && source.Read == 2, "Not the second item.");
            Expect(first.MoveNext() && first.MoveNext() && first.MoveNext() && first.Current.Key == 4, "Not the last item.");
            Expect(source.Read == Count && !second.MoveNext() && !first.MoveNext(), "There is more.");
            Throws<NotSupportedException>(first.Reset);
        }
        Expect(source.IsDisposed, "The end is not the end.");
        ((IDisposable)partitions).Dispose();
        Throws<ObjectDisposedException>(() => partitions.GetEnumerator());

        source = new Source();
        var both = Partitioner.Create(source, EnumerablePartitionerOptions.NoBuffering).GetPartitions(2);
        var items = new ConcurrentBag<int>();
        Run(both.Select(partition => new ThreadStart(() =>
        {
            using (partition)
            {
                while (partition.MoveNext())
                {
                    items.Add(partition.Current);
                }
            }
        })).ToArray());
        Expect(items.Order().SequenceEqual(Enumerable.Range(0, Count)), $"The items are {string.Join(", ", items)}.");

        source = new Source { Failure = new TimeoutException() };
        partitions = Partitioner.Create(source).GetOrderableDynamicPartitions();
        var failing = partitions.GetEnumerator();
        Throws<TimeoutException>(() =>
        {
            while (failing.MoveNext())
            {
            }
        });
        Expect(!partitions.GetEnumerator().MoveNext(), "There is more after a failure.");
    }

    public static void AThreadTakesMoreAndMoreItems()
    {
        static string ItemsRead(EnumerablePartitionerOptions options)
        {
            var source = new Source { Length = 100 };
            using var items = Partitioner.Create(source, options).GetOrderableDynamicPartitions().GetEnumerator();
            return string.Join(" ", Enumerable.Range(0, 15).Select(_ => items.MoveNext() ? source.Read : 0));
        }

        var read = ItemsRead(EnumerablePartitionerOptions.None);
        Expect(read == "1 2 3 5 5 7 7 9 9 13 13 13 13 17 17", $"It has read {read}.");
        read = ItemsRead(EnumerablePartitionerOptions.NoBuffering);
        Expect(read == "1 2 3 4 5 6 7 8 9 10 11 12 13 14 15", $"It has read {read}.");

        // There are three ranges per processor, and at least one processor.
        foreach (var (from, to) in Partitioner.Create(0, 24).GetDynamicPartitions())
        {
            Expect(to - from <= 8, $"{from} to {to} is too much.");
        }
        foreach (var (from, to) in Partitioner.Create(0L, 24).GetDynamicPartitions())
        {
            Expect(to - from <= 8, $"{from} to {to} is too much.");
        }
    }

    /// <summary>Would go on after a failure.</summary>
    private sealed class FailingOnce : IEnumerable<int>, IEnumerator<int>
    {
        public int Current { get; private set; }

        object IEnumerator.Current => Current;

        public int Disposals { get; private set; }

        public IEnumerator<int> GetEnumerator() => this;

        IEnumerator IEnumerable.GetEnumerator() => this;

        public bool MoveNext() => ++Current == 2 ? throw new TimeoutException() : true;

        public void Reset()
        {
        }

        public void Dispose() => Disposals++;
    }

    public static void PartitionersCloseTheirSource()
    {
        var source = new Source();
        var both = Partitioner.Create(source).GetPartitions(2);
        Expect(both[0].MoveNext(), "There is nothing.");
        both[0].Dispose();
        Expect(!source.IsDisposed, "The other thread needs it.");
        both[1].Dispose();
        Expect(source.IsDisposed, "Nobody needs it anymore.");

        var failing = new FailingOnce();
        var partitions = Partitioner.Create(failing).GetOrderableDynamicPartitions();
        var first = partitions.GetEnumerator();
        Expect(first.MoveNext(), "There is nothing.");
        Throws<TimeoutException>(() => first.MoveNext());
        Expect(!partitions.GetEnumerator().MoveNext() && failing.Current == 2, "Somebody goes on after a failure.");
        ((IDisposable)partitions).Dispose();
        ((IDisposable)partitions).Dispose();
        Expect(failing.Disposals == 1, $"The source was closed {failing.Disposals} times.");
    }

    /// <summary>The ranges, and how many iterations a thread takes at once.</summary>
    public static void OneThreadKeepsTheOrder()
    {
        var numbers = new List<int>();
        var thread = Environment.CurrentManagedThreadId;
        Parallel.For(0, 50, Threads(1), i =>
        {
            Expect(Environment.CurrentManagedThreadId == thread && Task.CurrentId != null, "Another thread.");
            numbers.Add(i);
        });
        Parallel.ForEach(Enumerable.Range(50, 50).Where(_ => true), Threads(1), numbers.Add);
        Expect(numbers.SequenceEqual(Enumerable.Range(0, 100)), $"The order is {string.Join(", ", numbers)}.");
    }

    public static void ThreadsAreLimited()
    {
        foreach (var limit in new[] { 1, 2, 3 })
        {
            var running = 0;
            var isExceeded = false;
            void Body(int i)
            {
                isExceeded |= Interlocked.Increment(ref running) > limit;
                Thread.Yield();
                Interlocked.Decrement(ref running);
            }

            Parallel.For(0, Count, Threads(limit), Body);
            Parallel.ForEach(new Source(), Threads(limit), Body);
            Parallel.ForAsync(0, Count, Threads(limit), async (i, _) =>
            {
                Body(i);
                await Task.Yield();
                Body(i);
            }).Wait();
            Parallel.Invoke(Threads(limit), Enumerable.Repeat(() => Body(0), Count).ToArray());
            Expect(!isExceeded, $"There are more than {limit} threads.");
        }
    }

    public static void SeveralThreadsMeet()
    {
        using var both = new Barrier(2);
        Parallel.For(0, 2, Threads(2), _ => both.SignalAndWait());
        Parallel.ForEach(new Source().Take(2), Threads(2), _ => both.SignalAndWait());
        Parallel.Invoke(() => both.SignalAndWait(), () => both.SignalAndWait());
        Parallel.ForAsync(0, 2, Threads(2), (_, _) =>
        {
            both.SignalAndWait();
            return default;
        }).Wait();
        Expect(both.CurrentPhaseNumber == 4, "They have not met.");
    }

    public static void ThreadsBeginAtDifferentIterations()
    {
        using var both = new Barrier(2);
        var first = new ConcurrentBag<int>();
        var started = 0;
        Parallel.For(0, 100, Threads(2), i =>
        {
            if (Interlocked.Increment(ref started) <= 2)
            {
                first.Add(i);
                both.SignalAndWait();
            }
        });
        Expect(first.Order().SequenceEqual(new[] { 0, 50 }), $"They begin with {string.Join(" and ", first)}.");
    }

    public static void LocalValuesAddUp()
    {
        var total = 0L;
        var threads = 0;
        long Init()
        {
            Interlocked.Increment(ref threads);
            return 0;
        }

        void Finally(long local)
        {
            Interlocked.Add(ref total, local);
            Interlocked.Decrement(ref threads);
        }

        Parallel.For(1, Count, Init, (i, _, local) => local + i, Finally);
        Parallel.For(10L, 20L, Threads(2), Init, (i, _, local) => local + i, Finally);
        Parallel.ForEach(new[] { 100, 200 }, Init, (i, _, local) => local + i, Finally);
        Parallel.ForEach(new Source().Select(i => 1000 * i), Init, (i, _, index, local) => local + i + index, Finally);
        Parallel.ForEach(new OwnPartitioner(), Init, (i, _, local) => local + 10000 * i, Finally);
        Expect(total == 10 + 145 + 300 + 10010 + 100000, $"The total is {total}.");

        // Also if the body fails.
        Throws<AggregateException>(() => Parallel.For(0, 1, Init, (_, _, _) => throw new TimeoutException(), Finally));
        Expect(threads == 0, $"{threads} threads have not ended.");
    }

    // -----------------------------------------------------------------
    // Ending a loop early
    // -----------------------------------------------------------------

    public static void BreakRunsWhatComesBefore()
    {
        var numbers = Enumerable.Range(0, 8);
        void Check(Func<Action<int, ParallelLoopState>, ParallelLoopResult> loop)
        {
            var calls = new int[8];
            var result = loop((i, state) =>
            {
                Interlocked.Increment(ref calls[i]);
                if (i >= 3)
                {
                    state.Break();
                    Expect(state.LowestBreakIteration <= i && !state.IsStopped && !state.IsExceptional, "There is no break.");
                }
                else
                {
                    Expect(!state.ShouldExitCurrentIteration, $"{i} comes before the break.");
                }
            });
            Expect(!result.IsCompleted && result.LowestBreakIteration == 3, $"The first break is {result.LowestBreakIteration}.");
            Expect(calls.Take(4).All(count => count == 1) && calls.All(count => count <= 1),
                $"The loop has made {string.Join(", ", calls)} calls.");
        }

        Check(body => Parallel.For(0, 8, body));
        Check(body => Parallel.For(0L, 8, (i, state) => body((int)i, state)));
        Check(body => Parallel.ForEach(numbers.ToArray(), body));
        Check(body => Parallel.ForEach(numbers.Where(_ => true), body));

        // Without indexes, everything is over.
        var end = Parallel.ForEach(new OwnPartitioner(), (_, state) => state.Break());
        Expect(!end.IsCompleted && end.LowestBreakIteration == 0, $"The first break is {end.LowestBreakIteration}.");

        // A single thread goes on until it notices that an item comes after the break.
        int CallsUntilTheEnd(Action<Action<ParallelLoopState>> loop)
        {
            var calls = 0;
            loop(state =>
            {
                calls++;
                state.Break();
            });
            return calls;
        }

        var forCalls = CallsUntilTheEnd(body => Parallel.For(0, 100, Threads(1), (_, state) => body(state)));
        var sourceCalls = CallsUntilTheEnd(body => Parallel.ForEach(new Source(), Threads(1), (_, state) => body(state)));
        var ownCalls = CallsUntilTheEnd(body => Parallel.ForEach(new OwnPartitioner(), Threads(1), (_, state) => body(state)));
        Expect((forCalls, sourceCalls, ownCalls) == (1, 2, 1), $"There are {forCalls}, {sourceCalls} and {ownCalls} calls.");
    }

    public static void StopEndsTheLoop()
    {
        void Check(Func<Action<int, ParallelLoopState>, ParallelLoopResult> loop)
        {
            var calls = 0;
            var result = loop((_, state) =>
            {
                Interlocked.Increment(ref calls);
                state.Stop();
                Expect(state is { IsStopped: true, ShouldExitCurrentIteration: true, LowestBreakIteration: null }, "It goes on.");
            });
            Expect(!result.IsCompleted && result.LowestBreakIteration == null && calls < 200, $"{calls} calls after all.");
        }

        Check(body => Parallel.For(0, 200, body));
        Check(body => Parallel.ForEach(Enumerable.Range(0, 200).ToList(), body));
        Check(body => Parallel.ForEach(Enumerable.Range(0, 200).Where(_ => true), body));

        // One thread waits until the other one ends the loop.
        var isWaiting = new ManualResetEventSlim();
        var end = Parallel.For(0, 2, Threads(2), (i, state) =>
        {
            if (i == 0)
            {
                isWaiting.Wait();
                state.Stop();
            }
            else
            {
                isWaiting.Set();
                while (!state.IsStopped)
                {
                    Thread.Yield();
                }
            }
        });
        Expect(!end.IsCompleted, "Nobody has stopped the loop.");
    }

    /// <summary>Knows whether the threads have closed what they have opened.</summary>
    private sealed class CountingPartitioner : Partitioner<int>, IEnumerable<int>, IDisposable
    {
        public int Opened;
        public int Closed;
        public bool IsDisposed;

        public override bool SupportsDynamicPartitions => true;

        public override IList<IEnumerator<int>> GetPartitions(int partitionCount) => throw new NotSupportedException();

        public override IEnumerable<int> GetDynamicPartitions() => this;

        public IEnumerator<int> GetEnumerator()
        {
            Interlocked.Increment(ref Opened);
            try
            {
                while (true)
                {
                    yield return 0;
                }
            }
            finally
            {
                Interlocked.Increment(ref Closed);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Dispose() => IsDisposed = true;
    }

    public static void LoopsCloseTheirSource()
    {
        foreach (var fails in new[] { false, true })
        {
            void Body(int i, ParallelLoopState state)
            {
                if (fails)
                {
                    throw new TimeoutException();
                }
                state.Stop();
            }

            void Check(Action loop)
            {
                if (fails)
                {
                    Throws<AggregateException>(loop);
                }
                else
                {
                    loop();
                }
            }

            var source = new Source { Length = 100 };
            Check(() => Parallel.ForEach(source, Body));
            Expect(source.IsDisposed && source.Read < 100, "The source is still open.");
            var partitioner = new CountingPartitioner();
            Check(() => Parallel.ForEach((Partitioner<int>)partitioner, Body));
            Expect(partitioner.Opened > 0 && partitioner.Opened == partitioner.Closed && partitioner.IsDisposed,
                $"{partitioner.Closed} of {partitioner.Opened} threads are done.");
        }

        var asyncSource = new Source { Length = 100 };
        Throws<AggregateException>(() => Parallel.ForEachAsync(asyncSource, (_, _) => throw new TimeoutException()).Wait());
        Expect(asyncSource.IsDisposed && asyncSource.Read < 100, "The source of the asynchronous loop is still open.");
    }

    public static void StopAndBreakExcludeEachOther()
    {
        Parallel.For(0, 1, (_, state) =>
        {
            state.Stop();
            state.Stop();
            Expect(Throws<InvalidOperationException>(state.Break).Message == "Break was called after Stop was called.",
                "Another message.");
        });
        Parallel.ForEach(new Source().Take(1), (_, state) =>
        {
            state.Break();
            state.Break();
            Expect(Throws<InvalidOperationException>(state.Stop).Message == "Stop was called after Break was called.",
                "Another message.");
        });
    }

    // -----------------------------------------------------------------
    // Exceptions and cancellation
    // -----------------------------------------------------------------

    /// <summary>The messages of all inner exceptions in alphabetical order.</summary>
    private static string Failures(Action action) =>
        string.Join(" ", Throws<AggregateException>(action).InnerExceptions.Select(e => e.Message).Order());

    public static void CollectsExceptions()
    {
        using var both = new Barrier(2);
        void Fail(int i)
        {
            both.SignalAndWait();
            throw new TimeoutException($"{i}");
        }

        Expect(Failures(() => Parallel.For(0, 2, Threads(2), Fail)) == "0 1", "For has lost an exception.");
        Expect(Failures(() => Parallel.ForEach(new[] { 2, 3 }, Threads(2), Fail)) == "2 3", "ForEach has lost an exception.");
        Expect(Failures(() => Parallel.ForEach(new Source().Take(2), Threads(2), Fail)) == "0 1",
            "ForEach has lost an exception of a source.");

        // The others notice that.
        var isStarted = new ManualResetEventSlim();
        Expect(Failures(() => Parallel.For(0, 2, Threads(2), (i, state) =>
        {
            if (i == 0)
            {
                isStarted.Wait();
                throw new TimeoutException("0");
            }
            isStarted.Set();
            while (!state.IsExceptional)
            {
                Thread.Yield();
            }
            Expect(state.ShouldExitCurrentIteration && !state.IsStopped, "The loop goes on.");
            state.Break();
            Expect(state.LowestBreakIteration == null, "The loop breaks after a failure.");
        })) == "0", "There is another exception.");

        // Nothing else starts.
        var calls = 0;
        Failures(() => Parallel.For(0, 200, _ =>
        {
            Interlocked.Increment(ref calls);
            throw new TimeoutException();
        }));
        Expect(calls < 200, "The loop does not end.");

        // Before and after the iterations.
        Expect(Failures(() => Parallel.For(0, 1, () => throw new TimeoutException("init"), (_, _, local) => local,
            (int _) => throw new TimeoutException("finally"))) == "init", "Another exception at the beginning.");
        Expect(Failures(() => Parallel.For(0, 1, () => 0, (_, _, _) => throw new TimeoutException("body"),
            _ => throw new TimeoutException("finally"))) == "finally", "Another exception at the end.");
        Expect(Failures(() => Parallel.ForEach(new Source { Failure = new TimeoutException("source") }, Threads(1), _ => { })) ==
            "source", "Another exception of the source.");
    }

    public static void LoopsCanBeCanceled()
    {
        static void Fail(int _) => throw new InvalidOperationException("The loop has started.");

        var canceled = new ParallelOptions { CancellationToken = Canceled };
        Expect(Throws<OperationCanceledException>(() => Parallel.For(0, 1, canceled, Fail)).CancellationToken == Canceled,
            "Another token.");
        Throws<OperationCanceledException>(() => Parallel.ForEach(new[] { 0 }, canceled, Fail));
        Throws<OperationCanceledException>(() => Parallel.ForEach(new Source(), canceled, Fail));
        Throws<OperationCanceledException>(() => Parallel.Invoke(canceled, () => Fail(0)));
        Throws<OperationCanceledException>(() => Parallel.Invoke(canceled));
        Expect(Parallel.For(0, 0, canceled, Fail).IsCompleted, "An empty loop has not completed.");

        // By an iteration.
        int CallsUntilTheEnd(Action<ParallelOptions, Action<int>> loop)
        {
            using var source = new CancellationTokenSource();
            var token = source.Token;
            var calls = 0;
            var e = Throws<OperationCanceledException>(() => loop(new ParallelOptions { CancellationToken = token }, _ =>
            {
                Interlocked.Increment(ref calls);
                source.Cancel();
            }));
            Expect(e.CancellationToken == token, "Another token.");
            return calls;
        }

        const int all = 10_000_000;
        Expect(CallsUntilTheEnd((options, body) => Parallel.For(0, all, options, body)) < all &&
            CallsUntilTheEnd((options, body) => Parallel.ForEach(Enumerable.Range(0, all).Where(_ => true), options, body)) < all,
            "The loop does not end.");
        // As soon as there are many actions, others go on with them.
        Expect(CallsUntilTheEnd((options, body) =>
            Parallel.Invoke(options, Enumerable.Repeat(() => body(0), 11).ToArray())) == 11, "Not all of the actions were called.");
    }

    public static void BodiesCanNoticeTheCancellation()
    {
        void Check(Action<ParallelOptions, Action<int>> loop)
        {
            // From elsewhere.
            using var source = new CancellationTokenSource();
            var options = new ParallelOptions { CancellationToken = source.Token, MaxDegreeOfParallelism = 2 };
            var canceler = new Thread(source.Cancel);
            canceler.Start();
            var e = Throws<OperationCanceledException>(() => loop(options, _ =>
            {
                options.CancellationToken.WaitHandle.WaitOne();
                options.CancellationToken.ThrowIfCancellationRequested();
            }));
            Expect(e.CancellationToken == options.CancellationToken, "Another token.");
            canceler.Join();
        }

        Check((options, body) => Parallel.For(0, 2, options, body));
        Check((options, body) => Parallel.ForEach(new Source(), options, body));

        // Unless one of them fails for another reason, or because of another token.
        foreach (var other in new Exception[] { new TimeoutException(), new OperationCanceledException(Canceled) })
        {
            using var both = new Barrier(2);
            using var source = new CancellationTokenSource();
            var token = source.Token;
            var e = Throws<AggregateException>(() => Parallel.Invoke(new ParallelOptions { CancellationToken = token }, () =>
            {
                both.SignalAndWait();
                source.Cancel();
                throw other;
            }, () =>
            {
                both.SignalAndWait();
                token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
            }));
            Expect(e.InnerExceptions.Count == 2 && e.InnerExceptions.Contains(other), $"The exception is {e}.");
        }

        // Anything else is an exception like all others.
        using var own = new CancellationTokenSource();
        var options = new ParallelOptions { CancellationToken = own.Token };
        Expect(Throws<AggregateException>(() => Parallel.For(0, 1, options,
            _ => throw new OperationCanceledException(own.Token))).InnerException is OperationCanceledException, "Canceled.");
        Expect(Throws<AggregateException>(() => Parallel.For(0, 1, options, _ =>
        {
            own.Cancel();
            throw new TimeoutException();
        })).InnerException is TimeoutException, "Canceled after all.");
    }

    // -----------------------------------------------------------------
    // Invoke
    // -----------------------------------------------------------------

    public static void InvokeCallsEachActionOnce()
    {
        foreach (var (count, threads) in new[] { (1, -1), (3, -1), (3, 3), (3, 2), (12, -1), (12, 1), (0, -1) })
        {
            var calls = new int[count];
            var actions = Enumerable.Range(0, count)
                .Select(i => new Action(() => Interlocked.Increment(ref calls[i]))).ToArray();
            Parallel.Invoke(Threads(threads), actions);
            Expect(calls.All(c => c == 1), $"Invoke has made {string.Join(", ", calls)} calls.");
        }
        var x = 0;
        Parallel.Invoke(() => Interlocked.Increment(ref x), () => Interlocked.Increment(ref x));
        Expect(x == 2, $"Invoke has made {x} calls.");

        // A few actions get a task each.
        var ids = new ConcurrentBag<int?>();
        Parallel.Invoke(Enumerable.Repeat(() => ids.Add(Task.CurrentId), 10).ToArray());
        Expect(ids.Distinct().Count() == 10, $"The tasks are {string.Join(", ", ids)}.");

        // It does not matter what happens to the array.
        var changed = new Action[2];
        changed[0] = () => changed[1] = () => throw new InvalidOperationException("The action is another one.");
        changed[1] = () => x++;
        Parallel.Invoke(Threads(1), changed);
        Expect(x == 3, "The action is missing.");
    }

    public static void InvokeCollectsExceptions()
    {
        foreach (var (count, threads) in new[] { (2, -1), (11, -1), (3, 1), (3, 2) })
        {
            var calls = 0;
            var actions = Enumerable.Range(0, count).Select(i => new Action(() =>
            {
                Interlocked.Increment(ref calls);
                throw new TimeoutException($"{i:00}");
            })).ToArray();
            Expect(Failures(() => Parallel.Invoke(Threads(threads), actions)) ==
                string.Join(" ", Enumerable.Range(0, count).Select(i => $"{i:00}")), "Invoke has lost an exception.");
            Expect(calls == count, $"Invoke has made {calls} calls.");
        }
        Expect(Throws<ArgumentException>(() => Parallel.Invoke(() => { }, null!)).Message ==
            "One of the actions was null.", "Another message.");
    }

    // -----------------------------------------------------------------
    // ForAsync and ForEachAsync
    // -----------------------------------------------------------------

    private static void ExpectEachOnceAsync(Func<Func<int, CancellationToken, ValueTask>, Task> loop)
    {
        var calls = new int[Count];
        var task = loop(async (i, token) =>
        {
            Expect(token is { CanBeCanceled: true, IsCancellationRequested: false }, "Another token.");
            await Task.Yield();
            Interlocked.Increment(ref calls[i]);
        });
        task.GetAwaiter().GetResult();
        Expect(calls.All(count => count == 1), $"The loop has made {string.Join(", ", calls)} calls.");
    }

    public static void AsyncLoopsCallTheBodyOnceEach()
    {
        var options = Threads(2);
        using var never = new CancellationTokenSource();
        var source = new Source();
        ExpectEachOnceAsync(body => Parallel.ForAsync(0, Count, body));
        ExpectEachOnceAsync(body => Parallel.ForAsync(0L, Count, never.Token, (i, token) => body((int)i, token)));
        ExpectEachOnceAsync(body => Parallel.ForAsync((short)0, (short)Count, options, (i, token) => body(i, token)));
        ExpectEachOnceAsync(body => Parallel.ForAsync(BigInteger.Zero, Count, (i, token) => body((int)i, token)));
        ExpectEachOnceAsync(body => Parallel.ForEachAsync(source, body));
        ExpectEachOnceAsync(body => Parallel.ForEachAsync(source, never.Token, body));
        ExpectEachOnceAsync(body => Parallel.ForEachAsync(source, options, body));
        ExpectEachOnceAsync(body => Parallel.ForEachAsync(source.ToList(), options, body));
        Expect(source.IsDisposed, "The source is still open.");
        Expect(Parallel.ForAsync(1, 0, (_, _) => throw new InvalidOperationException()).IsCompletedSuccessfully,
            "An empty loop has not completed.");
        Parallel.ForEachAsync(Array.Empty<int>(), (_, _) => throw new InvalidOperationException()).Wait();
    }

    public static void AsyncLoopsReadChannels()
    {
        IAsyncEnumerable<int> Items()
        {
            var channel = Channel.CreateUnbounded<int>();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                for (var i = 0; i < Count; i++)
                {
                    channel.Writer.TryWrite(i);
                }
                channel.Writer.Complete();
            });
            return channel.Reader.ReadAllAsync();
        }

        using var never = new CancellationTokenSource();
        ExpectEachOnceAsync(body => Parallel.ForEachAsync(Items(), body));
        ExpectEachOnceAsync(body => Parallel.ForEachAsync(Items(), never.Token, body));
        ExpectEachOnceAsync(body => Parallel.ForEachAsync(Items(), Threads(2), body));

        var failing = Channel.CreateUnbounded<int>();
        failing.Writer.Complete(new TimeoutException("closed"));
        Expect(Failures(Parallel.ForEachAsync(failing.Reader.ReadAllAsync(), (_, _) => default).Wait) == "closed",
            "Another exception.");
    }

    public static void AsyncLoopsCollectExceptions()
    {
        // The others are told to stop.
        var loop = Parallel.ForEachAsync(new Source(), Threads(3), async (i, token) =>
        {
            if (i == 1)
            {
                await Task.Yield();
                throw new TimeoutException("1");
            }
            await Task.Delay(Timeout.Infinite, token);
        });
        var exceptions = Throws<AggregateException>(loop.Wait).InnerExceptions;
        Expect(exceptions[0] is TimeoutException && exceptions.Skip(1).All(e => e is TaskCanceledException) &&
            loop.IsFaulted, $"The exceptions are {string.Join(", ", exceptions)}.");

        // Without an await.
        Expect(Failures(Parallel.ForAsync(0, 1, (_, _) => throw new TimeoutException("body")).Wait) == "body",
            "Another exception of the body.");
        Expect(Failures(Parallel.ForAsync(0, 1, (_, token) =>
        {
            token.Register(() => throw new TimeoutException("callback"));
            throw new TimeoutException("body");
        }).Wait) == "body callback", "Another exception of a callback.");

        var source = new Source { Failure = new TimeoutException("source") };
        Expect(Failures(Parallel.ForEachAsync(source, Threads(2), (_, _) => default).Wait) == "source" && source.IsDisposed,
            "Another exception of the source.");
        var failure = Parallel.ForEachAsync((IEnumerable<int>)new WithoutEnumerator(), (_, _) => default).Exception!.InnerException!;
        Expect(failure is InvalidOperationException && failure.Message == "The source returned a null enumerator.",
            $"The exception is {failure}.");
    }

    public static void AsyncLoopsCanBeCanceled()
    {
        var canceled = new ParallelOptions { CancellationToken = Canceled };
        static ValueTask Fail(int i, CancellationToken token) => throw new InvalidOperationException("The loop has started.");
        foreach (var task in new[]
                 {
                     Parallel.ForAsync(0, 1, canceled, Fail), Parallel.ForEachAsync(new Source(), canceled, Fail),
                     Parallel.ForAsync(1, 0, Canceled, Fail),
                 })
        {
            Expect(task.IsCanceled, $"The task is {task.Status}.");
        }

        // The body gets another token that is canceled as well.
        using var source = new CancellationTokenSource();
        var loop = Parallel.ForEachAsync(Enumerable.Range(0, 200), source.Token, async (_, token) =>
        {
            Expect(token != source.Token, "The same token.");
            await Task.Delay(Timeout.Infinite, token);
        });
        source.Cancel();
        var e = Throws<TaskCanceledException>(() => loop.GetAwaiter().GetResult());
        Expect(loop.IsCanceled && e.CancellationToken == source.Token, "Another token.");

        // Without any exception, too. The body does not hear of anything that happens after the end.
        foreach (var isAsync in new[] { false, true })
        {
            using var outer = new CancellationTokenSource();
            var calls = 0;
            var inner = CancellationToken.None;
            ValueTask Cancel(int i, CancellationToken token)
            {
                Interlocked.Increment(ref calls);
                outer.Cancel();
                return default;
            }

            // While one thread is about to cancel the loop, the others can do a lot.
            const int all = 10_000_000;
            Throws<TaskCanceledException>(() => (isAsync
                ? Parallel.ForEachAsync(Enumerable.Range(0, all), outer.Token, Cancel)
                : Parallel.ForAsync(0, all, outer.Token, Cancel)).GetAwaiter().GetResult());
            Expect(calls < all, "The loop does not end.");

            using var late = new CancellationTokenSource();
            Parallel.ForAsync(0, 1, late.Token, (_, token) =>
            {
                inner = token;
                return default;
            }).Wait();
            late.Cancel();
            Expect(!inner.IsCancellationRequested, "The loop is over.");
        }

        // It is canceled even if the body fails.
        using var own = new CancellationTokenSource();
        loop = Parallel.ForAsync(0, 200, own.Token, (_, _) =>
        {
            own.Cancel();
            throw new TimeoutException();
        });
        Throws<TaskCanceledException>(() => loop.GetAwaiter().GetResult());
    }

    /// <summary>The second item needs time.</summary>
    private sealed class SlowItems : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private readonly TaskCompletionSource<bool> _second = new();

        public readonly TaskCompletionSource IsWaiting = new();
        public int Calls;

        public int Current => Calls;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            switch (Interlocked.Increment(ref Calls))
            {
                case 1:
                    return new ValueTask<bool>(true);
                case 2:
                    IsWaiting.SetResult();
                    return new ValueTask<bool>(_second.Task);
                default:
                    return new ValueTask<bool>(false);
            }
        }

        public void GoOn() => _second.SetResult(true);

        public ValueTask DisposeAsync() => default;
    }

    /// <summary>One thread waits for the next item, and another one until it is its turn.</summary>
    public static void AsyncLoopsTakeNothingAfterTheEnd()
    {
        using var source = new CancellationTokenSource();
        var items = new SlowItems();
        var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = source.Token };
        var loop = Parallel.ForEachAsync(items, options, (_, _) => default);
        items.IsWaiting.Task.Wait();
        source.Cancel();
        items.GoOn();
        Throws<TaskCanceledException>(() => loop.GetAwaiter().GetResult());
        Expect(items.Calls == 2, $"The loop has asked {items.Calls} times for an item.");
    }

    // -----------------------------------------------------------------
    // Where the code runs
    // -----------------------------------------------------------------

    public static void LoopsRunOnTheirScheduler()
    {
        var scheduler = new TaskStartTargets.LimitedScheduler(2);
        var options = new ParallelOptions { TaskScheduler = scheduler };
        void Expected() => Expect(TaskScheduler.Current == scheduler, "Another scheduler.");

        var calls = 0;
        Parallel.For(0, 3, options, _ =>
        {
            Expected();
            Interlocked.Increment(ref calls);
        });
        Parallel.ForEach(new Source().Take(3), options, _ =>
        {
            Expected();
            Interlocked.Increment(ref calls);
        });
        Parallel.Invoke(options, Expected, Expected);
        Parallel.ForAsync(0, 3, options, async (_, _) =>
        {
            Expected();
            await Task.Yield();
            Expected();
            Interlocked.Increment(ref calls);
        }).Wait();
        Expect(calls == 9, $"There are {calls} calls.");

        // Null stands for the current one.
        Task.Factory.StartNew(() =>
        {
            Parallel.For(0, 2, new ParallelOptions { TaskScheduler = null }, _ => Expected());
            Parallel.For(0, 2, _ => Expect(TaskScheduler.Current == TaskScheduler.Default, "Not the default."));
        }, CancellationToken.None, TaskCreationOptions.None, scheduler).Wait();
    }

    /// <summary>Runs all tasks on the thread that waits for them.</summary>
    private sealed class WaitingThreadScheduler : TaskScheduler
    {
        private readonly int _limit;

        public WaitingThreadScheduler(int limit) => _limit = limit;

        public override int MaximumConcurrencyLevel => _limit;

        protected override void QueueTask(Task task)
        {
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => TryExecuteTask(task);

        protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    }

    /// <summary>One after the other, so that it is clear how many tasks a loop starts.</summary>
    public static void LoopsStartTasksUntilTheEnd()
    {
        int Calls(Action<ParallelOptions, Action> loop, int limit = -1, int limitOfScheduler = int.MaxValue)
        {
            using var source = new CancellationTokenSource();
            var calls = 0;
            try
            {
                loop(new ParallelOptions
                {
                    TaskScheduler = new WaitingThreadScheduler(limitOfScheduler), MaxDegreeOfParallelism = limit,
                    CancellationToken = source.Token,
                }, () =>
                {
                    calls++;
                    source.Cancel();
                    source.Token.ThrowIfCancellationRequested();
                });
            }
            catch (OperationCanceledException)
            {
            }
            return calls;
        }

        // The second task was already there.
        var calls = Calls((options, body) => Parallel.ForEach(new Source(), options, _ => body()));
        Expect(calls == 2, $"ForEach has made {calls} calls.");
        calls = Calls((options, body) => Parallel.For(0, 100, options, _ => body()));
        Expect(calls == 1, $"For has made {calls} calls.");
        // Here, others go on.
        const int many = 150;
        void Invoke(ParallelOptions options, Action body) =>
            Parallel.Invoke(options, Enumerable.Repeat(body, many).ToArray());
        calls = Calls(Invoke);
        Expect(calls == many, $"Invoke has made {calls} calls.");
        calls = Calls(Invoke, limit: 3);
        Expect(calls == 3, $"Invoke with 3 threads has made {calls} calls.");
        calls = Calls(Invoke, limit: 3, limitOfScheduler: 2);
        Expect(calls == 2, $"Invoke with 2 threads of the scheduler has made {calls} calls.");
        calls = Calls(Invoke, limitOfScheduler: 4);
        Expect(calls == 4, $"Invoke with 4 threads of the scheduler has made {calls} calls.");
    }

    public static void LoopsKeepTheContext()
    {
        var local = new AsyncLocal<int> { Value = 1 };
        void Expected()
        {
            Expect(local.Value == 1, $"The value is {local.Value}.");
            local.Value = 2;
        }

        Parallel.For(0, 2, Threads(2), (int _, ParallelLoopState state) =>
        {
            Expected();
            state.Stop();
        });
        Parallel.ForAsync(0, 3, (_, _) =>
        {
            // The same thread may have changed it in an earlier iteration.
            Expect(local.Value is 1 or 2, $"The value is {local.Value}.");
            local.Value = 2;
            return default;
        }).Wait();
        Expect(local.Value == 1, "The loop has changed the value of the caller.");
    }

    public static void LoopsCanBeNested()
    {
        var calls = 0;
        Parallel.For(0, 2, _ => Parallel.ForEach(new[] { 0, 1 }, _ =>
            Parallel.ForAsync(0, 2, (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return default;
            }).Wait()));
        Expect(calls == 8, $"There are {calls} calls.");
    }

    // -----------------------------------------------------------------
    // Invalid arguments
    // -----------------------------------------------------------------

    /// <summary>Knows indexes, but not those that a loop needs.</summary>
    private sealed class WithOtherKeys : OrderablePartitioner<int>
    {
        public WithOtherKeys() : base(false, false, false)
        {
        }

        public override bool SupportsDynamicPartitions => true;

        public override IList<IEnumerator<KeyValuePair<long, int>>> GetOrderablePartitions(int partitionCount) =>
            throw new NotSupportedException();
    }

    public static void RejectsWhatDotNetRejects()
    {
        static void Body(int i)
        {
        }

        static void ExpectNull(string name, Action action)
        {
            var e = Throws<ArgumentNullException>(action);
            Expect(e.ParamName == name, $"{name} is called {e.ParamName}.");
        }

        ExpectNull("body", () => Parallel.For(0, 1, (Action<int>)null!));
        ExpectNull("body", () => Parallel.For(0, 0, (Action<long, ParallelLoopState>)null!));
        ExpectNull("parallelOptions", () => Parallel.For(0, 1, null!, Body));
        ExpectNull("localInit", () => Parallel.For<int>(0, 1, null!, (_, _, local) => local, _ => { }));
        ExpectNull("localFinally", () => Parallel.For(0, 1, () => 0, (_, _, local) => local, null!));
        ExpectNull("source", () => Parallel.ForEach((IEnumerable<int>)null!, Body));
        ExpectNull("source", () => Parallel.ForEach((Partitioner<int>)null!, Body));
        ExpectNull("body", () => Parallel.ForEach(new Source(), (Action<int>)null!));
        ExpectNull("parallelOptions", () => Parallel.Invoke((ParallelOptions)null!, () => { }));
        ExpectNull("actions", () => Parallel.Invoke((Action[])null!));
        ExpectNull("source", () => Parallel.ForEachAsync((IEnumerable<int>)null!, (_, _) => default));
        ExpectNull("body", () => Parallel.ForEachAsync(new Source(), null!));
        ExpectNull("parallelOptions", () => Parallel.ForAsync(0, 1, null!, (_, _) => default));
        ExpectNull("source", () => Partitioner.Create((IEnumerable<int>)null!));
        Expect(Throws<ArgumentOutOfRangeException>(() => Partitioner.Create(1, 1)).ParamName == "toExclusive", "Another one.");
        Throws<ArgumentOutOfRangeException>(() => Partitioner.Create(new Source(), (EnumerablePartitionerOptions)2));

        static void ExpectMessage(string message, Action action)
        {
            var e = Throws<InvalidOperationException>(action);
            Expect(e.Message == message, $"The message is: {e.Message}");
        }

        ExpectMessage("The Partitioner must support dynamic partitioning.",
            () => Parallel.ForEach(new OwnPartitioner { IsDynamic = false }, Body));
        ExpectMessage("The Partitioner returned a null partitioner source.",
            () => Parallel.ForEach(new OwnPartitioner { Partitions = null }, Body));
        ExpectMessage("This method requires the use of an OrderedPartitioner with the KeysNormalized property set to true.",
            () => Parallel.ForEach(new WithOtherKeys(), (_, _, _) => { }));
        Expect(Failures(() => Parallel.ForEach(new OwnPartitioner { Partitions = new WithoutEnumerator() }, Threads(1), Body)) ==
            "The source returned a null enumerator.", "Another message.");
    }

    // -----------------------------------------------------------------
    // Only under Fray
    // -----------------------------------------------------------------

    /// <summary>In .NET, the thread pool needs a few seconds until there are enough threads.</summary>
    public static void AllIterationsMeet()
    {
        using var all = new Barrier(9);
        Parallel.For(0, 9, _ => all.SignalAndWait());
        Expect(all.CurrentPhaseNumber == 1, "They have not met.");
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    public static void SumsUpWithoutALock()
    {
        var total = 0;
        Parallel.For(0, 4, i => total += i);
        Expect(total == 6, "An addition got lost.");
    }

    public static void SumsUpAsyncWithoutALock()
    {
        var total = 0;
        Parallel.ForEachAsync(new[] { 1, 2, 3 }, async (i, _) =>
        {
            await Task.Yield();
            total += i;
        }).Wait();
        Expect(total == 6, "An addition got lost.");
    }

    public static void ChecksBeforeActing()
    {
        var results = new ConcurrentDictionary<int, int>();
        var calls = 0;
        Parallel.ForEach(new[] { 1, 1 }, i =>
        {
            if (!results.ContainsKey(i))
            {
                Interlocked.Increment(ref calls);
                results[i] = i;
            }
        });
        Expect(calls == 1, "The same was calculated twice.");
    }

    /// <summary>The iteration with the highest number does not have to be the last one.</summary>
    public static void ReliesOnTheOrder()
    {
        var last = 0;
        Parallel.For(0, 3, i => Volatile.Write(ref last, i));
        Expect(last == 2, "Another one was the last.");
    }

    public static void CollectsInAList()
    {
        var numbers = new List<int>();
        Parallel.For(0, 4, numbers.Add);
    }

    public static void ChangesWhatItGoesThrough()
    {
        var numbers = new List<int> { 1, 2, 3 };
        Parallel.ForEach(numbers, i =>
        {
            lock (numbers)
            {
                numbers.Add(-i);
            }
        });
    }

    public static void ChangesASetItGoesThrough()
    {
        var numbers = new HashSet<int> { 1, 2, 3 };
        try
        {
            Parallel.ForEach(numbers, i =>
            {
                lock (numbers)
                {
                    numbers.Add(-i);
                }
            });
        }
        catch (AggregateException e) when (e.InnerException is InvalidOperationException)
        {
            // It also notices some changes that do not happen at the same time.
        }
    }

    public static void HoldsTheLockOfTheBody()
    {
        var total = 0;
        var myLock = new object();
        lock (myLock)
        {
            Parallel.For(0, 4, i =>
            {
                lock (myLock)
                {
                    total += i;
                }
            });
        }
    }
}
