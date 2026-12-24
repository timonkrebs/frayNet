using System.Collections.Concurrent;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="Partitioner"/>, used by the IL rewriter. Others
/// are not necessary: those for lists and arrays do not use locks.
/// </summary>
[Replaces(typeof(Partitioner))]
public static class ControlledPartitioner
{
    public static OrderablePartitioner<TSource> Create<TSource>(IEnumerable<TSource> source) =>
        Create(source, EnumerablePartitionerOptions.None);

    public static OrderablePartitioner<TSource> Create<TSource>(IEnumerable<TSource> source,
        EnumerablePartitionerOptions partitionerOptions)
    {
        // Rejects what .NET rejects.
        _ = Partitioner.Create(source, partitionerOptions);
        return new EnumerablePartitioner<TSource>(source,
            buffersItems: !partitionerOptions.HasFlag(EnumerablePartitionerOptions.NoBuffering));
    }

    // Without a size, .NET creates three ranges per processor.

    public static OrderablePartitioner<Tuple<int, int>> Create(int fromInclusive, int toExclusive) =>
        FrayRuntime.ControlledContext() is { } runContext
            ? Partitioner.Create(fromInclusive, toExclusive,
                (int)Math.Max(1, ((long)toExclusive - fromInclusive) / (3 * runContext.ProcessorCount)))
            : Partitioner.Create(fromInclusive, toExclusive);

    public static OrderablePartitioner<Tuple<long, long>> Create(long fromInclusive, long toExclusive) =>
        FrayRuntime.ControlledContext() is { } runContext
            ? Partitioner.Create(fromInclusive, toExclusive,
                (long)Math.Max(1, ((decimal)toExclusive - fromInclusive) / (3 * runContext.ProcessorCount)))
            : Partitioner.Create(fromInclusive, toExclusive);
}
