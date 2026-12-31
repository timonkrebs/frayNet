using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Spawns a controlled carrier thread: the execution vehicle for
/// <see cref="Task"/> bodies, resumed async-method continuations and whatever
/// else .NET would run on its own threads.
/// </summary>
internal static class ControlledCarrier
{
    /// <param name="isPoolThread">Whether it stands for one of the thread pool.</param>
    internal static ThreadContext Start(RunContext runContext, Action body, string name, bool isPoolThread = true) =>
        Start(runContext, parent: null, waitForItsTurn =>
        {
            waitForItsTurn();
            LibraryCode.Call(body);
        }, name, isPoolThread, thread => thread.Start());

    /// <param name="body">
    /// Must call its argument, which waits until it is the turn of the thread.
    /// Whatever it does before still happens while the caller waits.
    /// </param>
    internal static void Start(RunContext runContext, Action<Action> body, string name) =>
        Start(runContext, parent: null, body, name, isPoolThread: true, thread => thread.Start());

    /// <summary>Starts a thread that does not inherit any <see cref="AsyncLocal{T}"/>.</summary>
    internal static ThreadContext UnsafeStart(RunContext runContext, Action body, string name) =>
        UnsafeStart(runContext, parent: null, UncontrolledCode.Current, body, name);

    private static ThreadContext UnsafeStart(RunContext runContext, ThreadContext? parent, UncontrolledCode? watcher,
        Action body, string name) =>
        Start(runContext, parent, waitForItsTurn =>
        {
            waitForItsTurn();
            watcher?.Watch();
            LibraryCode.Call(body);
        }, name, isPoolThread: true, thread => thread.UnsafeStart());

    /// <summary>
    /// Starts the thread at the deadline. As with the timers that .NET uses
    /// internally, it does not inherit any <see cref="AsyncLocal{T}"/>.
    /// </summary>
    /// <param name="elapsed">Called at the deadline. The thread is only necessary if it returns true.</param>
    /// <param name="kind">What the deadline is for by now. By default, it is a timeout.</param>
    internal static ModelTimer StartAt(RunContext runContext, long deadline, Func<bool> elapsed, Action body,
        string name, Func<WaitKind>? kind = null)
    {
        var start = StartLater(runContext, body, name);
        return runContext.StartTimer(deadline, () =>
        {
            if (elapsed())
            {
                start();
            }
        }, kind: kind);
    }

    /// <summary>
    /// Returns what starts a thread for a timer. Whichever thread calls it, the
    /// new one is a child of the current thread.
    /// </summary>
    internal static Func<ThreadContext> StartLater(RunContext runContext, Action body, string name)
    {
        var parent = FrayRuntime.CurrentThreadContext;
        var watcher = UncontrolledCode.Current;
        return () => UnsafeStart(runContext, parent, watcher, body, name);
    }

    private static ThreadContext Start(RunContext runContext, ThreadContext? parent, Action<Action> body, string name,
        bool isPoolThread, Action<Thread> start)
    {
        var started = new ManualResetEventSlim(false);
        ThreadContext? context = null;
        var thread = new Thread(() => ControlledThreadLifecycle.RunControlledBody(
            runContext, context!, started, body, completed: null), ControlledThreadLifecycle.StackSize)
        {
            IsBackground = true,
            Name = name,
        };
        using var call = RunContext.BeginCall();
        context = runContext.ThreadCreate(thread, name, parent);
        context.IsPoolThread = isPoolThread;
        using var engineScope = FrayRuntime.EnterEngine();
        start(thread);
        // Rendezvous: the carrier registered itself and parked.
        RealWait.Uninterrupted(started.Wait);
        return context;
    }
}
