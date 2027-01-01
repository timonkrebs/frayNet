using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="Timer"/>, used by the IL rewriter. As
/// long as Fray is in control, the real timer never ticks. It only knows whether it
/// is disposed, because code that was not rewritten can do that as well.
/// </summary>
[Replaces(typeof(Timer))]
public static class ControlledTimer
{
    /// <param name="Tick">What the callback does before it runs any code of the test.</param>
    private sealed record Registration(TimerCallback Callback, object? State, ExecutionContext? Context,
        MemoryOpType Tick = MemoryOpType.MemoryRead);

    /// <summary>What an execution knows about a timer.</summary>
    internal sealed class Model
    {
        public ModelTimer? NextTick;
        public int RunningCallbacks;

        /// <summary>Set once the timer is disposed, if somebody wants to know when the last callback has ended.</summary>
        public Action? AfterLastCallback;

        /// <summary>What <see cref="DisposeAsync"/> returns then.</summary>
        public TaskCompletionSource? LastCallback;
    }

    private static readonly ConditionalWeakTable<Timer, Registration> Registrations = new();

    /// <summary>Rejects the times that .NET rejects, and does nothing otherwise.</summary>
    private static readonly Timer Disposed = CreateDisposed();

    private static readonly ManualResetEvent Nobody = new(false);

    private static Timer CreateDisposed()
    {
        var timer = new Timer(_ => { });
        timer.Dispose();
        return timer;
    }

    // -----------------------------------------------------------------
    // Creation
    // -----------------------------------------------------------------

    public static Timer Create(TimerCallback callback)
    {
        // It does not start by itself.
        var timer = new Timer(callback);
        return Register(timer, callback, state: timer);
    }

    public static Timer Create(TimerCallback callback, object? state, int dueTime, int period) =>
        Create(callback, state, (long)dueTime, period);

    public static Timer Create(TimerCallback callback, object? state, uint dueTime, uint period) =>
        Create(callback, state, ToMilliseconds(dueTime), ToMilliseconds(period));

    public static Timer Create(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        Create(callback, state, (long)dueTime.TotalMilliseconds, (long)period.TotalMilliseconds);

    public static Timer Create(TimerCallback callback, object? state, long dueTime, long period)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return Register(new Timer(callback, state, dueTime, period), callback, state);
        }
        Disposed.Change(dueTime, period);
        using var call = RunContext.BeginCall();
        var timer = Register(new Timer(callback, state, Timeout.Infinite, Timeout.Infinite), callback, state);
        Start(runContext, timer, dueTime, period);
        return timer;
    }

    private static Timer Register(Timer timer, TimerCallback callback, object? state)
    {
        Registrations.Add(timer, new Registration(callback, state, ExecutionContext.Capture()));
        return timer;
    }

    /// <summary>For a timer that .NET has created itself. Only the first call matters.</summary>
    internal static void Register(Timer timer, TimerCallback callback, object? state, MemoryOpType tick) =>
        Registrations.GetValue(timer, _ => new Registration(callback, state, ExecutionContext.Capture(), tick));

    private static long ToMilliseconds(uint time) => time == uint.MaxValue ? Timeout.Infinite : time;

    // -----------------------------------------------------------------
    // Use
    // -----------------------------------------------------------------

    public static bool Change(Timer timer, int dueTime, int period) => Change(timer, (long)dueTime, period);

    public static bool Change(Timer timer, uint dueTime, uint period) =>
        Change(timer, ToMilliseconds(dueTime), ToMilliseconds(period));

    public static bool Change(Timer timer, TimeSpan dueTime, TimeSpan period) =>
        Change(timer, (long)dueTime.TotalMilliseconds, (long)period.TotalMilliseconds);

    public static bool Change(Timer timer, long dueTime, long period)
    {
        if (!IsControlled(timer, out var runContext))
        {
            return timer.Change(dueTime, period);
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(timer, MemoryOpType.MemoryWrite);
        return Restart(runContext, timer, dueTime, period);
    }

    /// <summary>The same as <see cref="Change(Timer, long, long)"/>, but without a scheduling point.</summary>
    internal static bool Restart(RunContext runContext, Timer timer, long dueTime, long period)
    {
        Disposed.Change(dueTime, period);
        if (IsDisposed(timer))
        {
            return false;
        }
        Start(runContext, timer, dueTime, period);
        return true;
    }

    /// <summary>How many timers there are at the moment, no matter what for.</summary>
    public static long GetActiveCount() => Timer.ActiveCount + (FrayRuntime.ControlledContext()?.TimerCount ?? 0);

    /// <summary>Those of code that was not rewritten stay real.</summary>
    private static bool IsControlled(Timer timer, [NotNullWhen(true)] out RunContext? runContext)
    {
        runContext = FrayRuntime.ControlledContext();
        return runContext != null && Registrations.TryGetValue(timer, out _);
    }

    /// <summary>
    /// From now on, a timer that was started before this execution, or in code that Fray
    /// does not control, belongs to the execution. For all others, nothing changes.
    /// </summary>
    internal static void TakeOver(RunContext runContext, Timer timer, long dueTime, long period)
    {
        using var call = RunContext.BeginCall();
        var isKnown = true;
        runContext.StateOf(timer, () =>
        {
            isKnown = false;
            return new Model();
        });
        if (!isKnown)
        {
            Restart(runContext, timer, dueTime, period);
        }
    }

    /// <summary>Also stops a real timer that was started outside of the execution.</summary>
    private static bool IsDisposed(Timer timer) => !timer.Change(Timeout.Infinite, Timeout.Infinite);

    private static Model GetModel(RunContext runContext, Timer timer) =>
        runContext.StateOf(timer, () => new Model());

    // -----------------------------------------------------------------
    // Ticks
    // -----------------------------------------------------------------

    private static void Start(RunContext runContext, Timer timer, long dueTime, long period)
    {
        var model = StopTicks(runContext, timer);
        if (dueTime == Timeout.Infinite)
        {
            return;
        }
        var startCallback = ControlledCarrier.StartLater(runContext, () => CallBack(runContext, timer, model), "timer");
        TickAt(runContext.DeadlineFor(dueTime));

        void TickAt(long deadline) => model.NextTick = runContext.StartTimer(deadline, () =>
        {
            model.NextTick = null;
            if (IsDisposed(timer))
            {
                return;
            }
            if (period > 0)
            {
                // Like .NET, it does not make up for the ticks that it has missed.
                TickAt(Math.Max(deadline + period, runContext.DeadlineFor(1)));
            }
            startCallback().IsTimerWork = true;
        }, isTick: true);
    }

    internal static Model StopTicks(RunContext runContext, Timer timer)
    {
        var model = GetModel(runContext, timer);
        model.NextTick?.PutOff();
        model.NextTick = null;
        return model;
    }

    private static void CallBack(RunContext runContext, Timer timer, Model model)
    {
        Registrations.TryGetValue(timer, out var registration);
        var (callback, state, context, tick) = registration!;
        using (RunContext.BeginCall())
        {
            // Somebody may be faster to dispose the timer.
            runContext.BeforeObjectOperation(timer, tick);
            if (IsDisposed(timer))
            {
                return;
            }
            model.RunningCallbacks++;
        }
        if (context == null)
        {
            LibraryCode.Call(callback.Invoke, state);
        }
        else
        {
            var watcher = UncontrolledCode.Current;
            ExecutionContext.Run(context, _ =>
            {
                // The timer may be older than this test.
                watcher?.Watch();
                LibraryCode.Call(callback.Invoke, state);
            }, null);
        }
        using var call = RunContext.BeginCall();
        // Others may notice that the callback is still running after its last operation.
        runContext.BeforeObjectOperation(timer, MemoryOpType.MemoryWrite);
        if (--model.RunningCallbacks == 0)
        {
            model.AfterLastCallback?.Invoke();
        }
    }

    // -----------------------------------------------------------------
    // End
    // -----------------------------------------------------------------

    public static void Dispose(Timer timer)
    {
        using var call = RunContext.BeginCall();
        if (IsControlled(timer, out var runContext))
        {
            BeforeDispose(runContext, timer);
        }
        timer.Dispose();
    }

    public static bool Dispose(Timer timer, WaitHandle notifyObject)
    {
        if (!IsControlled(timer, out var runContext) || notifyObject == null)
        {
            return timer.Dispose(notifyObject!);
        }
        using var call = RunContext.BeginCall();
        var model = BeforeDispose(runContext, timer);
        // The real timer has to know that there was a handle.
        if (!timer.Dispose(Nobody))
        {
            return false;
        }
        if (model.RunningCallbacks == 0)
        {
            Signal(notifyObject);
        }
        else
        {
            model.AfterLastCallback = () => Signal(notifyObject);
        }
        return true;
    }

    public static ValueTask DisposeAsync(Timer timer)
    {
        if (!IsControlled(timer, out var runContext))
        {
            return timer.DisposeAsync();
        }
        using var call = RunContext.BeginCall();
        var model = BeforeDispose(runContext, timer);
        var result = timer.DisposeAsync();
        if (!result.IsCompletedSuccessfully || model.RunningCallbacks == 0)
        {
            return result;
        }
        if (model.LastCallback == null)
        {
            var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ControlledTask.Track(end.Task);
            model.LastCallback = end;
            model.AfterLastCallback = () => ControlledTask.Complete(end.Task, end.TrySetResult);
        }
        return new ValueTask(model.LastCallback.Task);
    }

    private static Model BeforeDispose(RunContext runContext, Timer timer)
    {
        runContext.BeforeObjectOperation(timer, MemoryOpType.MemoryWrite);
        return StopTicks(runContext, timer);
    }

    private static void Signal(WaitHandle handle)
    {
        if (handle is EventWaitHandle eventHandle)
        {
            ControlledEventWaitHandle.Set(eventHandle);
        }
        else
        {
            // Another kind of handle is up to .NET.
            new Timer(_ => { }).Dispose(handle);
        }
    }
}

/// <summary>Replacements for the members of <see cref="TimeProvider"/>, used by the IL rewriter.</summary>
[Replaces(typeof(TimeProvider))]
public static class ControlledTimeProvider
{
    public static TimeProvider GetSystem() =>
        FrayRuntime.ContextOfHarmlessCode() == null ? TimeProvider.System : ModelTimeProvider.Instance;

    public static DateTimeOffset GetUtcNow(TimeProvider timeProvider) =>
        Inherited.By(timeProvider).GetUtcNow ? ControlledDateTimeOffset.GetUtcNow() : timeProvider.GetUtcNow();

    public static DateTimeOffset GetLocalNow(TimeProvider timeProvider) =>
        // Without a time zone, .NET throws.
        Inherited.By(timeProvider).GetUtcNow && timeProvider.LocalTimeZone is { } timeZone
            ? TimeZoneInfo.ConvertTime(ControlledDateTimeOffset.GetUtcNow(), timeZone)
            : timeProvider.GetLocalNow();

    public static long GetTimestamp(TimeProvider timeProvider) =>
        Inherited.By(timeProvider).GetTimestamp ? ControlledStopwatch.GetTimestamp() : timeProvider.GetTimestamp();

    public static TimeSpan GetElapsedTime(TimeProvider timeProvider, long startingTimestamp) =>
        timeProvider.GetElapsedTime(startingTimestamp, GetTimestamp(timeProvider));

    /// <summary>For <c>base.GetUtcNow()</c>.</summary>
    public static DateTimeOffset BaseGetUtcNow(TimeProvider timeProvider) => ControlledDateTimeOffset.GetUtcNow();

    /// <summary>For <c>base.GetTimestamp()</c>.</summary>
    public static long BaseGetTimestamp(TimeProvider timeProvider) => ControlledStopwatch.GetTimestamp();

    public static ITimer CreateTimer(TimeProvider timeProvider, TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period) =>
        IsSystem(timeProvider)
            ? BaseCreateTimer(timeProvider, callback, state, dueTime, period)
            : timeProvider.CreateTimer(callback, state, dueTime, period);

    /// <summary>For <c>base.CreateTimer()</c>. It is a timer of the system, as in .NET.</summary>
    public static ITimer BaseCreateTimer(TimeProvider timeProvider, TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return ControlledTimer.Create(callback, state, dueTime, period);
    }

    /// <summary>
    /// Whether the timers are those of the system. A test can have a time of its own
    /// and elapse them itself, or have another clock with the usual timers.
    /// </summary>
    internal static bool IsSystem(TimeProvider timeProvider) =>
        timeProvider != null && Inherited.By(timeProvider).CreateTimer;

    /// <summary>What a provider does not decide for itself, so that it is up to the system.</summary>
    private sealed record Inherited(bool GetUtcNow, bool GetTimestamp, bool CreateTimer)
    {
        private static readonly ConditionalWeakTable<Type, Inherited> Known = new();

        public static Inherited By(TimeProvider timeProvider) => Known.GetValue(timeProvider.GetType(), _ => new Inherited(
            IsInherited(timeProvider.GetUtcNow), IsInherited(timeProvider.GetTimestamp),
            IsInherited(timeProvider.CreateTimer)));

        private static bool IsInherited(Delegate method) =>
            method.Method.DeclaringType is var type && (type == typeof(TimeProvider) || type == typeof(ModelTimeProvider));
    }
}

/// <summary>Replacement for the method of <see cref="ITimer"/>, used by the IL rewriter.</summary>
[Replaces(typeof(ITimer))]
public static class ControlledITimer
{
    public static bool Change(ITimer timer, TimeSpan dueTime, TimeSpan period) =>
        timer is Timer systemTimer
            ? ControlledTimer.Change(systemTimer, dueTime, period)
            : timer.Change(dueTime, period);
}
