#if NET10_0_OR_GREATER
namespace Fray.Interception;

/// <summary>
/// Replacement for <see cref="Enumerable.Shuffle"/>, used by the IL rewriter. .NET would use
/// <see cref="Random.Shared"/>. As there, every enumeration has another order.
/// </summary>
[Replaces(typeof(Enumerable))]
public static class ControlledShuffle
{
    public static IEnumerable<TSource> Shuffle<TSource>(IEnumerable<TSource> source) =>
        RandomNumbers.CurrentRun == null ? source.Shuffle() : source.OrderBy(_ => SharedRandom.Instance.NextInt64());
}

/// <summary>The same for <see cref="AsyncEnumerable.Shuffle"/>.</summary>
[Replaces(typeof(AsyncEnumerable))]
public static class ControlledAsyncShuffle
{
    public static IAsyncEnumerable<TSource> Shuffle<TSource>(IAsyncEnumerable<TSource> source) =>
        RandomNumbers.CurrentRun == null ? source.Shuffle() : source.OrderBy(_ => SharedRandom.Instance.NextInt64());
}
#endif
