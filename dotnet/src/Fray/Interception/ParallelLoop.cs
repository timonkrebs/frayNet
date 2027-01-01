using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Fray.Core;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// The loops of <see cref="Parallel"/> under Fray's control. They distribute the iterations
/// among several threads in the same way as those of .NET. But these would wait for each
/// other in reality, and it depends on the time and on the machine who does what.
/// </summary>
internal static class ParallelLoop
{
    // -----------------------------------------------------------------
    // Ending a loop early
    // -----------------------------------------------------------------

    /// <summary>Whether the threads of a loop may go on. All of them can change that.</summary>
    public sealed class Status
    {
        private readonly RunContext _runContext;
        private bool _isCanceled;

        public Status(RunContext runContext) => _runContext = runContext;

        public bool HasFailed { get; private set; }

        public bool IsStopped { get; private set; }

        public long? LowestBreakIteration { get; private set; }

        public bool HasEnded => HasFailed || IsStopped || _isCanceled || LowestBreakIteration != null;

        public bool HasEndedBefore(long iteration) =>
            HasFailed || IsStopped || _isCanceled || iteration > LowestBreakIteration;

        /// <summary>A scheduling point.</summary>
        public void BeforeOperation(MemoryOpType type) => _runContext.BeforeObjectOperation(this, type);

        public void Fail()
        {
            using var call = RunContext.BeginCall();
            BeforeOperation(MemoryOpType.MemoryWrite);
            HasFailed = true;
        }

        public void Cancel()
        {
            using var call = RunContext.BeginCall();
            BeforeOperation(MemoryOpType.MemoryWrite);
            _isCanceled = true;
        }

        public void Stop()
        {
            using var call = RunContext.BeginCall();
            BeforeOperation(MemoryOpType.MemoryWrite);
            if (LowestBreakIteration != null)
            {
                throw new InvalidOperationException("Stop was called after Break was called.");
            }
            IsStopped = true;
        }

        public void Break(long iteration)
        {
            using var call = RunContext.BeginCall();
            BeforeOperation(MemoryOpType.MemoryWrite);
            if (IsStopped)
            {
                throw new InvalidOperationException("Break was called after Stop was called.");
            }
            if (!HasFailed && !_isCanceled)
            {
                LowestBreakIteration = Math.Min(iteration, LowestBreakIteration ?? long.MaxValue);
            }
        }

        public ParallelLoopResult Result => CreateResult(!HasEnded, LowestBreakIteration);
    }

    /// <summary>
    /// What stands behind the <see cref="ParallelLoopState"/> that a thread passes to the code of
    /// the test. Only .NET can create a real one, so this belongs to an empty one.
    /// </summary>
    public sealed class State
    {
        private static readonly ConditionalWeakTable<ParallelLoopState, State> States = new();

        public readonly Status Loop;
        public readonly ParallelLoopState Handle;

        /// <summary>The one that the thread executes at the moment.</summary>
        public long Iteration;

        public State(Status loop)
        {
            Loop = loop;
            Handle = (ParallelLoopState)RuntimeHelpers.GetUninitializedObject(typeof(ParallelLoopState));
            States.Add(Handle, this);
        }

        /// <summary>Null if .NET has created it.</summary>
        public static State? Of(ParallelLoopState? handle) =>
            handle != null && States.TryGetValue(handle, out var state) ? state : null;
    }

    private static ParallelLoopResult CreateResult(bool isCompleted, long? lowestBreakIteration)
    {
        var result = default(ParallelLoopResult);
        Completed(ref result) = isCompleted;
        LowestBreak(ref result) = lowestBreakIteration;
        return result;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_completed")]
    private static extern ref bool Completed(ref ParallelLoopResult result);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lowestBreakIteration")]
    private static extern ref long? LowestBreak(ref ParallelLoopResult result);

    // -----------------------------------------------------------------
    // For
    // -----------------------------------------------------------------

    /// <summary>
    /// The iterations of a loop, in as many ranges as there are threads. Each thread begins
    /// with another one, takes more and more iterations at once, and then helps the others.
    /// </summary>
    private sealed class Ranges
    {
        private const int MaxIterationsAtOnce = 16;

        private readonly (long Next, long End)[] _ranges;
        private int _threads;

        public Ranges(long from, long to, int threads)
        {
            var count = (ulong)(to - from);
            var size = Math.Max(1, count / (ulong)Math.Max(2, threads));
            _ranges = new (long, long)[count / size + (count % size > 0 ? 1u : 0)];
            for (var i = 0; i < _ranges.Length; i++)
            {
                var next = from + (long)((ulong)i * size);
                _ranges[i] = (next, i == _ranges.Length - 1 ? to : next + (long)size);
            }
        }

        public bool AreEmpty => _ranges.All(range => range.Next == range.End);

        public int FirstOfNextThread() => _threads++ % _ranges.Length;

        /// <param name="range">With which one the thread goes on.</param>
        /// <param name="count">How many iterations it takes if there are enough.</param>
        /// <param name="from">The first of them.</param>
        /// <param name="to">The one after the last of them.</param>
        public bool TryTake(ref int range, ref int count, out long from, out long to)
        {
            for (var i = 0; i < _ranges.Length; i++)
            {
                (from, var end) = _ranges[range];
                if (from < end)
                {
                    to = (ulong)(end - from) > (ulong)count ? from + count : end;
                    _ranges[range].Next = to;
                    count = Math.Min(2 * count, MaxIterationsAtOnce);
                    return true;
                }
                range = (range + 1) % _ranges.Length;
            }
            from = to = 0;
            return false;
        }
    }

    /// <param name="body">Gets the local value of the thread and returns the next one.</param>
    /// <param name="passesState">Otherwise, the body does not get any <see cref="ParallelLoopState"/>.</param>
    /// <param name="localInit">Creates the first local value.</param>
    /// <param name="localFinally">Gets the last one.</param>
    public static ParallelLoopResult For<TLocal>(long from, long to, ParallelOptions options,
        Func<long, ParallelLoopState, TLocal, TLocal> body, bool passesState, Func<TLocal>? localInit = null,
        Action<TLocal>? localFinally = null)
    {
        if (to <= from)
        {
            return CreateResult(isCompleted: true, lowestBreakIteration: null);
        }
        var runContext = FrayRuntime.ControlledContext()!;
        ThrowIfCanceled(options);
        var settings = new ParallelSettings(options);
        var ranges = new Ranges(from, to, settings.MaxThreads ?? runContext.ProcessorCount);
        return Run(runContext, options, status => new TaskReplicator(runContext, settings, () =>
        {
            int range;
            var count = 1;
            long iteration;
            long end;
            using (RunContext.BeginCall())
            {
                // It depends on this who gets which iterations.
                runContext.BeforeObjectOperation(ranges, MemoryOpType.MemoryWrite);
                range = ranges.FirstOfNextThread();
                if (!ranges.TryTake(ref range, ref count, out iteration, out end) || status.HasEndedBefore(iteration))
                {
                    return;
                }
            }
            RunThread(status, passesState, localInit, localFinally, (state, local) =>
            {
                var hasMore = true;
                while (hasMore)
                {
                    for (; iteration < end; iteration++)
                    {
                        status.BeforeOperation(MemoryOpType.MemoryRead);
                        if (status.HasEndedBefore(iteration))
                        {
                            break;
                        }
                        if (state != null)
                        {
                            state.Iteration = iteration;
                        }
                        local.Value = LibraryCode.Call(body, iteration, state?.Handle!, local.Value!);
                    }
                    using var call = RunContext.BeginCall();
                    runContext.BeforeObjectOperation(ranges, MemoryOpType.MemoryWrite);
                    hasMore = ranges.TryTake(ref range, ref count, out iteration, out end) &&
                        !status.HasEndedBefore(iteration);
                }
            });
        }, hasWork: () => !ranges.AreEmpty, stopsOnFailure: true));
    }

    // -----------------------------------------------------------------
    // ForEach
    // -----------------------------------------------------------------

    /// <inheritdoc cref="For"/>
    /// <param name="body">Also gets the index of the item.</param>
    public static ParallelLoopResult ForEach<TSource, TLocal>(IEnumerable<TSource> source, ParallelOptions options,
        Func<TSource, ParallelLoopState, long, TLocal, TLocal> body, bool passesState, Func<TLocal>? localInit = null,
        Action<TLocal>? localFinally = null)
    {
        const string method = $"{nameof(Parallel)}.{nameof(Parallel.ForEach)}";
        ThrowIfCanceled(options);
        switch (source)
        {
            case TSource[] array:
                return For(0, array.Length, options, (i, state, local) =>
                {
                    MemoryHooks.OnElementRead(array, (nint)i);
                    return LibraryCode.Call(body, array[i], state, i, local);
                }, passesState, localInit, localFinally);
            case IList<TSource> list:
                CollectionHooks.OnCall(list, CollectionUse.Peek, method, isVirtual: true);
                return For(0, list.Count, options, (i, state, local) =>
                {
                    CollectionHooks.OnCall(list, CollectionUse.Read, method, isVirtual: true);
                    return LibraryCode.Call(body, list[(int)i], state, i, local);
                }, passesState, localInit, localFinally);
            default:
                return ForEach(new EnumerablePartitioner<TSource>(source, buffersItems: true), options, body, passesState,
                    localInit, localFinally);
        }
    }

    /// <inheritdoc cref="For"/>
    /// <param name="body">Also gets the index of the item, if the partitioner knows it.</param>
    public static ParallelLoopResult ForEach<TSource, TLocal>(Partitioner<TSource> source, ParallelOptions options,
        Func<TSource, ParallelLoopState, long, TLocal, TLocal> body, bool passesState, Func<TLocal>? localInit = null,
        Action<TLocal>? localFinally = null)
    {
        ThrowIfCanceled(options);
        return source is OrderablePartitioner<TSource> orderable
            ? ForEachItem(orderable.GetOrderableDynamicPartitions(), options,
                (item, state, local) => LibraryCode.Call(body, item.Value, state, item.Key, local), item => item.Key,
                passesState, localInit, localFinally)
            : ForEachItem(source.GetDynamicPartitions(), options,
                (item, state, local) => LibraryCode.Call(body, item, state, 0, local), indexOf: null,
                passesState, localInit, localFinally);
    }

    /// <param name="items">Everybody who enumerates them gets other ones.</param>
    private static ParallelLoopResult ForEachItem<TItem, TLocal>(IEnumerable<TItem>? items, ParallelOptions options,
        Func<TItem, ParallelLoopState, TLocal, TLocal> body, Func<TItem, long>? indexOf, bool passesState,
        Func<TLocal>? localInit, Action<TLocal>? localFinally)
    {
        if (items == null)
        {
            throw new InvalidOperationException("The Partitioner returned a null partitioner source.");
        }
        var runContext = FrayRuntime.ControlledContext()!;
        // Code of the test, or of Fray, has its own scheduling points.
        var belongsToNet = items.GetType().Assembly == typeof(Partitioner).Assembly;
        try
        {
            return Run(runContext, options, status => new TaskReplicator(runContext, new ParallelSettings(options), () =>
            {
                IEnumerator<TItem>? enumerator = null;
                try
                {
                    RunThread(status, passesState, localInit, localFinally, (state, local) =>
                    {
                        enumerator = items.GetEnumerator() ??
                            throw new InvalidOperationException("The source returned a null enumerator.");
                        while (true)
                        {
                            if (belongsToNet)
                            {
                                runContext.BeforeObjectOperation(items, MemoryOpType.MemoryWrite);
                            }
                            if (!LibraryCode.MoveNext(enumerator))
                            {
                                break;
                            }
                            var item = enumerator.Current;
                            if (state != null)
                            {
                                state.Iteration = indexOf?.Invoke(item) ?? 0;
                            }
                            local.Value = body(item, state?.Handle!, local.Value!);
                            status.BeforeOperation(MemoryOpType.MemoryRead);
                            if (indexOf == null ? status.HasEnded : status.HasEndedBefore(indexOf(item)))
                            {
                                break;
                            }
                        }
                    });
                }
                finally
                {
                    if (enumerator != null)
                    {
                        LibraryCode.Dispose(enumerator);
                    }
                }
            }, hasWork: () => true, stopsOnFailure: true));
        }
        finally
        {
            (items as IDisposable)?.Dispose();
        }
    }

    // -----------------------------------------------------------------
    // Common to all loops
    // -----------------------------------------------------------------

    private static void RunThread<TLocal>(Status status, bool passesState, Func<TLocal>? localInit,
        Action<TLocal>? localFinally, Action<State?, StrongBox<TLocal>> loop)
    {
        var local = new StrongBox<TLocal>();
        var isInitialized = false;
        try
        {
            var state = passesState ? new State(status) : null;
            if (localInit != null)
            {
                local.Value = LibraryCode.Call(localInit);
                isInitialized = true;
            }
            loop(state, local);
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            status.Fail();
            throw;
        }
        finally
        {
            if (isInitialized)
            {
                LibraryCode.Call(localFinally!, local.Value!);
            }
        }
    }

    private static ParallelLoopResult Run(RunContext runContext, ParallelOptions options,
        Func<Status, TaskReplicator> createReplicator)
    {
        var token = options.CancellationToken;
        var status = new Status(runContext);
        OperationCanceledException? cancellation = null;
        var registration = !token.CanBeCanceled ? default : CancellationCallbacks.Register(token, () =>
        {
            cancellation = new OperationCanceledException(token);
            status.Cancel();
        });
        try
        {
            createReplicator(status).Run();
        }
        catch (AggregateException e)
        {
            Throw(e, token);
        }
        finally
        {
            ControlledCancellationTokenRegistration.Dispose(ref registration);
        }
        return cancellation == null ? status.Result : throw cancellation;
    }

    private static void ThrowIfCanceled(ParallelOptions options)
    {
        var token = options.CancellationToken;
        if (token.CanBeCanceled)
        {
            ControlledCancellationToken.ThrowIfCancellationRequested(ref token);
        }
    }

    /// <summary>If all threads only failed because of the cancellation, the caller gets one of their exceptions.</summary>
    private static void Throw(AggregateException exception, CancellationToken token)
    {
        using var call = RunContext.BeginCall();
        var isCanceled = token.IsCancellationRequested && exception.InnerExceptions.All(inner =>
            inner is OperationCanceledException canceled && canceled.CancellationToken == token);
        ExceptionDispatchInfo.Throw(isCanceled ? exception.InnerExceptions[0] : exception);
    }

    // -----------------------------------------------------------------
    // Invoke
    // -----------------------------------------------------------------

    /// <summary>For more actions than that, .NET does not start a task each.</summary>
    private const int MaxTasks = 10;

    public static void Invoke(ParallelOptions options, Action[] actions)
    {
        var token = options.CancellationToken;
        var scheduler = options.TaskScheduler ?? TaskScheduler.Current;
        ThrowIfCanceled(options);
        if (actions.Length == 0)
        {
            return;
        }
        try
        {
            if (actions.Length > MaxTasks || (uint)options.MaxDegreeOfParallelism < (uint)actions.Length)
            {
                TakeTurns(options, actions);
            }
            else
            {
                var others = actions.Skip(1).Select(action => ControlledTaskFactory.StartNew(Task.Factory, action, token,
                    TaskCreationOptions.None, scheduler)).ToArray();
                var first = ControlledTaskCreation.Create(actions[0], token);
                ControlledTaskCreation.RunSynchronously(first, scheduler);
                ControlledTask.WaitAll(others.Prepend(first).ToArray());
            }
        }
        catch (AggregateException e)
        {
            Throw(e, token);
        }
    }

    private static void TakeTurns(ParallelOptions options, Action[] actions)
    {
        var runContext = FrayRuntime.ControlledContext()!;
        var exceptions = new List<Exception>();
        var next = 0;
        try
        {
            new TaskReplicator(runContext, new ParallelSettings(options), () =>
            {
                while (true)
                {
                    Action action;
                    using (RunContext.BeginCall())
                    {
                        runContext.BeforeObjectOperation(actions, MemoryOpType.MemoryWrite);
                        if (next == actions.Length)
                        {
                            return;
                        }
                        action = actions[next++];
                    }
                    try
                    {
                        LibraryCode.Call(action);
                    }
                    catch (Exception e) when (e is not TargetTerminateException)
                    {
                        exceptions.Add(e);
                    }
                    ThrowIfCanceled(options);
                }
            }, hasWork: () => next < actions.Length, stopsOnFailure: false).Run();
        }
        catch (AggregateException e)
        {
            exceptions.AddRange(e.InnerExceptions);
        }
        if (exceptions.Count > 0)
        {
            throw new AggregateException(exceptions);
        }
    }
}
