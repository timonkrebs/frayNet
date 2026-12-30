namespace Fray.Core;

/// <summary>State of a controlled thread, as tracked by the Fray engine.</summary>
public enum FrayThreadState
{
    /// <summary>The thread object exists but has not started running yet.</summary>
    Created,

    /// <summary>The thread is able to run and waits to be picked by the scheduler.</summary>
    Runnable,

    /// <summary>The thread is the (single) currently executing thread.</summary>
    Running,

    /// <summary>The thread is blocked on a controlled primitive.</summary>
    Blocked,

    /// <summary>The main thread finished the test body and waits for remaining threads.</summary>
    MainExiting,

    /// <summary>The thread finished execution.</summary>
    Completed,
}

/// <summary>The kind of memory access performed by a racing operation.</summary>
public enum MemoryOpType
{
    MemoryRead,
    MemoryWrite,
}

/// <summary>Why a blocked thread is being unblocked.</summary>
public enum InterruptionType
{
    Timeout,
    Interrupt,
    Force,
    ResourceAvailable,
}

/// <summary>Which interrupts end a wait. The others only end the next one.</summary>
internal enum Interrupts
{
    None,

    /// <summary>Those that come while the thread is waiting.</summary>
    DuringTheWait,

    /// <summary>Also one that has come before.</summary>
    All,
}

/// <summary>A wait that an interrupt can end.</summary>
/// <param name="UnsureUntil">
/// Until when an interrupt can end the wait although the signal came first. That is always so for whatever
/// .NET builds on <see cref="Monitor.Wait(object)"/>: whoever sends the signal holds a lock, which the
/// thread needs to go on.
/// </param>
internal readonly record struct InterruptibleWait(long BlockedUntil, long UnsureUntil)
{
    public const long Never = -1;
    public const long Always = long.MaxValue;
}

/// <summary>
/// For as long as a thread waits for something, and gives up at the deadline. That can take several scheduling points
/// at which the thread is not blocked, but the <see cref="Clock"/> has to know about the deadline all the time.
/// </summary>
internal readonly struct TimeLimit : IDisposable
{
    private readonly ThreadContext _thread;
    private readonly long _outerDeadline;

    public TimeLimit(ThreadContext thread, long deadline)
    {
        _thread = thread;
        _outerDeadline = thread.GivesUpAt;
        thread.GivesUpAt = deadline;
        Deadline = deadline;
    }

    /// <summary><see cref="Operations.BlockedOperation.NotTimed"/> if there is none.</summary>
    public long Deadline { get; }

    public void Dispose() => _thread.GivesUpAt = _outerDeadline;
}
