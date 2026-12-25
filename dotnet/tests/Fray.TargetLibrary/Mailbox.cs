using System.Threading.Tasks.Sources;

namespace Fray.TargetLibrary;

/// <summary>
/// Whoever waits for letters gets all that have arrived by the time they look, as with a
/// <c>PipeReader</c>. They go on in the thread pool.
/// </summary>
public sealed class Mailbox : IValueTaskSource<int>
{
    // Not readonly: it is a struct that changes itself.
    private ManualResetValueTaskSourceCore<bool> _firstLetter = new() { RunContinuationsAsynchronously = true };
    private int _letters;

    /// <summary>How long it takes in the thread pool until they notice the first letter.</summary>
    public int DelayMs { get; init; }

    public ValueTask<int> WaitForLettersAsync() => new(this, _firstLetter.Version);

    public void Add()
    {
        if (Interlocked.Increment(ref _letters) == 1)
        {
            _firstLetter.SetResult(true);
        }
    }

    public int GetResult(short token)
    {
        _firstLetter.GetResult(token);
        return Volatile.Read(ref _letters);
    }

    public ValueTaskSourceStatus GetStatus(short token) => _firstLetter.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        _firstLetter.OnCompleted(state =>
        {
            Thread.Sleep(DelayMs);
            continuation(state);
        }, state, token, flags);
    }
}
