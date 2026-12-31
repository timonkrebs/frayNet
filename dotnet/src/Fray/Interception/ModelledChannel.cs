using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Fray.Core;
using Fray.Core.Contexts;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Stands in for every channel that rewritten code creates. A real one contains the
/// items and decides which of them to drop, but whoever has to wait for it does so here.
/// Without Fray, it does everything.
/// </summary>
internal sealed class ModelledChannel<T> : Channel<T>
{
    /// <summary>An operation that could not complete at once.</summary>
    private class Operation<TResult>
    {
        // Unlike a TaskCompletionSource, it passes on the exception that has canceled it.
        private AsyncTaskMethodBuilder<TResult> _builder = AsyncTaskMethodBuilder<TResult>.Create();
        private bool _isOver;

        public CancellationTokenRegistration Cancellation;

        /// <summary>Whether the thread that completes the operation may run the code that awaits it.</summary>
        public bool MayRunAtOnce { get; init; }

        public ValueTask<TResult> Result => new(Pending, 0);

        public ValueTask Completion => new(Pending, 0);

        private PendingValueTask<TResult> Pending => new(ControlledTask.Track(_builder.Task), ResourceType.Channel)
        {
            Completer = Completer.Channel,
            MayRunAtOnce = MayRunAtOnce,
        };

        /// <summary>From now on, nobody can begin to cancel it.</summary>
        public void Reserve() => Cancellation.Unregister();

        // Whoever completes several operations may run code of the test in between, which can cancel the others.

        public void Complete(TResult result)
        {
            if (!_isOver)
            {
                _isOver = true;
                Cancellation.Unregister();
                LibraryCode.Call(() => _builder.SetResult(result));
            }
        }

        public void Fail(Exception exception)
        {
            if (!_isOver)
            {
                _isOver = true;
                Cancellation.Unregister();
                LibraryCode.Call(() => _builder.SetException(exception));
                // Nobody has to look at it.
                _ = _builder.Task.Exception;
            }
        }
    }

    private sealed class WriteOperation : Operation<bool>
    {
        public required T Item { get; init; }
    }

    /// <summary>Who waits, in the order in which they came.</summary>
    private sealed class Model
    {
        /// <summary>They get an item.</summary>
        public readonly List<Operation<T>> Readers = new();

        /// <summary>They only want to know when to try to read.</summary>
        public readonly List<Operation<bool>> WaitingReaders = new();

        /// <summary>They have an item.</summary>
        public readonly List<WriteOperation> Writers = new();

        /// <summary>They only want to know when to try to write.</summary>
        public readonly List<Operation<bool>> WaitingWriters = new();
    }

    private readonly Channel<T> _items;
    private readonly int _capacity;
    private readonly bool _dropsItems;
    private readonly bool _hasSingleReader;
    private readonly bool _allowsSynchronousContinuations;

    /// <summary>
    /// Completes like that of the real channel, but a moment later: .NET may hold a lock when it does so, and code of
    /// the test can go on right then.
    /// </summary>
    private readonly TaskCompletionSource _completion;

    /// <summary>From then on, nobody has to wait anymore, so that the real channel can answer everything.</summary>
    private volatile bool _isClosed;

    /// <param name="items">The real channel.</param>
    /// <param name="capacity">How many items there is room for.</param>
    /// <param name="dropsItems">Whether it accepts more than that.</param>
    /// <param name="hasSingleReader">Whether the real channel relies on that.</param>
    /// <param name="allowsSynchronousContinuations">Whether an operation may run code that waits for it.</param>
    public ModelledChannel(Channel<T> items, int capacity = int.MaxValue, bool dropsItems = false,
        bool hasSingleReader = false, bool allowsSynchronousContinuations = false)
    {
        _items = items;
        _capacity = capacity;
        _dropsItems = dropsItems;
        _hasSingleReader = hasSingleReader;
        _allowsSynchronousContinuations = allowsSynchronousContinuations;
        _completion = new TaskCompletionSource(allowsSynchronousContinuations
            ? TaskCreationOptions.None
            : TaskCreationOptions.RunContinuationsAsynchronously);
        Reader = new ModelledReader(this);
        Writer = new ModelledWriter(this);
    }

    /// <summary>
    /// Null if Fray does not control the current thread. Otherwise this is a scheduling
    /// point, and the caller can do the rest of its operation in one step.
    /// </summary>
    private Model? BeforeOperation()
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return null;
        }
        runContext.BeforeObjectOperation(this, MemoryOpType.MemoryWrite);
        return ModelIn(runContext);
    }

    /// <inheritdoc cref="BeforeOperation"/>
    private Model? BeforeReading(string method, MemoryOpType type = MemoryOpType.MemoryWrite)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return null;
        }
        if (_hasSingleReader)
        {
            runContext.UnsafeOperation(new SingleReaderOperation(this, type, typeof(ChannelReader<T>), method));
        }
        else
        {
            runContext.BeforeObjectOperation(this, type);
        }
        return ModelIn(runContext);
    }

    private Model ModelIn(RunContext runContext) => runContext.StateOf(this, () => new Model());

    // The documentation only promises that synchronous continuations are possible. This is what .NET really does.

    private bool ReaderMayRunAtOnce(CancellationToken cancellationToken) => _allowsSynchronousContinuations &&
        (Environment.Version.Major >= 10 || _capacity == int.MaxValue || !cancellationToken.CanBeCanceled);

    private bool WriterMayRunAtOnce(CancellationToken cancellationToken) =>
        _allowsSynchronousContinuations && _capacity == 0 && cancellationToken.CanBeCanceled;

    /// <summary>A loop may repeat the operation until it succeeds.</summary>
    private static bool Polled(bool answer) => FrayRuntime.ControlledContext()?.Polled(answer) ?? answer;

    private TOperation Wait<TOperation, TResult>(List<TOperation> queue, TOperation operation, CancellationToken cancellationToken)
        where TOperation : Operation<TResult>
    {
        queue.Add(operation);
        operation.Cancellation = CancellationCallbacks.React(FrayRuntime.ControlledContext()!, cancellationToken, () =>
        {
            using var call = RunContext.BeginCall();
            // Another thread may complete it at the same time.
            BeforeOperation();
            queue.Remove(operation);
            operation.Fail(new OperationCanceledException(cancellationToken));
        });
        return operation;
    }

    private static List<TOperation> TakeAll<TOperation>(List<TOperation> queue)
    {
        var all = new List<TOperation>(queue);
        queue.Clear();
        return all;
    }

    /// <summary>Lets everybody try again who waits for the chance to do so.</summary>
    private void Wake(List<Operation<bool>> all)
    {
        if (Environment.Version.Major >= 10)
        {
            all.ForEach(operation => operation.Reserve());
        }
        foreach (var operation in all)
        {
            // Others may already go on, or cancel an operation that is still to come.
            BeforeOperation();
            operation.Complete(true);
        }
    }

    private static bool TryDequeue<TOperation>(List<TOperation> queue, [NotNullWhen(true)] out TOperation? operation)
        where TOperation : class
    {
        operation = queue.FirstOrDefault();
        return operation != null && queue.Remove(operation);
    }

    // -----------------------------------------------------------------
    // One step each. Whatever completes an operation may run code of the test, so this comes last.
    // -----------------------------------------------------------------

    /// <summary>Has to be called after whatever closes the channel or may take the last item.</summary>
    private void CompleteIfOver()
    {
        var real = _items.Reader.Completion;
        if (!real.IsCompleted || _completion.Task.IsCompleted)
        {
            return;
        }
        ControlledTask.Complete(_completion.Task, () =>
            real.IsCanceled ? _completion.TrySetCanceled(new TaskCanceledException(real).CancellationToken)
            : real.Exception is { } failure ? _completion.TrySetException(failure.InnerExceptions)
            : _completion.TrySetResult());
        // Nobody has to look at it.
        _ = _completion.Task.Exception;
    }

    private bool TryTake([MaybeNullWhen(false)] out T item)
    {
        var isTaken = _items.Reader.TryRead(out item);
        CompleteIfOver();
        return isTaken;
    }

    private bool TryTake(Model model, [MaybeNullWhen(false)] out T item)
    {
        if (TryTake(out item))
        {
            // There is room for another one.
            if (TryDequeue(model.Writers, out var next))
            {
                _items.Writer.TryWrite(next.Item);
                next.Complete(true);
            }
            else
            {
                Wake(TakeAll(model.WaitingWriters));
            }
            return true;
        }
        // Only a channel without any capacity is empty although somebody wants to write.
        if (TryDequeue(model.Writers, out var writer))
        {
            item = writer.Item;
            writer.Complete(true);
            return true;
        }
        return false;
    }

    private bool TryPut(Model model, T item)
    {
        if (TryDequeue(model.Readers, out var reader))
        {
            reader.Complete(item);
            return true;
        }
        // If there are any, the channel is empty. It may drop an item otherwise, which
        // can run code of the test. Without a capacity, it does not keep this one.
        var waiting = _capacity > 0 ? TakeAll(model.WaitingReaders) : new List<Operation<bool>>();
        var isWritten = _items.Writer.TryWrite(item);
        Wake(waiting);
        return isWritten;
    }

    private bool Close(Model model, Exception? error)
    {
        if (!Close(error))
        {
            return false;
        }
        // Nobody else comes anymore.
        var readers = TakeAll(model.Readers);
        var writers = TakeAll(model.Writers);
        var waitingForAny = TakeAll(model.WaitingReaders).Concat(TakeAll(model.WaitingWriters)).ToList();
        var closed = error switch
        {
            null => new ChannelClosedException(),
            OperationCanceledException => error,
            _ => new ChannelClosedException(error),
        };
        var completions = readers.Select(reader => (Action)(() => reader.Fail(closed)))
            .Concat(writers.Select(writer => (Action)(() => writer.Fail(closed))))
            .Concat(waitingForAny.Select(waiting => error == null
                ? (Action)(() => waiting.Complete(false))
                : () => waiting.Fail(error)));
        foreach (var complete in completions)
        {
            // As in Wake.
            BeforeOperation();
            complete();
        }
        return true;
    }

    private bool Close(Exception? error)
    {
        _isClosed = true;
        var isFirst = _items.Writer.TryComplete(error);
        CompleteIfOver();
        return isFirst;
    }

    // -----------------------------------------------------------------
    // What the test sees
    // -----------------------------------------------------------------

    private sealed class ModelledReader : ChannelReader<T>
    {
        private readonly ModelledChannel<T> _channel;
        private readonly ChannelReader<T> _items;

        public ModelledReader(ModelledChannel<T> channel)
        {
            _channel = channel;
            _items = channel._items.Reader;
        }

        public override Task Completion => FrayRuntime.ControlledContext() == null
            ? _items.Completion
            : ControlledTask.Track(_channel._completion.Task);

        public override bool CanCount => _items.CanCount;

        public override bool CanPeek => _items.CanPeek;

        public override int Count
        {
            get
            {
                using var call = RunContext.BeginCall();
                if (_channel.BeforeReading(nameof(Count), MemoryOpType.MemoryRead) != null)
                {
                    // A loop may wait for any number.
                    Polled(false);
                }
                return _items.Count;
            }
        }

        public override bool TryPeek([MaybeNullWhen(false)] out T item)
        {
            using var call = RunContext.BeginCall();
            var model = _channel.BeforeReading(nameof(TryPeek), MemoryOpType.MemoryRead);
            // A loop may also wait until there is no item anymore.
            Polled(false);
            if (_items.TryPeek(out item))
            {
                return true;
            }
            if (model is { Writers: [var writer, ..] })
            {
                item = writer.Item;
                return true;
            }
            return false;
        }

        public override bool TryRead([MaybeNullWhen(false)] out T item)
        {
            using var call = RunContext.BeginCall();
            return Polled(_channel.BeforeReading(nameof(TryRead)) is { } model
                ? _channel.TryTake(model, out item)
                : _channel.TryTake(out item));
        }

        public override ValueTask<T> ReadAsync(CancellationToken cancellationToken = default)
        {
            using var call = RunContext.BeginCall();
            if (_channel.BeforeReading(nameof(ReadAsync)) is not { } model || _channel._isClosed ||
                cancellationToken.IsCancellationRequested)
            {
                var result = _items.ReadAsync(cancellationToken);
                _channel.CompleteIfOver();
                return result;
            }
            if (_channel.TryTake(model, out var item))
            {
                return new ValueTask<T>(item);
            }
            var read = WaitInsteadOfEarlier(model.Readers, cancellationToken);
            if (_channel._capacity == 0)
            {
                _channel.Wake(TakeAll(model.WaitingWriters));
            }
            return read.Result;
        }

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
        {
            using var call = RunContext.BeginCall();
            if (_channel.BeforeReading(nameof(WaitToReadAsync)) is not { } model || _channel._isClosed ||
                cancellationToken.IsCancellationRequested)
            {
                return _items.WaitToReadAsync(cancellationToken);
            }
            if (_items.TryPeek(out _) || model.Writers.Count > 0)
            {
                return new ValueTask<bool>(true);
            }
            return WaitInsteadOfEarlier(model.WaitingReaders, cancellationToken).Result;
        }

        /// <summary>.NET cancels the earlier operation if it was promised that there is only one reader.</summary>
        private Operation<TResult> WaitInsteadOfEarlier<TResult>(List<Operation<TResult>> queue,
            CancellationToken cancellationToken)
        {
            var earlier = _channel._hasSingleReader ? TakeAll(queue) : new List<Operation<TResult>>();
            var operation = _channel.Wait<Operation<TResult>, TResult>(queue,
                new Operation<TResult> { MayRunAtOnce = _channel.ReaderMayRunAtOnce(cancellationToken) }, cancellationToken);
            earlier.ForEach(operation => operation.Fail(new OperationCanceledException()));
            return operation;
        }

        public override IAsyncEnumerable<T> ReadAllAsync(CancellationToken cancellationToken = default) =>
            FrayRuntime.ControlledContext() == null
                ? base.ReadAllAsync(cancellationToken)
                : new ChannelItems<T>(this, cancellationToken);
    }

    private sealed class ModelledWriter : ChannelWriter<T>
    {
        private readonly ModelledChannel<T> _channel;
        private readonly ChannelWriter<T> _items;

        public ModelledWriter(ModelledChannel<T> channel)
        {
            _channel = channel;
            _items = channel._items.Writer;
        }

        public override bool TryComplete(Exception? error = null)
        {
            using var call = RunContext.BeginCall();
            return _channel.BeforeOperation() is { } model ? _channel.Close(model, error) : _channel.Close(error);
        }

        public override bool TryWrite(T item)
        {
            using var call = RunContext.BeginCall();
            return Polled(_channel.BeforeOperation() is { } model ? _channel.TryPut(model, item) : _items.TryWrite(item));
        }

        public override ValueTask WriteAsync(T item, CancellationToken cancellationToken = default)
        {
            using var call = RunContext.BeginCall();
            if (_channel.BeforeOperation() is not { } model || _channel._isClosed || cancellationToken.IsCancellationRequested)
            {
                return _items.WriteAsync(item, cancellationToken);
            }
            if (_channel.TryPut(model, item))
            {
                return default;
            }
            var write = _channel.Wait<WriteOperation, bool>(model.Writers,
                new WriteOperation { Item = item, MayRunAtOnce = _channel.WriterMayRunAtOnce(cancellationToken) },
                cancellationToken);
            if (_channel._capacity == 0)
            {
                _channel.Wake(TakeAll(model.WaitingReaders));
            }
            return write.Completion;
        }

        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
        {
            using var call = RunContext.BeginCall();
            if (_channel.BeforeOperation() is not { } model || _channel._isClosed || cancellationToken.IsCancellationRequested)
            {
                return _items.WaitToWriteAsync(cancellationToken);
            }
            if (_channel._dropsItems || _channel._capacity == int.MaxValue || model.Readers.Count > 0 ||
                _channel._items.Reader.Count < _channel._capacity)
            {
                return new ValueTask<bool>(true);
            }
            return _channel.Wait<Operation<bool>, bool>(model.WaitingWriters,
                new Operation<bool> { MayRunAtOnce = _channel.WriterMayRunAtOnce(cancellationToken) }, cancellationToken).Result;
        }
    }
}

/// <summary>What <see cref="ChannelReader{T}.ReadAllAsync"/> returns, with the same code as in .NET.</summary>
internal sealed class ChannelItems<T> : IAsyncEnumerable<T>
{
    private readonly ChannelReader<T> _reader;
    private readonly CancellationToken _cancellationToken;

    public ChannelItems(ChannelReader<T> reader, CancellationToken cancellationToken)
    {
        _reader = reader;
        _cancellationToken = cancellationToken;
    }

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        new Enumerator(_reader, _cancellationToken, cancellationToken);

    private sealed class Enumerator : IAsyncEnumerator<T>
    {
        private readonly ChannelReader<T> _reader;
        private readonly CancellationTokenSource? _anyCancellation;
        private readonly CancellationToken _cancellationToken;
        private bool _hasWaited;
        private bool _hasEnded;

        public Enumerator(ChannelReader<T> reader, CancellationToken first, CancellationToken second)
        {
            _reader = reader;
            if (first.CanBeCanceled && second.CanBeCanceled && first != second)
            {
                _anyCancellation = ControlledCancellationTokenSource.CreateLinkedTokenSource(first, second);
                _cancellationToken = _anyCancellation.Token;
            }
            else
            {
                _cancellationToken = first.CanBeCanceled ? first : second;
            }
        }

        public T Current { get; private set; } = default!;

        public ValueTask<bool> MoveNextAsync() => PendingValueTask.Of(ReadNextAsync(), ResourceType.Channel);

        private async ValueTask<bool> ReadNextAsync()
        {
            var isOver = true;
            try
            {
                while (!_hasEnded)
                {
                    if (_hasWaited && _reader.TryRead(out var item))
                    {
                        Current = item;
                        isOver = false;
                        return true;
                    }
                    _hasWaited = await _reader.WaitToReadAsync(_cancellationToken).ConfigureAwait(false);
                    _hasEnded = !_hasWaited;
                }
                return false;
            }
            finally
            {
                if (isOver)
                {
                    End();
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            End();
            return default;
        }

        private void End()
        {
            _hasEnded = true;
            _anyCancellation?.Dispose();
        }
    }
}
