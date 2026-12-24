using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="Barrier"/>, used by the IL
/// rewriter. The real object counts and ends the phases; only the participants
/// that have to wait for others do so in the model.
/// </summary>
[Replaces(typeof(Barrier))]
public static class ControlledBarrier
{
    private const int MaxParticipants = short.MaxValue;

    /// <summary>In the field below, the number of those that have arrived follows the total number.</summary>
    private const int OneArrival = 1 << 16;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_currentTotalCount")]
    private static extern ref int Participants(Barrier barrier);

    /// <summary>The thread that runs the post-phase action at the moment, or 0.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_actionCallerID")]
    private static extern ref int ActionThread(Barrier barrier);

    /// <summary>What the last post-phase action has thrown.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_exception")]
    private static extern ref Exception? ActionFailure(Barrier barrier);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_disposed")]
    private static extern ref bool IsDisposed(Barrier barrier);

    public static Barrier Create(int participantCount) => Create(participantCount, null);

    /// <summary>
    /// For a moment, all participants of a phase have arrived, but the next one has not
    /// begun yet. A thread that signals then fails: there are more threads than participants.
    /// </summary>
    public static Barrier Create(int participantCount, Action<Barrier>? postPhaseAction) =>
        new(participantCount, barrier =>
        {
            FrayRuntime.ControlledContext()?.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
            postPhaseAction?.Invoke(barrier);
        });

    // -----------------------------------------------------------------
    // SignalAndWait
    // -----------------------------------------------------------------

    public static void SignalAndWait(Barrier barrier) =>
        SignalAndWait(barrier, Timeout.Infinite, CancellationToken.None);

    public static void SignalAndWait(Barrier barrier, CancellationToken cancellationToken) =>
        SignalAndWait(barrier, Timeout.Infinite, cancellationToken);

    public static bool SignalAndWait(Barrier barrier, int millisecondsTimeout) =>
        SignalAndWait(barrier, millisecondsTimeout, CancellationToken.None);

    public static bool SignalAndWait(Barrier barrier, TimeSpan timeout) =>
        SignalAndWait(barrier, timeout.ToMilliseconds(), CancellationToken.None);

    public static bool SignalAndWait(Barrier barrier, TimeSpan timeout, CancellationToken cancellationToken) =>
        SignalAndWait(barrier, timeout.ToMilliseconds(), cancellationToken);

    public static bool SignalAndWait(Barrier barrier, int millisecondsTimeout, CancellationToken cancellationToken)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || millisecondsTimeout < Timeout.Infinite)
        {
            return barrier.SignalAndWait(millisecondsTimeout, cancellationToken);
        }
        var blockedUntil = runContext.DeadlineFor(millisecondsTimeout);
        runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        // Does nothing if there are others to wait for. Otherwise, it ends the phase.
        if (Update(runContext, barrier, () => barrier.SignalAndWait(0, cancellationToken)))
        {
            return true;
        }
        var phase = barrier.CurrentPhaseNumber;
        bool HasEnded() => barrier.CurrentPhaseNumber != phase;
        // .NET looks for the first time after 100 ms whether somebody has disposed of the barrier.
        var noticesDisposal = millisecondsTimeout is Timeout.Infinite or > 100;
        Interlocked.Add(ref Participants(barrier), OneArrival);
        if (millisecondsTimeout == 0)
        {
            // The others can notice that it has arrived, although it gives up at once.
            runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        }
        OperationCanceledException? cancellation = null;
        var hasEnded = false;
        try
        {
            hasEnded = runContext.WaitUntil(barrier, ResourceType.Barrier,
                () => HasEnded() || (noticesDisposal && IsDisposed(barrier)), blockedUntil, cancellationToken);
        }
        catch (OperationCanceledException e)
        {
            cancellation = e;
        }
        if (!hasEnded)
        {
            if (ActionThread(barrier) == 0)
            {
                // The others have to wait for it again.
                Interlocked.Add(ref Participants(barrier), -OneArrival);
                return cancellation == null ? false : throw cancellation;
            }
            // All of them have arrived, so that it is too late to give up.
            runContext.WaitUntil(barrier, ResourceType.Barrier, HasEnded);
        }
        if (!HasEnded())
        {
            throw new ObjectDisposedException(typeof(ManualResetEventSlim).FullName);
        }
        return ActionFailure(barrier) is { } failure ? throw new BarrierPostPhaseException(failure) : true;
    }

    /// <summary>Calls a method of the real barrier that may end the phase. The post-phase action runs in there.</summary>
    private static bool Update(RunContext runContext, Barrier barrier, Func<bool> update)
    {
        var phase = barrier.CurrentPhaseNumber;
        try
        {
            return update();
        }
        finally
        {
            if (barrier.CurrentPhaseNumber != phase)
            {
                runContext.Wake(barrier);
            }
        }
    }

    // -----------------------------------------------------------------
    // Participants
    // -----------------------------------------------------------------

    public static long AddParticipant(Barrier barrier) => AddParticipants(barrier, 1, barrier.AddParticipant);

    public static long AddParticipants(Barrier barrier, int participantCount) =>
        AddParticipants(barrier, participantCount, () => barrier.AddParticipants(participantCount));

    private static long AddParticipants(Barrier barrier, int participantCount, Func<long> add)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return add();
        }
        runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        var actionThread = ActionThread(barrier);
        if (actionThread == 0 || actionThread == Environment.CurrentManagedThreadId ||
            participantCount <= 0 || participantCount > MaxParticipants - barrier.ParticipantCount)
        {
            // Either it does not have to wait, or .NET rejects it.
            return add();
        }
        // They participate from the next phase on. .NET waits until that has begun.
        Interlocked.Add(ref Participants(barrier), participantCount);
        var phase = barrier.CurrentPhaseNumber;
        runContext.WaitUntil(barrier, ResourceType.Barrier, () => barrier.CurrentPhaseNumber != phase);
        return phase + 1;
    }

    public static void RemoveParticipant(Barrier barrier) => RemoveParticipants(barrier, 1);

    public static void RemoveParticipants(Barrier barrier, int participantCount)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            barrier.RemoveParticipants(participantCount);
            return;
        }
        runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        Update(runContext, barrier, () =>
        {
            barrier.RemoveParticipants(participantCount);
            return true;
        });
    }

    public static void Dispose(Barrier barrier)
    {
        var runContext = FrayRuntime.ControlledContext();
        runContext?.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        barrier.Dispose();
        runContext?.Wake(barrier);
    }

    // -----------------------------------------------------------------
    // Properties
    // -----------------------------------------------------------------

    public static int GetParticipantCount(Barrier barrier) => Read(barrier, () => barrier.ParticipantCount);

    public static int GetParticipantsRemaining(Barrier barrier) => Read(barrier, () => barrier.ParticipantsRemaining);

    public static long GetCurrentPhaseNumber(Barrier barrier) => Read(barrier, () => barrier.CurrentPhaseNumber);

    private static T Read<T>(Barrier barrier, Func<T> read)
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryRead);
            // A loop may wait for any value.
            runContext.Polled(false);
        }
        return read();
    }
}
