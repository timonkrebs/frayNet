using Fray.Core;
using Fray.Core.Contexts;
using Fray.Interception;

namespace Fray;

/// <summary>
/// The lifecycle protocol shared by every kind of controlled thread
/// (<see cref="FrayThread"/> and rewritten <see cref="Thread"/> instances):
/// registration handshake, body execution with bug reporting, completion, and
/// join.
/// </summary>
internal static class ControlledThreadLifecycle
{
    /// <summary>
    /// For threads that do not ask for another size; 0 is the default. With .NET 8, that is only 512 KB
    /// on macOS, a third of what it is with .NET 10, and Fray needs a part of it for itself.
    /// </summary>
    internal static readonly int StackSize =
        OperatingSystem.IsMacOS() && Environment.Version.Major < 10 ? 1536 * 1024 : 0;

    /// <summary>
    /// Whether nobody can join a thread before others can have the mutexes that it has not released. Even
    /// then, it no longer seems to be alive before.
    /// </summary>
    private static readonly bool JoinWaitsForMutexes =
        Environment.Version.Major >= 11 && !OperatingSystem.IsWindows();

    /// <summary>Since .NET 11, this contradicts the documentation.</summary>
    private static readonly Interrupts InterruptsOfJoin =
        Environment.Version.Major < 11 ? Interrupts.All
        : OperatingSystem.IsWindows() ? Interrupts.DuringTheWait
        : Interrupts.None;

    /// <summary>To be called right after a thread was started. It registers itself, and waits for its turn.</summary>
    internal static void WaitForStart(ManualResetEventSlim started)
    {
        RealWait.Uninterrupted(started.Wait);
        // .NET uses locks to start a thread, for which one of the two sometimes has to wait.
        FrayRuntime.CurrentThreadContext!.Presence.CountContentions();
    }

    /// <param name="body">
    /// Must call its argument first, which waits until it is the turn of the thread.
    /// </param>
    /// <param name="completed">
    /// Called when the thread is about to end; null if nobody can wait for that.
    /// </param>
    internal static void RunControlledBody(RunContext runContext, ThreadContext context,
        ManualResetEventSlim started, Action<Action> body, Action? completed)
    {
        byte local = 0;
        OwnStack.StartsBelow(ref local);
        Exception? unhandled = null;
        try
        {
            body(() => runContext.ThreadRun(context, started));
        }
        catch (TargetTerminateException)
        {
            // The execution is winding down (bug found or main exited).
        }
        catch (Exception e)
        {
            unhandled = e;
        }
        // The rest is up to Fray. However long this takes, others do not go on before.
        if (!context.Presence.TryArriveInFray())
        {
            // Nobody waits for the thread anymore. The execution may already be over.
            return;
        }
        try
        {
            if (unhandled != null)
            {
                ReportUnhandled(runContext, unhandled);
            }
        }
        finally
        {
            Complete(runContext, context, completed);
        }
    }

    private static void Complete(RunContext runContext, ThreadContext context, Action? completed)
    {
        context.IsExiting = true;
        if (JoinWaitsForMutexes && context.OwnedMutexes.Count > 0)
        {
            runContext.BeforeObjectOperation(context.Thread, MemoryOpType.MemoryWrite);
            context.HasStopped = true;
            runContext.AbandonMutexes(context);
            completed?.Invoke();
        }
        else
        {
            completed?.Invoke();
            runContext.AbandonMutexes(context);
        }
        runContext.ThreadCompleted(context);
    }

    internal static void RunControlledBody(RunContext runContext, ThreadContext context,
        ManualResetEventSlim started, Action body, Action? completed) =>
        RunControlledBody(runContext, context, started, waitForItsTurn =>
        {
            waitForItsTurn();
            LibraryCode.Call(body);
        }, completed);

    /// <summary>For an exception that nobody catches on a thread. In .NET, it ends the process.</summary>
    internal static void ReportUnhandled(RunContext runContext, Exception exception)
    {
        if (!runContext.Config.IgnoreUnhandledExceptions)
        {
            runContext.ReportUnhandled(exception);
        }
    }

    /// <summary>Lets the threads continue that wait in <see cref="Join"/>.</summary>
    internal static void Complete(RunContext runContext, object thread, Action markCompleted)
    {
        // Others may notice that it is still running after its last operation.
        runContext.BeforeObjectOperation(thread, MemoryOpType.MemoryWrite);
        markCompleted();
        runContext.Wake(thread);
    }

    /// <summary>Returns whether the thread has ended in time.</summary>
    internal static bool Join(RunContext runContext, object thread, Func<bool> isCompleted, int millisecondsTimeout)
    {
        using var call = RunContext.BeginCall();
        using var limit = runContext.LimitWait(millisecondsTimeout);
        if (!isCompleted() && millisecondsTimeout != Timeout.Infinite)
        {
            // It depends on the others whether the thread ends in time.
            runContext.BeforeObjectOperation(thread, MemoryOpType.MemoryRead);
        }
        if (InterruptsOfJoin == Interrupts.All && !isCompleted())
        {
            // Even if it would not have to wait, because the timeout is 0.
            FrayRuntime.CurrentThreadContext!.CheckInterrupt();
        }
        return runContext.WaitUntil(thread, ResourceType.Thread, isCompleted, limit.Deadline,
            interrupts: InterruptsOfJoin);
    }
}
