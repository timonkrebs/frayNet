using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the compiler-generated async machinery
/// (<see cref="AsyncTaskMethodBuilder"/>, <see cref="TaskAwaiter"/>), used by
/// the IL rewriter. The real builder and awaiter structs are kept — only
/// their key calls are redirected, which keeps every type signature in
/// rewritten code intact.
///
/// Model: <c>MoveNext</c> runs inline up to the first suspension, exactly as
/// in real .NET. At <c>AwaitUnsafeOnCompleted</c> the continuation becomes a
/// controlled carrier thread that model-joins the awaited task and then
/// resumes the state machine, so every async method is a schedulable unit of
/// the exploration. Builder tasks are promise entries completed by
/// <c>SetResult</c>/<c>SetException</c>.
/// </summary>
public static class ControlledAsync
{
    // -----------------------------------------------------------------
    // AsyncTaskMethodBuilder (async Task methods)
    // -----------------------------------------------------------------

    public static Task GetTask(ref AsyncTaskMethodBuilder builder)
    {
        var task = builder.Task;
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.EnsurePromiseEntry(task);
        }
        return task;
    }

    public static void SetResult(ref AsyncTaskMethodBuilder builder)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.SetResult();
            return;
        }
        var task = builder.Task;
        // Real state first so the fast path (real IsCompleted) never runs
        // ahead of the model.
        builder.SetResult();
        ControlledTask.CompletePromise(runContext, task, null);
    }

    public static void SetException(ref AsyncTaskMethodBuilder builder, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.SetException(exception);
            return;
        }
        var task = builder.Task;
        builder.SetException(exception);
        ControlledTask.CompletePromise(runContext, task, exception);
    }

    public static void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncTaskMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        // Materialize the builder's task in place BEFORE the state machine is
        // copied below: the copy's embedded builder must share the same Task.
        ControlledTask.EnsurePromiseEntry(builder.Task);
        Suspend(runContext, ref awaiter, stateMachine);
    }

    public static void AwaitOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncTaskMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.AwaitOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        ControlledTask.EnsurePromiseEntry(builder.Task);
        Suspend(runContext, ref awaiter, stateMachine);
    }

    // -----------------------------------------------------------------
    // AsyncTaskMethodBuilder<TResult> (async Task<TResult> methods)
    // -----------------------------------------------------------------

    public static Task<TResult> GetTask<TResult>(ref AsyncTaskMethodBuilder<TResult> builder)
    {
        var task = builder.Task;
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.EnsurePromiseEntry(task);
        }
        return task;
    }

    public static void SetResult<TResult>(ref AsyncTaskMethodBuilder<TResult> builder, TResult result)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.SetResult(result);
            return;
        }
        var task = builder.Task;
        builder.SetResult(result);
        ControlledTask.CompletePromise(runContext, task, null);
    }

    public static void SetException<TResult>(ref AsyncTaskMethodBuilder<TResult> builder, Exception exception)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.SetException(exception);
            return;
        }
        var task = builder.Task;
        builder.SetException(exception);
        ControlledTask.CompletePromise(runContext, task, exception);
    }

    public static void AwaitUnsafeOnCompleted<TResult, TAwaiter, TStateMachine>(
        ref AsyncTaskMethodBuilder<TResult> builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        ControlledTask.EnsurePromiseEntry(builder.Task);
        Suspend(runContext, ref awaiter, stateMachine);
    }

    public static void AwaitOnCompleted<TResult, TAwaiter, TStateMachine>(
        ref AsyncTaskMethodBuilder<TResult> builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.AwaitOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        ControlledTask.EnsurePromiseEntry(builder.Task);
        Suspend(runContext, ref awaiter, stateMachine);
    }

    // -----------------------------------------------------------------
    // AsyncVoidMethodBuilder: async void cannot be controlled (there is no
    // task to join), so suspending under Fray fails loudly instead of
    // resuming on an uncontrolled thread-pool thread.
    // -----------------------------------------------------------------

    public static void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncVoidMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (FrayRuntime.ControlledContext() == null)
        {
            builder.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        throw AsyncVoidNotSupported();
    }

    public static void AwaitOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncVoidMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (FrayRuntime.ControlledContext() == null)
        {
            builder.AwaitOnCompleted(ref awaiter, ref stateMachine);
            return;
        }
        throw AsyncVoidNotSupported();
    }

    private static NotSupportedException AsyncVoidNotSupported() => new(
        "Fray: async void methods cannot be controlled (their continuations have no " +
        "task to join). Use async Task instead.");

    public static void SetException(ref AsyncVoidMethodBuilder builder, Exception exception)
    {
        if (exception is TargetTerminateException)
        {
            // Fray is ending this thread. The caller has to end as well, or it
            // could go on forever, for example in a loop that raises an event.
            ExceptionDispatchInfo.Throw(exception);
        }
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            builder.SetException(exception);
            return;
        }
        // The real SetException rethrows on the thread pool and kills the
        // process; under control the exception is the finding itself.
        runContext.ReportUnhandled(exception);
    }

    // -----------------------------------------------------------------
    // Suspension: continuation carriers
    // -----------------------------------------------------------------

    internal static void Suspend<TAwaiter, TStateMachine>(RunContext runContext, ref TAwaiter awaiter,
        TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        var (awaited, immediate) = ResolveAwait(ref awaiter);
        // The state machine is captured by value (structs in release builds):
        // the abandoned original returned right after storing its state, so
        // the copy carries everything needed to resume — the same effect as
        // the real builder boxing it once.
        var continuation = stateMachine;
        ControlledCarrier.Start(runContext, new object(), () =>
        {
            if (awaited != null)
            {
                // Faults are not surfaced here: the resumed state machine
                // observes them through the awaiter's GetResult.
                ControlledTask.JoinSilently(runContext, awaited);
            }
            else if (!immediate)
            {
                throw new NotSupportedException(
                    $"Fray: await on an unrecognized awaiter type {typeof(TAwaiter).Name} is not controlled.");
            }
            continuation.MoveNext();
        }, () => { }, "async-continuation");
    }

    private static readonly ConcurrentDictionary<Type, FieldInfo?> AwaitedTaskFields = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo?> AwaitedValueTaskFields = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo?> ValueTaskBackingFields = new();

    /// <summary>
    /// Resolves what an awaiter is waiting for: a joinable <see cref="Task"/>,
    /// an already-available result (yield, completed ValueTask), or something
    /// Fray cannot control.
    /// </summary>
    private static (Task? Awaited, bool Immediate) ResolveAwait<TAwaiter>(ref TAwaiter awaiter)
    {
        if (typeof(TAwaiter) == typeof(YieldAwaitable.YieldAwaiter))
        {
            return (null, true);
        }
        var task = ExtractAwaitedTask(ref awaiter);
        if (task != null)
        {
            return (task, false);
        }
        // (Configured)ValueTaskAwaiter: unwrap the ValueTask's backing object.
        var valueTaskField = AwaitedValueTaskFields.GetOrAdd(typeof(TAwaiter), type =>
            type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .FirstOrDefault(f => f.FieldType == typeof(ValueTask) ||
                                     (f.FieldType.IsGenericType &&
                                      f.FieldType.GetGenericTypeDefinition() == typeof(ValueTask<>))));
        if (valueTaskField != null)
        {
            object boxedAwaiter = awaiter!;
            var boxedValueTask = valueTaskField.GetValue(boxedAwaiter)!;
            var backing = GetValueTaskBacking(boxedValueTask);
            if (backing == null)
            {
                return (null, true); // Result already available.
            }
            if (backing is Task backingTask)
            {
                return (backingTask, false);
            }
            // IValueTaskSource-backed: not controlled.
        }
        return (null, false);
    }

    /// <summary>The <c>_obj</c> of a boxed ValueTask: null, a Task, or an IValueTaskSource.</summary>
    internal static object? GetValueTaskBacking(object boxedValueTask)
    {
        var field = ValueTaskBackingFields.GetOrAdd(boxedValueTask.GetType(), type =>
            type.GetField("_obj", BindingFlags.Instance | BindingFlags.NonPublic));
        return field?.GetValue(boxedValueTask);
    }

    /// <summary>Pulls the awaited <see cref="Task"/> out of a (Configured)TaskAwaiter.</summary>
    private static Task? ExtractAwaitedTask<TAwaiter>(ref TAwaiter awaiter)
    {
        var field = AwaitedTaskFields.GetOrAdd(typeof(TAwaiter), type =>
            type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .FirstOrDefault(f => typeof(Task).IsAssignableFrom(f.FieldType)));
        if (field == null)
        {
            return null;
        }
        object boxed = awaiter!;
        return (Task?)field.GetValue(boxed);
    }

    // -----------------------------------------------------------------
    // TaskAwaiter
    // -----------------------------------------------------------------

    public static void GetResult(ref TaskAwaiter awaiter)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext != null)
        {
            // A Delay task's real Task never completes; its model entry does.
            var awaited = ExtractAwaitedTask(ref awaiter);
            if (awaited != null && ControlledTask.IsMappedDelay(awaited))
            {
                return;
            }
        }
        awaiter.GetResult();
    }
}
