using System.Runtime.CompilerServices;

namespace Fray.Interception;

/// <summary>Replacements for the methods of <see cref="TaskAsyncEnumerableExtensions"/>, used by the IL rewriter.</summary>
[Replaces(typeof(TaskAsyncEnumerableExtensions))]
public static class ControlledTaskAsyncEnumerableExtensions
{
    // What these methods return, awaits the value tasks of the stream in .NET itself.

    public static ConfiguredCancelableAsyncEnumerable<T> ConfigureAwait<T>(IAsyncEnumerable<T> source,
        bool continueOnCapturedContext) =>
        TakeControl(source).ConfigureAwait(continueOnCapturedContext);

    public static ConfiguredCancelableAsyncEnumerable<T> WithCancellation<T>(IAsyncEnumerable<T> source,
        CancellationToken cancellationToken) =>
        TakeControl(source).WithCancellation(cancellationToken);

    private static IAsyncEnumerable<T> TakeControl<T>(IAsyncEnumerable<T> source) =>
        FrayRuntime.ControlledContext() == null || source == null || ValueTaskSources.IsControlled(source)
            ? source!
            : new ForeignStream<T>(source);

    /// <summary>A stream of code that was not rewritten.</summary>
    private sealed class ForeignStream<T> : IAsyncEnumerable<T>
    {
        private readonly IAsyncEnumerable<T> _source;

        public ForeignStream(IAsyncEnumerable<T> source) => _source = source;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken) =>
            new Enumerator(ControlledAsyncEnumerable.GetAsyncEnumerator(_source, cancellationToken));

        private sealed class Enumerator : IAsyncEnumerator<T>
        {
            private readonly IAsyncEnumerator<T> _source;

            public Enumerator(IAsyncEnumerator<T> source) => _source = source;

            public T Current => _source.Current;

            public ValueTask<bool> MoveNextAsync() => PendingValueTask.Await(_source.MoveNextAsync());

            public ValueTask DisposeAsync() => PendingValueTask.Await(ControlledAsyncDisposable.DisposeAsync(_source));
        }
    }

    /// <summary>The same as in .NET, except for how it waits.</summary>
    public static IEnumerable<T> ToBlockingEnumerable<T>(IAsyncEnumerable<T> source, CancellationToken cancellationToken)
    {
        var enumerator = ControlledAsyncEnumerable.GetAsyncEnumerator(source, cancellationToken);
        try
        {
            while (WaitFor(enumerator.MoveNextAsync()))
            {
                yield return enumerator.Current;
            }
        }
        finally
        {
            WaitFor(ControlledAsyncDisposable.DisposeAsync(enumerator));
        }
    }

    private static T WaitFor<T>(ValueTask<T> valueTask)
    {
        valueTask = PendingValueTask.Await(valueTask);
        if (valueTask.IsCompleted)
        {
            return valueTask.Result;
        }
        var awaiter = ControlledTask.GetAwaiter(ControlledValueTask.AsTask(ref valueTask));
        return ControlledAwaiter.GetResult(ref awaiter);
    }

    private static void WaitFor(ValueTask valueTask)
    {
        valueTask = PendingValueTask.Await(valueTask);
        if (valueTask.IsCompleted)
        {
            valueTask.GetAwaiter().GetResult();
            return;
        }
        var awaiter = ControlledTask.GetAwaiter(ControlledValueTask.AsTask(ref valueTask));
        ControlledAwaiter.GetResult(ref awaiter);
    }
}
