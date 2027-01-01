using System.Numerics;
using Fray.Core;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// The loop behind <see cref="Parallel.ForAsync{T}(T,T,Func{T,CancellationToken,ValueTask})"/> and
/// the methods called <c>ForEachAsync</c> under Fray's control. As in .NET, several workers
/// take turns to get an item, and call the body for it.
/// </summary>
internal sealed class AsyncParallelLoop<TItem>
{
    private readonly RunContext _runContext;
    private readonly ParallelSettings _settings;
    private readonly CancellationToken _token;
    private readonly Func<TItem, CancellationToken, ValueTask> _body;
    private readonly ExecutionContext? _executionContext = ExecutionContext.Capture();
    private readonly TaskCompletionSource _end = new();
    private readonly List<Exception> _exceptions = new();

    /// <summary>Tells the workers and the body to stop.</summary>
    private readonly CancellationTokenSource _cancellation = new();

    /// <summary>Whoever holds it gets an item. Null if that is possible in one step.</summary>
    private readonly SemaphoreSlim? _lock;

    private CancellationTokenRegistration _registration;
    private IAsyncEnumerator<TItem> _items = null!;
    private int _possibleWorkers;
    private int _activeWorkers;

    private AsyncParallelLoop(RunContext runContext, ParallelOptions options, bool needsLock,
        Func<TItem, CancellationToken, ValueTask> body)
    {
        _runContext = runContext;
        _settings = new ParallelSettings(options);
        _token = options.CancellationToken;
        _lock = needsLock ? new SemaphoreSlim(1, 1) : null;
        _possibleWorkers = _settings.MaxThreads ?? runContext.ProcessorCount;
        _body = body;
    }

    /// <param name="needsLock">Whether it takes more than one step to get an item.</param>
    /// <param name="getItems">Gets a token that is canceled as soon as the loop has to end.</param>
    public static Task Start(ParallelOptions options, bool needsLock,
        Func<CancellationToken, IAsyncEnumerator<TItem>?> getItems, Func<TItem, CancellationToken, ValueTask> body)
    {
        var runContext = FrayRuntime.ControlledContext()!;
        var token = options.CancellationToken;
        if (ControlledCancellationToken.GetIsCancellationRequested(ref token))
        {
            return Task.FromCanceled(token);
        }
        try
        {
            var loop = new AsyncParallelLoop<TItem>(runContext, options, needsLock, body);
            if (token.CanBeCanceled)
            {
                loop._registration = CancellationCallbacks.Register(token,
                    () => ControlledCancellationTokenSource.Cancel(loop._cancellation));
            }
            loop._items = getItems(loop._cancellation.Token) ??
                throw new InvalidOperationException("The source returned a null enumerator.");
            loop.StartWorker();
            return ControlledTask.Track(loop._end.Task);
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            return Task.FromException(e);
        }
    }

    private void StartWorker()
    {
        using (RunContext.BeginCall())
        {
            if (_possibleWorkers == 0)
            {
                return;
            }
            _possibleWorkers--;
            _activeWorkers++;
        }
        if (_settings.Scheduler != TaskScheduler.Default)
        {
            ControlledTaskFactory.StartNew(Task.Factory, () => { _ = WorkAsync(); }, CancellationToken.None,
                TaskCreationOptions.DenyChildAttach, _settings.Scheduler);
        }
        else if (_executionContext == null)
        {
            ControlledCarrier.UnsafeStart(_runContext, () => _ = WorkAsync(), "parallel-worker");
        }
        else
        {
            ControlledCarrier.UnsafeStart(_runContext,
                () => ExecutionContext.Run(_executionContext, _ => _ = WorkAsync(), null), "parallel-worker");
        }
    }

    /// <summary>A scheduling point.</summary>
    private bool HasToEnd()
    {
        using var call = RunContext.BeginCall();
        _runContext.BeforeObjectOperation(_cancellation, MemoryOpType.MemoryRead);
        return _cancellation.IsCancellationRequested;
    }

    /// <summary>In one step: nobody else gets one before it is clear which one this is.</summary>
    private bool TryGetItem(out TItem item)
    {
        using var call = RunContext.BeginCall();
        var hasItem = _items.MoveNextAsync().Result;
        item = _items.Current;
        return hasItem;
    }

    /// <summary>
    /// This is not rewritten, so it must not wait for anything but the result
    /// of <see cref="PendingValueTask"/>.
    /// </summary>
    private async Task WorkAsync()
    {
        var hasStartedNext = false;
        try
        {
            while (!HasToEnd())
            {
                TItem item;
                if (_lock == null)
                {
                    if (!TryGetItem(out item))
                    {
                        break;
                    }
                }
                else
                {
                    await PendingValueTask.Await(ControlledSemaphoreSlim.WaitAsync(_lock));
                    try
                    {
                        if (HasToEnd() || !await PendingValueTask.Await(LibraryCode.Call(_items.MoveNextAsync)))
                        {
                            break;
                        }
                        item = _items.Current;
                    }
                    finally
                    {
                        ControlledSemaphoreSlim.Release(_lock);
                    }
                }
                if (!hasStartedNext)
                {
                    hasStartedNext = true;
                    StartWorker();
                }
                await PendingValueTask.Await(LibraryCode.Call(_body, item, _cancellation.Token));
            }
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            RecordException(e);
        }
        if (!IsLast())
        {
            return;
        }
        try
        {
            ControlledCancellationTokenRegistration.Dispose(ref _registration);
            await PendingValueTask.Await(ControlledAsyncDisposable.DisposeAsync(_items));
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            RecordException(e);
        }
        Complete();
    }

    private bool IsLast()
    {
        using var call = RunContext.BeginCall();
        return --_activeWorkers == 0;
    }

    private void RecordException(Exception exception)
    {
        _exceptions.Add(exception);
        try
        {
            ControlledCancellationTokenSource.Cancel(_cancellation);
        }
        catch (AggregateException e)
        {
            _exceptions.AddRange(e.InnerExceptions);
        }
    }

    private void Complete()
    {
        bool isCanceled;
        using (RunContext.BeginCall())
        {
            ControlledTask.BeforeCompletion(_end.Task);
            isCanceled = _token.IsCancellationRequested;
        }
        if (isCanceled)
        {
            _end.SetCanceled(_token);
        }
        else if (_exceptions.Count > 0)
        {
            _end.SetException(_exceptions);
        }
        else
        {
            _end.SetResult();
        }
    }
}

/// <summary>What such a loop goes through if it is not asynchronous.</summary>
internal static class AsyncParallelItems
{
    public static IAsyncEnumerator<TItem>? Of<TItem>(IEnumerable<TItem> source)
    {
        CollectionHooks.OnCall(source, CollectionUse.Read, "." + nameof(source.GetEnumerator), isVirtual: true);
        return source.GetEnumerator() is { } enumerator ? new Items<TItem>(enumerator) : null;
    }

    public static IAsyncEnumerator<T> Range<T>(T from, T to) where T : IBinaryInteger<T> => new Numbers<T>(from, to);

    private sealed class Items<TItem> : IAsyncEnumerator<TItem>
    {
        private readonly IEnumerator<TItem> _enumerator;

        public Items(IEnumerator<TItem> enumerator) => _enumerator = enumerator;

        public TItem Current => _enumerator.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            CollectionHooks.OnMoveNext(_enumerator);
            return new ValueTask<bool>(LibraryCode.MoveNext(_enumerator));
        }

        public ValueTask DisposeAsync()
        {
            LibraryCode.Dispose(_enumerator);
            return default;
        }
    }

    private sealed class Numbers<T> : IAsyncEnumerator<T> where T : IBinaryInteger<T>
    {
        private readonly T _end;
        private T _next;

        public Numbers(T from, T to)
        {
            _next = from;
            _end = to;
            Current = from;
        }

        public T Current { get; private set; }

        public ValueTask<bool> MoveNextAsync()
        {
            FrayRuntime.ControlledContext()!.BeforeObjectOperation(this, MemoryOpType.MemoryWrite);
            if (_next >= _end)
            {
                return new ValueTask<bool>(false);
            }
            Current = _next++;
            return new ValueTask<bool>(true);
        }

        public ValueTask DisposeAsync() => default;
    }
}
