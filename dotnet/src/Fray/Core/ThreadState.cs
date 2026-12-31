using Fray.Core.Operations;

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
/// Something that code does because time has passed. In reality, it hardly takes any time. So the <see cref="Clock"/>
/// stands still until the code waits for a time again, if possible.
/// </summary>
/// <param name="Since">In which step time has passed.</param>
/// <param name="StepsLeft">If this is 0, the code does something else.</param>
/// <param name="Cause">Why the code does it.</param>
internal readonly record struct Reaction(int Since, int StepsLeft, ReactionCause Cause = ReactionCause.Time)
{
    public bool IsOver => StepsLeft == 0;

    /// <summary>What other code does that is woken by this.</summary>
    public Reaction ForOthers =>
        this with { Cause = Cause == ReactionCause.Timer ? ReactionCause.Time : ReactionCause.Request };

    /// <summary>What is left of it if the code makes a step.</summary>
    public Reaction AfterStep() => IsOver ? this : this with { StepsLeft = StepsLeft - 1 };

    /// <summary>What code does that has two reasons for it.</summary>
    public Reaction Or(Reaction other) =>
        other.IsOver || (!IsOver && (Since, StepsLeft).CompareTo((other.Since, other.StepsLeft)) >= 0) ? this : other;
}

internal enum ReactionCause
{
    /// <summary>
    /// It has waited for that time, or for something that a timer does then. The same goes for a thread that is started
    /// for it.
    /// </summary>
    Time,

    /// <summary>It is something that a timer does. Whoever that wakes has waited for the time as well.</summary>
    Timer,

    /// <summary>Other code needs it.</summary>
    Request,
}

/// <summary>
/// For as long as a thread waits for something, and gives up at the deadline. That can take several scheduling points
/// at which the thread is not blocked, but the <see cref="Clock"/> has to know about the deadline all the time.
/// </summary>
internal sealed class TimeLimit : IDisposable
{
    private static readonly TimeLimit None = new(BlockedOperation.NotTimed);

    private ThreadContext? _thread;
    private TimeLimit? _outer;

    private TimeLimit(long deadline) => Deadline = deadline;

    public static TimeLimit Begin(ThreadContext thread, long deadline)
    {
        if (deadline == BlockedOperation.NotTimed)
        {
            return None;
        }
        var limit = new TimeLimit(deadline)
        {
            _thread = thread,
            _outer = thread.Limit,
            Start = thread.RunContext.Now,
            Since = thread.RunContext.Step,
        };
        thread.Limit = limit;
        return limit;
    }

    /// <summary>When the wait has begun, in milliseconds.</summary>
    public long Start { get; private init; }

    /// <summary><see cref="BlockedOperation.NotTimed"/> if there is none.</summary>
    public long Deadline { get; }

    /// <summary>In which step the wait has begun.</summary>
    public int Since { get; private init; }

    public void Dispose()
    {
        if (_thread != null)
        {
            _thread.Limit = _outer;
        }
    }
}
