using System.Collections.Concurrent;
using System.Threading.Channels;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Pairs of an operation that changes an object, and one that notices that.</summary>
public static class StepTargets
{
    /// <summary>Lets two threads run at the same time. Both get the object that they share.</summary>
    private delegate void Runner<T>(Action<T> first, Action<T> second);

    private static Runner<T> With<T>(Func<T> create) => (first, second) =>
    {
        var shared = create();
        Run(() => first(shared), () => second(shared));
    };

    /// <summary>The threads of the same loop.</summary>
    private static void InLoop(Action<ParallelLoopState> first, Action<ParallelLoopState> second)
    {
        try
        {
            Parallel.For(0, 2, new ParallelOptions { MaxDegreeOfParallelism = 2 },
                (i, state) => (i == 0 ? first : second)(state));
        }
        catch (AggregateException e) when (e.InnerExceptions.All(inner => inner is TimeoutException))
        {
        }
    }

    /// <param name="prepare">What the thread that makes the change does before.</param>
    /// <param name="isPolled">Whether a loop can wait for the change.</param>
    private static (string, Action, Action, Action?) Pair<T>(string name, Runner<T> run, Action<T> change,
        Func<T, bool> isChanged, Action<T>? prepare = null, bool isPolled = true)
    {
        // The first two programs have a bug: they rely on nobody else running right before one
        // of the operations. Between this one and the start, there is no other access to memory
        // where Fray could switch threads.
        void ChangeComesLater()
        {
            var hasStarted = 0;
            run(shared =>
            {
                var operation = change;
                prepare?.Invoke(shared);
                Volatile.Write(ref hasStarted, 1);
                operation(shared);
            }, shared =>
            {
                if (Volatile.Read(ref hasStarted) == 1)
                {
                    Expect(isChanged(shared), "The change comes later.");
                }
            });
        }

        void ChangeIsFaster()
        {
            var hasStarted = 0;
            run(shared =>
            {
                var operation = isChanged;
                Volatile.Write(ref hasStarted, 1);
                Expect(!operation(shared), "The change was faster.");
            }, shared =>
            {
                prepare?.Invoke(shared);
                if (Volatile.Read(ref hasStarted) == 1)
                {
                    change(shared);
                }
            });
        }

        void LoopWaitsForChange() => run(shared =>
        {
            prepare?.Invoke(shared);
            Thread.Sleep(5);
            change(shared);
        }, shared =>
        {
            while (!isChanged(shared))
            {
            }
        });

        return (name, ChangeComesLater, ChangeIsFaster, isPolled ? LoopWaitsForChange : null);
    }

    private static bool Fails<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    public static IEnumerable<(string, Action, Action, Action?)> OfEventsAndSemaphores() => new[]
    {
        Pair("Set, IsSet", With(() => new ManualResetEventSlim()), e => e.Set(), e => e.IsSet),
        Pair("Set, Wait", With(() => new ManualResetEventSlim()), e => e.Set(), e => e.Wait(0)),
        Pair("Reset, IsSet", With(() => new ManualResetEventSlim(true)), e => e.Reset(), e => !e.IsSet),
        Pair("Set, WaitOne", With(() => new AutoResetEvent(false)), e => e.Set(), e => e.WaitOne(0)),
        Pair("WaitOne, WaitOne", With(() => new Semaphore(1, 1)), s => s.WaitOne(0), s => !s.WaitOne(0), isPolled: false),
        Pair("Release, CurrentCount", With(() => new SemaphoreSlim(0)), s => s.Release(), s => s.CurrentCount == 1),
        Pair("Release, Wait", With(() => new SemaphoreSlim(0)), s => s.Release(), s => s.Wait(0)),
        Pair("Wait, CurrentCount", With(() => new SemaphoreSlim(1)), s => s.Wait(), s => s.CurrentCount == 0),
        Pair("WaitAsync, CurrentCount", With(() => new SemaphoreSlim(1)), s => s.WaitAsync(), s => s.CurrentCount == 0),
        Pair("Cancel, IsCancellationRequested", With(() => new CancellationTokenSource()), s => s.Cancel(),
            s => s.IsCancellationRequested),
        Pair("SetResult, IsCompleted", With(() => new TaskCompletionSource()), s => s.SetResult(), s => s.Task.IsCompleted),
        Pair("Value, IsValueCreated", With(() => new Lazy<int>(() => 1)), l => _ = l.Value, l => l.IsValueCreated),
    };

    public static IEnumerable<(string, Action, Action, Action?)> OfCountdowns() => new[]
    {
        Pair("Signal, CurrentCount", With(() => new CountdownEvent(1)), c => c.Signal(), c => c.CurrentCount == 0),
        Pair("Signal, IsSet", With(() => new CountdownEvent(1)), c => c.Signal(1), c => c.IsSet),
        Pair("Signal, Wait", With(() => new CountdownEvent(1)), c => c.Signal(), c => c.Wait(0)),
        Pair("AddCount, CurrentCount", With(() => new CountdownEvent(1)), c => c.AddCount(), c => c.CurrentCount == 2),
        Pair("TryAddCount, CurrentCount", With(() => new CountdownEvent(1)), c => c.TryAddCount(), c => c.CurrentCount == 2),
        Pair("Reset, IsSet", With(() => new CountdownEvent(0)), c => c.Reset(1), c => !c.IsSet),
    };

    public static IEnumerable<(string, Action, Action, Action?)> OfBarriers() => new[]
    {
        Pair("SignalAndWait, CurrentPhaseNumber", With(() => new Barrier(1)), b => b.SignalAndWait(),
            b => b.CurrentPhaseNumber == 1),
        Pair("AddParticipant, ParticipantCount", With(() => new Barrier(1)), b => b.AddParticipant(),
            b => b.ParticipantCount == 2),
        Pair("RemoveParticipant, ParticipantsRemaining", With(() => new Barrier(2)), b => b.RemoveParticipant(),
            b => b.ParticipantsRemaining == 1),
        Pair("RemoveParticipant, SignalAndWait", With(() => new Barrier(2)), b => b.RemoveParticipant(),
            b => b.SignalAndWait(0)),
        Pair("Dispose, SignalAndWait", With(() => new Barrier(2)), b => b.Dispose(),
            b => Fails<ObjectDisposedException>(() => b.SignalAndWait(0))),
    };

    public static IEnumerable<(string, Action, Action, Action?)> OfReaderWriterLocks()
    {
        Runner<ReaderWriterLockSlim> threads = With(() => new ReaderWriterLockSlim());
        return new[]
        {
            Pair("EnterReadLock, CurrentReadCount", threads, l => l.EnterReadLock(), l => l.CurrentReadCount == 1),
            Pair("TryEnterReadLock, TryEnterWriteLock", threads, l => l.TryEnterReadLock(0),
                l => !l.TryEnterWriteLock(0), isPolled: false),
            Pair("TryEnterWriteLock, TryEnterReadLock", threads, l => l.TryEnterWriteLock(0),
                l => !l.TryEnterReadLock(0), isPolled: false),
            Pair("TryEnterUpgradeableReadLock, itself", threads, l => l.TryEnterUpgradeableReadLock(0),
                l => !l.TryEnterUpgradeableReadLock(0), isPolled: false),
            Pair("ExitReadLock, CurrentReadCount", threads, l => l.ExitReadLock(), l => l.CurrentReadCount == 0,
                prepare: l => l.EnterReadLock()),
            Pair("ExitWriteLock, TryEnterReadLock", threads, l => l.ExitWriteLock(), l => l.TryEnterReadLock(0),
                prepare: l => l.EnterWriteLock(), isPolled: false),
            Pair("ExitUpgradeableReadLock, TryEnterWriteLock", threads, l => l.ExitUpgradeableReadLock(),
                l => l.TryEnterWriteLock(0), prepare: l => l.EnterUpgradeableReadLock(), isPolled: false),
            Pair("Dispose, TryEnterReadLock", threads, l => l.Dispose(),
                l => Fails<ObjectDisposedException>(() => l.TryEnterReadLock(0)), isPolled: false),
        };
    }

    public static IEnumerable<(string, Action, Action, Action?)> OfBlockingCollections()
    {
        Runner<BlockingCollection<int>> threads = With(() => new BlockingCollection<int>(1));
        return new[]
        {
            Pair("Add, Count", threads, c => c.Add(1), c => c.Count == 1),
            Pair("TryAdd, ToArray", threads, c => c.TryAdd(1), c => c.ToArray().Length == 1),
            Pair("Add, TryTake", threads, c => c.Add(1), c => c.TryTake(out _)),
            Pair("AddToAny, TryTakeFromAny", threads, c => BlockingCollection<int>.AddToAny(new[] { c }, 1),
                c => BlockingCollection<int>.TryTakeFromAny(new[] { c }, out _) == 0),
            Pair("Take, TryAdd", threads, c => c.Take(), c => c.TryAdd(2), prepare: c => c.TryAdd(1)),
            Pair("CompleteAdding, IsAddingCompleted", threads, c => c.CompleteAdding(), c => c.IsAddingCompleted),
            Pair("CompleteAdding, IsCompleted", threads, c => c.CompleteAdding(), c => c.IsCompleted),
            Pair("CompleteAdding, TryAdd", threads, c => c.CompleteAdding(),
                c => Fails<InvalidOperationException>(() => c.TryAdd(1))),
        };
    }

    public static IEnumerable<(string, Action, Action, Action?)> OfChannels()
    {
        Runner<Channel<int>> threads = With(() => Channel.CreateBounded<int>(1));
        Runner<Channel<int>> readers = With(() =>
            Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true }));
        return new[]
        {
            Pair("TryWrite, TryRead", threads, c => c.Writer.TryWrite(1), c => c.Reader.TryRead(out _)),
            Pair("TryWrite, TryRead of a single reader", readers, c => c.Writer.TryWrite(1), c => c.Reader.TryRead(out _)),
            Pair("TryWrite, TryPeek", threads, c => c.Writer.TryWrite(1), c => c.Reader.TryPeek(out _)),
            Pair("TryWrite, Count", threads, c => c.Writer.TryWrite(1), c => c.Reader.Count == 1),
            Pair("TryRead, TryPeek", threads, c => c.Reader.TryRead(out _), c => !c.Reader.TryPeek(out _),
                prepare: c => c.Writer.TryWrite(1)),
            Pair("WriteAsync, ReadAsync", threads, c => c.Writer.WriteAsync(1).AsTask(),
                c => c.Reader.ReadAsync().IsCompleted, isPolled: false),
            Pair("WriteAsync, WaitToReadAsync", threads, c => c.Writer.WriteAsync(1).AsTask(),
                c => c.Reader.WaitToReadAsync().IsCompleted, isPolled: false),
            Pair("TryRead, TryWrite", threads, c => c.Reader.TryRead(out _), c => c.Writer.TryWrite(2),
                prepare: c => c.Writer.TryWrite(1)),
            Pair("ReadAsync, WaitToWriteAsync", threads, c => c.Reader.ReadAsync().AsTask(),
                c => c.Writer.WaitToWriteAsync().IsCompleted, prepare: c => c.Writer.TryWrite(1), isPolled: false),
            Pair("Complete, TryWrite", threads, c => c.Writer.Complete(), c => !c.Writer.TryWrite(1)),
            Pair("Complete, Completion", threads, c => c.Writer.Complete(), c => c.Reader.Completion.IsCompleted),
        };
    }

    public static IEnumerable<(string, Action, Action, Action?)> OfTasks()
    {
        Runner<TaskCompletionSource<int>> source = With(() => new TaskCompletionSource<int>());
        ValueTask NoResult(TaskCompletionSource<int> s) => new(s.Task);
        ValueTask<int> Result(TaskCompletionSource<int> s) => new(s.Task);
        foreach (var (name, looks) in new (string, Func<TaskCompletionSource<int>, bool>)[]
        {
            ("IsCompleted", s => s.Task.IsCompleted), ("Status", s => s.Task.Status == TaskStatus.RanToCompletion),
            ("IsCompletedSuccessfully", s => s.Task.IsCompletedSuccessfully),
            ("ValueTask.IsCompleted", s => NoResult(s).IsCompleted),
            ("ValueTask.IsCompletedSuccessfully", s => NoResult(s).IsCompletedSuccessfully),
            ("ValueTask<T>.IsCompleted", s => Result(s).IsCompleted),
            ("ValueTask<T>.IsCompletedSuccessfully", s => Result(s).IsCompletedSuccessfully),
        })
        {
            yield return Pair("SetResult, " + name, source, s => s.SetResult(1), looks);
        }
        foreach (var (name, looks) in new (string, Func<TaskCompletionSource<int>, bool>)[]
        {
            ("IsFaulted", s => s.Task.IsFaulted), ("Exception", s => s.Task.Exception != null),
            ("ValueTask.IsFaulted", s => NoResult(s).IsFaulted), ("ValueTask<T>.IsFaulted", s => Result(s).IsFaulted),
        })
        {
            yield return Pair("SetException, " + name, source, s => s.SetException(new TimeoutException()), looks);
        }
        foreach (var (name, looks) in new (string, Func<TaskCompletionSource<int>, bool>)[]
        {
            ("IsCanceled", s => s.Task.IsCanceled), ("ValueTask.IsCanceled", s => NoResult(s).IsCanceled),
            ("ValueTask<T>.IsCanceled", s => Result(s).IsCanceled),
        })
        {
            yield return Pair("SetCanceled, " + name, source, s => s.SetCanceled(), looks);
        }
    }

    public static IEnumerable<(string, Action, Action, Action?)> OfTimers()
    {
        Runner<System.Threading.Timer> plain = With(() => new System.Threading.Timer(_ => { }));
        Runner<PeriodicTimer> periodic = With(() => new PeriodicTimer(Timeout.InfiniteTimeSpan));
        Runner<System.Timers.Timer> events = With(() => new System.Timers.Timer(60_000));
        bool IsTaken(PeriodicTimer timer) => Fails<InvalidOperationException>(() => timer.WaitForNextTickAsync());
        return new[]
        {
            Pair("Dispose, Change", plain, t => t.Dispose(), t => !t.Change(1, 1), isPolled: false),
            Pair("Dispose, WaitForNextTickAsync", periodic, t => t.Dispose(), t => t.WaitForNextTickAsync().IsCompleted,
                isPolled: false),
            // Only the first one is allowed to wait.
            Pair("WaitForNextTickAsync, itself", periodic, t => IsTaken(t), IsTaken, isPolled: false),
            Pair("Period, itself", periodic, t => t.Period = TimeSpan.FromDays(1), t => t.Period.TotalDays == 1),
            Pair("Start, Enabled", events, t => t.Start(), t => t.Enabled),
            Pair("Enabled, itself", events, t => t.Enabled = true, t => t.Enabled),
            Pair("Stop, Enabled", events, t => t.Stop(), t => !t.Enabled, prepare: t => t.Start()),
            Pair("Close, Enabled", events, t => t.Close(), t => !t.Enabled, prepare: t => t.Start()),
            Pair("BeginInit, Enabled", events, t => t.BeginInit(), t => !t.Enabled, prepare: t => t.Start()),
            Pair("EndInit, Enabled", events, t => t.EndInit(), t => t.Enabled, prepare: t =>
            {
                t.BeginInit();
                t.Start();
            }),
            Pair("Interval, itself", events, t => t.Interval = 70_000, t => t.Interval == 70_000),
            Pair("AutoReset, itself", events, t => t.AutoReset = false, t => !t.AutoReset),
            Pair("Dispose, Start", events, t => t.Dispose(), t => Fails<ObjectDisposedException>(() => t.Start()),
                isPolled: false),
            Pair("the end of using, Start", events, t => ((IDisposable)t).Dispose(),
                t => Fails<ObjectDisposedException>(() => t.Start()), isPolled: false),
        };
    }

    public static IEnumerable<(string, Action, Action, Action?)> OfStreams()
    {
        static async IAsyncEnumerable<int> Count()
        {
            for (var i = 1; i < 5; i++)
            {
                yield return i;
            }
            await Task.CompletedTask;
        }

        Runner<ValueTaskSourceTargets.Promise> source = With(() => new ValueTaskSourceTargets.Promise(isAsynchronous: false));
        return new[]
        {
            Pair("MoveNextAsync, Current", With(() => Count().GetAsyncEnumerator()), e => _ = e.MoveNextAsync(),
                e => e.Current == 1, isPolled: false),
            Pair("SetResult, IsCompleted", source, s => s.Complete(1), s => s.Result.IsCompleted),
            Pair("SetException, IsCompleted", source, s => s.Fail(new TimeoutException()), s => s.Result.IsCompleted),
#if NET9_0_OR_GREATER
            // Only the first one gets the tasks.
            Pair("MoveNextAsync of WhenEach, another one", With(() =>
            {
                var tasks = Task.WhenEach(Task.CompletedTask);
                return (First: tasks.GetAsyncEnumerator(), Second: tasks.GetAsyncEnumerator());
            }), s => _ = s.First.MoveNextAsync(), s => !s.Second.MoveNextAsync().Result, isPolled: false),
#endif
        };
    }

    public static IEnumerable<(string, Action, Action, Action?)> OfLoops() => new[]
    {
        Pair<ParallelLoopState>("Stop, IsStopped", InLoop, s => s.Stop(), s => s.IsStopped),
        Pair<ParallelLoopState>("Stop, ShouldExitCurrentIteration", InLoop, s => s.Stop(), s => s.ShouldExitCurrentIteration),
        Pair<ParallelLoopState>("Break, LowestBreakIteration", InLoop, s => s.Break(), s => s.LowestBreakIteration != null),
        Pair<ParallelLoopState>("an exception, IsExceptional", InLoop, _ => throw new TimeoutException(), s => s.IsExceptional),
    };

    // -----------------------------------------------------------------
    // Between two iterations
    // -----------------------------------------------------------------

    /// <summary>All of them have a bug, too: they rely on nobody else running between two iterations.</summary>
    public static IEnumerable<(string, Action, string)> OfIterations()
    {
        var loops = new (string, Action<int, ParallelOptions, Action<int>>)[]
        {
            ("For", (count, options, body) => Parallel.For(0, count, options, body)),
            ("ForEach", (count, options, body) => Parallel.ForEach(Enumerable.Range(0, count).Where(_ => true), options, body)),
            ("Invoke", (count, options, body) =>
                Parallel.Invoke(options, Enumerable.Range(0, count).Select(i => new Action(() => body(i))).ToArray())),
            ("ForAsync", (count, options, body) => Parallel.ForAsync(0, count, options, (i, _) =>
            {
                body(i);
                return default;
            }).GetAwaiter().GetResult()),
            ("ForEachAsync", (count, options, body) => Parallel.ForEachAsync(Enumerable.Range(0, count), options, (i, _) =>
            {
                body(i);
                return default;
            }).GetAwaiter().GetResult()),
        };
        foreach (var (name, loop) in loops)
        {
            yield return (name, () => IsCanceledAfterAnIteration(loop), "The loop has ended after two iterations.");
            yield return (name, () => AnotherThreadGoesOn(loop), "Another thread has done all the others.");
            // In contrast to the others, this one does not wait until somebody tells it about the cancellation.
            if (name != "Invoke")
            {
                yield return (name, () => GoesOnAfterTheCancellation(loop), "The first iteration has noticed the cancellation.");
            }
        }
        yield return ("ForEach with a list", GrowsBeforeTheLoop, "The list has grown.");
    }

    private static void IsCanceledAfterAnIteration(Action<int, ParallelOptions, Action<int>> loop)
    {
        // Here, a thread takes the second and the third one at once.
        const int count = 6;
        using var source = new CancellationTokenSource();
        var calls = 0;
        Run(() => RunUntilCanceled(loop, count, source.Token, _ => Volatile.Write(ref calls, calls + 1)), () =>
        {
            Action cancel = source.Cancel;
            if (Volatile.Read(ref calls) == 2)
            {
                cancel();
            }
        });
        Expect(calls != 2, "The loop has ended after two iterations.");
    }

    private static void GoesOnAfterTheCancellation(Action<int, ParallelOptions, Action<int>> loop)
    {
        using var source = new CancellationTokenSource();
        var hasNoticed = false;
        var goesOn = false;
        Run(() => RunUntilCanceled(loop, 2, source.Token, _ =>
        {
            goesOn |= hasNoticed;
            hasNoticed = source.IsCancellationRequested;
        }), source.Cancel);
        Expect(!goesOn, "The first iteration has noticed the cancellation.");
    }

    private static void RunUntilCanceled(Action<int, ParallelOptions, Action<int>> loop, int count, CancellationToken token,
        Action<int> body)
    {
        try
        {
            loop(count, new ParallelOptions { MaxDegreeOfParallelism = 1, CancellationToken = token }, body);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void AnotherThreadGoesOn(Action<int, ParallelOptions, Action<int>> loop)
    {
        var first = 0;
        var other = 0;
        loop(3, new ParallelOptions { MaxDegreeOfParallelism = 2 }, i =>
        {
            var current = Environment.CurrentManagedThreadId;
            switch (i)
            {
                case 0:
                    Volatile.Write(ref first, current);
                    break;
                case 1 when Volatile.Read(ref first) is not 0 and var thread && thread != current:
                    other = current;
                    break;
                case 2:
                    Expect(other != current, "Another thread has done all the others.");
                    break;
            }
        });
    }

    private static void GrowsBeforeTheLoop()
    {
        var numbers = new List<int> { 0 };
        var hasStarted = 0;
        var calls = 0;
        Run(() =>
        {
            var list = numbers;
            Action<int> body = _ => Interlocked.Increment(ref calls);
            Volatile.Write(ref hasStarted, 1);
            Parallel.ForEach(list, body);
        }, () =>
        {
            var list = numbers;
            if (Volatile.Read(ref hasStarted) == 1)
            {
                list.Add(1);
            }
        });
        Expect(calls == 1, "The list has grown.");
    }
}
