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
/// itself decides when it completes and how; Fray only waits for that.
/// </summary>
internal static class ValueTaskSources
{
    private static readonly ConcurrentDictionary<Type, Action<object, Action>> Registrations = new();

    /// <summary>Whether threads under Fray's control complete it.</summary>
    /// <param name="source">What is behind a value task, but not a task.</param>
    public static bool IsControlled(object source) =>
        source is IPendingValueTask || CallbackHooks.IsRewritten(source.GetType().Assembly);

    /// <summary>What to do with the boxed <paramref name="valueTask"/> to await it.</summary>
    /// <param name="source">What is behind it.</param>
    public static IPendingValueTask Find(object valueTask, object source) =>
        source as IPendingValueTask ?? new Awaited(valueTask, IsControlled(source));

    private sealed class Awaited : IPendingValueTask
    {
        private readonly object _valueTask;
        private readonly bool _isControlled;

        public Awaited(object valueTask, bool isControlled)
        {
            _valueTask = valueTask;
            _isControlled = isControlled;
        }

        public ResourceType Type => ResourceType.Task;

        public Task StartAwaiting() => ValueTaskSources.StartAwaiting(_valueTask, _isControlled);
    }

    /// <inheritdoc cref="IPendingValueTask.StartAwaiting"/>
    public static Task StartAwaiting(object valueTask, bool isControlled = true)
    {
        var completion = new Completion();
        Registrations.GetOrAdd(valueTask.GetType(), FindRegistration)(valueTask, completion.Signal);
        return isControlled ? ControlledTask.Track(completion.Task) : ControlledTask.Controlled(completion.Task);
    }

    private sealed class Completion : TaskCompletionSource
    {
        public void Signal() => SetResult();
    }

    /// <summary>Whether this belongs to a continuation of Fray that only wakes a thread.</summary>
    /// <param name="state">What a source gets together with the continuation.</param>
    public static bool OnlyWakes(object? state) => state is Action { Target: Completion };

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

    // Without the context, which is not up to the source here.

    private static void Register(object valueTask, Action continuation) =>
        ((ValueTask)valueTask).ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);

    private static void RegisterWithResult<TResult>(object valueTask, Action continuation) =>
        ((ValueTask<TResult>)valueTask).ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);
}
