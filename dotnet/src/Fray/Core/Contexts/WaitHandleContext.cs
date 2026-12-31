using System.Runtime.InteropServices;
using Fray.Core.Operations;

namespace Fray.Core.Contexts;

/// <summary>
/// The model of a <see cref="WaitHandle"/>. As in the operating system, the
/// thread that makes it available also ends the waits that have become
/// possible, in the order of their arrival. No other thread gets in between,
/// and waiting threads do not miss an event that is reset again at once. For
/// exceptions, see <see cref="HandleWait.TakesHandlesItself"/>.
/// </summary>
internal abstract class WaitHandleContext : Acquirable
{
    /// <summary>The waits of the threads that are blocked on this handle, among others.</summary>
    public List<HandleWait> Waits { get; } = new();

    protected WaitHandleContext(WaitHandle waitHandle, ResourceType type)
        : base(new ResourceInfo(ObjectIds.Of(waitHandle), type))
    {
    }

    /// <summary>Whether the handle would let the thread pass right now.</summary>
    public abstract bool IsAvailableTo(ThreadContext thread);

    /// <summary>Lets the thread pass. Returns whether the thread takes over an abandoned mutex.</summary>
    public abstract bool Take(ThreadContext thread);

    protected void EndWaits()
    {
        while (Waits.Find(wait => wait.CanEnd) is { } wait)
        {
            if (wait.TakesHandlesItself)
            {
                wait.LookAgain();
            }
            else
            {
                wait.End();
            }
        }
    }
}

internal sealed class MutexContext : WaitHandleContext
{
    /// <summary>Since .NET 11, except on Windows, somebody can open a mutex as long as it is held.</summary>
    private static readonly bool ExistsWhileHeld = Environment.Version.Major >= 11 && !OperatingSystem.IsWindows();

    private readonly List<WaitHandle> _instances = new();
    private ThreadContext? _owner;
    private int _count;

    public MutexContext(WaitHandle mutex) : base(mutex, ResourceType.Lock)
    {
    }

    public bool IsNamed { get; init; }

    /// <summary>Only matters with a name.</summary>
    public bool IsForCurrentUserOnly { get; init; }

    /// <summary>Whether the last owner has ended without releasing the mutex, and nobody has taken it since.</summary>
    public bool IsAbandoned { get; private set; }

    /// <summary>Whether a mutex with a name still exists.</summary>
    public bool Exists => _instances.Exists(instance => !instance.SafeWaitHandle.IsClosed) ||
        (ExistsWhileHeld && _owner != null);

    /// <summary>Everybody who opens a mutex with a name gets another object for it.</summary>
    public void AddInstance(WaitHandle instance) => _instances.Add(instance);

    public bool IsHeldBy(ThreadContext thread) => _owner == thread;

    public override bool IsAvailableTo(ThreadContext thread) => _owner == null || _owner == thread;

    public override bool Take(ThreadContext thread)
    {
        if (_owner == null)
        {
            _owner = thread;
            thread.OwnedMutexes.Add(this);
            thread.AcquiredResources.Add(this);
        }
        _count++;
        var wasAbandoned = IsAbandoned;
        IsAbandoned = false;
        return wasAbandoned;
    }

    public void Release()
    {
        _count--;
        if (_count == 0)
        {
            Free();
        }
    }

    /// <summary>The owner has ended without releasing the mutex.</summary>
    public void Abandon()
    {
        _count = 0;
        IsAbandoned = true;
        Free();
    }

    private void Free()
    {
        _owner!.OwnedMutexes.Remove(this);
        _owner.AcquiredResources.Remove(this);
        _owner = null;
        EndWaits();
    }
}

internal sealed class EventHandleContext : WaitHandleContext
{
    private readonly bool _autoReset;
    private bool _isSet;

    public EventHandleContext(WaitHandle eventHandle, bool autoReset, bool isSet, bool isCancellation = false)
        : base(eventHandle, ResourceType.Event)
    {
        _autoReset = autoReset;
        _isSet = isSet;
        IsCancellation = isCancellation;
    }

    /// <summary>Whether it only tells that something is no longer wanted.</summary>
    public bool IsCancellation { get; }

    public override bool IsAvailableTo(ThreadContext thread) => _isSet;

    public override bool Take(ThreadContext thread)
    {
        _isSet = !_autoReset;
        return false;
    }

    public void Set()
    {
        _isSet = true;
        EndWaits();
    }

    public void Reset() => _isSet = false;
}

internal sealed class SemaphoreHandleContext : WaitHandleContext
{
    private readonly int _maximum;
    private int _count;

    public SemaphoreHandleContext(WaitHandle semaphore, int count, int maximum)
        : base(semaphore, ResourceType.Semaphore)
    {
        _count = count;
        _maximum = maximum;
    }

    public override bool IsAvailableTo(ThreadContext thread) => _count > 0;

    public override bool Take(ThreadContext thread)
    {
        _count--;
        return false;
    }

    /// <summary>Returns the count before, or null if it would exceed the maximum.</summary>
    public int? Release(int releaseCount)
    {
        var previous = _count;
        if (releaseCount > _maximum - previous)
        {
            return null;
        }
        _count += releaseCount;
        EndWaits();
        return previous;
    }
}

/// <summary>A thread waits for one or for all of some handles.</summary>
internal sealed class HandleWait
{
    /// <summary>
    /// Except on Windows, .NET leaves a mutex with a name to the operating system, which does not know
    /// interrupts. Since .NET 11, it only does so on Linux, and not with an ARM processor.
    /// </summary>
    private static readonly bool NamesIgnoreInterrupts = !OperatingSystem.IsWindows() &&
        (Environment.Version.Major < 11 || (OperatingSystem.IsLinux() &&
            RuntimeInformation.ProcessArchitecture is not (Architecture.Arm or Architecture.Arm64)));

    private readonly ThreadContext _thread;
    private readonly IReadOnlyList<WaitHandleContext> _handles;
    private readonly bool _all;
    private readonly bool _isForNameOnUnix;
    private bool _isBlocked;

    public HandleWait(ThreadContext thread, IReadOnlyList<WaitHandleContext> handles, bool all, bool ignoresInterrupts)
    {
        _thread = thread;
        _handles = handles;
        _all = all;
        _isForNameOnUnix = !OperatingSystem.IsWindows() && handles.Any(handle => handle is MutexContext { IsNamed: true });
        IgnoresInterrupts = ignoresInterrupts || (_isForNameOnUnix && NamesIgnoreInterrupts);
    }

    /// <summary>What the thread is waiting for: the first handle that it cannot have at the moment.</summary>
    public ResourceInfo ResourceInfo =>
        (_handles.FirstOrDefault(handle => !handle.IsAvailableTo(_thread)) ?? _handles[0]).ResourceInfo;

    /// <summary>Whether an interrupt during the wait only ends the next one.</summary>
    public bool IgnoresInterrupts { get; }

    /// <summary>With a timeout, <c>token.WaitHandle.WaitOne(1000)</c> is a sleep that ends early if the token is canceled.</summary>
    public bool IsPause => _handles is [EventHandleContext { IsCancellation: true }];

    /// <summary>
    /// Whether the thread itself has to find out that it can have all the handles, as on Windows. Until
    /// then, an interrupt can end the wait.
    /// </summary>
    public bool CollectsHandles => _all && _handles.Count > 1 && OperatingSystem.IsWindows();

    /// <summary>
    /// Whether nobody hands the handles over to the thread, so that others can be faster even if they have
    /// not waited at all.
    /// </summary>
    public bool TakesHandlesItself => _isForNameOnUnix || CollectsHandles;

    public bool HasEnded { get; private set; }

    /// <summary>Which of the handles has ended the wait; the first one if all of them had to.</summary>
    public int Index { get; private set; }

    /// <summary>Whether the thread has got a mutex that its owner did not release.</summary>
    public bool TookAbandonedMutex { get; private set; }

    public bool CanEnd => _all
        ? _handles.All(handle => handle.IsAvailableTo(_thread))
        : _handles.Any(handle => handle.IsAvailableTo(_thread));

    /// <summary>Whether the wait has ended or can do so right now.</summary>
    public bool TryEnd()
    {
        if (!HasEnded && CanEnd)
        {
            End();
        }
        return HasEnded;
    }

    /// <summary>Takes what the thread was waiting for and lets it continue.</summary>
    public void End()
    {
        for (var i = 0; i < _handles.Count && (_all || !HasEnded); i++)
        {
            if (!_handles[i].IsAvailableTo(_thread))
            {
                continue;
            }
            TookAbandonedMutex |= _handles[i].Take(_thread);
            if (!HasEnded)
            {
                Index = i;
                HasEnded = true;
            }
        }
        if (_isBlocked)
        {
            Resume(noTimeout: true);
        }
    }

    /// <summary>Lets the thread find out whether the handles are still available.</summary>
    public void LookAgain() => Resume(noTimeout: true);

    public void Block()
    {
        _isBlocked = true;
        foreach (var handle in _handles)
        {
            handle.Waits.Add(this);
        }
    }

    public void Resume(bool noTimeout)
    {
        Leave();
        _thread.PendingOperation = new ThreadResumeOperation(noTimeout);
        _thread.State = FrayThreadState.Runnable;
    }

    /// <summary>From now on, the handles are for other threads.</summary>
    public void Leave()
    {
        _isBlocked = false;
        foreach (var handle in _handles)
        {
            handle.Waits.Remove(this);
        }
    }
}
