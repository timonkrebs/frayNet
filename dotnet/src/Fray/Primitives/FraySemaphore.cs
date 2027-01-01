using Fray.Core;
using Fray.Core.Contexts;

namespace Fray;

/// <summary>
/// Controlled counting semaphore, equivalent to Java's <c>Semaphore</c>.
/// </summary>
public sealed class FraySemaphore
{
    private sealed class Model
    {
        public int Permits;

        public bool TryAcquire(int permits)
        {
            if (Permits < permits)
            {
                return false;
            }
            Permits -= permits;
            return true;
        }
    }

    private readonly object _real = new();
    private readonly int _initialPermits;
    private int _permits;

    public FraySemaphore(int permits)
    {
        _initialPermits = permits;
        _permits = permits;
    }

    private Model GetModel(RunContext runContext) =>
        runContext.StateOf(this, () => new Model { Permits = _initialPermits });

    public void Acquire(int permits = 1)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            lock (_real)
            {
                while (_permits < permits)
                {
                    Monitor.Wait(_real);
                }
                _permits -= permits;
            }
            return;
        }
        runContext.BeforeObjectOperation(this, MemoryOpType.MemoryWrite);
        runContext.WaitUntil(this, ResourceType.Semaphore, () => GetModel(runContext).TryAcquire(permits));
    }

    public bool TryAcquire(int permits = 1)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            lock (_real)
            {
                if (_permits < permits)
                {
                    return false;
                }
                _permits -= permits;
                return true;
            }
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(this, MemoryOpType.MemoryWrite);
        return runContext.Polled(GetModel(runContext).TryAcquire(permits));
    }

    public void Release(int permits = 1)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            lock (_real)
            {
                _permits += permits;
                Monitor.PulseAll(_real);
            }
            return;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(this, MemoryOpType.MemoryWrite);
        GetModel(runContext).Permits += permits;
        runContext.Wake(this);
    }

    public int AvailablePermits
    {
        get
        {
            var runContext = FrayRuntime.ControlledContext();
            if (runContext == null)
            {
                lock (_real)
                {
                    return _permits;
                }
            }
            using var call = RunContext.BeginCall();
            runContext.BeforeObjectOperation(this, MemoryOpType.MemoryRead);
            // A loop may wait for any value.
            runContext.Polled(false);
            return GetModel(runContext).Permits;
        }
    }
}
