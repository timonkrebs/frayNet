using System.Threading.Channels;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that passes items on with a <see cref="Channel{T}"/>.</summary>
public static class ChannelTargets
{
    private static readonly CancellationToken Canceled = new(canceled: true);

    /// <summary>Exists for all iterations, and is used without Fray, too.</summary>
    private static readonly Channel<int> Shared = Channel.CreateBounded<int>(1);

    /// <summary>Returns the exception, which must be exactly of this type.</summary>
    private static async Task<TException> Fails<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException e) when (e.GetType() == typeof(TException))
        {
            return e;
        }
        throw new InvalidOperationException($"{typeof(TException).Name} was not thrown.");
    }

    private static Task<TException> Fails<TException, T>(ValueTask<T> task) where TException : Exception =>
        Fails<TException>(async () => await task);

    private static Task<TException> Fails<TException>(ValueTask task) where TException : Exception =>
        Fails<TException>(async () => await task);

    // -----------------------------------------------------------------
    // Producers and consumers
    // -----------------------------------------------------------------

    public static void EveryItemArrivesOnce() => PassOn(Channel.CreateUnbounded<int>());

    public static void EveryItemArrivesOnceThroughABottleneck() => PassOn(Channel.CreateBounded<int>(1));

    public static void EveryItemArrivesOnceWithSynchronousContinuations() =>
        PassOn(Channel.CreateBounded<int>(new BoundedChannelOptions(2) { AllowSynchronousContinuations = true }));

#if NET9_0_OR_GREATER
    public static void EveryItemArrivesOnceByPriority() => PassOn(Channel.CreateUnboundedPrioritized<int>());
#endif

#if NET10_0_OR_GREATER
    public static void EveryItemArrivesOnceWithoutABuffer() => PassOn(Channel.CreateBounded<int>(0));
#endif

    private static void PassOn(Channel<int> channel)
    {
        var sum = 0;
        async Task Produce(int first)
        {
            await channel.Writer.WriteAsync(first);
            while (!channel.Writer.TryWrite(first + 1))
            {
                Expect(await channel.Writer.WaitToWriteAsync(), "It is closed already.");
            }
        }

        async Task ReadAll()
        {
            await foreach (var item in channel.Reader.ReadAllAsync())
            {
                Interlocked.Add(ref sum, item);
            }
        }

        async Task ReadWhatIsThere()
        {
            while (await channel.Reader.WaitToReadAsync())
            {
                while (channel.Reader.TryRead(out var item))
                {
                    Interlocked.Add(ref sum, item);
                }
            }
        }

        async Task ReadUntilItIsClosed()
        {
            try
            {
                while (true)
                {
                    var item = await channel.Reader.ReadAsync();
                    Interlocked.Add(ref sum, item);
                }
            }
            catch (ChannelClosedException)
            {
            }
        }

        async Task Test()
        {
            var consumers = new[] { Task.Run(ReadAll), ReadWhatIsThere(), ReadUntilItIsClosed() };
            await Task.WhenAll(Produce(1), Task.Run(() => Produce(10)));
            channel.Writer.Complete();
            await Task.WhenAll(consumers);
            await channel.Reader.Completion;
        }

        Test().GetAwaiter().GetResult();
        Expect(sum == 24, $"Wrong sum: {sum}.");
        Expect(!channel.Writer.TryWrite(1) && !channel.Writer.TryComplete(), "It is not closed.");
    }

    public static void KeepsTheOrder()
    {
        async Task Test(Channel<string> channel, params string[] order)
        {
            async Task Produce()
            {
                foreach (var item in new[] { "c", "a", "b" })
                {
                    await channel.Writer.WriteAsync(item);
                }
                channel.Writer.Complete();
            }

            var items = new List<string>();
            var producer = Produce();
            if (channel.Reader.CanCount && channel.Reader.Count == order.Length)
            {
                Expect(channel.Reader.CanPeek && channel.Reader.TryPeek(out var first) && first == order[0], "Wrong order.");
            }
            await foreach (var item in channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                items.Add(item);
            }
            await producer;
            Expect(items.SequenceEqual(order), "Wrong order.");
        }

        async Task TestAll()
        {
            await Test(Channel.CreateUnbounded<string>(), "c", "a", "b");
            await Test(Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true }), "c", "a", "b");
            await Test(Channel.CreateBounded<string>(1), "c", "a", "b");
#if NET9_0_OR_GREATER
            // It has written everything before anybody reads.
            await Test(Channel.CreateUnboundedPrioritized<string>(), "a", "b", "c");
            await Test(Channel.CreateUnboundedPrioritized(new UnboundedPrioritizedChannelOptions<string>
            {
                Comparer = Comparer<string>.Create((a, b) => string.CompareOrdinal(b, a)),
            }), "c", "b", "a");
#endif
#if NET10_0_OR_GREATER
            await Test(Channel.CreateBounded<string>(0), "c", "a", "b");
#endif
        }

        TestAll().GetAwaiter().GetResult();
    }

    public static void OutlivesTheIteration()
    {
        async Task Produce()
        {
            await Shared.Writer.WriteAsync(1);
            await Shared.Writer.WriteAsync(2);
        }

        async Task Test()
        {
            var producer = Produce();
            Expect(await Shared.Reader.ReadAsync() + await Shared.Reader.ReadAsync() == 3, "This is from another iteration.");
            await producer;
        }

        Test().GetAwaiter().GetResult();
    }

    // -----------------------------------------------------------------
    // Waiting
    // -----------------------------------------------------------------

    public static void EveryKindOfWaitEnds()
    {
        async Task Test(Channel<int> empty, Channel<int> full)
        {
            using var source = new CancellationTokenSource();
            var token = source.Token;
            var waits = new Task[]
            {
                Fails<OperationCanceledException, int>(empty.Reader.ReadAsync(token)),
                Fails<OperationCanceledException, bool>(empty.Reader.WaitToReadAsync(token)),
                Fails<OperationCanceledException>(full.Writer.WriteAsync(2, token)),
                Fails<OperationCanceledException, bool>(full.Writer.WaitToWriteAsync(token)),
                Fails<OperationCanceledException>(async () => await empty.Reader.ReadAsync(token).AsTask()),
                Fails<OperationCanceledException>(async () =>
                {
                    await foreach (var _ in empty.Reader.ReadAllAsync().WithCancellation(token))
                    {
                    }
                }),
            };
            source.Cancel();
            await Task.WhenAll(waits);
            await Fails<TaskCanceledException, int>(empty.Reader.ReadAsync(Canceled));
            await Fails<TaskCanceledException, bool>(full.Reader.WaitToReadAsync(Canceled));
            await Fails<TaskCanceledException>(empty.Writer.WriteAsync(1, Canceled));
            await Fails<TaskCanceledException, bool>(empty.Writer.WaitToWriteAsync(Canceled));

            var read = empty.Reader.ReadAsync();
            var toRead = empty.Reader.WaitToReadAsync();
            var write = full.Writer.WriteAsync(2);
            var toWrite = full.Writer.WaitToWriteAsync();
            Expect(!read.IsCompleted && !toRead.IsCompleted && !write.IsCompleted && !toWrite.IsCompleted, "Nobody else uses them.");
            empty.Writer.Complete();
            full.Writer.Complete();
            await Fails<ChannelClosedException, int>(read);
            await Fails<ChannelClosedException>(write);
            Expect(!await toRead && !await toWrite, "It is closed.");
            await Fails<ChannelClosedException, int>(empty.Reader.ReadAsync());
            await Fails<ChannelClosedException>(empty.Writer.WriteAsync(1));
            Expect(!await empty.Reader.WaitToReadAsync() && !await empty.Writer.WaitToWriteAsync(), "It is closed.");
            await empty.Reader.Completion;
        }

        var full = Channel.CreateBounded<int>(1);
        Expect(full.Writer.TryWrite(1) && !full.Writer.TryWrite(2), "It has room for one.");
        Test(Channel.CreateUnbounded<int>(), full).GetAwaiter().GetResult();
        Expect(!full.Reader.Completion.IsCompleted, "There is still an item.");
        Expect(full.Reader.TryRead(out var item) && item == 1 && full.Reader.Completion.IsCompleted, "It was the last one.");
        var closed = Channel.CreateUnbounded<int>();
        Expect(closed.Writer.TryWrite(1) && closed.Writer.TryComplete(), "It was not closed before.");
        Expect(closed.Reader.ReadAsync().AsTask().Result == 1 && closed.Reader.Completion.IsCompleted, "It was the last one.");
#if NET10_0_OR_GREATER
        Test(Channel.CreateBounded<int>(0), Channel.CreateBounded<int>(0)).GetAwaiter().GetResult();
#endif
    }

    /// <summary>Whoever has waited for room does not have to wait until somebody reads the item.</summary>
    public static void TheNextItemMovesUp()
    {
        var channel = Channel.CreateBounded<int>(1);
        Expect(channel.Writer.TryWrite(1), "It is empty.");
        var second = channel.Writer.WriteAsync(2);
        var third = channel.Writer.WriteAsync(3);
        Expect(!second.IsCompleted && !third.IsCompleted && channel.Reader.Count == 1, "It is full.");
        Expect(channel.Reader.TryRead(out var item) && item == 1 && channel.Reader.Count == 1 &&
            second.IsCompletedSuccessfully && !third.IsCompleted, "There is room for another item.");
        Expect(channel.Reader.ReadAsync().Result == 2 && third.IsCompletedSuccessfully, "There is room for the last one.");
#if NET10_0_OR_GREATER

        // Without any room, it still waits for its reader.
        channel = Channel.CreateBounded<int>(0);
        Expect(!channel.Reader.TryPeek(out _), "There is nothing.");
        var fourth = channel.Writer.WriteAsync(4);
        Expect(channel.Reader.TryPeek(out item) && item == 4 && channel.Reader.Count == 0 && !fourth.IsCompleted,
            "Nobody has read it.");
        Expect(channel.Reader.TryRead(out item) && item == 4 && fourth.IsCompletedSuccessfully, "Somebody has read it.");
#endif
    }

    private static CancellationTokenSource? _lastSource;
    private static bool _goesOn;

    /// <summary>Only under Fray: what waits at the end of an iteration never goes on.</summary>
    public static void CancelsAReadOfAnotherIteration()
    {
        async Task Read(CancellationToken token)
        {
            await Fails<OperationCanceledException, int>(Channel.CreateUnbounded<int>().Reader.ReadAsync(token));
            _goesOn = true;
        }

        _lastSource?.Cancel();
        Thread.Yield();
        Expect(!_goesOn, "The last iteration goes on.");
        _lastSource = new CancellationTokenSource();
        Expect(!Read(_lastSource.Token).IsCompleted, "There is nothing.");
    }

    public static void PassesFailuresOn()
    {
        async Task Test(Exception failure)
        {
            var channel = Channel.CreateBounded<int>(1);
            var read = channel.Reader.ReadAsync();
            var toRead = channel.Reader.WaitToReadAsync();
            Expect(channel.Writer.TryComplete(failure) && !channel.Writer.TryComplete(), "It was not closed before.");
            if (failure is OperationCanceledException { CancellationToken: var token })
            {
                Expect(await Fails<OperationCanceledException, int>(read) == failure, "Another exception.");
                await Fails<TaskCanceledException, int>(channel.Reader.ReadAsync());
                var end = await Fails<TaskCanceledException>(() => channel.Reader.Completion);
                Expect(channel.Reader.Completion.IsCanceled && end.CancellationToken == token, "It was canceled.");
            }
            else
            {
                Expect((await Fails<ChannelClosedException, int>(read)).InnerException == failure, "Another exception.");
                Expect((await Fails<ChannelClosedException, int>(channel.Reader.ReadAsync())).InnerException == failure, "Another exception.");
                Expect(await Fails<FormatException>(() => channel.Reader.Completion) == failure, "Another exception.");
            }
            Expect(await FailureOf(toRead) == failure && await FailureOf(channel.Reader.WaitToReadAsync()) == failure &&
                await FailureOf(channel.Writer.WaitToWriteAsync()) == failure, "Another exception.");
            Throws<ChannelClosedException>(() => channel.Writer.Complete());
        }

        static async Task<Exception?> FailureOf(ValueTask<bool> task)
        {
            try
            {
                await task;
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }

        Test(new FormatException()).GetAwaiter().GetResult();
        Test(new OperationCanceledException()).GetAwaiter().GetResult();
        Test(new OperationCanceledException(Canceled)).GetAwaiter().GetResult();
    }

    public static void NobodyLooksAtTheFailure(Exception failure)
    {
        var channel = Channel.CreateUnbounded<int>();
        _ = channel.Reader.Completion;
        _ = channel.Reader.ReadAsync();
        channel.Writer.Complete(failure);
    }

    public static void DropsItems()
    {
        void Test(BoundedChannelFullMode mode, int left, params int[] dropped)
        {
            var hasDropped = new List<int>();
            var channel = Channel.CreateBounded<int>(new BoundedChannelOptions(2) { FullMode = mode }, item =>
            {
                lock (hasDropped)
                {
                    hasDropped.Add(item);
                }
            });
            Expect(channel.Writer.TryWrite(1) && channel.Writer.WriteAsync(2).IsCompletedSuccessfully &&
                channel.Writer.WaitToWriteAsync().Result && channel.Writer.TryWrite(3) &&
                channel.Writer.WriteAsync(4).IsCompletedSuccessfully, "It must never be full.");
            Expect(hasDropped.SequenceEqual(dropped) && channel.Reader.Count == 2, "The wrong items were dropped.");
            Expect(channel.Reader.TryRead(out var first) && channel.Reader.TryRead(out var second) &&
                10 * first + second == left && !channel.Reader.TryRead(out _), "The wrong items are left.");
        }

        Test(BoundedChannelFullMode.DropWrite, 12, 3, 4);
        Test(BoundedChannelFullMode.DropNewest, 14, 2, 3);
        Test(BoundedChannelFullMode.DropOldest, 34, 1, 2);
#if NET10_0_OR_GREATER
        var item = 0;
        var nobody = Channel.CreateBounded<int>(new BoundedChannelOptions(0) { FullMode = BoundedChannelFullMode.DropOldest },
            dropped => item = dropped);
        var waiting = nobody.Reader.WaitToReadAsync();
        Expect(nobody.Writer.TryWrite(1) && item == 1 && !waiting.IsCompleted, "Nobody has read it.");
        var read = nobody.Reader.ReadAsync();
        Expect(nobody.Writer.TryWrite(2) && item == 1 && read.AsTask().Result == 2, "It got lost.");
        nobody.Writer.Complete();
        Expect(nobody.Writer.TryWrite(3) && item == 3 && !waiting.AsTask().Result, "It does not notice that it is closed.");
#endif
    }

    public static void EachChannelHasASingleReader()
    {
        Both(() =>
        {
            var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });
            channel.Writer.TryWrite(1);
            Expect(channel.Reader.TryRead(out var item) && item == 1 && !channel.Reader.TryRead(out _), "Wrong items.");
        });
    }

    /// <summary>In contrast to a task, one cannot block until the result is there, and use it only once.</summary>
    public static void ResultsCanBeUsedOnce()
    {
        async Task Test(Channel<int> channel, CancellationToken cancellationToken)
        {
            Throws<InvalidOperationException>(() => channel.Reader.ReadAsync(cancellationToken).GetAwaiter().GetResult());
            Throws<InvalidOperationException>(() => _ = channel.Reader.WaitToReadAsync(cancellationToken).Result);
            await channel.Writer.WriteAsync(1); // The read from above gets it.
            Throws<InvalidOperationException>(() => channel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false).GetAwaiter().GetResult());
            await channel.Writer.WriteAsync(1);

            var read = channel.Reader.ReadAsync(cancellationToken);
            await channel.Writer.WriteAsync(1);
            Expect(await read == 1, "Wrong item.");
            await Fails<InvalidOperationException, int>(read);
            Throws<InvalidOperationException>(() => _ = read.IsCompleted);

            var task = channel.Reader.ReadAsync(cancellationToken).AsTask();
            var preserved = channel.Reader.ReadAsync(cancellationToken).Preserve();
            var ended = channel.Writer.Completion();
            var writer = Task.Run(async () =>
            {
                await channel.Writer.WriteAsync(2);
                await channel.Writer.WriteAsync(3);
            });
            Expect(task.Result == 2 && task.GetAwaiter().GetResult() == 2 && await task == 2, "Wrong item.");
            Expect(preserved.Result == 3 && await preserved == 3 && await preserved.AsTask() == 3, "Wrong item.");
            await writer;
            Expect(!ended, "It is still open.");
        }

        using var source = new CancellationTokenSource();
        Test(Channel.CreateUnbounded<int>(), CancellationToken.None).GetAwaiter().GetResult();
        Test(Channel.CreateBounded<int>(1), source.Token).GetAwaiter().GetResult();
    }

    private static bool Completion(this ChannelWriter<int> writer) => writer.WaitToWriteAsync().Preserve().Result == false;

    /// <summary>It was promised that there is only one, so .NET thinks that nobody waits for the first one anymore.</summary>
    public static void TheSecondReadCancelsTheFirst()
    {
        async Task Test()
        {
            var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });
            Expect(!channel.Reader.CanCount && channel.Reader.CanPeek, "Another kind of channel.");
            Throws<NotSupportedException>(() => _ = channel.Reader.Count);
            var first = channel.Reader.ReadAsync();
            var second = channel.Reader.ReadAsync();
            await Fails<OperationCanceledException, int>(first);
            var firstWait = channel.Reader.WaitToReadAsync();
            var secondWait = channel.Reader.WaitToReadAsync();
            await Fails<OperationCanceledException, bool>(firstWait);
            Expect(channel.Writer.TryWrite(1) && await second == 1 && !secondWait.IsCompleted, "Wrong item.");
            Expect(channel.Writer.TryWrite(2) && await secondWait && channel.Reader.TryRead(out var item) && item == 2, "Wrong item.");
        }

        Test().GetAwaiter().GetResult();
    }

    public static void RejectsWhatDotNetRejects()
    {
        Throws<ArgumentOutOfRangeException>(() => Channel.CreateBounded<int>(-1));
        Throws<ArgumentNullException>(() => Channel.CreateUnbounded<int>(null!));
        Throws<ArgumentNullException>(() => Channel.CreateBounded<int>((BoundedChannelOptions)null!));
#if !NET10_0_OR_GREATER
        Throws<ArgumentOutOfRangeException>(() => Channel.CreateBounded<int>(0));
#endif
    }

    // -----------------------------------------------------------------
    // Several things at once
    // -----------------------------------------------------------------

    /// <summary>Whoever loses must not have taken an item.</summary>
    public static void AnItemIsNotLostIfTheReadIsCanceled()
    {
        async Task Test()
        {
            var channel = Channel.CreateUnbounded<int>();
            using var source = new CancellationTokenSource();
            async Task<int> Read()
            {
                try
                {
                    return await channel.Reader.ReadAsync(source.Token);
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }
            }

            var read = Read();
            var cancel = Task.Run(source.Cancel);
            await channel.Writer.WriteAsync(1);
            await cancel;
            var item = await read;
            Expect(item == 1 != channel.Reader.TryRead(out _), "The item got lost, or arrived twice.");
        }

        Test().GetAwaiter().GetResult();
    }

    public static void WorksWithTimeouts()
    {
        async Task Test()
        {
            var channel = Channel.CreateUnbounded<int>();
            var read = channel.Reader.ReadAsync().AsTask();
            Expect(await Task.WhenAny(read, Task.Delay(5)) != read, "There is nothing to read.");
            using var source = new CancellationTokenSource(5);
            try
            {
                await foreach (var _ in channel.Reader.ReadAllAsync(source.Token).WithCancellation(source.Token))
                {
                }
                throw new InvalidOperationException("There is still nothing to read.");
            }
            catch (OperationCanceledException)
            {
                // Another type if the time is over before the loop begins.
            }
            channel.Writer.TryWrite(1);
            Expect(await Task.WhenAny(read, Task.Delay(60_000)) == read && await read == 1, "The item got lost.");
        }

        Test().GetAwaiter().GetResult();
    }

    public static void EnumeratorsEnd()
    {
        async Task Test()
        {
            var channel = Channel.CreateUnbounded<int>();
            using var first = new CancellationTokenSource();
            using var second = new CancellationTokenSource();
            await using (var enumerator = channel.Reader.ReadAllAsync(first.Token).GetAsyncEnumerator(second.Token))
            {
                var next = enumerator.MoveNextAsync();
                Expect(!next.IsCompleted && enumerator.Current == 0, "There is nothing yet.");
                channel.Writer.TryWrite(1);
                Expect(await next && enumerator.Current == 1, "Wrong item.");
                next = enumerator.MoveNextAsync();
                second.Cancel();
                await Fails<OperationCanceledException, bool>(next);
                channel.Writer.TryWrite(2);
                Expect(!await enumerator.MoveNextAsync(), "It has failed.");
            }
            await foreach (var item in channel.Reader.ReadAllAsync(first.Token))
            {
                Expect(item == 2, "Wrong item.");
                channel.Writer.TryWrite(3);
                break;
            }
            first.Cancel();
            await Fails<TaskCanceledException>(async () =>
                await channel.Reader.ReadAllAsync(first.Token).GetAsyncEnumerator().MoveNextAsync());
            Expect(channel.Reader.Count == 1, "It is still reading.");
        }

        Test().GetAwaiter().GetResult();
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>A bug: the consumer waits for more.</summary>
    public static void NobodyClosesTheChannel()
    {
        var channel = Channel.CreateUnbounded<int>();
        async Task Consume()
        {
            await foreach (var _ in channel.Reader.ReadAllAsync())
            {
            }
        }

        var consumer = Consume();
        channel.Writer.TryWrite(1);
        consumer.Wait();
    }

    /// <summary>A bug: the second item gets lost if the consumer is slow.</summary>
    public static void IgnoresThatTheChannelIsFull()
    {
        var channel = Channel.CreateBounded<int>(1);
        var producer = Task.Run(() =>
        {
            channel.Writer.TryWrite(1);
            channel.Writer.TryWrite(2);
            channel.Writer.Complete();
        });
        async Task<int> Sum()
        {
            var sum = 0;
            while (await channel.Reader.WaitToReadAsync())
            {
                sum += await channel.Reader.ReadAsync();
            }
            return sum;
        }

        Expect(Sum().Result == 3, "An item got lost.");
        producer.Wait();
    }

    /// <summary>A bug: another consumer can take the item in between.</summary>
    public static void WaitsBeforeReading()
    {
        var channel = Channel.CreateUnbounded<int>();
        async Task Consume()
        {
            while (await channel.Reader.WaitToReadAsync())
            {
                await channel.Reader.ReadAsync();
            }
        }

        var consumers = Task.WhenAll(Task.Run(Consume), Task.Run(Consume));
        channel.Writer.TryWrite(1);
        channel.Writer.Complete();
        consumers.GetAwaiter().GetResult();
    }

    /// <summary>A bug: an item can still be faster than the cancellation of the read.</summary>
    public static void RereadsAfterTheCancellation()
    {
        var channel = Channel.CreateUnbounded<int>();
        using var source = new CancellationTokenSource();
        _ = channel.Reader.ReadAsync(source.Token).AsTask();
        Run(source.Cancel, () =>
        {
            if (source.IsCancellationRequested)
            {
                channel.Writer.TryWrite(1);
                Expect(channel.Reader.TryRead(out _), "The canceled read has got the item.");
            }
        });
    }

    /// <summary>A bug: there are two.</summary>
    public static void PromisesASingleReader()
    {
        var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });
        channel.Writer.TryWrite(1);
        channel.Writer.TryWrite(2);
        Both(() => channel.Reader.TryRead(out _));
    }

    /// <summary>A bug: this ends the process, because the method cannot go on.</summary>
    public static void AwaitsAReadTwice()
    {
        var channel = Channel.CreateUnbounded<int>();
        var read = channel.Reader.ReadAsync();
        async Task Await() => await read;

        var tasks = Task.WhenAll(Await(), Await());
        channel.Writer.TryWrite(1);
        channel.Writer.TryWrite(2);
        tasks.Wait();
    }
}
