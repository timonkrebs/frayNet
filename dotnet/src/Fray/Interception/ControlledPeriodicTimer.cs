using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="PeriodicTimer"/>, used by the IL rewriter.
/// .NET still decides what a tick means for whoever waits for it. Only the timer that
/// causes the ticks belongs to Fray, see <see cref="ControlledTimer"/>.
/// </summary>
[Replaces(typeof(PeriodicTimer))]
public static class ControlledPeriodicTimer
{
    private static readonly ConditionalWeakTable<PeriodicTimer, Time> Times = new();

    /// <summary>Where a <see cref="PeriodicTimer"/> gets the timer from that causes its ticks.</summary>
    private sealed class Time : TimeProvider
    {
        private readonly TimeProvider _source;

        public Time(TimeProvider source) => _source = source;

        /// <summary>Null if the test has timers of its own.</summary>
        public Timer? Timer { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = ControlledTimeProvider.CreateTimer(_source, callback, state, dueTime, period);
            Timer = timer as Timer;
            return Timer == null ? timer : new TimerOfSystem(Timer);
        }
    }

    /// <summary>Redirects the calls that .NET makes itself.</summary>
    private sealed class TimerOfSystem : ITimer
    {
        private readonly Timer _timer;

        public TimerOfSystem(Timer timer) => _timer = timer;

        public bool Change(TimeSpan dueTime, TimeSpan period) => ControlledTimer.Change(_timer, dueTime, period);

        public void Dispose() => ControlledTimer.Dispose(_timer);

        public ValueTask DisposeAsync() => ControlledTimer.DisposeAsync(_timer);
    }

    /// <summary>
    /// The tick that somebody waits for. In contrast to a task, .NET only takes notice of
    /// further ticks once the result has been used.
    /// </summary>
    private sealed class Tick : IPendingValueTask, IValueTaskSource<bool>
    {
        private readonly ValueTask<bool> _tick;

        public Tick(ValueTask<bool> tick) => _tick = tick;

        public ResourceType Type => ResourceType.Timer;

        public Task StartAwaiting() =>
            _tick.IsCompleted ? Task.CompletedTask : ValueTaskSources.StartAwaiting(_tick);

        public bool GetResult(short token) => _tick.Result;

        public ValueTaskSourceStatus GetStatus(short token) =>
            !_tick.IsCompleted ? ValueTaskSourceStatus.Pending
            : _tick.IsCanceled ? ValueTaskSourceStatus.Canceled
            : ValueTaskSourceStatus.Succeeded;

        /// <summary>Only code that was not rewritten calls this.</summary>
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            Action resume = () => continuation(state);
            if (flags.HasFlag(ValueTaskSourceOnCompletedFlags.FlowExecutionContext))
            {
                resume = ControlledAsync.WithCurrentLocals(resume);
            }
            if (flags.HasFlag(ValueTaskSourceOnCompletedFlags.UseSchedulingContext))
            {
                resume = ControlledAsync.CaptureContext(resume) ?? resume;
            }
            if (_tick.IsCompleted)
            {
                ControlledThreadPool.UnsafeQueueUserWorkItem(_ => resume(), null);
            }
            else
            {
                _tick.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(resume);
            }
        }
    }

    // -----------------------------------------------------------------
    // Creation
    // -----------------------------------------------------------------

    public static PeriodicTimer Create(TimeSpan period) => Create(period, TimeProvider.System);

    public static PeriodicTimer Create(TimeSpan period, TimeProvider timeProvider)
    {
        if (timeProvider == null)
        {
            return new PeriodicTimer(period, timeProvider!); // Throws.
        }
        var time = new Time(timeProvider);
        var timer = new PeriodicTimer(period, time);
        Times.Add(timer, time);
        if (FrayRuntime.ControlledContext() != null)
        {
            // Otherwise, the garbage collector would decide how long an abandoned timer ticks.
            GC.SuppressFinalize(timer);
        }
        return timer;
    }

    // -----------------------------------------------------------------
    // Use
    // -----------------------------------------------------------------

    public static ValueTask<bool> WaitForNextTickAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        CancellationTokenHooks.OnToken(cancellationToken);
        if (!BeforeOperation(timer, MemoryOpType.MemoryWrite, out var runContext, out var time))
        {
            return TaskHooks.OnValueTaskWithResult(timer.WaitForNextTickAsync(cancellationToken));
        }
        if (time.Timer != null)
        {
            var period = (long)timer.Period.TotalMilliseconds;
            ControlledTimer.TakeOver(runContext, time.Timer, period, period);
        }
        var tick = timer.WaitForNextTickAsync(cancellationToken);
        return tick.IsCompleted ? tick : new ValueTask<bool>(new Tick(tick), 0);
    }

    public static TimeSpan GetPeriod(PeriodicTimer timer)
    {
        if (BeforeOperation(timer, MemoryOpType.MemoryRead, out var runContext, out _))
        {
            runContext.Polled(false);
        }
        return timer.Period;
    }

    public static void SetPeriod(PeriodicTimer timer, TimeSpan value)
    {
        BeforeOperation(timer, MemoryOpType.MemoryWrite, out _, out _);
        timer.Period = value;
    }

    /// <summary>Returns false if Fray does not control the timer: code that was not rewritten may have created it.</summary>
    private static bool BeforeOperation(PeriodicTimer timer, MemoryOpType type,
        [NotNullWhen(true)] out RunContext? runContext, [NotNullWhen(true)] out Time? time)
    {
        runContext = FrayRuntime.ControlledContext();
        time = null;
        if (runContext == null || timer == null || !Times.TryGetValue(timer, out time))
        {
            return false;
        }
        runContext.BeforeObjectOperation((object?)time.Timer ?? timer, type);
        return true;
    }
}
