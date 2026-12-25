using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Value tasks that have neither a task nor Fray behind them, but an
/// <see cref="IValueTaskSource"/> of the test, such as an async iterator. The source
/// itself decides when it completes and how, and who runs the code that waits for it.
/// </summary>
internal static class ValueTaskSources
{
    private static readonly ConcurrentDictionary<Type, Action<object, Action>> Registrations = new();

    /// <summary>Whether threads under Fray's control complete it.</summary>
    /// <param name="source">What is behind a value task, but not a task.</param>
    public static bool IsControlled(object source) =>
        source is IPendingValueTask || CallbackHooks.IsRewritten(source.GetType().Assembly);

    /// <summary>
    /// What has to be awaited instead of the boxed <paramref name="valueTask"/>: an <see cref="IPendingValueTask"/>,
    /// or the source itself if it knows on its own where to go on.
    /// </summary>
    /// <param name="source">What is behind the value task.</param>
    public static object Find(object valueTask, object source) => IsControlled(source) ? source : new Foreign(valueTask);

    /// <summary>One that threads complete which Fray does not control.</summary>
    private sealed class Foreign : IPendingValueTask
    {
        private readonly object _valueTask;

        public Foreign(object valueTask) => _valueTask = valueTask;

        public ResourceType Type => ResourceType.Task;

        /// <summary>Libraries usually have a <see cref="ManualResetValueTaskSourceCore{TResult}"/> in their sources, too.</summary>
        public Completer Completer => Completer.Source;

        public Task StartAwaiting() => ControlledTask.Controlled(CompletionOf(_valueTask, isCompleted: false));
    }

    /// <summary>
    /// Many sources let nobody go on on the thread that completes them, but use the thread pool. That is up to the
    /// context, however, if there is one, and they ask it on that very thread. Fray has to notice there that they have
    /// completed: if a thread of the test has done it, it can see that right afterwards.
    /// </summary>
    private sealed class CompletingThread : SynchronizationContext
    {
        public static readonly CompletingThread Instance = new();

        public override void Post(SendOrPostCallback d, object? state) => d(state);

        public override SynchronizationContext CreateCopy() => this;
    }

    /// <summary>
    /// Returns a task that completes together with the value task, on the same thread. Nobody else may await that one.
    /// </summary>
    public static Task CompletionOf(ValueTask valueTask) => CompletionOf(valueTask, valueTask.IsCompleted);

    /// <inheritdoc cref="CompletionOf(ValueTask)"/>
    public static Task CompletionOf<TResult>(ValueTask<TResult> valueTask) => CompletionOf(valueTask, valueTask.IsCompleted);

    private static Task CompletionOf(object valueTask, bool isCompleted)
    {
        var completion = new TaskCompletionSource();
        if (isCompleted)
        {
            completion.SetResult();
        }
        else
        {
            var context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(CompletingThread.Instance);
            // The thread that completes the source does not become one of the test because of this.
            var flow = ExecutionContext.SuppressFlow();
            try
            {
                Registrations.GetOrAdd(valueTask.GetType(), FindRegistration)(valueTask, completion.SetResult);
            }
            finally
            {
                flow.Undo();
                SynchronizationContext.SetSynchronizationContext(context);
            }
        }
        return completion.Task;
    }

    private static Action<object, Action> FindRegistration(Type valueTask)
    {
        if (!valueTask.IsGenericType)
        {
            return Register;
        }
        return typeof(ValueTaskSources)
            .GetMethod(nameof(RegisterWithResult), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(valueTask.GenericTypeArguments).CreateDelegate<Action<object, Action>>();
    }

    // Not UnsafeOnCompleted: with a context, .NET 8 and 10 would throw another exception if somebody else has already
    // awaited the source.

    private static void Register(object valueTask, Action continuation) =>
        ((ValueTask)valueTask).GetAwaiter().OnCompleted(continuation);

    private static void RegisterWithResult<TResult>(object valueTask, Action continuation) =>
        ((ValueTask<TResult>)valueTask).GetAwaiter().OnCompleted(continuation);
}
