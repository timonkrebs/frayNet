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
            body();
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

    /// <inheritdoc cref="UnsafeStart(RunContext, Action, string)"/>
    /// <param name="body"><inheritdoc cref="Start(RunContext, Action{Action}, string)"/></param>
    internal static void UnsafeStart(RunContext runContext, Action<Action> body, string name) =>
        UnsafeStart(runContext, parent: null, UncontrolledCode.Current, body, name);

    private static ThreadContext UnsafeStart(RunContext runContext, ThreadContext? parent, UncontrolledCode? watcher,
        Action body, string name) =>
        UnsafeStart(runContext, parent, watcher, waitForItsTurn =>
        {
            waitForItsTurn();
            body();
        }, name);

    private static ThreadContext UnsafeStart(RunContext runContext, ThreadContext? parent, UncontrolledCode? watcher,
        Action<Action> body, string name) =>
        Start(runContext, parent, waitForItsTurn => body(() =>
        {
            waitForItsTurn();
            watcher?.Watch();
        }), name, isPoolThread: true, thread => thread.UnsafeStart());

    /// <summary>
    /// Starts the thread at the deadline. As with the timers that .NET uses
    /// internally, it does not inherit any <see cref="AsyncLocal{T}"/>.
    /// </summary>
    /// <param name="elapsed">Called at the deadline. The thread is only necessary if it returns true.</param>
    internal static ModelTimer StartAt(RunContext runContext, long deadline, Func<bool> elapsed, Action body,
        string name)
    {
        var start = StartLater(runContext, body, name);
        return runContext.StartTimer(deadline, () =>
        {
            if (elapsed())
            {
                start();
            }
        });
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
            runContext, context!, started, body, completed: null))
        {
            IsBackground = true,
            Name = name,
        };
        context = runContext.ThreadCreate(thread, name, parent);
        context.IsPoolThread = isPoolThread;
        start(thread);
        // Rendezvous: the carrier registered itself and parked.
        started.Wait();
        return context;
    }
}
