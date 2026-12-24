namespace Fray.TargetCode;

/// <summary>Another clock, but the timers of the system.</summary>
internal sealed class Tomorrow : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddDays(1);
}

/// <summary>Its own timers are those of the system in the end.</summary>
internal sealed class SlowTime : TimeProvider
{
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        base.CreateTimer(callback, state, 2 * dueTime, period);
}

/// <summary>Its timers only elapse when somebody asks for it, on the thread that does so.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly List<Action> _callbacks = new();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_callbacks)
        {
            _callbacks.Add(() => callback(state));
        }
        return new ManualTimer();
    }

    public void Elapse()
    {
        Action[] callbacks;
        lock (_callbacks)
        {
            callbacks = _callbacks.ToArray();
        }
        foreach (var callback in callbacks)
        {
            callback();
        }
    }

    private sealed class ManualTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => default;
    }
}
