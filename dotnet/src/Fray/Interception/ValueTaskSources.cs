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
    /// <summary>
    /// Their methods only wait for what they get from the test, and do so without any thread.
    /// The first one is part of .NET 10, the other one is a package for older versions.
    /// </summary>
    private static readonly HashSet<string?> AsyncLinq = new() { "System.Linq.AsyncEnumerable", "System.Linq.Async" };

    private static readonly ConditionalWeakTable<Assembly, object> Assemblies = new();
    private static readonly ConditionalWeakTable<Type, object> TasksOfAsyncLinq = new();
    private static readonly ConcurrentDictionary<Type, Action<object, Action>> Registrations = new();

    /// <summary>Whether threads under Fray's control complete it.</summary>
    /// <param name="source">What is behind a value task, but not a task.</param>
    public static bool IsControlled(object source) =>
        source is IPendingValueTask || (bool)Assemblies.GetValue(source.GetType().Assembly, static assembly =>
            CallbackHooks.IsRewritten(assembly) || AsyncLinq.Contains(assembly.GetName().Name));

    /// <summary>Whether this is the task of an async method like <c>CountAsync()</c>.</summary>
    public static bool IsOfAsyncLinq(Task task) =>
        (bool)TasksOfAsyncLinq.GetValue(task.GetType(), static type => type.GenericTypeArguments.Any(argument =>
            argument.IsAssignableTo(typeof(IAsyncStateMachine)) && AsyncLinq.Contains(argument.Assembly.GetName().Name)));

    /// <summary>What to do with the boxed <paramref name="valueTask"/> to await it.</summary>
    /// <param name="source">What is behind it.</param>
    public static IPendingValueTask? Find(object valueTask, object source) =>
        source as IPendingValueTask ?? (IsControlled(source) ? new Awaited(valueTask) : null);

    /// <param name="awaited">What is behind a value task, or the type of an awaiter.</param>
    public static NotSupportedException NotControlled(object awaited)
    {
        var type = awaited as Type ?? awaited.GetType();
        return UncontrolledCode.Reject(
            $"Fray: cannot wait for a {type}. Threads that Fray does not control may complete it, " +
            $"because the assembly {type.Assembly.GetName().Name} was not rewritten.");
    }

    private sealed class Awaited : IPendingValueTask
    {
        private readonly object _valueTask;

        public Awaited(object valueTask) => _valueTask = valueTask;

        public ResourceType Type => ResourceType.Task;

        public Task StartAwaiting() => ValueTaskSources.StartAwaiting(_valueTask);
    }

    /// <inheritdoc cref="IPendingValueTask.StartAwaiting"/>
    public static Task StartAwaiting(object valueTask)
    {
        var completion = new Completion();
        Registrations.GetOrAdd(valueTask.GetType(), FindRegistration)(valueTask, completion.Signal);
        return ControlledTask.Track(completion.Task);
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
