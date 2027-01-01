using Fray.Core;
using Fray.Core.Contexts;

namespace Fray;

/// <summary>
/// Controlled countdown latch, equivalent to Java's <c>CountDownLatch</c> /
/// .NET's <see cref="CountdownEvent"/>.
/// </summary>
public sealed class FrayCountdownEvent
{
    private sealed class Model
    {
        public long Count;
    }

    private readonly object _real = new();
    private readonly long _initialCount;
    private long _count;

    public FrayCountdownEvent(int count)
    {
        _initialCount = count;
        _count = count;
    }

    private Model GetModel(RunContext runContext) =>
        runContext.StateOf(this, () => new Model { Count = _initialCount });

    /// <summary>Blocks until the count reaches zero.</summary>
    public void Wait()
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            lock (_real)
            {
                while (_count > 0)
                {
                    Monitor.Wait(_real);
                }
            }
            return;
        }
        Wait(runContext, Timeout.Infinite);
    }

    /// <summary>Blocks until the count reaches zero; false when the timeout elapsed first.</summary>
    public bool Wait(int millisecondsTimeout)
    {
        if (millisecondsTimeout == Timeout.Infinite)
        {
            Wait();
            return true;
        }
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            lock (_real)
            {
                var deadline = Environment.TickCount64 + millisecondsTimeout;
                while (_count > 0)
                {
                    var remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0 || !Monitor.Wait(_real, (int)remaining))
                    {
                        return _count == 0;
                    }
                }
                return true;
            }
        }
        return Wait(runContext, millisecondsTimeout);
    }

    private bool Wait(RunContext runContext, int millisecondsTimeout)
    {
        using var limit = runContext.LimitWait(millisecondsTimeout);
        runContext.BeforeObjectOperation(this, MemoryOpType.MemoryRead);
        return runContext.WaitUntil(this, ResourceType.CountdownLatch, () => GetModel(runContext).Count == 0,
            limit.Deadline);
    }

    /// <summary>Decrements the count, releasing waiters when it reaches zero.</summary>
    public void Signal()
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            lock (_real)
            {
                if (_count > 0 && --_count == 0)
                {
                    Monitor.PulseAll(_real);
                }
            }
            return;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(this, MemoryOpType.MemoryWrite);
        var model = GetModel(runContext);
        if (model.Count > 0 && --model.Count == 0)
        {
            runContext.Wake(this);
        }
    }

    public long CurrentCount
    {
        get
        {
            var runContext = FrayRuntime.ControlledContext();
            if (runContext == null)
            {
                lock (_real)
                {
                    return _count;
                }
            }
            using var call = RunContext.BeginCall();
            runContext.BeforeObjectOperation(this, MemoryOpType.MemoryRead);
            // A loop may wait for any value.
            runContext.Polled(false);
            return GetModel(runContext).Count;
        }
    }
}
