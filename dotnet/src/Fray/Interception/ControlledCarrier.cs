using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Spawns a controlled carrier thread: the execution vehicle for
/// <see cref="Task"/> bodies, resumed async-method continuations and whatever
/// else .NET would run on its own threads.
/// </summary>
internal static class ControlledCarrier
{
    internal static void Start(RunContext runContext, Action body, string name) =>
        Start(runContext, waitForItsTurn =>
        {
            waitForItsTurn();
            body();
        }, name);

    /// <param name="body">
    /// Must call its argument, which waits until it is the turn of the thread.
    /// Whatever it does before still happens while the caller waits.
    /// </param>
    internal static void Start(RunContext runContext, Action<Action> body, string name) =>
        Start(runContext, parent: null, body, name, thread => thread.Start());

    /// <summary>
    /// Starts the thread at the deadline. As with the timers that .NET uses
    /// internally, it does not inherit any <see cref="AsyncLocal{T}"/>.
    /// </summary>
    /// <param name="elapsed">Called at the deadline. The thread is only necessary if it returns true.</param>
    internal static ModelTimer StartAt(RunContext runContext, long deadline, Func<bool> elapsed, Action body, string name)
    {
        var parent = FrayRuntime.CurrentThreadContext;
        var watcher = UncontrolledCode.Current;
        return runContext.StartTimer(deadline, () =>
        {
            if (!elapsed())
            {
                return;
            }
            Start(runContext, parent, waitForItsTurn =>
            {
                waitForItsTurn();
                watcher?.Watch();
                body();
            }, name, thread => thread.UnsafeStart());
        });
    }

    private static void Start(RunContext runContext, ThreadContext? parent, Action<Action> body, string name,
        Action<Thread> start)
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
        context.IsPoolThread = true;
        start(thread);
        // Rendezvous: the carrier registered itself and parked.
        started.Wait();
    }
}
