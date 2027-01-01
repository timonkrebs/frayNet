using System.Collections;
using System.Collections.Concurrent;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Stands in for the partitioner that .NET uses for an <see cref="IEnumerable{T}"/>. The threads
/// take turns to get items, but whoever waits for the other one does not block for real.
/// </summary>
internal sealed class EnumerablePartitioner<TSource> : OrderablePartitioner<TSource>
{
    /// <summary>How many items a thread gets at once in the end.</summary>
    private static readonly int MaxBufferedItems = typeof(TSource).IsValueType ? 128 : 512 / IntPtr.Size;

    /// <summary>After so many turns, it gets twice as many.</summary>
    private const int TurnsUntilGrowth = 3;

    private readonly IEnumerable<TSource> _source;
    private readonly bool _buffersItems;

    public EnumerablePartitioner(IEnumerable<TSource> source, bool buffersItems)
        : base(keysOrderedInEachPartition: true, keysOrderedAcrossPartitions: false, keysNormalized: true)
    {
        _source = source;
        _buffersItems = buffersItems;
    }

    public override bool SupportsDynamicPartitions => true;

    public override IList<IEnumerator<KeyValuePair<long, TSource>>> GetOrderablePartitions(int partitionCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(partitionCount);
        var items = new Items(_source, _buffersItems, partitionCount);
        return Enumerable.Range(0, partitionCount).Select(_ => items.GetEnumerator()).ToArray();
    }

    public override IEnumerable<KeyValuePair<long, TSource>> GetOrderableDynamicPartitions() =>
        new Items(_source, _buffersItems, partitions: null);

    /// <summary>Everybody who enumerates them gets other ones.</summary>
    private sealed class Items : IEnumerable<KeyValuePair<long, TSource>>, IDisposable
    {
        private readonly IEnumerator<TSource> _reader;
        private readonly bool _buffersItems;
        private readonly object _lock = new();
        private int _partitions;
        private long _count;
        private bool _isOver;
        private bool _isDisposed;

        /// <param name="partitions">After how many of them nobody needs the source anymore. Null if whoever asks for the items decides that.</param>
        public Items(IEnumerable<TSource> source, bool buffersItems, int? partitions)
        {
            CollectionHooks.OnCall(source, CollectionUse.Read, "." + nameof(IEnumerable.GetEnumerator), isVirtual: true);
            _reader = source.GetEnumerator();
            _buffersItems = buffersItems;
            _partitions = partitions ?? 0;
        }

        public IEnumerator<KeyValuePair<long, TSource>> GetEnumerator()
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            return new Partition(this, _buffersItems ? MaxBufferedItems : 1);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>Returns how many there are. If the source throws, nobody gets anything anymore.</summary>
        public int Read(KeyValuePair<long, TSource>[] items, int count)
        {
            var read = 0;
            ControlledMonitor.Enter(_lock);
            try
            {
                while (!_isOver && read < count)
                {
                    _isOver = true;
                    CollectionHooks.OnMoveNext(_reader);
                    if (LibraryCode.MoveNext(_reader))
                    {
                        items[read++] = new KeyValuePair<long, TSource>(_count++, _reader.Current);
                        _isOver = false;
                    }
                }
                return read;
            }
            finally
            {
                ControlledMonitor.Exit(_lock);
            }
        }

        public void EndPartition()
        {
            if (Interlocked.Decrement(ref _partitions) == 0)
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            if (!_isDisposed)
            {
                _isDisposed = true;
                LibraryCode.Dispose(_reader);
            }
        }
    }

    private sealed class Partition : IEnumerator<KeyValuePair<long, TSource>>
    {
        private readonly Items _source;
        private readonly KeyValuePair<long, TSource>[] _items;
        private int _count;
        private int _position = -1;
        private int _nextCount = 1;
        private int _turns;

        public Partition(Items source, int maxCount)
        {
            _source = source;
            _items = new KeyValuePair<long, TSource>[maxCount];
        }

        public KeyValuePair<long, TSource> Current => _position >= 0
            ? _items[_position]
            : throw new InvalidOperationException("MoveNext must be called at least once before calling Current.");

        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (_position < _count - 1)
            {
                _position++;
                return true;
            }
            if (_turns++ == TurnsUntilGrowth)
            {
                _turns = 1;
                _nextCount = Math.Min(2 * _nextCount, _items.Length);
            }
            _count = _source.Read(_items, _nextCount);
            _position = 0;
            return _count > 0;
        }

        public void Reset() => throw new NotSupportedException();

        public void Dispose() => _source.EndPartition();
    }
}
