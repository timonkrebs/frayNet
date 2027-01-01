namespace Fray.Core;

/// <summary>
/// Lets one thread wait for others. In contrast to a <see cref="SemaphoreSlim"/>, for example, there is no lock in here.
/// Otherwise, whoever wakes up would sometimes have to wait for it. .NET counts that, so it would look as if the thread
/// waited for a lock of a library right afterwards (see <see cref="LockContentions"/>).
/// </summary>
internal sealed class ThreadSignal
{
    private const int None = 0;
    private const int Given = 1;
    private const int Awaited = 2;

    /// <summary>
    /// Most signals come within some microseconds, and it takes longer than that to put a thread to sleep and to wake it up.
    /// A <see cref="SemaphoreSlim"/> looks as often.
    /// </summary>
    private static readonly int MaxSpins = Environment.ProcessorCount == 1 ? 1 : 140;

    private int _state;
    private AutoResetEvent? _event;

    public void Give()
    {
        if (Interlocked.Exchange(ref _state, Given) == Awaited)
        {
            _event!.Set();
        }
    }

    /// <summary>It is always the same thread that waits. Sometimes, this returns without a signal.</summary>
    /// <exception cref="ThreadInterruptedException">Somebody has interrupted the thread.</exception>
    public void Wait()
    {
        var spinWait = new SpinWait();
        while (Volatile.Read(ref _state) != Given && spinWait.Count < MaxSpins)
        {
            spinWait.SpinOnce(sleep1Threshold: -1);
        }
        if (Volatile.Read(ref _state) != Given)
        {
            _event ??= new AutoResetEvent(false);
            if (Interlocked.CompareExchange(ref _state, Awaited, None) == None)
            {
                try
                {
                    _event.WaitOne();
                }
                catch (ThreadInterruptedException)
                {
                    // If somebody has just given the signal, the next wait ends at once.
                    Interlocked.CompareExchange(ref _state, None, Awaited);
                    throw;
                }
            }
        }
        // Whoever gives the signal once more from now on lets the next wait end.
        Interlocked.Exchange(ref _state, None);
    }
}
