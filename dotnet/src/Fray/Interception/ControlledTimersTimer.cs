using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Fray.Core;
using ElapsedEventArgs = System.Timers.ElapsedEventArgs;
using ElapsedEventHandler = System.Timers.ElapsedEventHandler;
using EventTimer = System.Timers.Timer;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="System.Timers.Timer"/>, used by the IL
/// rewriter. .NET itself still keeps track of what the timer is supposed to do and raises
/// the event. But as long as Fray is in control, the <see cref="Timer"/> that it uses for
/// that never ticks by itself, see <see cref="ControlledTimer"/>.
/// </summary>
[Replaces(typeof(EventTimer))]
public static class ControlledTimersTimer
{
    // -----------------------------------------------------------------
    // Start and end
    // -----------------------------------------------------------------

    public static bool GetEnabled(EventTimer timer)
    {
        BeforeReading(timer);
        return timer.Enabled;
    }

    public static void SetEnabled(EventTimer timer, bool value)
    {
        using var call = RunContext.BeginCall();
        if (!BeforeOperation(timer, MemoryOpType.MemoryWrite, out var runContext))
        {
            timer.Enabled = value;
        }
        else if (value)
        {
            Start(runContext, timer, () => timer.Enabled = true);
        }
        else
        {
            StopTicks(runContext, timer);
            timer.Enabled = false;
        }
    }

    public static void Start(EventTimer timer) => SetEnabled(timer, true);

    public static void Stop(EventTimer timer) => SetEnabled(timer, false);

    public static void EndInit(EventTimer timer)
    {
        using var call = RunContext.BeginCall();
        if (BeforeOperation(timer, MemoryOpType.MemoryWrite, out var runContext))
        {
            // Now it starts, if somebody has asked for that in the meantime.
            Start(runContext, timer, timer.EndInit);
        }
        else
        {
            timer.EndInit();
        }
    }

    public static void BeginInit(EventTimer timer)
    {
        using var call = RunContext.BeginCall();
        BeforeEnd(timer);
        timer.BeginInit();
    }

    public static void Close(EventTimer timer)
    {
        using var call = RunContext.BeginCall();
        BeforeEnd(timer);
        timer.Close();
    }

    internal static void BeforeEnd(EventTimer timer)
    {
        using var call = RunContext.BeginCall();
        if (BeforeOperation(timer, MemoryOpType.MemoryWrite, out var runContext))
        {
            StopTicks(runContext, timer);
        }
    }

    /// <param name="start">Lets .NET start the timer, unless there is a reason not to.</param>
    private static void Start(RunContext runContext, EventTimer timer, Action start)
    {
        if (timer.Enabled)
        {
            start(); // It just goes on.
            return;
        }
        ref var interval = ref IntervalOf(timer);
        var original = interval;
        // The real timer must not tick before Fray stops it. Longer times are too long for .NET as well.
        interval = Math.Max(original, int.MaxValue);
        try
        {
            start();
        }
        finally
        {
            interval = original;
            StopTicks(runContext, timer);
        }
        if (timer.Enabled)
        {
            StartTicks(runContext, timer);
        }
    }

    // -----------------------------------------------------------------
    // Settings
    // -----------------------------------------------------------------

    public static double GetInterval(EventTimer timer)
    {
        BeforeReading(timer);
        return timer.Interval;
    }

    public static void SetInterval(EventTimer timer, double value)
    {
        using var call = RunContext.BeginCall();
        if (BeforeOperation(timer, MemoryOpType.MemoryWrite, out var runContext))
        {
            Change(runContext, timer, () => timer.Interval = value);
        }
        else
        {
            timer.Interval = value;
        }
    }

    public static bool GetAutoReset(EventTimer timer)
    {
        BeforeReading(timer);
        return timer.AutoReset;
    }

    public static void SetAutoReset(EventTimer timer, bool value)
    {
        using var call = RunContext.BeginCall();
        if (BeforeOperation(timer, MemoryOpType.MemoryWrite, out var runContext) && timer.AutoReset != value)
        {
            Change(runContext, timer, () => timer.AutoReset = value);
        }
        else
        {
            timer.AutoReset = value;
        }
    }

    public static void AddElapsed(EventTimer timer, ElapsedEventHandler value)
    {
        using var call = RunContext.BeginCall();
        BeforeOperation(timer, MemoryOpType.MemoryWrite, out _);
        timer.Elapsed += value;
    }

    public static void RemoveElapsed(EventTimer timer, ElapsedEventHandler value)
    {
        using var call = RunContext.BeginCall();
        BeforeOperation(timer, MemoryOpType.MemoryWrite, out _);
        timer.Elapsed -= value;
    }

    /// <param name="change">Whatever this does, .NET starts the interval anew afterwards.</param>
    private static void Change(RunContext runContext, EventTimer timer, Action change)
    {
        ref var source = ref TimerOf(timer);
        var original = source;
        source = null; // Leaves the start of the interval to Fray.
        try
        {
            change();
        }
        finally
        {
            source = original;
        }
        // Before .NET 11, this even applies to a timer that has already ticked for the last time.
        if (timer.Enabled || Environment.Version.Major < 11)
        {
            StartTicks(runContext, timer);
        }
    }

    // -----------------------------------------------------------------
    // Ticks
    // -----------------------------------------------------------------

    private static void StartTicks(RunContext runContext, EventTimer timer)
    {
        if (FindSource(timer) is { } source)
        {
            var (dueTime, period) = TimesOf(timer);
            ControlledTimer.Restart(runContext, source, dueTime, period);
        }
    }

    private static void StopTicks(RunContext runContext, EventTimer timer)
    {
        if (FindSource(timer) is { } source)
        {
            ControlledTimer.StopTicks(runContext, source);
        }
    }

    /// <summary>The timer behind it. If there is none, it has not been started yet, or it was stopped.</summary>
    private static Timer? FindSource(EventTimer timer)
    {
        var source = TimerOf(timer);
        if (source != null)
        {
            ControlledTimer.Register(source, state => Tick(timer, state), CookieOf(timer), MemoryOpType.MemoryWrite);
        }
        return source;
    }

    /// <summary>
    /// Lets .NET raise the event. It looks at the real clock for <see cref="ElapsedEventArgs.SignalTime"/>, so
    /// the first one that gets to know the event corrects that. Until then, others do not go on.
    /// </summary>
    private static void Tick(EventTimer timer, object? state)
    {
        // Such an object belongs to the test, and .NET asks it first.
        using var beforeEvent = new Preparation(timer.SynchronizingObject == null);
        ref var handler = ref HandlerOf(timer);
        if (ModelClock.Peek() is not { } moment || handler is not { } original)
        {
            beforeEvent.Dispose();
            CallbackOf(timer)(state);
            return;
        }
        var signalTime = moment.UtcNow.ToLocalTime();
        ElapsedEventHandler corrected = null!;
        corrected = (ElapsedEventHandler)Delegate.Combine(new ElapsedEventHandler((_, args) =>
        {
            SignalTimeOf(args) = signalTime;
            Restore();
            beforeEvent.Dispose();
        }), original);
        handler = corrected;
        try
        {
            CallbackOf(timer)(state);
        }
        finally
        {
            // Nobody has stopped the timer or asked for the event if this did not happen.
            FrayRuntime.OnReturn();
            Restore();
        }

        void Restore()
        {
            ref var current = ref HandlerOf(timer);
            if (current == corrected)
            {
                current = original;
            }
        }
    }

    /// <summary>What Fray does before the test does something. It is over as soon as anybody disposes of it.</summary>
    private sealed class Preparation : IDisposable
    {
        private RunContext.Call? _call;

        public Preparation(bool isForFrayOnly) => _call = isForFrayOnly ? RunContext.BeginCall() : null;

        public void Dispose()
        {
            _call?.Dispose();
            _call = null;
        }
    }

    /// <summary>The same as in .NET.</summary>
    private static (long DueTime, long Period) TimesOf(EventTimer timer)
    {
        var interval = (int)Math.Ceiling(timer.Interval);
        return (interval, timer.AutoReset ? interval : Timeout.Infinite);
    }

    private static void BeforeReading(EventTimer timer)
    {
        using var call = RunContext.BeginCall();
        if (BeforeOperation(timer, MemoryOpType.MemoryRead, out var runContext))
        {
            // A loop can wait until the timer has ticked for the last time, for example.
            runContext.Polled(false);
        }
    }

    private static bool BeforeOperation(EventTimer timer, MemoryOpType type,
        [NotNullWhen(true)] out RunContext? runContext)
    {
        runContext = FrayRuntime.ControlledContext();
        if (runContext == null || timer == null)
        {
            return false;
        }
        runContext.BeforeObjectOperation((object?)TimerOf(timer) ?? timer, type);
        if (timer.Enabled && FindSource(timer) is { } source)
        {
            var (dueTime, period) = TimesOf(timer);
            ControlledTimer.TakeOver(runContext, source, dueTime, period);
        }
        return true;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_interval")]
    private static extern ref double IntervalOf(EventTimer timer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_onIntervalElapsed")]
    private static extern ref ElapsedEventHandler? HandlerOf(EventTimer timer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<SignalTime>k__BackingField")]
    private static extern ref DateTime SignalTimeOf(ElapsedEventArgs args);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_timer")]
    private static extern ref Timer? TimerOf(EventTimer timer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_callback")]
    private static extern ref TimerCallback CallbackOf(EventTimer timer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_cookie")]
    private static extern ref object? CookieOf(EventTimer timer);
}

/// <summary>
/// Replacement for <see cref="Component.Dispose()"/>, used by the IL rewriter: that is
/// where <see cref="System.Timers.Timer"/> has the method from.
/// </summary>
[Replaces(typeof(Component))]
public static class ControlledComponent
{
    public static void Dispose(Component component)
    {
        if (component is EventTimer timer)
        {
            ControlledTimersTimer.BeforeEnd(timer);
        }
        component.Dispose();
    }
}
