namespace Fray.Interception;

/// <summary>
/// Replacement for the method of <see cref="TaskAsyncEnumerableExtensions"/> that blocks
/// the calling thread, used by the IL rewriter.
/// </summary>
[Replaces(typeof(TaskAsyncEnumerableExtensions))]
public static class ControlledTaskAsyncEnumerableExtensions
{
    /// <summary>The same as in .NET, except for how it waits.</summary>
    public static IEnumerable<T> ToBlockingEnumerable<T>(IAsyncEnumerable<T> source, CancellationToken cancellationToken)
    {
        var enumerator = source.GetAsyncEnumerator(cancellationToken);
        try
        {
            while (WaitFor(enumerator.MoveNextAsync()))
            {
                yield return enumerator.Current;
            }
        }
        finally
        {
            WaitFor(enumerator.DisposeAsync());
        }
    }

    private static T WaitFor<T>(ValueTask<T> valueTask)
    {
        if (valueTask.IsCompleted)
        {
            return valueTask.Result;
        }
        var awaiter = ControlledValueTask.AsTask(ref valueTask).GetAwaiter();
        return ControlledAwaiter.GetResult(ref awaiter);
    }

    private static void WaitFor(ValueTask valueTask)
    {
        if (valueTask.IsCompleted)
        {
            valueTask.GetAwaiter().GetResult();
            return;
        }
        var awaiter = ControlledValueTask.AsTask(ref valueTask).GetAwaiter();
        ControlledAwaiter.GetResult(ref awaiter);
    }
}
