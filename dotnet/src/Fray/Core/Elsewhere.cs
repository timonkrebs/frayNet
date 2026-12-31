using System.Diagnostics;

namespace Fray.Core;

/// <summary>Lets a thread really wait for something that happens without Fray.</summary>
internal sealed class Elsewhere
{
    private readonly object _monitor = new();

    /// <summary>Something has happened.</summary>
    public void Notify()
    {
        lock (_monitor)
        {
            Monitor.PulseAll(_monitor);
        }
    }

    /// <summary>Returns whether the condition is met in time.</summary>
    public bool Wait(Func<bool> condition, double milliseconds)
    {
        using var engineScope = FrayRuntime.EnterEngine();
        var start = Stopwatch.GetTimestamp();
        lock (_monitor)
        {
            while (!condition())
            {
                var remaining = milliseconds - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (remaining <= 0)
                {
                    return false;
                }
                try
                {
                    Monitor.Wait(_monitor, (int)Math.Min(int.MaxValue, Math.Ceiling(remaining)));
                }
                catch (ThreadInterruptedException)
                {
                    RealWait.OnInterrupt();
                }
            }
            return true;
        }
    }
}
