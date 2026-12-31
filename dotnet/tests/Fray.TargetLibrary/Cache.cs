namespace Fray.TargetLibrary;

/// <summary>Forgets everything after some time, like a cache of a library that is not rewritten.</summary>
public sealed class Cache
{
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _duration;
    private long _start;

    public Cache(TimeProvider time, TimeSpan duration)
    {
        _time = time;
        _duration = duration;
    }

    public void Fill()
    {
        lock (_gate)
        {
            _start = _time.GetTimestamp();
        }
    }

    public bool IsFull
    {
        get
        {
            lock (_gate)
            {
                return _time.GetElapsedTime(_start) < _duration;
            }
        }
    }

    /// <summary>Returns as soon as it has forgotten everything.</summary>
    /// <param name="sleeps">Whether the thread sleeps before it looks at the clock again.</param>
    public void WaitUntilItIsEmpty(bool sleeps)
    {
        while (IsFull)
        {
            if (sleeps)
            {
                Thread.Sleep(1);
            }
        }
    }

    /// <summary>Does something that really takes so long. Nobody else can know that.</summary>
    public void Work(TimeSpan duration) => Thread.Sleep(duration);

    /// <summary>When the date is according to the library.</summary>
    public DateTimeOffset Now => _time.GetLocalNow();

    /// <summary>A timer of the library.</summary>
    public ITimer CallAfter(TimeSpan duration, Action action) =>
        _time.CreateTimer(_ => action(), null, duration, Timeout.InfiniteTimeSpan);
}
