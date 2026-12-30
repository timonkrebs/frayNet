namespace Fray.TargetLibrary;

/// <summary>Forgets everything after some time, like a cache of a library that is not rewritten.</summary>
public sealed class Cache
{
    private readonly TimeProvider _time;
    private readonly TimeSpan _duration;
    private long _start;

    public Cache(TimeProvider time, TimeSpan duration)
    {
        _time = time;
        _duration = duration;
    }

    public void Fill() => _start = _time.GetTimestamp();

    public bool IsFull => _time.GetElapsedTime(_start) < _duration;

    /// <summary>When the date is according to the library.</summary>
    public DateTimeOffset Now => _time.GetLocalNow();

    /// <summary>A timer of the library.</summary>
    public ITimer CallAfter(TimeSpan duration, Action action) =>
        _time.CreateTimer(_ => action(), null, duration, Timeout.InfiniteTimeSpan);
}
