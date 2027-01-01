using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="CancellationTokenSource"/>, used by
/// the IL rewriter. The real source keeps the state and calls the callbacks, on
/// the thread that cancels it. Fray takes care of what would happen elsewhere:
/// timeouts and <see cref="CancellationTokenSource.CancelAsync"/>.
/// </summary>
[Replaces(typeof(CancellationTokenSource))]
public static class ControlledCancellationTokenSource
{
    /// <summary>If somebody has looked so often in vain whether a source is canceled, loops probably run until then.</summary>
    private const int LooksOfLoops = 10;

    private sealed class State
    {
        public ModelTimer? Timer;
        public bool TimerHasElapsed;
        public int LooksInVain;
    }

    /// <summary>
    /// A source that is canceled together with others. In .NET, disposing one
    /// waits for the callback that does this, and that would block for real.
    /// </summary>
    private sealed class LinkedSource : CancellationTokenSource
    {
        private CancellationTokenRegistration[] _links;

        public LinkedSource(IEnumerable<CancellationToken> tokens) =>
            _links = tokens.Where(token => token.CanBeCanceled)
                .Select(token => CancellationCallbacks.Register(token, CancelToo)).ToArray();

        private void CancelToo() => CancelUnlessDisposed(this);

        /// <summary>Whoever looks at this one also wants to know about the others.</summary>
        public void OnLookInVain(RunContext runContext)
        {
            foreach (var link in _links)
            {
                (CancellationCallbacks.SourceOf(link.Token) as CancellationTokenSource)?.OnLookInVain(runContext);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var link in Interlocked.Exchange(ref _links, Array.Empty<CancellationTokenRegistration>()))
                {
                    var registration = link;
                    ControlledCancellationTokenRegistration.Dispose(ref registration);
                }
            }
            base.Dispose(disposing);
        }
    }

    // -----------------------------------------------------------------
    // Creation
    // -----------------------------------------------------------------

    public static CancellationTokenSource Create(int millisecondsDelay)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || millisecondsDelay <= 0)
        {
            return new CancellationTokenSource(millisecondsDelay);
        }
        using var call = RunContext.BeginCall();
        var source = new CancellationTokenSource();
        StartTimer(runContext, source, millisecondsDelay);
        return source;
    }

    public static CancellationTokenSource Create(TimeSpan delay)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || delay == TimeSpan.Zero)
        {
            return new CancellationTokenSource(delay);
        }
        using var call = RunContext.BeginCall();
        // Rejects what .NET rejects.
        new CancellationTokenSource(delay).Dispose();
        var source = new CancellationTokenSource();
        StartTimer(runContext, source, (long)delay.TotalMilliseconds);
        return source;
    }

    public static CancellationTokenSource Create(TimeSpan delay, TimeProvider timeProvider) =>
        // With its own time, the test cancels the source itself.
        ControlledTimeProvider.IsSystem(timeProvider)
            ? Create(delay)
            : new CancellationTokenSource(delay, timeProvider);

    public static CancellationTokenSource CreateLinkedTokenSource(CancellationToken token) =>
        FrayRuntime.ControlledContext() == null
            ? CancellationTokenSource.CreateLinkedTokenSource(token)
            : new LinkedSource(new[] { token });

    public static CancellationTokenSource CreateLinkedTokenSource(CancellationToken token1, CancellationToken token2) =>
        FrayRuntime.ControlledContext() == null
            ? CancellationTokenSource.CreateLinkedTokenSource(token1, token2)
            : new LinkedSource(new[] { token1, token2 });

    public static CancellationTokenSource CreateLinkedTokenSource(params CancellationToken[] tokens) =>
        FrayRuntime.ControlledContext() == null || tokens is not { Length: > 0 }
            ? CancellationTokenSource.CreateLinkedTokenSource(tokens)
            : new LinkedSource(tokens);

    /// <summary>What <c>CreateLinkedTokenSource(a, b, c)</c> means since .NET 9.</summary>
    public static CancellationTokenSource CreateLinkedTokenSource(ReadOnlySpan<CancellationToken> tokens) =>
        CreateLinkedTokenSource(tokens.ToArray());

    // -----------------------------------------------------------------
    // Cancellation
    // -----------------------------------------------------------------

    public static bool GetIsCancellationRequested(CancellationTokenSource source)
    {
        using var call = RunContext.BeginCall();
        if (!source.IsCancellationRequested && FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.ForeignTimeouts.LookAt(source);
            runContext.BeforeObjectOperation(source, MemoryOpType.MemoryRead);
            if (!runContext.Polled(source.IsCancellationRequested))
            {
                source.OnLookInVain(runContext);
            }
        }
        return source.IsCancellationRequested;
    }

    internal static void OnLookInVain(this CancellationTokenSource source, RunContext runContext)
    {
        GetState(runContext, source).LooksInVain++;
        (source as LinkedSource)?.OnLookInVain(runContext);
    }

    public static void Cancel(CancellationTokenSource source) => Cancel(source, throwOnFirstException: false);

    public static void Cancel(CancellationTokenSource source, bool throwOnFirstException)
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            using var call = RunContext.BeginCall();
            runContext.BeforeObjectOperation(source, MemoryOpType.MemoryWrite);
            // Throws if the source is disposed.
            _ = source.Token;
            CancellationCallbacks.SignalWaitHandle(runContext, source);
        }
        try
        {
            source.Cancel(throwOnFirstException);
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    /// <summary>For what .NET cancels by itself. It does not matter anymore if the source is disposed.</summary>
    internal static void CancelUnlessDisposed(CancellationTokenSource source)
    {
        try
        {
            Cancel(source);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static Task CancelAsync(CancellationTokenSource source)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return source.CancelAsync();
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(source, MemoryOpType.MemoryWrite);
        if (source.IsCancellationRequested || IsDisposed(source))
        {
            // There is nothing left to do.
            return source.CancelAsync();
        }
        CancellationCallbacks.SignalWaitHandle(runContext, source);
        var builder = AsyncTaskMethodBuilder.Create();
        var task = ControlledTask.Track(builder.Task);
        ControlledCarrier.Start(runContext, waitForItsTurn =>
        {
            // The caller finds the source canceled, but the callbacks run on
            // their own. The one that was registered last is the first to run.
            source.Token.UnsafeRegister(_ => waitForItsTurn(), null);
            Exception? failure = null;
            try
            {
                source.Cancel();
            }
            catch (AggregateException e)
            {
                failure = e;
            }
            ControlledTask.BeforeCompletion(task);
            if (failure == null)
            {
                builder.SetResult();
            }
            else
            {
                builder.SetException(failure);
            }
        }, "cancellation");
        return task;
    }

    public static void CancelAfter(CancellationTokenSource source, int millisecondsDelay)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            source.CancelAfter(millisecondsDelay);
            return;
        }
        using (var probe = new CancellationTokenSource())
        {
            // Rejects what .NET rejects.
            probe.CancelAfter(millisecondsDelay);
        }
        CancelAfter(runContext, source, millisecondsDelay);
    }

    public static void CancelAfter(CancellationTokenSource source, TimeSpan delay)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            source.CancelAfter(delay);
            return;
        }
        using (var probe = new CancellationTokenSource())
        {
            probe.CancelAfter(delay);
        }
        CancelAfter(runContext, source, (long)delay.TotalMilliseconds);
    }

    private static void CancelAfter(RunContext runContext, CancellationTokenSource source, long milliseconds)
    {
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(source, MemoryOpType.MemoryWrite);
        // Throws if the source is disposed.
        source.CancelAfter(Timeout.Infinite);
        if (!source.IsCancellationRequested)
        {
            StopTimer(runContext, source);
            StartTimer(runContext, source, milliseconds);
        }
    }

    public static bool TryReset(CancellationTokenSource source)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return source.TryReset();
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(source, MemoryOpType.MemoryWrite);
        if (!IsDisposed(source) && GetState(runContext, source).TimerHasElapsed)
        {
            // It is about to be canceled.
            return false;
        }
        var wasReset = source.TryReset();
        if (wasReset)
        {
            StopTimer(runContext, source);
        }
        return wasReset;
    }

    public static void Dispose(CancellationTokenSource source)
    {
        source.Dispose();
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            using var call = RunContext.BeginCall();
            StopTimer(runContext, source);
        }
    }

    // -----------------------------------------------------------------
    // Timers
    // -----------------------------------------------------------------

    private static State GetState(RunContext runContext, CancellationTokenSource source) =>
        runContext.StateOf(source, () => new State());

    private static void StartTimer(RunContext runContext, CancellationTokenSource source, long milliseconds)
    {
        if (milliseconds == Timeout.Infinite)
        {
            return;
        }
        var state = GetState(runContext, source);
        state.Timer = ControlledCarrier.StartAt(runContext, runContext.DeadlineFor(milliseconds), () =>
        {
            state.TimerHasElapsed = true;
            return !IsDisposed(source);
        }, () => CancelUnlessDisposed(source), "cancellation-timer",
            () => state.LooksInVain >= LooksOfLoops ? WaitKind.Unclear : WaitKind.Timeout);
    }

    private static void StopTimer(RunContext runContext, CancellationTokenSource source)
    {
        var state = GetState(runContext, source);
        state.Timer?.Stop();
        state.Timer = null;
    }

    private static bool IsDisposed(CancellationTokenSource source)
    {
        try
        {
            _ = source.Token;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }
}

/// <summary>Replacements for the members of <see cref="CancellationToken"/>, used by the IL rewriter.</summary>
[Replaces(typeof(CancellationToken))]
public static class ControlledCancellationToken
{
    public static bool GetIsCancellationRequested(ref CancellationToken token)
    {
        using var call = RunContext.BeginCall();
        // Also for a token that is never canceled: a loop that asks for it lets
        // the others go on.
        if (!token.IsCancellationRequested && FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.ForeignTimeouts.LookAt(token);
            var source = CancellationCallbacks.SourceOf(token);
            runContext.BeforeObjectOperation(source, MemoryOpType.MemoryRead);
            if (!runContext.Polled(token.IsCancellationRequested))
            {
                (source as CancellationTokenSource)?.OnLookInVain(runContext);
            }
        }
        return token.IsCancellationRequested;
    }

    public static void ThrowIfCancellationRequested(ref CancellationToken token)
    {
        GetIsCancellationRequested(ref token);
        token.ThrowIfCancellationRequested();
    }

    public static WaitHandle GetWaitHandle(ref CancellationToken token) => CancellationCallbacks.GetWaitHandle(token);

    public static CancellationTokenRegistration Register(ref CancellationToken token, Action callback) =>
        Register(ref token, callback, useSynchronizationContext: false);

    public static CancellationTokenRegistration Register(ref CancellationToken token, Action callback,
        bool useSynchronizationContext)
    {
        var original = token;
        return callback == null
            ? token.Register(callback!, useSynchronizationContext)
            : CancellationCallbacks.Register(token,
                run => original.Register(() => run(callback), useSynchronizationContext));
    }

    public static CancellationTokenRegistration Register(ref CancellationToken token, Action<object?> callback,
        object? state) =>
        Register(ref token, callback, state, useSynchronizationContext: false);

    public static CancellationTokenRegistration Register(ref CancellationToken token, Action<object?> callback,
        object? state, bool useSynchronizationContext)
    {
        var original = token;
        return callback == null
            ? token.Register(callback!, state, useSynchronizationContext)
            : CancellationCallbacks.Register(token,
                run => original.Register(s => run(() => LibraryCode.Call(callback, s)), state, useSynchronizationContext));
    }

    public static CancellationTokenRegistration Register(ref CancellationToken token,
        Action<object?, CancellationToken> callback, object? state)
    {
        var original = token;
        return callback == null
            ? token.Register(callback!, state)
            : CancellationCallbacks.Register(token,
                run => original.Register((s, canceled) => run(() => LibraryCode.Call(callback, s, canceled)), state));
    }

    public static CancellationTokenRegistration UnsafeRegister(ref CancellationToken token, Action<object?> callback,
        object? state)
    {
        var original = token;
        return callback == null
            ? token.UnsafeRegister(callback!, state)
            : CancellationCallbacks.Register(token,
                run => original.UnsafeRegister(s => run(() => LibraryCode.Call(callback, s)), state));
    }

    public static CancellationTokenRegistration UnsafeRegister(ref CancellationToken token,
        Action<object?, CancellationToken> callback, object? state)
    {
        var original = token;
        return callback == null
            ? token.UnsafeRegister(callback!, state)
            : CancellationCallbacks.Register(token,
                run => original.UnsafeRegister((s, canceled) => run(() => LibraryCode.Call(callback, s, canceled)), state));
    }
}

/// <summary>
/// Replacements for the members of <see cref="CancellationTokenRegistration"/>,
/// used by the IL rewriter.
/// </summary>
[Replaces(typeof(CancellationTokenRegistration))]
public static class ControlledCancellationTokenRegistration
{
    public static bool Unregister(ref CancellationTokenRegistration registration)
    {
        if (registration == default || FrayRuntime.ControlledContext() is not { } runContext)
        {
            return registration.Unregister();
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(CancellationCallbacks.SourceOf(registration.Token), MemoryOpType.MemoryWrite);
        return registration.Unregister();
    }

    public static void Dispose(ref CancellationTokenRegistration registration)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            registration.Dispose();
        }
        else if (!Unregister(ref registration))
        {
            CancellationCallbacks.WaitForEnd(runContext, registration);
        }
    }

    public static ValueTask DisposeAsync(ref CancellationTokenRegistration registration)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return registration.DisposeAsync();
        }
        return Unregister(ref registration) ? default : CancellationCallbacks.WaitForEndAsync(runContext, registration);
    }
}

/// <summary>
/// What rewritten code has registered with cancellation tokens. Whoever disposes
/// a registration waits for its callback if another thread is just running it.
/// </summary>
internal static class CancellationCallbacks
{
    private sealed class Callback
    {
        public CancellationTokenRegistration Registration;
        public ThreadContext? Thread;
        public TaskCompletionSource? End;
    }

    private static readonly object NeverCanceled = new();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_source")]
    private static extern ref CancellationTokenSource? Source(ref CancellationToken token);

    /// <summary>The object that stands for the token and all of its copies.</summary>
    public static object SourceOf(CancellationToken token) => Source(ref token) ?? NeverCanceled;

    public static CancellationTokenRegistration Register(CancellationToken token, Action callback) =>
        Register(token, run => token.UnsafeRegister(_ => run(callback), null));

    /// <param name="register">
    /// Registers a callback with the real token that passes the original one on
    /// to the argument.
    /// </param>
    public static CancellationTokenRegistration Register(CancellationToken token,
        Func<Action<Action>, CancellationTokenRegistration> register)
    {
        using var call = RunContext.BeginCall();
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.ForeignTimeouts.LookAt(token);
            runContext.BeforeObjectOperation(SourceOf(token), MemoryOpType.MemoryWrite);
        }
        var callback = new Callback();
        callback.Registration = register(body => Run(callback, body));
        return callback.Registration;
    }

    /// <summary>
    /// For Fray itself: calls <paramref name="reaction"/> on the thread that cancels the token. Others do not go on in the
    /// middle of it.
    /// </summary>
    public static CancellationTokenRegistration React(RunContext runContext, CancellationToken token, Action reaction)
    {
        if (!token.CanBeCanceled)
        {
            return default;
        }
        runContext.ForeignTimeouts.LookAt(token);
        var watcher = UncontrolledCode.Current;
        return token.UnsafeRegister(_ =>
        {
            using var call = RunContext.BeginCall();
            if (FrayRuntime.ContextOfCallback() == runContext)
            {
                reaction();
            }
            else
            {
                watcher?.OnForeignCancellation();
            }
        }, null);
    }

    /// <summary>Those that are running at the moment.</summary>
    private static List<Callback> Running(RunContext runContext) =>
        runContext.StateOf(typeof(CancellationCallbacks), () => new List<Callback>());

    private static void Run(Callback callback, Action body)
    {
        using var call = RunContext.BeginCall();
        if (FrayRuntime.ContextOfCallback() is not { } runContext)
        {
            LibraryCode.Call(body);
            return;
        }
        callback.Thread = FrayRuntime.CurrentThreadContext;
        Running(runContext).Add(callback);
        try
        {
            LibraryCode.Call(body);
        }
        finally
        {
            // Others may notice that it is still running after its last operation.
            runContext.BeforeObjectOperation(callback, MemoryOpType.MemoryWrite);
            Running(runContext).Remove(callback);
            runContext.Wake(callback);
            if (callback.End is { } end)
            {
                ControlledTask.Complete(end.Task, end.TrySetResult);
            }
        }
    }

    /// <summary>Null unless another thread under Fray's control is running the callback.</summary>
    private static Callback? FindRunning(RunContext runContext, CancellationTokenRegistration registration) =>
        registration == default
            ? null
            : Running(runContext).Find(callback =>
                callback.Registration == registration && callback.Thread != FrayRuntime.CurrentThreadContext);

    public static void WaitForEnd(RunContext runContext, CancellationTokenRegistration registration)
    {
        using var call = RunContext.BeginCall();
        if (FindRunning(runContext, registration) is { } callback)
        {
            runContext.WaitUntil(callback, ResourceType.Callback, () => !Running(runContext).Contains(callback));
            return;
        }
        // Any other thread may be running it as well. Then .NET really waits.
        LibraryCode.Dispose(registration);
    }

    public static ValueTask WaitForEndAsync(RunContext runContext, CancellationTokenRegistration registration)
    {
        using var call = RunContext.BeginCall();
        if (FindRunning(runContext, registration) is not { } callback)
        {
            return TaskHooks.OnValueTask(WaitForEndInDotNet(registration));
        }
        callback.End ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return new ValueTask(ControlledTask.Track(callback.End.Task));
    }

    /// <summary>
    /// A thread of .NET looks again and again whether the callback has ended. It does not run any code of the test, so it does
    /// not get the context of the test.
    /// </summary>
    private static ValueTask WaitForEndInDotNet(CancellationTokenRegistration registration)
    {
        using var flow = ExecutionContext.IsFlowSuppressed() ? (AsyncFlowControl?)null : ExecutionContext.SuppressFlow();
        return registration.DisposeAsync();
    }

    public static WaitHandle GetWaitHandle(CancellationToken token)
    {
        using var call = RunContext.BeginCall();
        var waitHandle = token.WaitHandle;
        var source = SourceOf(token);
        if (ControlledWaitHandle.RegisterEventOf(source, waitHandle, _ => token.IsCancellationRequested))
        {
            FrayRuntime.ControlledContext()?.ForeignTimeouts.LookAt(token);
            // For a source that other code cancels, such as a linked one. Another
            // execution can still use the event.
            var watcher = UncontrolledCode.Current;
            token.UnsafeRegister(_ =>
            {
                if (FrayRuntime.ContextOfCallback() is { } runContext)
                {
                    using var call = RunContext.BeginCall();
                    SignalWaitHandle(runContext, source);
                }
                else
                {
                    watcher?.OnForeignCancellation();
                }
            }, null);
        }
        return waitHandle;
    }

    /// <summary>Has to be called before the callbacks run, because they may rely on it.</summary>
    public static void SignalWaitHandle(RunContext runContext, object source) =>
        ControlledWaitHandle.UpdateEventOf(runContext, source, isSet: true);
}
