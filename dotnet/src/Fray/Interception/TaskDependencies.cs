using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Fray.Interception;

/// <summary>
/// Follows what .NET does once a task has completed, to find out which tasks cannot complete
/// before others: an async method does not go on before the task that it awaits.
/// </summary>
internal static class TaskDependencies
{
    private const BindingFlags InstanceFields =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly ConcurrentDictionary<Type, FieldInfo[]> Links = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo?> StateMachines = new();
    private static readonly ConcurrentDictionary<Type, Type?> StateMachineTypes = new();
    private static readonly ConcurrentDictionary<Type, bool> RuntimeAsyncTasks = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo?> Destinations = new();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_continuationObject")]
    private static extern ref object? ContinuationOf(Task task);

    /// <summary>
    /// Whether code that was not rewritten goes on when the task completes, on whichever thread does that. The
    /// test and Fray itself only ever use a <see cref="TaskScheduler"/> for it.
    /// </summary>
    public static bool IsAwaitedByLibrary(Task task)
    {
        var continuation = Volatile.Read(ref ContinuationOf(task));
        if (continuation is not List<object?> continuations)
        {
            return RunsAnywhere(continuation);
        }
        lock (continuations)
        {
            return continuations.Exists(RunsAnywhere);
        }
    }

    private static bool RunsAnywhere(object? continuation)
    {
        if (continuation == null)
        {
            return false;
        }
        var destination = Destinations.GetOrAdd(continuation.GetType(), static type =>
        {
            var fields = type.GetFields(InstanceFields);
            return Array.Find(fields, field => field.FieldType == typeof(TaskScheduler) || field.FieldType == typeof(SynchronizationContext));
        });
        return destination == null || destination.GetValue(continuation) == TaskScheduler.Default;
    }

    /// <summary>Whether something that code of the test completes has not completed yet.</summary>
    /// <param name="own">A task or an async iterator.</param>
    public static bool IsPending(object own) =>
        own is Task task ? !task.IsCompleted : AsyncIteratorHooks.IsSuspended(own);

    /// <summary>
    /// Returns, among others, the tasks that wait for one of <paramref name="own"/>, directly or not. One
    /// cannot see what happens within the code of a library: if it completes a task by itself
    /// as a consequence, that one is missing.
    /// </summary>
    public static HashSet<object> FindDependentOn(IEnumerable<object> own)
    {
        var found = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var remaining = new Stack<object?>(own);
        while (remaining.TryPop(out var current))
        {
            if (current != null && found.Add(current))
            {
                foreach (var next in Follow(current))
                {
                    remaining.Push(next);
                }
            }
        }
        return found;
    }

    private static IEnumerable<object?> Follow(object current)
    {
        switch (current)
        {
            case Task task:
                // The state machine is only an object of its own if it belongs to an async iterator.
                return new[] { ContinuationOf(task), (task.AsyncState as IPendingValueTask)?.Awaiting, StateMachineOf(task) };
            case Delegate action:
                return new[] { action.Target };
            case List<object?> continuations:
                lock (continuations)
                {
                    return continuations.ToArray();
                }
            case IAsyncStateMachine:
            case { } other when other.GetType().Assembly == typeof(Task).Assembly:
                return LinksOf(current.GetType()).SelectMany(field => Follow(field, current));
            default:
                return Array.Empty<object>();
        }
    }

    private static IEnumerable<object?> Follow(FieldInfo field, object owner)
    {
        var value = field.GetValue(owner);
        return field.FieldType.IsValueType
            ? LinksOf(field.FieldType).Select(inner => inner.GetValue(value))
            : new[] { value };
    }

    /// <summary>The fields that can lead to a task which waits.</summary>
    private static FieldInfo[] LinksOf(Type type) => Links.GetOrAdd(type, static type =>
    {
        var isSource = IsValueTaskSource(type);
        var fields = new List<FieldInfo>();
        for (var t = type; t != null; t = t.BaseType)
        {
            fields.AddRange(t.GetFields(InstanceFields).Where(field =>
                field.FieldType.IsAssignableTo(typeof(Task)) || field.FieldType.IsAssignableTo(typeof(Delegate)) ||
                IsValueTaskSource(field.FieldType) || (isSource && field.FieldType == typeof(object))));
        }
        return fields.ToArray();
    });

    private static bool IsValueTaskSource(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ManualResetValueTaskSourceCore<>);

    /// <summary>Null unless the task belongs to an async method that has been suspended.</summary>
    private static IAsyncStateMachine? StateMachineOf(Task task) =>
        (IAsyncStateMachine?)StateMachines.GetOrAdd(task.GetType(), static type =>
            FindStateMachine(type) is { IsValueType: false } ? type.GetField("StateMachine") : null)?.GetValue(task);

    /// <summary>The type that the compiler has made out of the async method to which a task belongs, if there is one.</summary>
    public static Type? FindStateMachine(Type task) => StateMachineTypes.GetOrAdd(task, static type =>
        type.GenericTypeArguments.FirstOrDefault(argument => argument.IsAssignableTo(typeof(IAsyncStateMachine))));

    /// <summary>Whether the task belongs to an async method that the runtime of .NET 11 has suspended by itself.</summary>
    public static bool IsRuntimeAsync(Task task) =>
        RuntimeAsyncTasks.GetOrAdd(task.GetType(), static type => type.Assembly == typeof(Task).Assembly &&
            type.Name.StartsWith("RuntimeAsyncTask", StringComparison.Ordinal));

    /// <summary>For reports: the async method to which the task belongs, if that is known.</summary>
    public static string NameOf(Task task) =>
        (FindStateMachine(task.GetType()) is { } method ? TypeNames.OfMethod(method) : null) ??
        $"a {TypeNames.Of(ResultOf(task.GetType()) is { } result ? typeof(Task<>).MakeGenericType(result) : typeof(Task))}";

    /// <summary>What the task returns, or null if it is not a <see cref="Task{TResult}"/>.</summary>
    public static Type? ResultOf(Type? task)
    {
        while (task != null && !(task.IsGenericType && task.GetGenericTypeDefinition() == typeof(Task<>)))
        {
            task = task.BaseType;
        }
        return task?.GenericTypeArguments[0];
    }
}
