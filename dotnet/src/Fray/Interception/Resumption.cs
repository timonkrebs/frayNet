using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Fray.Core;
using Fray.Core.Contexts;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>What has to complete before code can go on. Each kind has its own rules in .NET for where it does so.</summary>
internal enum Completer
{
    Task,

    /// <summary>A <c>ManualResetValueTaskSourceCore</c>, such as the one in every async iterator.</summary>
    Source,

    Channel,
}

/// <summary>
/// Code that goes on once something has completed, such as the rest of an async method after an
/// <c>await</c>. As in .NET, the thread that completes it often runs the code itself, before it returns to
/// what it has been doing. Otherwise the code gets a thread of its own, or its
/// <see cref="SynchronizationContext"/> or <see cref="TaskScheduler"/> decides.
/// </summary>
internal sealed class Resumption
{
    /// <summary>
    /// How many may run within each other on one thread. .NET only stops when the stack is almost full. That
    /// is the case after about a thousand, but a replay must not depend on the machine. A thread has
    /// 1.5 MB on Windows and macOS, for example, but usually 8 MB or more on Linux.
    /// </summary>
    private const int MaxDepth = 100;

    private readonly Action _code;
    private readonly ExecutionContext? _locals;
    private readonly SynchronizationContext? _context;
    private readonly TaskScheduler? _scheduler;
    private readonly bool _isPartOfTimerWork = FrayRuntime.CurrentThreadContext!.IsTimerWork;
    private readonly Polls _polls = FrayRuntime.CurrentThreadContext!.Polls.Copy();
    private readonly Turns _turns = FrayRuntime.CurrentThreadContext!.Turns.Copy();
    private readonly Reaction _reaction = FrayRuntime.CurrentThreadContext!.Reaction;
    private readonly int _since;
    private Reaction? _reactionAfterwards;
    private Task? _awaited;
    private bool _isRegistered;

    /// <param name="usesContext">Whether to go on where the current code runs, if that is a special place.</param>
    /// <param name="flowsLocals">Whether the code sees every <see cref="AsyncLocal{T}"/> as it is now.</param>
    public Resumption(RunContext runContext, Action code, bool usesContext, bool flowsLocals)
        : this(runContext, code, usesContext ? CurrentDestination : null) =>
        _locals = flowsLocals ? ExecutionContext.Capture() : null;

    /// <param name="destination">The context or the scheduler where the code goes on, if that is a special place.</param>
    public Resumption(RunContext runContext, Action code, object? destination)
    {
        RunContext = runContext;
        _since = runContext.Step;
        _code = code;
        _context = destination as SynchronizationContext;
        _scheduler = destination as TaskScheduler;
    }

    public RunContext RunContext { get; }

    public Completer Completer { get; init; }

    /// <summary>For reports: what the code waits for.</summary>
    public ResourceType Type { get; init; }

    /// <summary>For reports: what the compiler has made out of the async method, if it is one.</summary>
    public Type? StateMachine { get; init; }

    /// <summary>What goes on if this is not code of the test (see <see cref="TaskDependencies"/>).</summary>
    public object? Awaiting { get; init; }

    /// <summary>Whether the code may run on the thread that completes what it waits for.</summary>
    public bool MayRunAtOnce { get; set; } = true;

    /// <summary>Whether the code has run until it had to wait again.</summary>
    public bool IsOver { get; private set; }

    public string Name => StateMachine == null
        ? "a continuation"
        : TypeNames.OfMethod(StateMachine) ?? TypeNames.Of(StateMachine);

    public ResourceInfo Resource { get; private set; }

    private bool IsTimerWork => _isPartOfTimerWork || Type == ResourceType.Timer;

    /// <summary>What the code does if it goes on right now.</summary>
    private Reaction CurrentReaction => RunContext.ReactionAfterWait(_since, _reaction);

    /// <summary>Its place among the others that wait (see <see cref="RunContext.Suspend"/>).</summary>
    internal LinkedListNode<Resumption>? Place { get; set; }

    private static SynchronizationContext? CurrentContext =>
        SynchronizationContext.Current is { } context && context.GetType() != typeof(SynchronizationContext)
            ? context
            : null;

    /// <summary>Where the code of the test goes on that awaits something now, if that is a special place.</summary>
    private static object? CurrentDestination => (object?)CurrentContext ??
        (TaskScheduler.Current is var scheduler && scheduler != TaskScheduler.Default ? scheduler : null);

    /// <summary>Whether the current code runs at a special place.</summary>
    public static bool HasContext => CurrentDestination != null;

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "t_currentTask")]
    private static extern ref Task? CurrentTask(Task? _);

    // -----------------------------------------------------------------
    // Waiting
    // -----------------------------------------------------------------

    /// <summary>
    /// For an <see cref="IValueTaskSource"/> of Fray. Only code that was not rewritten calls its
    /// <c>OnCompleted</c>, such as the async methods of Fray itself, to which the arguments belong.
    /// </summary>
    /// <param name="awaited">What completes at the same time as the source.</param>
    public static void Register(IPendingValueTask source, Task awaited, Action<object?> continuation, object? state,
        ValueTaskSourceOnCompletedFlags flags)
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            Of(runContext, continuation, state, flags, source).After(awaited);
        }
        else
        {
            awaited.ContinueWith((_, state) => continuation(state), state, CancellationToken.None,
                TaskContinuationOptions.HideScheduler, CarrierScheduler.ForContinuations);
        }
    }

    /// <inheritdoc cref="Register"/>
    public static Resumption Of(RunContext runContext, Action<object?> continuation, object? state,
        ValueTaskSourceOnCompletedFlags flags, IPendingValueTask? source) =>
        new(runContext, () => continuation(state), flags.HasFlag(ValueTaskSourceOnCompletedFlags.UseSchedulingContext),
            flags.HasFlag(ValueTaskSourceOnCompletedFlags.FlowExecutionContext))
        {
            Completer = source?.Completer ?? Completer.Source,
            MayRunAtOnce = source?.MayRunAtOnce ?? true,
            Type = source?.Type ?? ResourceType.Task,
            Awaiting = state,
        };

    /// <summary>Has to be called if the code really has to wait.</summary>
    public void WaitFor(object resource)
    {
        Resource = new ResourceInfo(ObjectIds.Of(resource), Type);
        RunContext.OnWait(_reaction);
        if (Awaiting == null)
        {
            RunContext.Suspend(this);
        }
        else
        {
            RunContext.ForeignTasks.AddOwn(this);
        }
    }

    /// <summary>Lets the code go on as soon as the task has completed.</summary>
    public void After(Task task)
    {
        using var call = RunContext.BeginCall();
        MayRunAtOnce &= !ControlledTask.RunsOthersElsewhere(task);
        if (Awaiting == null)
        {
            task = ControlledTask.Controlled(task);
        }
        if (!task.IsCompleted && MayRunAtOnce && Awaiting == null)
        {
            // Whoever completes the task may do so before the code has registered itself. Then nobody runs it, and it
            // has to go on on its own. A library may hold a lock at this moment, so it does not let anybody else run.
            RunContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
        }
        if (task.IsCompleted)
        {
            GoOn(mayRunAtOnce: false);
            return;
        }
        WaitFor(task);
        _awaited = task;
        MayRunAtOnce = MayRunAtOnce && ControlledTask.TryBeFirstToAwait(task, this);
        Hook.Add(task, OnCompletion, afterOthers: MayRunAtOnce);
        _isRegistered = true;
    }

    /// <summary>
    /// A thread that Fray does not control may complete the task just before the code has registered itself. Then this is
    /// still the thread that has to wait.
    /// </summary>
    private void OnCompletion() => Try(() => GoOn(_isRegistered && !ControlledTask.RunsOthersElsewhere(_awaited!)));

    /// <summary>For when there is nobody who could deal with an exception.</summary>
    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            // In .NET this ends the process.
            ControlledThreadLifecycle.ReportUnhandled(RunContext, e);
        }
    }

    // -----------------------------------------------------------------
    // Going on
    // -----------------------------------------------------------------

    /// <summary>To be called when the code can go on.</summary>
    /// <param name="mayRunAtOnce">Whether it may do so on the current thread, as far as the caller knows.</param>
    public void GoOn(bool mayRunAtOnce)
    {
        RunContext.Resume(this);
        if (FrayRuntime.ContextOfCallback() != RunContext)
        {
            if (FrayRuntime.CurrentThreadContext == null)
            {
                // A thread beyond Fray's control has completed it.
                GoOnUncontrolled();
            }
            return;
        }
        if (RunContext.IsWindingDown)
        {
            // Nothing that waits goes on anymore.
            return;
        }
        // Another thread may run the code, but the current one is the reason for it.
        _reactionAfterwards = CurrentReaction;
        var thread = FrayRuntime.CurrentThreadContext!;
        mayRunAtOnce &= MayRunAtOnce && thread.ResumptionDepth < MaxDepth &&
            RuntimeHelpers.TryEnsureSufficientExecutionStack() &&
            // Others may wait for a lock that Fray does not know.
            thread.CallbackDepth == 0;
        if (_context != null)
        {
            if (mayRunAtOnce && Completer != Completer.Source && _context == SynchronizationContext.Current)
            {
                RunAtOnce();
            }
            else
            {
                ControlledSynchronizationContext.Post(_context, _ => Run(), null);
            }
        }
        else if (_scheduler != null)
        {
            GoOnWith(_scheduler, mayRunAtOnce, thread);
        }
        else if (mayRunAtOnce && (Completer != Completer.Task || !HasContext))
        {
            RunAtOnce();
        }
        else
        {
            using var call = RunContext.BeginCall();
            var carrier = ControlledCarrier.UnsafeStart(RunContext, Run, "async-continuation");
            carrier.Polls = _polls;
            carrier.Turns = _turns;
        }
    }

    private void GoOnUncontrolled()
    {
        if (_context != null)
        {
            _context.Post(_ => Run(), null);
        }
        else if (_scheduler != null)
        {
            Task.Factory.StartNew(RunWithoutCaller, CancellationToken.None, TaskCreationOptions.None, _scheduler);
        }
        else
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ => Run(), null);
        }
    }

    private void GoOnWith(TaskScheduler scheduler, bool mayRunAtOnce, ThreadContext thread)
    {
        var isCurrent = scheduler == TaskScheduler.Current;
        if (mayRunAtOnce && Completer == Completer.Channel && isCurrent)
        {
            RunAtOnce();
        }
        else if (mayRunAtOnce && Completer == Completer.Task && (isCurrent || thread.IsPoolThread))
        {
            // The scheduler may still refuse.
            LibraryCode.Call(() => Task.CompletedTask.ContinueWith(_ => RunWithoutCaller(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, scheduler));
        }
        else
        {
            LibraryCode.Call(() =>
                Task.Factory.StartNew(RunWithoutCaller, CancellationToken.None, TaskCreationOptions.None, scheduler));
        }
    }

    private void RunAtOnce()
    {
        if (Completer != Completer.Task)
        {
            Run();
            return;
        }
        // The code does not belong to the task that is just running here.
        var outer = CurrentTask(null);
        CurrentTask(null) = null;
        try
        {
            Run();
        }
        finally
        {
            CurrentTask(null) = outer;
        }
    }

    /// <summary>Within a task that nobody knows.</summary>
    private void RunWithoutCaller()
    {
        try
        {
            Run();
        }
        catch (Exception e) when (e is not TargetTerminateException)
        {
            ControlledThreadLifecycle.ReportUnhandled(RunContext, e);
        }
    }

    /// <summary>Runs the code on whatever thread calls this.</summary>
    public void Run()
    {
        RunContext.Resume(this);
        if (FrayRuntime.CurrentThreadContext is not { } thread || thread.RunContext != RunContext)
        {
            // The execution may have ended, maybe long ago. Then nothing of the test goes on, but a library does.
            if (Awaiting != null || FrayRuntime.IsActive(RunContext))
            {
                RunCode();
            }
            return;
        }
        if (RunContext.IsWindingDown)
        {
            return;
        }
        var wasTimerWork = thread.IsTimerWork;
        var reaction = thread.Reaction;
        thread.IsTimerWork = IsTimerWork;
        thread.Reaction = _reactionAfterwards ?? CurrentReaction;
        thread.ResumptionDepth++;
        try
        {
            if (Awaiting == null)
            {
                RunCode();
            }
            else
            {
                RunContext.ForeignTasks.GoOn(Awaiting, RunCode);
            }
        }
        finally
        {
            thread.ResumptionDepth--;
            thread.IsTimerWork = wasTimerWork;
            thread.Reaction = reaction;
            IsOver = true;
        }
    }

    private void RunCode()
    {
        if (_locals == null)
        {
            LibraryCode.Call(_code);
        }
        else
        {
            ExecutionContext.Run(_locals, static code => LibraryCode.Call((Action)code!), _code);
        }
    }
}

/// <summary>
/// Something that Fray does when a task completes. It is no task itself: while it runs, the current task and
/// the current scheduler are still those of the code that completes the task.
/// </summary>
internal sealed class Hook : TaskScheduler
{
    private static readonly Hook Scheduler = new();

    /// <summary>For hooks that never run code of the test.</summary>
    private static readonly Hook SchedulerOfWakeUps = new();

    private Hook()
    {
    }

    /// <param name="action">
    /// Must not throw anything but a <see cref="TargetTerminateException"/>. The thread that completes the
    /// task calls it.
    /// </param>
    /// <param name="afterOthers">
    /// Whether it is called after all that do not have this option. Without it, .NET calls it before any
    /// code that runs on the thread that completes the task.
    /// </param>
    public static void Add(Task task, Action action, bool afterOthers) => Add(task, action, afterOthers, Scheduler);

    /// <summary>For an action that only wakes threads.</summary>
    public static void AddWakeUp(Task task, Action wakeUp) => Add(task, wakeUp, afterOthers: false, SchedulerOfWakeUps);

    private static void Add(Task task, Action action, bool afterOthers, Hook scheduler) =>
        task.ContinueWith(static (_, _) => { }, action, CancellationToken.None,
            afterOthers ? TaskContinuationOptions.ExecuteSynchronously : TaskContinuationOptions.None, scheduler);

    /// <summary>Whether the continuation of a task only wakes threads.</summary>
    /// <param name="scheduler">That of the continuation.</param>
    public static bool OnlyWakes(object? scheduler) => scheduler == SchedulerOfWakeUps;

    /// <summary>.NET wants to run the continuation, which has done its job with that.</summary>
    protected override void QueueTask(Task task)
    {
        try
        {
            // Libraries may have gone on before on the same thread.
            FrayRuntime.OnReturn();
            ((Action)task.AsyncState!)();
        }
        catch (TargetTerminateException e)
        {
            // .NET would swallow it.
            FrayRuntime.CurrentThreadContext!.Unwinding = e;
        }
    }

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

    protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
}
