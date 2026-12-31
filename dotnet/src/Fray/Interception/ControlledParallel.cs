using System.Collections.Concurrent;
using System.Numerics;

namespace Fray.Interception;

/// <summary>
/// Replacements for the methods of <see cref="Parallel"/>, used by the IL rewriter (see
/// <see cref="ParallelLoop"/>). The real ones reject invalid arguments.
/// </summary>
[Replaces(typeof(Parallel))]
public static class ControlledParallel
{
    private static bool IsControlled(params object?[] arguments) =>
        FrayRuntime.ControlledContext() != null && arguments.All(argument => argument != null);

    private static bool SupportsLoops<TSource>(Partitioner<TSource> source, bool needsIndex = false) =>
        source.SupportsDynamicPartitions && (!needsIndex || ((OrderablePartitioner<TSource>)source).KeysNormalized);

    // -----------------------------------------------------------------
    // Invoke
    // -----------------------------------------------------------------

    public static void Invoke(params Action[] actions) => Invoke(new ParallelOptions(), actions);

    public static void Invoke(ParallelOptions parallelOptions, params Action[] actions)
    {
        // The test may change its array meanwhile.
        actions = actions?.ToArray()!;
        if (IsControlled(parallelOptions, actions) && !actions!.Contains(null!))
        {
            ParallelLoop.Invoke(parallelOptions, actions!);
        }
        else
        {
            Parallel.Invoke(parallelOptions, actions!);
        }
    }

    // -----------------------------------------------------------------
    // For
    // -----------------------------------------------------------------

    public static ParallelLoopResult For(int fromInclusive, int toExclusive, Action<int> body) =>
        For(fromInclusive, toExclusive, new ParallelOptions(), body);

    public static ParallelLoopResult For(long fromInclusive, long toExclusive, Action<long> body) =>
        For(fromInclusive, toExclusive, new ParallelOptions(), body);

    public static ParallelLoopResult For(int fromInclusive, int toExclusive, ParallelOptions parallelOptions,
        Action<int> body) =>
        IsControlled(parallelOptions, body)
            ? ParallelLoop.For<object?>(fromInclusive, toExclusive, parallelOptions, (i, _, _) =>
            {
                LibraryCode.Call(body, (int)i);
                return null;
            }, passesState: false)
            : Parallel.For(fromInclusive, toExclusive, parallelOptions, body);

    public static ParallelLoopResult For(long fromInclusive, long toExclusive, ParallelOptions parallelOptions,
        Action<long> body) =>
        IsControlled(parallelOptions, body)
            ? ParallelLoop.For<object?>(fromInclusive, toExclusive, parallelOptions, (i, _, _) =>
            {
                LibraryCode.Call(body, i);
                return null;
            }, passesState: false)
            : Parallel.For(fromInclusive, toExclusive, parallelOptions, body);

    public static ParallelLoopResult For(int fromInclusive, int toExclusive, Action<int, ParallelLoopState> body) =>
        For(fromInclusive, toExclusive, new ParallelOptions(), body);

    public static ParallelLoopResult For(long fromInclusive, long toExclusive, Action<long, ParallelLoopState> body) =>
        For(fromInclusive, toExclusive, new ParallelOptions(), body);

    public static ParallelLoopResult For(int fromInclusive, int toExclusive, ParallelOptions parallelOptions,
        Action<int, ParallelLoopState> body) =>
        IsControlled(parallelOptions, body)
            ? ParallelLoop.For<object?>(fromInclusive, toExclusive, parallelOptions, (i, state, _) =>
            {
                LibraryCode.Call(body, (int)i, state);
                return null;
            }, passesState: true)
            : Parallel.For(fromInclusive, toExclusive, parallelOptions, body);

    public static ParallelLoopResult For(long fromInclusive, long toExclusive, ParallelOptions parallelOptions,
        Action<long, ParallelLoopState> body) =>
        IsControlled(parallelOptions, body)
            ? ParallelLoop.For<object?>(fromInclusive, toExclusive, parallelOptions, (i, state, _) =>
            {
                LibraryCode.Call(body, i, state);
                return null;
            }, passesState: true)
            : Parallel.For(fromInclusive, toExclusive, parallelOptions, body);

    public static ParallelLoopResult For<TLocal>(int fromInclusive, int toExclusive, Func<TLocal> localInit,
        Func<int, ParallelLoopState, TLocal, TLocal> body, Action<TLocal> localFinally) =>
        For(fromInclusive, toExclusive, new ParallelOptions(), localInit, body, localFinally);

    public static ParallelLoopResult For<TLocal>(long fromInclusive, long toExclusive, Func<TLocal> localInit,
        Func<long, ParallelLoopState, TLocal, TLocal> body, Action<TLocal> localFinally) =>
        For(fromInclusive, toExclusive, new ParallelOptions(), localInit, body, localFinally);

    public static ParallelLoopResult For<TLocal>(int fromInclusive, int toExclusive, ParallelOptions parallelOptions,
        Func<TLocal> localInit, Func<int, ParallelLoopState, TLocal, TLocal> body, Action<TLocal> localFinally) =>
        IsControlled(parallelOptions, localInit, body, localFinally)
            ? ParallelLoop.For(fromInclusive, toExclusive, parallelOptions,
                (i, state, local) => LibraryCode.Call(body, (int)i, state, local), passesState: true, localInit, localFinally)
            : Parallel.For(fromInclusive, toExclusive, parallelOptions, localInit, body, localFinally);

    public static ParallelLoopResult For<TLocal>(long fromInclusive, long toExclusive, ParallelOptions parallelOptions,
        Func<TLocal> localInit, Func<long, ParallelLoopState, TLocal, TLocal> body, Action<TLocal> localFinally) =>
        IsControlled(parallelOptions, localInit, body, localFinally)
            ? ParallelLoop.For(fromInclusive, toExclusive, parallelOptions, body, passesState: true, localInit, localFinally)
            : Parallel.For(fromInclusive, toExclusive, parallelOptions, localInit, body, localFinally);

    // -----------------------------------------------------------------
    // ForEach
    // -----------------------------------------------------------------

    public static ParallelLoopResult ForEach<TSource>(IEnumerable<TSource> source, Action<TSource> body) =>
        ForEach(source, new ParallelOptions(), body);

    public static ParallelLoopResult ForEach<TSource>(IEnumerable<TSource> source, ParallelOptions parallelOptions,
        Action<TSource> body) =>
        IsControlled(source, parallelOptions, body)
            ? ParallelLoop.ForEach<TSource, object?>(source, parallelOptions, (item, _, _, _) =>
            {
                LibraryCode.Call(body, item);
                return null;
            }, passesState: false)
            : Parallel.ForEach(source, parallelOptions, body);

    public static ParallelLoopResult ForEach<TSource>(IEnumerable<TSource> source,
        Action<TSource, ParallelLoopState> body) =>
        ForEach(source, new ParallelOptions(), body);

    public static ParallelLoopResult ForEach<TSource>(IEnumerable<TSource> source, ParallelOptions parallelOptions,
        Action<TSource, ParallelLoopState> body) =>
        IsControlled(source, parallelOptions, body)
            ? ParallelLoop.ForEach<TSource, object?>(source, parallelOptions, (item, state, _, _) =>
            {
                LibraryCode.Call(body, item, state);
                return null;
            }, passesState: true)
            : Parallel.ForEach(source, parallelOptions, body);

    public static ParallelLoopResult ForEach<TSource>(IEnumerable<TSource> source,
        Action<TSource, ParallelLoopState, long> body) =>
        ForEach(source, new ParallelOptions(), body);

    public static ParallelLoopResult ForEach<TSource>(IEnumerable<TSource> source, ParallelOptions parallelOptions,
        Action<TSource, ParallelLoopState, long> body) =>
        IsControlled(source, parallelOptions, body)
            ? ParallelLoop.ForEach<TSource, object?>(source, parallelOptions, (item, state, i, _) =>
            {
                LibraryCode.Call(body, item, state, i);
                return null;
            }, passesState: true)
            : Parallel.ForEach(source, parallelOptions, body);

    public static ParallelLoopResult ForEach<TSource, TLocal>(IEnumerable<TSource> source, Func<TLocal> localInit,
        Func<TSource, ParallelLoopState, TLocal, TLocal> body, Action<TLocal> localFinally) =>
        ForEach(source, new ParallelOptions(), localInit, body, localFinally);

    public static ParallelLoopResult ForEach<TSource, TLocal>(IEnumerable<TSource> source,
        ParallelOptions parallelOptions, Func<TLocal> localInit, Func<TSource, ParallelLoopState, TLocal, TLocal> body,
        Action<TLocal> localFinally) =>
        IsControlled(source, parallelOptions, localInit, body, localFinally)
            ? ParallelLoop.ForEach(source, parallelOptions,
                (item, state, _, local) => LibraryCode.Call(body, item, state, local), passesState: true, localInit, localFinally)
            : Parallel.ForEach(source, parallelOptions, localInit, body, localFinally);

    public static ParallelLoopResult ForEach<TSource, TLocal>(IEnumerable<TSource> source, Func<TLocal> localInit,
        Func<TSource, ParallelLoopState, long, TLocal, TLocal> body, Action<TLocal> localFinally) =>
        ForEach(source, new ParallelOptions(), localInit, body, localFinally);

    public static ParallelLoopResult ForEach<TSource, TLocal>(IEnumerable<TSource> source,
        ParallelOptions parallelOptions, Func<TLocal> localInit,
        Func<TSource, ParallelLoopState, long, TLocal, TLocal> body, Action<TLocal> localFinally) =>
        IsControlled(source, parallelOptions, localInit, body, localFinally)
            ? ParallelLoop.ForEach(source, parallelOptions, body, passesState: true, localInit, localFinally)
            : Parallel.ForEach(source, parallelOptions, localInit, body, localFinally);

    // -----------------------------------------------------------------
    // ForEach with a partitioner
    // -----------------------------------------------------------------

    public static ParallelLoopResult ForEach<TSource>(Partitioner<TSource> source, Action<TSource> body) =>
        ForEach(source, new ParallelOptions(), body);

    public static ParallelLoopResult ForEach<TSource>(Partitioner<TSource> source, ParallelOptions parallelOptions,
        Action<TSource> body) =>
        IsControlled(source, parallelOptions, body) && SupportsLoops(source)
            ? ParallelLoop.ForEach<TSource, object?>(source, parallelOptions, (item, _, _, _) =>
            {
                LibraryCode.Call(body, item);
                return null;
            }, passesState: false)
            : Parallel.ForEach(source, parallelOptions, body);

    public static ParallelLoopResult ForEach<TSource>(Partitioner<TSource> source,
        Action<TSource, ParallelLoopState> body) =>
        ForEach(source, new ParallelOptions(), body);

    public static ParallelLoopResult ForEach<TSource>(Partitioner<TSource> source, ParallelOptions parallelOptions,
        Action<TSource, ParallelLoopState> body) =>
        IsControlled(source, parallelOptions, body) && SupportsLoops(source)
            ? ParallelLoop.ForEach<TSource, object?>(source, parallelOptions, (item, state, _, _) =>
            {
                LibraryCode.Call(body, item, state);
                return null;
            }, passesState: true)
            : Parallel.ForEach(source, parallelOptions, body);

    public static ParallelLoopResult ForEach<TSource>(OrderablePartitioner<TSource> source,
        Action<TSource, ParallelLoopState, long> body) =>
        ForEach(source, new ParallelOptions(), body);

    public static ParallelLoopResult ForEach<TSource>(OrderablePartitioner<TSource> source,
        ParallelOptions parallelOptions, Action<TSource, ParallelLoopState, long> body) =>
        IsControlled(source, parallelOptions, body) && SupportsLoops(source, needsIndex: true)
            ? ParallelLoop.ForEach<TSource, object?>(source, parallelOptions, (item, state, i, _) =>
            {
                LibraryCode.Call(body, item, state, i);
                return null;
            }, passesState: true)
            : Parallel.ForEach(source, parallelOptions, body);

    public static ParallelLoopResult ForEach<TSource, TLocal>(Partitioner<TSource> source, Func<TLocal> localInit,
        Func<TSource, ParallelLoopState, TLocal, TLocal> body, Action<TLocal> localFinally) =>
        ForEach(source, new ParallelOptions(), localInit, body, localFinally);

    public static ParallelLoopResult ForEach<TSource, TLocal>(Partitioner<TSource> source,
        ParallelOptions parallelOptions, Func<TLocal> localInit, Func<TSource, ParallelLoopState, TLocal, TLocal> body,
        Action<TLocal> localFinally) =>
        IsControlled(source, parallelOptions, localInit, body, localFinally) && SupportsLoops(source)
            ? ParallelLoop.ForEach(source, parallelOptions,
                (item, state, _, local) => LibraryCode.Call(body, item, state, local), passesState: true, localInit, localFinally)
            : Parallel.ForEach(source, parallelOptions, localInit, body, localFinally);

    public static ParallelLoopResult ForEach<TSource, TLocal>(OrderablePartitioner<TSource> source,
        Func<TLocal> localInit, Func<TSource, ParallelLoopState, long, TLocal, TLocal> body,
        Action<TLocal> localFinally) =>
        ForEach(source, new ParallelOptions(), localInit, body, localFinally);

    public static ParallelLoopResult ForEach<TSource, TLocal>(OrderablePartitioner<TSource> source,
        ParallelOptions parallelOptions, Func<TLocal> localInit,
        Func<TSource, ParallelLoopState, long, TLocal, TLocal> body, Action<TLocal> localFinally) =>
        IsControlled(source, parallelOptions, localInit, body, localFinally) && SupportsLoops(source, needsIndex: true)
            ? ParallelLoop.ForEach(source, parallelOptions, body, passesState: true, localInit, localFinally)
            : Parallel.ForEach(source, parallelOptions, localInit, body, localFinally);

    // -----------------------------------------------------------------
    // ForAsync and ForEachAsync
    // -----------------------------------------------------------------

    public static Task ForAsync<T>(T fromInclusive, T toExclusive, Func<T, CancellationToken, ValueTask> body)
        where T : notnull, IBinaryInteger<T> =>
        ForAsync(fromInclusive, toExclusive, new ParallelOptions(), body);

    public static Task ForAsync<T>(T fromInclusive, T toExclusive, CancellationToken cancellationToken,
        Func<T, CancellationToken, ValueTask> body) where T : notnull, IBinaryInteger<T> =>
        ForAsync(fromInclusive, toExclusive, new ParallelOptions { CancellationToken = cancellationToken }, body);

    public static Task ForAsync<T>(T fromInclusive, T toExclusive, ParallelOptions parallelOptions,
        Func<T, CancellationToken, ValueTask> body) where T : notnull, IBinaryInteger<T> =>
        IsControlled(fromInclusive, toExclusive, parallelOptions, body) && fromInclusive < toExclusive
            ? AsyncParallelLoop<T>.Start(parallelOptions, needsLock: false,
                _ => AsyncParallelItems.Range(fromInclusive, toExclusive), body)
            : Parallel.ForAsync(fromInclusive, toExclusive, parallelOptions, body);

    public static Task ForEachAsync<TSource>(IEnumerable<TSource> source,
        Func<TSource, CancellationToken, ValueTask> body) =>
        ForEachAsync(source, new ParallelOptions(), body);

    public static Task ForEachAsync<TSource>(IEnumerable<TSource> source, CancellationToken cancellationToken,
        Func<TSource, CancellationToken, ValueTask> body) =>
        ForEachAsync(source, new ParallelOptions { CancellationToken = cancellationToken }, body);

    public static Task ForEachAsync<TSource>(IEnumerable<TSource> source, ParallelOptions parallelOptions,
        Func<TSource, CancellationToken, ValueTask> body) =>
        IsControlled(source, parallelOptions, body)
            ? AsyncParallelLoop<TSource>.Start(parallelOptions, needsLock: true, _ => AsyncParallelItems.Of(source), body)
            : Parallel.ForEachAsync(source, parallelOptions, body);

    public static Task ForEachAsync<TSource>(IAsyncEnumerable<TSource> source,
        Func<TSource, CancellationToken, ValueTask> body) =>
        ForEachAsync(source, new ParallelOptions(), body);

    public static Task ForEachAsync<TSource>(IAsyncEnumerable<TSource> source, CancellationToken cancellationToken,
        Func<TSource, CancellationToken, ValueTask> body) =>
        ForEachAsync(source, new ParallelOptions { CancellationToken = cancellationToken }, body);

    public static Task ForEachAsync<TSource>(IAsyncEnumerable<TSource> source, ParallelOptions parallelOptions,
        Func<TSource, CancellationToken, ValueTask> body) =>
        IsControlled(source, parallelOptions, body)
            ? AsyncParallelLoop<TSource>.Start(parallelOptions, needsLock: true,
                token => ControlledAsyncEnumerable.GetAsyncEnumerator(source, token), body)
            : Parallel.ForEachAsync(source, parallelOptions, body);
}
