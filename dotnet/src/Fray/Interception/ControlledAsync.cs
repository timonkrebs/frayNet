using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Fray.Core;
using Fray.Core.Contexts;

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
[Replaces(typeof(AsyncTaskMethodBuilder), typeof(AsyncTaskMethodBuilder<>), typeof(AsyncVoidMethodBuilder))]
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
            ControlledTask.Track(task);
        }
        return task;
    }

    public static void SetResult(ref AsyncTaskMethodBuilder builder)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.BeforeCompletion(builder.Task);
        }
        builder.SetResult();
    }

    public static void SetException(ref AsyncTaskMethodBuilder builder, Exception exception)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.BeforeCompletion(builder.Task);
        }
        builder.SetException(exception);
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
        ControlledTask.Track(builder.Task);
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
        ControlledTask.Track(builder.Task);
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
            ControlledTask.Track(task);
        }
        return task;
    }

    public static void SetResult<TResult>(ref AsyncTaskMethodBuilder<TResult> builder, TResult result)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.BeforeCompletion(builder.Task);
        }
        builder.SetResult(result);
    }

    public static void SetException<TResult>(ref AsyncTaskMethodBuilder<TResult> builder, Exception exception)
    {
        if (FrayRuntime.ControlledContext() != null)
        {
            ControlledTask.BeforeCompletion(builder.Task);
        }
        builder.SetException(exception);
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
        ControlledTask.Track(builder.Task);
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
        ControlledTask.Track(builder.Task);
        Suspend(runContext, ref awaiter, stateMachine);
    }

    // -----------------------------------------------------------------
    // AsyncVoidMethodBuilder (async void methods): nobody can wait for them.
    // At most, the SynchronizationContext of their caller learns how they end.
    // -----------------------------------------------------------------

    public static void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncVoidMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            Suspend(runContext, ref awaiter, stateMachine);
        }
        else
        {
            builder.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
        }
    }

    public static void AwaitOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncVoidMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            Suspend(runContext, ref awaiter, stateMachine);
        }
        else
        {
            builder.AwaitOnCompleted(ref awaiter, ref stateMachine);
        }
    }

    public static void SetResult(ref AsyncVoidMethodBuilder builder)
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            NotifyOfCompletion(runContext, ContextOf(ref builder));
        }
        else
        {
            builder.SetResult();
        }
    }

    public static void SetException(ref AsyncVoidMethodBuilder builder, Exception exception)
    {
        if (exception is TargetTerminateException)
        {
            // Fray is ending this thread. The caller has to end as well, or it
            // could go on forever, for example in a loop that raises an event.
            ExceptionDispatchInfo.Throw(exception);
        }
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            builder.SetException(exception);
            return;
        }
        var context = ContextOf(ref builder);
        if (context == null)
        {
            ControlledThreadLifecycle.ReportUnhandled(runContext, exception);
            return;
        }
        var failure = ExceptionDispatchInfo.Capture(exception);
        try
        {
            ControlledSynchronizationContext.Post(context, _ => failure.Throw(), null);
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            ControlledThreadLifecycle.ReportUnhandled(runContext, new AggregateException(exception, e));
        }
        NotifyOfCompletion(runContext, context);
    }

    private static void NotifyOfCompletion(RunContext runContext, SynchronizationContext? context)
    {
        try
        {
            context?.OperationCompleted();
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            // .NET throws it on the thread pool, which ends the process.
            ControlledThreadLifecycle.ReportUnhandled(runContext, e);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_synchronizationContext")]
    private static extern ref SynchronizationContext? ContextOf(ref AsyncVoidMethodBuilder builder);

    // -----------------------------------------------------------------
    // Suspension: continuation carriers
    // -----------------------------------------------------------------

    internal static void Suspend<TAwaiter, TStateMachine>(RunContext runContext, ref TAwaiter awaiter,
        TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        var (awaited, immediate) = ResolveAwait(ref awaiter);
        var task = awaited as Task;
        if (awaited is IPendingValueTask pending)
        {
            try
            {
                task = pending.StartAwaiting();
            }
            catch (InvalidOperationException e)
            {
                // In .NET this ends the process: the method cannot go on.
                ControlledThreadLifecycle.ReportUnhandled(runContext, e);
                return;
            }
        }
        // The state machine is captured by value (structs in release builds):
        // the abandoned original returned right after storing its state, so
        // the copy carries everything needed to resume — the same effect as
        // the real builder boxing it once.
        var continuation = stateMachine;
        void Resume() => continuation.MoveNext();
        var resume = CaptureContext(Resume);
        if (resume != null && IgnoresContext(ref awaiter))
        {
            resume = null;
        }
        if (immediate && resume != null)
        {
            // As in .NET, this keeps its place among whatever the test does next.
            resume();
            return;
        }
        ControlledCarrier.Start(runContext, () =>
        {
            if (task != null)
            {
                // Faults are not surfaced here: the resumed state machine
                // observes them through the awaiter's GetResult.
                ControlledTask.Await(runContext, task, (awaited as IPendingValueTask)?.Type ?? ResourceType.Task);
            }
            else if (!immediate)
            {
                throw new NotSupportedException(
                    $"Fray: await on an unrecognized awaiter type {typeof(TAwaiter).Name} is not controlled.");
            }
            (resume ?? Resume)();
        }, "async-continuation");
    }

    /// <summary>
    /// Null if the current code can go on anywhere after an <c>await</c>. Otherwise it has
    /// its own <see cref="SynchronizationContext"/> or <see cref="TaskScheduler"/>, which is
    /// where the returned delegate runs <paramref name="resume"/>.
    /// </summary>
    internal static Action? CaptureContext(Action resume)
    {
        if (SynchronizationContext.Current is { } context && context.GetType() != typeof(SynchronizationContext))
        {
            return () =>
            {
                var executionContext = ExecutionContext.Capture();
                ControlledSynchronizationContext.Post(context, _ =>
                {
                    if (executionContext == null)
                    {
                        resume();
                    }
                    else
                    {
                        ExecutionContext.Run(executionContext, _ => resume(), null);
                    }
                }, null);
            };
        }
        var scheduler = TaskScheduler.Current;
        return scheduler == TaskScheduler.Default
            ? null
            : () => Task.Factory.StartNew(resume, CancellationToken.None, TaskCreationOptions.None, scheduler);
    }

    /// <summary>Whether this is about <c>ConfigureAwait(false)</c>.</summary>
    private static bool IgnoresContext<TAwaiter>(ref TAwaiter awaiter)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        object boxed = awaiter!;
        if (typeof(TAwaiter).GetField("m_options", fields) is { } options)
        {
            return !((ConfigureAwaitOptions)options.GetValue(boxed)!)
                .HasFlag(ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        // Only the awaiter of a ConfiguredValueTaskAwaitable looks at this field.
        return typeof(TAwaiter).IsNested && typeof(TAwaiter).GetField("_value", fields)?.GetValue(boxed) is { } value &&
            value.GetType().GetField("_continueOnCapturedContext", fields)?.GetValue(value) is false;
    }

    private static readonly ConcurrentDictionary<Type, FieldInfo?> AwaitedTaskFields = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo?> AwaitedValueTaskFields = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo?> ValueTaskBackingFields = new();

    /// <summary>The task whose completion an awaiter is waiting for, if there is one.</summary>
    internal static Task? GetAwaitedTask<TAwaiter>(ref TAwaiter awaiter) => ResolveAwait(ref awaiter).Awaited as Task;

    /// <summary>
    /// Resolves what an awaiter is waiting for: a joinable <see cref="Task"/>, an
    /// <see cref="IPendingValueTask"/>, an already-available result (yield,
    /// completed ValueTask), or something Fray cannot control.
    /// </summary>
    private static (object? Awaited, bool Immediate) ResolveAwait<TAwaiter>(ref TAwaiter awaiter)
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
            if (backing is Task or IPendingValueTask)
            {
                return (backing, false);
            }
            // Another IValueTaskSource: not controlled.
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
}
