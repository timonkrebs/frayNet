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
/// in real .NET. At <c>AwaitUnsafeOnCompleted</c> the rest of the method becomes a
/// <see cref="Resumption"/>, which goes on where .NET would do so once the awaited
/// task has completed. Builder tasks are promise entries completed by
/// <c>SetResult</c>/<c>SetException</c>.
/// </summary>
[Replaces(typeof(AsyncTaskMethodBuilder), typeof(AsyncTaskMethodBuilder<>), typeof(AsyncVoidMethodBuilder),
    typeof(AsyncIteratorMethodBuilder))]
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
    // AsyncIteratorMethodBuilder (async iterators, see also AsyncIteratorHooks)
    // -----------------------------------------------------------------

    public static void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncIteratorMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            AsyncIteratorHooks.OnSuspension(runContext, stateMachine);
            Suspend(runContext, ref awaiter, stateMachine);
        }
        else
        {
            builder.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
        }
    }

    public static void AwaitOnCompleted<TAwaiter, TStateMachine>(
        ref AsyncIteratorMethodBuilder builder, ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            AsyncIteratorHooks.OnSuspension(runContext, stateMachine);
            Suspend(runContext, ref awaiter, stateMachine);
        }
        else
        {
            builder.AwaitOnCompleted(ref awaiter, ref stateMachine);
        }
    }

    // -----------------------------------------------------------------
    // Suspension, see Resumption
    // -----------------------------------------------------------------

    /// <param name="stateMachine">
    /// Passed by value (structs in release builds): the abandoned original returned right
    /// after storing its state, so the copy carries everything needed to resume, the same
    /// effect as the real builder boxing it once.
    /// </param>
    internal static void Suspend<TAwaiter, TStateMachine>(RunContext runContext, ref TAwaiter awaiter,
        TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine =>
        ContinueAfter(runContext, ref awaiter, () => stateMachine.MoveNext(), flowsLocals: true, typeof(TStateMachine));

    /// <summary>Calls <paramref name="continuation"/> once that has completed which the awaiter stands for.</summary>
    /// <param name="flowsLocals">Whether the continuation sees the same <see cref="AsyncLocal{T}"/>s.</param>
    /// <param name="stateMachine">Null if the continuation does not belong to an async method.</param>
    internal static void ContinueAfter<TAwaiter>(RunContext runContext, ref TAwaiter awaiter, Action continuation,
        bool flowsLocals, Type? stateMachine = null)
    {
        var isKnown = TryFindAwaited(ref awaiter, out var awaited);
        var isLibrary = !isKnown && !CallbackHooks.IsRewritten(typeof(TAwaiter).Assembly);
        if (isLibrary)
        {
            UncontrolledCode.RequireLibrary(typeof(TAwaiter));
        }
        try
        {
            if (isKnown && awaited is null or Task or IPendingValueTask)
            {
                var pending = awaited as IPendingValueTask;
                new Resumption(runContext, continuation,
                    usesContext: Resumption.HasContext && !IgnoresContext(ref awaiter), flowsLocals)
                {
                    Completer = pending?.Completer ?? Completer.Task,
                    MayRunAtOnce = pending?.MayRunAtOnce ?? true,
                    Type = pending?.Type ?? ResourceType.Task,
                    StateMachine = stateMachine,
                }.After(awaited as Task ?? pending?.StartAwaiting() ?? Task.CompletedTask);
                return;
            }
            // It decides itself when and where the code goes on.
            var resumption = new Resumption(runContext, continuation, usesContext: false, flowsLocals: stateMachine != null)
            {
                StateMachine = stateMachine,
            };
            resumption.WaitFor(awaited ?? awaiter!);
            var goOn = isLibrary ? ForeignTasks.Defer(resumption) : resumption.Run;
            if (awaiter is ICriticalNotifyCompletion critical && (stateMachine != null || !flowsLocals))
            {
                critical.UnsafeOnCompleted(goOn);
            }
            else
            {
                ((INotifyCompletion)awaiter!).OnCompleted(goOn);
            }
            FrayRuntime.OnReturn();
        }
        catch (Exception e) when (stateMachine != null && e is not TargetTerminateException)
        {
            // In .NET this ends the process: the method cannot go on.
            ControlledThreadLifecycle.ReportUnhandled(runContext, e);
        }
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
    internal static Task? GetAwaitedTask<TAwaiter>(ref TAwaiter awaiter) =>
        TryFindAwaited(ref awaiter, out var awaited) ? awaited as Task : null;

    /// <summary>Whether it is an awaiter of .NET, so that Fray knows what it waits for.</summary>
    /// <param name="awaited">
    /// What has to complete first: a <see cref="Task"/>, an <see cref="IPendingValueTask"/> or an
    /// <see cref="System.Threading.Tasks.Sources.IValueTaskSource"/> of the test. Null means that the
    /// result is already there, as with <see cref="Task.Yield"/>.
    /// </param>
    private static bool TryFindAwaited<TAwaiter>(ref TAwaiter awaiter, out object? awaited)
    {
        awaited = null;
        if (typeof(TAwaiter).Assembly != typeof(TaskAwaiter).Assembly)
        {
            return false;
        }
        if (typeof(TAwaiter) == typeof(YieldAwaitable.YieldAwaiter))
        {
            return true;
        }
        awaited = ExtractAwaitedTask(ref awaiter);
        if (awaited != null)
        {
            return true;
        }
        // (Configured)ValueTaskAwaiter: unwrap the ValueTask's backing object.
        var valueTaskField = AwaitedValueTaskFields.GetOrAdd(typeof(TAwaiter), type =>
            type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .FirstOrDefault(f => f.FieldType == typeof(ValueTask) ||
                                     (f.FieldType.IsGenericType &&
                                      f.FieldType.GetGenericTypeDefinition() == typeof(ValueTask<>))));
        if (valueTaskField == null)
        {
            return false;
        }
        object boxedAwaiter = awaiter!;
        var boxedValueTask = valueTaskField.GetValue(boxedAwaiter)!;
        var backing = GetValueTaskBacking(boxedValueTask);
        awaited = backing is null or Task ? backing : ValueTaskSources.Find(boxedValueTask, backing);
        return true;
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
