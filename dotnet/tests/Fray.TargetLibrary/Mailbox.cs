using System.Threading.Channels;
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

    public ValueTask<int> WaitForLettersAsync() => new(this, _firstLetter.Version);

    public void Add()
    {
        if (Interlocked.Increment(ref _letters) == 1)
        {
            _firstLetter.SetResult(true);
        }
    }

    /// <summary>Whoever has been waiting for letters does not hear about any new ones.</summary>
    public void Replace()
    {
        _letters = 0;
        _firstLetter.Reset();
    }

    /// <summary>Somebody else writes the letter.</summary>
    public void AddLater(int delayMs) => ThreadPool.QueueUserWorkItem(_ =>
    {
        Thread.Sleep(delayMs);
        Add();
    });

    public int GetResult(short token)
    {
        _firstLetter.GetResult(token);
        return Volatile.Read(ref _letters);
    }

    public ValueTaskSourceStatus GetStatus(short token) => _firstLetter.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags) => _firstLetter.OnCompleted(continuation, state, token, flags);
}

/// <summary>Here, they get one letter each, and also go on in the thread pool.</summary>
public sealed class Inbox
{
    private readonly Channel<int> _letters = Channel.CreateUnbounded<int>();

    public ValueTask<int> TakeAsync() => _letters.Reader.ReadAsync();

    public async IAsyncEnumerable<int> TakeAllAsync()
    {
        while (true)
        {
            yield return await TakeAsync();
        }
    }

    public bool Add(int letter) => _letters.Writer.TryWrite(letter);
}
