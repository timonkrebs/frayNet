using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Fray.Interception;

/// <summary>Code that was not rewritten and that awaits a task.</summary>
/// <param name="Waiting">What waits, such as the task of an async method.</param>
/// <param name="Destination">The <see cref="SynchronizationContext"/> or <see cref="TaskScheduler"/> to which it returns, if it does.</param>
/// <param name="GoOn">Runs the rest of it on the current thread.</param>
/// <param name="Next">What .NET runs afterwards if all of it happens on the thread that completes the task. Null if there is nothing else.</param>
internal sealed record ForeignAwait(Task Awaited, object Waiting, object? Destination, Action GoOn, object? Next)
{
    /// <summary>What may complete then, if it is no async method that goes on: a task such as that of <see cref="Task.WhenAll(Task[])"/>.</summary>
    public Task? Combination { get; init; }
}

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

    // Not every version of .NET has to have these types.
    private static readonly Type? AsyncMethod = FindType("System.Runtime.CompilerServices.IAsyncStateMachineBox");
    private static readonly Type? Reaction = FindType("System.Threading.Tasks.ITaskCompletionAction");

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_continuationObject")]
    private static extern ref object? ContinuationOf(Task task);

    private static Type? FindType(string name) => typeof(Task).Assembly.GetType(name);

    /// <summary>Everything that happens when the task completes.</summary>
    private static object[] ContinuationsOf(Task task)
    {
        var continuation = Volatile.Read(ref ContinuationOf(task));
        if (continuation is not List<object?> continuations)
        {
            return continuation == null ? Array.Empty<object>() : new[] { continuation };
        }
        lock (continuations)
        {
            return continuations.OfType<object>().ToArray();
        }
    }

    /// <summary>
    /// Whether code that was not rewritten goes on when the task completes, on whichever thread does that. The
    /// test and Fray itself only ever use a <see cref="TaskScheduler"/> for it.
    /// </summary>
    public static bool IsAwaitedByLibrary(Task task) =>
        ContinuationsOf(task).Any(continuation => DestinationOf(continuation) is var destination &&
            (destination == null || destination == TaskScheduler.Default));

    /// <summary>
    /// Whether nothing happens when the task completes, except that threads continue which wait for it.
    /// </summary>
    public static bool OnlyWakes(Task task) =>
        ContinuationsOf(task).All(continuation => Hook.OnlyWakes(DestinationOf(continuation)));

    /// <summary>
    /// Whether an <c>await</c> of code that was not rewritten waits for the task, or the like. .NET knows no others,
    /// because Fray uses a <see cref="Hook"/> for those of the test.
    /// </summary>
    public static bool IsAwaited(Task task) => ContinuationsOf(task).Any(IsAwait);

    private static bool IsAwait(object continuation) =>
        continuation is Action or IThreadPoolWorkItem || AsyncMethod?.IsInstanceOfType(continuation) == true;

    /// <summary>
    /// Removes the code from the task that was not rewritten, unless it can go on anywhere and .NET would run it on the
    /// current thread if that completed the task. The caller has to see to it that the code goes on.
    /// </summary>
    /// <param name="isAwaitedByTest">Whether the test has awaited a task before anybody else.</param>
    public static IEnumerable<ForeignAwait> TakeFromDotNet(Task task, Func<Task, bool> isAwaitedByTest)
    {
        var taken = new List<ForeignAwait>();
        var continuations = ContinuationsOf(task);
        void Take(object continuation, object? destination, Task? combination = null)
        {
            if (TryRemove(continuation, task))
            {
                var next = continuations.SkipWhile(other => other != continuation).FirstOrDefault(other => !IsAwait(other));
                taken.Add(new ForeignAwait(task, continuation, destination, GoOnAfter(continuation, task), next)
                {
                    Combination = combination,
                });
            }
        }
        var isAsynchronous = ControlledTask.RunsOthersElsewhere(task);
        // Only the first one that awaits the task may go on on the thread that completes it.
        var mayStay = !isAsynchronous && !Resumption.HasContext && !isAwaitedByTest(task);
        foreach (var continuation in continuations)
        {
            if (IsAwait(continuation))
            {
                var destination = DestinationOf(continuation);
                if (!mayStay || destination != null)
                {
                    Take(continuation, destination);
                }
                mayStay = false;
            }
            else if (Reaction?.IsInstanceOfType(continuation) == true)
            {
                if (!isAsynchronous && continuation is Task next)
                {
                    // Such as that of Task.WhenAll. It completes on the same thread.
                    taken.AddRange(TakeFromDotNet(next, isAwaitedByTest));
                }
                else if (isAsynchronous && Reaction.GetProperty("InvokeMayRunArbitraryCode")!.GetValue(continuation) is true)
                {
                    Take(continuation, destination: null, continuation as Task);
                }
            }
        }
        return taken;
    }

    /// <summary>
    /// Removes a continuation in the same way as .NET does. Returns false if a thread that Fray does not control has just
    /// completed the task, because then .NET already takes care of it.
    /// </summary>
    private static bool TryRemove(object continuation, Task task)
    {
        ref var current = ref ContinuationOf(task);
        // Without any, .NET expects an empty list.
        if (Interlocked.CompareExchange(ref current, new List<object?>(), continuation) is var before && before == continuation)
        {
            return true;
        }
        if (before is not List<object?> continuations)
        {
            return false;
        }
        lock (continuations)
        {
            var index = continuations.IndexOf(continuation);
            if (index < 0 || Volatile.Read(ref current) != continuations)
            {
                return false;
            }
            continuations[index] = null;
            return true;
        }
    }

    /// <summary>Lets the most recent continuation of the task run before an earlier one.</summary>
    public static void MoveLastBefore(object next, Task task)
    {
        ref var current = ref ContinuationOf(task);
        if (Volatile.Read(ref current) is not List<object?> continuations)
        {
            return;
        }
        lock (continuations)
        {
            var index = continuations.IndexOf(next);
            // .NET does not wait for the lock anymore once it has begun to run them.
            if (index >= 0 && Volatile.Read(ref current) == continuations)
            {
                var last = continuations[^1];
                continuations.RemoveAt(continuations.Count - 1);
                continuations.Insert(index, last);
            }
        }
    }

    /// <summary>Returns what .NET would do with a continuation in the thread pool, or wherever it wants to go on.</summary>
    private static Action GoOnAfter(object continuation, Task task) => continuation switch
    {
        Action action => action,
        IThreadPoolWorkItem item => () => Execute(item),
        _ when IsAwait(continuation) => AsyncMethod!.GetMethod("MoveNext")!.CreateDelegate<Action>(continuation),
        _ => () => Reaction!.GetMethod("Invoke")!.CreateDelegate<Action<Task>>(continuation)(task),
    };

    /// <summary>A thread of the thread pool would not mind which values every <see cref="AsyncLocal{T}"/> has afterwards.</summary>
    private static void Execute(IThreadPoolWorkItem item)
    {
        if (ExecutionContext.Capture() is { } locals)
        {
            ExecutionContext.Run(locals, static item => ((IThreadPoolWorkItem)item!).Execute(), item);
        }
        else
        {
            item.Execute();
        }
    }

    /// <summary>The scheduler or the context that a continuation wants. Null if there is none.</summary>
    private static object? DestinationOf(object continuation) =>
        Destinations.GetOrAdd(continuation.GetType(), static type =>
            Array.Find(type.GetFields(InstanceFields), field => field.FieldType == typeof(TaskScheduler) ||
                field.FieldType == typeof(SynchronizationContext) || field.Name == "ContinuationContext"))
            ?.GetValue(continuation);

    /// <summary>Whether something that code of the test completes has not completed yet.</summary>
    /// <param name="own">A task, an async iterator or a <see cref="Resumption"/>.</param>
    public static bool IsPending(object own) => own switch
    {
        Task task => !task.IsCompleted,
        Resumption code => !code.IsOver,
        _ => AsyncIteratorHooks.IsSuspended(own),
    };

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
                return new[] { ContinuationOf(task), task.AsyncState as Delegate, StateMachineOf(task) };
            case Delegate action:
                return new[] { action.Target };
            case Resumption code:
                return new[] { code.Awaiting };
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
    /// <param name="taskOrSource">Behind a value task, there can also be another kind of object.</param>
    public static string NameOf(object taskOrSource)
    {
        var type = taskOrSource.GetType();
        // An async iterator is the source of its own value tasks.
        return TypeNames.OfMethod(FindStateMachine(type) ?? type) ?? (taskOrSource is not Task
            ? $"a value task of {TypeNames.Of(type)}"
            : $"a {TypeNames.Of(ResultOf(type) is { } result ? typeof(Task<>).MakeGenericType(result) : typeof(Task))}");
    }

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
