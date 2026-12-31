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

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_postPhaseAction")]
    private static extern ref Action<Barrier>? PostPhaseAction(Barrier barrier);

    /// <summary>What the last post-phase action has thrown.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_exception")]
    private static extern ref Exception? ActionFailure(Barrier barrier);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_disposed")]
    private static extern ref bool IsDisposed(Barrier barrier);

    private sealed class Model
    {
        /// <summary>
        /// Somebody has disposed of the barrier when a phase was just about to end. The last participant gets an
        /// exception instead of waking the others, and these wait forever.
        /// </summary>
        public bool IsStuck;
    }

    /// <summary>
    /// For a moment, all participants of a phase have arrived, but the next one has not
    /// begun yet. A thread that signals then fails: there are more threads than participants.
    /// </summary>
    private static readonly Action<Barrier> LetOthersRun = barrier =>
        FrayRuntime.ControlledContext()?.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);

    public static Barrier Create(int participantCount) => Create(participantCount, null);

    public static Barrier Create(int participantCount, Action<Barrier>? postPhaseAction) =>
        new(participantCount, postPhaseAction == null ? LetOthersRun : barrier =>
        {
            LetOthersRun(barrier);
            try
            {
                LibraryCode.Call(postPhaseAction, barrier);
            }
            finally
            {
                LetOthersRun(barrier);
            }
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
        using var call = RunContext.BeginCall();
        using var limit = runContext.LimitWait(millisecondsTimeout);
        runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        // Does nothing if there are others to wait for. Otherwise, it ends the phase.
        if (Update(runContext, barrier, () => barrier.SignalAndWait(0, cancellationToken)))
        {
            return true;
        }
        var phase = barrier.CurrentPhaseNumber;
        bool HasEnded() => EndedPhases(runContext, barrier) > phase;
        Interlocked.Add(ref Participants(barrier), OneArrival);
        // .NET looks whether somebody has disposed of the barrier before the thread waits, and again after 100 ms.
        var looksAgain = millisecondsTimeout is Timeout.Infinite or > 100;
        if (!looksAgain)
        {
            // The others can notice that it has arrived, although it soon gives up.
            runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        }
        var looksForDisposal = true;
        OperationCanceledException? cancellation = null;
        var isOver = false;
        try
        {
            isOver = runContext.WaitUntil(barrier, ResourceType.Barrier, () =>
            {
                var isDisposed = looksForDisposal && IsDisposed(barrier);
                looksForDisposal = looksAgain;
                return HasEnded() || isDisposed;
            }, limit.Deadline, cancellationToken);
        }
        catch (OperationCanceledException e)
        {
            cancellation = e;
        }
        if (barrier.CurrentPhaseNumber == phase)
        {
            if (isOver)
            {
                throw new ObjectDisposedException(typeof(ManualResetEventSlim).FullName);
            }
            if (ActionThread(barrier) == 0)
            {
                // The others have to wait for it again.
                Interlocked.Add(ref Participants(barrier), -OneArrival);
                return cancellation == null ? false : throw cancellation;
            }
        }
        // If the barrier is stuck, .NET can still get away with it by looking for the disposal at the right moment.
        if (!HasEnded() && !(isOver && runContext.Randomness.NextInt() % 2 == 0))
        {
            // All of them have arrived, so that it is too late to give up.
            runContext.WaitUntil(barrier, ResourceType.Barrier, HasEnded);
        }
        ThrowIfActionFailed(barrier);
        return true;
    }

    /// <summary>
    /// Calls a method of the real barrier that may end the phase. The post-phase action runs in there.
    /// </summary>
    /// <returns>What the method returns. True if the action has failed, but a later one has succeeded.</returns>
    private static bool Update(RunContext runContext, Barrier barrier, Func<bool> update)
    {
        var phase = barrier.CurrentPhaseNumber;
        var result = true;
        try
        {
            result = update();
        }
        catch (BarrierPostPhaseException)
        {
            // See below.
        }
        catch (ObjectDisposedException) when (barrier.CurrentPhaseNumber != phase)
        {
            runContext.StateOf(barrier, () => new Model()).IsStuck = true;
            throw;
        }
        if (barrier.CurrentPhaseNumber != phase)
        {
            runContext.Wake(barrier);
            if (PostPhaseAction(barrier) != LetOthersRun)
            {
                // Only now, .NET looks whether the action has failed. If others have already ended the next phase, it
                // is the action of that one.
                runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryRead);
            }
            ThrowIfActionFailed(barrier);
        }
        return result;
    }

    private static void ThrowIfActionFailed(Barrier barrier)
    {
        if (ActionFailure(barrier) is { } failure)
        {
            throw new BarrierPostPhaseException(failure);
        }
    }

    /// <summary>How many phases have ended, as far as the threads know that wait for it.</summary>
    private static long EndedPhases(RunContext runContext, Barrier barrier) =>
        barrier.CurrentPhaseNumber - (runContext.StateOf(barrier, () => new Model()).IsStuck ? 1 : 0);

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
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        var actionThread = ActionThread(barrier);
        if (actionThread == 0 || actionThread == Environment.CurrentManagedThreadId || IsDisposed(barrier) ||
            participantCount <= 0 || participantCount > MaxParticipants - barrier.ParticipantCount)
        {
            // Either it does not have to wait, or .NET rejects it.
            return add();
        }
        // They participate from the next phase on. .NET waits until that has begun.
        Interlocked.Add(ref Participants(barrier), participantCount);
        var phase = barrier.CurrentPhaseNumber;
        runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryRead);
        if (IsDisposed(barrier))
        {
            throw new ObjectDisposedException(typeof(ManualResetEventSlim).FullName);
        }
        // .NET uses two events in turn, and the end of the next phase resets this one. Whoever is too slow misses it.
        runContext.WaitUntil(barrier, ResourceType.Barrier, () => (EndedPhases(runContext, barrier) - phase) % 2 != 0);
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
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        Update(runContext, barrier, () =>
        {
            barrier.RemoveParticipants(participantCount);
            return true;
        });
    }

    public static void Dispose(Barrier barrier)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            barrier.Dispose();
            return;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryWrite);
        barrier.Dispose();
        runContext.Wake(barrier);
    }

    // -----------------------------------------------------------------
    // Properties
    // -----------------------------------------------------------------

    public static int GetParticipantCount(Barrier barrier) => Read(barrier, () => barrier.ParticipantCount);

    public static int GetParticipantsRemaining(Barrier barrier) => Read(barrier, () => barrier.ParticipantsRemaining);

    public static long GetCurrentPhaseNumber(Barrier barrier) => Read(barrier, () => barrier.CurrentPhaseNumber);

    private static T Read<T>(Barrier barrier, Func<T> read)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return read();
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(barrier, MemoryOpType.MemoryRead);
        // A loop may wait for any value.
        runContext.Polled(false);
        return read();
    }
}
