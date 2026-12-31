namespace Fray.TargetLibrary;

/// <summary>Calls somebody after some time, like a library that is not rewritten. One can change that later.</summary>
public sealed class Alarm : IDisposable
{
    private readonly object _gate = new();
    private readonly ITimer _timer;

    public Alarm(TimeProvider time, Action action) =>
        _timer = time.CreateTimer(_ =>
        {
            lock (_gate)
            {
                action();
            }
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    public void Start(TimeSpan duration)
    {
        lock (_gate)
        {
            _timer.Change(duration, Timeout.InfiniteTimeSpan);
        }
    }

    public void Stop() => Start(Timeout.InfiniteTimeSpan);

    public void Dispose() => _timer.Dispose();

    /// <summary>A timeout of the library.</summary>
    public static CancellationTokenSource StartTimeout(TimeProvider time, TimeSpan duration) => new(duration, time);

    public static void StopTimeout(CancellationTokenSource timeout) => timeout.CancelAfter(Timeout.InfiniteTimeSpan);
}
