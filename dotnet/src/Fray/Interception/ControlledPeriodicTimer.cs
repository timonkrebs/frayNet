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
        /// <summary>How long to wait for a real tick to end. Whoever has waited for it may go on within it.</summary>
        private const int MaxTickMs = 1000;

        private readonly TimeProvider _source;
        private volatile bool _ticksForReal;
        private int _realTicks;

        public Time(TimeProvider source) => _source = source;

        /// <summary>Null if the test has timers of its own.</summary>
        public Timer? Timer { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            NoticeStart();
            var timer = ControlledTimeProvider.CreateTimer(_source, s => Tick(callback, s), state, dueTime, period);
            Timer = timer as Timer;
            return Timer == null ? timer : new TimerOfSystem(this, Timer);
        }

        /// <summary>To be called before the timer is started.</summary>
        public void NoticeStart() => _ticksForReal |= FrayRuntime.ControlledContext() == null;

        /// <summary>
        /// Real ticks can come late, when the timer already belongs to an execution. Fray would
        /// not notice that somebody can go on, and later ticks have no effect then.
        /// </summary>
        private void Tick(TimerCallback callback, object? state)
        {
            if (FrayRuntime.CurrentThreadContext != null || Timer == null)
            {
                callback(state);
                return;
            }
            Interlocked.Increment(ref _realTicks);
            try
            {
                if (_ticksForReal)
                {
                    callback(state);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _realTicks);
            }
        }

        /// <summary>From now on, the execution decides when the timer ticks.</summary>
        public void TakeOver(RunContext runContext, long period)
        {
            if (Timer == null)
            {
                return;
            }
            ControlledTimer.TakeOver(runContext, Timer, period, period);
            if (_ticksForReal)
            {
                _ticksForReal = false;
                Interlocked.MemoryBarrier();
                using var engineScope = FrayRuntime.EnterEngine();
                RealWait.Uninterrupted(() => SpinWait.SpinUntil(() => Volatile.Read(ref _realTicks) == 0, MaxTickMs));
            }
        }
    }

    /// <summary>Redirects the calls that .NET makes itself.</summary>
    private sealed class TimerOfSystem : ITimer
    {
        private readonly Time _time;
        private readonly Timer _timer;

        public TimerOfSystem(Time time, Timer timer)
        {
            _time = time;
            _timer = timer;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _time.NoticeStart();
            return ControlledTimer.Change(_timer, dueTime, period);
        }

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

        public Completer Completer => Completer.Source;

        public Task StartAwaiting()
        {
            using var call = RunContext.BeginCall();
            return ControlledTask.Track(ValueTaskSources.CompletionOf(_tick));
        }

        public bool GetResult(short token)
        {
            using var call = RunContext.BeginCall();
            return _tick.Result;
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            using var call = RunContext.BeginCall();
            return !_tick.IsCompleted ? ValueTaskSourceStatus.Pending
                : _tick.IsCanceled ? ValueTaskSourceStatus.Canceled
                : ValueTaskSourceStatus.Succeeded;
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            Resumption.Register(this, StartAwaiting(), continuation, state, flags);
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
        using var call = RunContext.BeginCall();
        if (!BeforeOperation(timer, MemoryOpType.MemoryWrite, out var runContext, out var time))
        {
            return TaskHooks.OnValueTaskWithResult(timer.WaitForNextTickAsync(cancellationToken));
        }
        time.TakeOver(runContext, (long)timer.Period.TotalMilliseconds);
        var tick = timer.WaitForNextTickAsync(cancellationToken);
        return tick.IsCompleted ? tick : new ValueTask<bool>(new Tick(tick), 0);
    }

    public static TimeSpan GetPeriod(PeriodicTimer timer)
    {
        using var call = RunContext.BeginCall();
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
