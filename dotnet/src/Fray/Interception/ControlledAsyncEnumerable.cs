using System.Runtime.CompilerServices;

namespace Fray.Interception;

/// <summary>
/// Replacement for <see cref="IAsyncEnumerable{T}.GetAsyncEnumerator"/>, used by the IL rewriter:
/// the start of an <c>await foreach</c>.
/// </summary>
[Replaces(typeof(IAsyncEnumerable<>))]
public static class ControlledAsyncEnumerable
{
    public static IAsyncEnumerator<T> GetAsyncEnumerator<T>(IAsyncEnumerable<T> source,
        CancellationToken cancellationToken)
    {
        if (source is IAsyncStateMachine)
        {
            AsyncIteratorHooks.OnSharedUse(source);
        }
        return source.GetAsyncEnumerator(cancellationToken);
    }
}
