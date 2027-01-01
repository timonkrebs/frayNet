using System.Diagnostics;
using Fray.Core;

namespace Fray;

/// <summary>
/// Ambient access to the active controlled execution. Controlled primitives
/// route through the engine only when (1) a Fray execution is installed and
/// (2) the calling thread is registered with it; otherwise they fall through
/// to the regular .NET primitives, so the same test code also runs normally
/// outside of Fray.
///
/// Plays the role of <c>org.pastalab.fray.runtime.Runtime</c> and its
/// delegate switching.
/// </summary>
public static class FrayRuntime
{
    /// <summary>No debugger can stop a program and call a property of it in less time.</summary>
    private static readonly TimeSpan ShortestStop = TimeSpan.FromMicroseconds(100);

    private static volatile RunContext? _activeContext;

    /// <summary>When a controlled thread last did something that Fray knows of, while a debugger is attached.</summary>
    private static long _lastOperation;

    [ThreadStatic] private static ThreadContext? _currentThreadContext;
    [ThreadStatic] private static int _engineDepth;

    /// <summary>The engine-side context of the calling thread, if registered.</summary>
    public static ThreadContext? CurrentThreadContext
    {
        get => _currentThreadContext;
        internal set => _currentThreadContext = value;
    }

    /// <summary>Whether the calling thread is currently controlled by Fray.</summary>
    public static bool IsControlled => ControlledContext() != null;

    /// <summary>
    /// Returns the active run context when the calling thread is controlled by
    /// it, otherwise null (primitive should use its passthrough path).
    /// </summary>
    internal static RunContext? ControlledContext()
    {
        if (_currentThreadContext == null && _activeContext != null)
        {
            UncontrolledCode.OnRewrittenCode();
        }
        return ContextOfHarmlessCode();
    }

    /// <summary>
    /// The same for something that no other thread notices, such as a look at a clock. It does not
    /// matter if Fray does not control the thread.
    /// </summary>
    internal static RunContext? ContextOfHarmlessCode()
    {
        var context = ContextOfCallback();
        if (context != null && Debugger.IsAttached)
        {
            NotifyDebugger();
        }
        return context;
    }

    /// <summary>
    /// A debugger that shows the value of a property lets no other thread run in the meantime. If Fray
    /// chose one now, both would hang. This makes the debugger give up instead. That takes a while even
    /// if it only runs the test, so Fray does not do it if the test cannot have been stopped just now.
    /// </summary>
    private static void NotifyDebugger()
    {
        var now = Stopwatch.GetTimestamp();
        var pause = Stopwatch.GetElapsedTime(_lastOperation, now);
        _lastOperation = now;
        if (pause > ShortestStop)
        {
            Debugger.NotifyOfCrossThreadDependency();
        }
    }

    /// <summary>
    /// The same for callbacks of Fray itself. They may run on any thread, and it is
    /// no sign that Fray does not control the test if it does not control that one.
    /// </summary>
    internal static RunContext? ContextOfCallback()
    {
        var active = _activeContext;
        var threadContext = _currentThreadContext;
        if (threadContext == null || _engineDepth > 0)
        {
            return null;
        }
        if (active == null || !ReferenceEquals(threadContext.RunContext, active))
        {
            threadContext.Presence.ThrowIfForgotten();
            return null;
        }
        threadContext.Presence.Arrive();
        return active;
    }

    /// <summary>
    /// Has to be called before code that may really wait for something, if this can happen in the middle of a
    /// <see cref="RunContext.BeginCall()"/>.
    /// </summary>
    /// <returns>What to pass to <see cref="OnReturn"/> afterwards.</returns>
    internal static int OnLeave() => _engineDepth > 0 ? 0 : _currentThreadContext?.Presence.LeaveFrayForNow() ?? 0;

    /// <summary>
    /// Has to be called after code that may really have waited for something, before Fray does anything else. If others have
    /// gone on without the thread, it waits for its turn.
    /// </summary>
    internal static void OnReturn(int depth = 0)
    {
        if (depth > 0)
        {
            _currentThreadContext!.Presence.ReturnToFray(depth);
        }
        else
        {
            ContextOfCallback();
        }
    }

    internal static void Install(RunContext context) => _activeContext = context;

    internal static bool IsActive(RunContext context) => ReferenceEquals(_activeContext, context);

    /// <summary>
    /// Uninstalls <paramref name="context"/> if it is still the active one. An
    /// iteration that timed out may finish much later; it must not take the
    /// context of the run that is active by then.
    /// </summary>
    internal static void Uninstall(RunContext context) =>
        Interlocked.CompareExchange(ref _activeContext, null, context);

    /// <summary>Marks engine-internal code so nested primitive uses pass through.</summary>
    internal static EngineScope EnterEngine() => new();

    /// <summary>The same for code that is not a part of Fray. If the thread waits in there, others can go on without it.</summary>
    internal static void BeginPassThrough() => _engineDepth++;

    internal static void EndPassThrough() => _engineDepth--;

    internal readonly struct EngineScope : IDisposable
    {
        private readonly Presence? _presence;

        public EngineScope()
        {
            _engineDepth++;
            _presence = _currentThreadContext?.Presence;
            _presence?.EnterFray();
        }

        public void Dispose()
        {
            _presence?.LeaveFray();
            _engineDepth--;
        }
    }
}
