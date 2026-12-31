using System.Runtime.CompilerServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for <see cref="Thread"/> constructors and lifecycle methods,
/// used by the IL rewriter. A rewritten <c>new Thread(body)</c> becomes
/// <see cref="Create(ThreadStart)"/>, which returns a real <see cref="Thread"/>
/// whose body is wrapped with the Fray lifecycle protocol; instance calls like
/// <c>thread.Start()</c> become static calls taking the thread as the first
/// argument. Threads started outside a Fray run behave like plain threads.
/// </summary>
[Replaces(typeof(Thread))]
public static class ControlledThread
{
    private sealed class Entry
    {
        public RunContext? RunContext;
        public ThreadContext? Context;
        public readonly ManualResetEventSlim Started = new(false);
        public volatile bool Completed;
    }

    private static readonly ConditionalWeakTable<Thread, Entry> Entries = new();

    /// <summary>Some threads of Fray stand for threads of the pool.</summary>
    public static bool GetIsThreadPoolThread(Thread thread) =>
        thread == Thread.CurrentThread && FrayRuntime.CurrentThreadContext is { } context
            ? context.IsPoolThread
            : thread.IsThreadPoolThread;

    public static Thread Create(ThreadStart start) => Create(start, ControlledThreadLifecycle.StackSize);

    public static Thread Create(ThreadStart start, int maxStackSize)
    {
        ArgumentNullException.ThrowIfNull(start);
        var entry = new Entry();
        Thread thread = null!;
        thread = new Thread(() => RunBody(thread, entry, start.Invoke), maxStackSize);
        Entries.Add(thread, entry);
        return thread;
    }

    public static Thread Create(ParameterizedThreadStart start) =>
        Create(start, ControlledThreadLifecycle.StackSize);

    public static Thread Create(ParameterizedThreadStart start, int maxStackSize)
    {
        ArgumentNullException.ThrowIfNull(start);
        var entry = new Entry();
        Thread thread = null!;
        thread = new Thread(parameter => RunBody(thread, entry, () => LibraryCode.Call(start.Invoke, parameter)), maxStackSize);
        Entries.Add(thread, entry);
        return thread;
    }

    private static void RunBody(Thread thread, Entry entry, Action body)
    {
        var runContext = entry.RunContext;
        var context = entry.Context;
        if (runContext == null || context == null)
        {
            body();
            return;
        }
        ControlledThreadLifecycle.RunControlledBody(runContext, context, entry.Started, body,
            () => ControlledThreadLifecycle.Complete(runContext, thread, () => entry.Completed = true));
    }

    public static void Start(Thread thread) => StartImpl(thread, null, hasParameter: false);

    public static void Start(Thread thread, object? parameter) => StartImpl(thread, parameter, hasParameter: true);

    private static void StartImpl(Thread thread, object? parameter, bool hasParameter)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext != null && Entries.TryGetValue(thread, out var entry) && entry.Context == null)
        {
            using var call = RunContext.BeginCall();
            entry.RunContext = runContext;
            entry.Context = runContext.ThreadCreate(thread, thread.Name ?? "thread");
            using var engineScope = FrayRuntime.EnterEngine();
            if (hasParameter)
            {
                thread.Start(parameter);
            }
            else
            {
                thread.Start();
            }
            // Rendezvous: the child registered itself and parked.
            RealWait.Uninterrupted(entry.Started.Wait);
            return;
        }
        if (hasParameter)
        {
            thread.Start(parameter);
        }
        else
        {
            thread.Start();
        }
    }

    public static void Join(Thread thread) => Join(thread, Timeout.Infinite);

    public static bool Join(Thread thread, int millisecondsTimeout)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext != null && Entries.TryGetValue(thread, out var entry) &&
            ReferenceEquals(entry.RunContext, runContext))
        {
            return ControlledThreadLifecycle.Join(runContext, thread, () => entry.Completed, millisecondsTimeout);
        }
        return thread.Join(millisecondsTimeout);
    }

    public static bool Join(Thread thread, TimeSpan timeout) => Join(thread, timeout.ToMilliseconds());

    public static bool GetIsAlive(Thread thread) =>
        (GetThreadState(thread) & (ThreadState.Unstarted | ThreadState.Stopped)) == 0;

    public static ThreadState GetThreadState(Thread thread)
    {
        if (thread == null || FrayRuntime.ControlledContext() is not { } runContext)
        {
            return thread!.ThreadState;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(thread, MemoryOpType.MemoryRead);
        // A loop can wait until the thread has ended, for example.
        runContext.Polled(false);
        if (Entries.TryGetValue(thread, out var entry) && (entry.Completed || entry.Context is { HasStopped: true }))
        {
            // The real thread may need a moment longer.
            return ThreadState.Stopped;
        }
        var state = thread.ThreadState;
        if (runContext.FindThread(thread) is { } context)
        {
            // The real thread also waits until it is its turn.
            state &= ~ThreadState.WaitSleepJoin;
            state |= context.State == FrayThreadState.Blocked ? ThreadState.WaitSleepJoin : ThreadState.Running;
        }
        return state;
    }

    public static void Interrupt(Thread thread)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            thread.Interrupt();
            return;
        }
        runContext.Interrupt(thread);
    }

    public static void Sleep(int millisecondsTimeout)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            Thread.Sleep(millisecondsTimeout);
            return;
        }
        runContext.ThreadSleep(millisecondsTimeout);
    }

    public static void Sleep(TimeSpan timeout) => Sleep(timeout.ToMilliseconds());

    public static bool Yield()
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return Thread.Yield();
        }
        runContext.Yield();
        return true;
    }

    /// <summary>The thread lets some time pass, but by far not a millisecond.</summary>
    public static void SpinWait(int iterations)
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            runContext.Yield(milliseconds: 0);
        }
        else
        {
            Thread.SpinWait(iterations);
        }
    }
}
