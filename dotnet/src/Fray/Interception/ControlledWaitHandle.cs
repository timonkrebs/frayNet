using System.Runtime.CompilerServices;
using Fray.Core;
using Fray.Core.Contexts;
using Microsoft.Win32.SafeHandles;

namespace Fray.Interception;

/// <summary>
/// Replacements for the methods of <see cref="WaitHandle"/>, the base class of
/// mutexes, events and semaphores, used by the IL rewriter. Only handles that
/// rewritten code has created or got from a <see cref="CancellationToken"/> are
/// modeled. Fray does not know when others are signaled,
/// <see cref="SemaphoreSlim.AvailableWaitHandle"/> for example, so waiting for
/// them blocks for real.
/// </summary>
[Replaces(typeof(WaitHandle))]
public static class ControlledWaitHandle
{
    private const int MaxWaitHandles = 64;

    private sealed record Registration(SafeWaitHandle SafeWaitHandle, Func<RunContext, WaitHandleContext> CreateModel);

    private static readonly ConditionalWeakTable<WaitHandle, Registration> Registrations = new();

    /// <summary>
    /// Makes Fray model the handle in every execution that uses it, starting
    /// with its real state. That stays as it is during the execution.
    /// </summary>
    internal static THandle Register<THandle>(THandle waitHandle, Func<RunContext, WaitHandleContext> createModel)
        where THandle : WaitHandle
    {
        Registrations.Add(waitHandle, new Registration(waitHandle.SafeWaitHandle, createModel));
        return waitHandle;
    }

    /// <summary>The events that other objects offer in order to wait for them, by object.</summary>
    private static readonly ConditionalWeakTable<object, WaitHandle> EventsOfOthers = new();

    /// <summary>Makes Fray model an event that <paramref name="owner"/> sets. Returns false if it already does.</summary>
    internal static bool RegisterEventOf(object owner, WaitHandle eventHandle, Func<bool> isSet)
    {
        if (!EventsOfOthers.TryAdd(owner, eventHandle))
        {
            return false;
        }
        Register(eventHandle, _ => new EventHandleContext(eventHandle, autoReset: false, isSet()));
        return true;
    }

    /// <summary>To be called when <paramref name="owner"/> may have set or reset its event, if there is one.</summary>
    internal static void UpdateEventOf(RunContext runContext, object owner, bool isSet)
    {
        if (!EventsOfOthers.TryGetValue(owner, out var eventHandle) ||
            GetModel(runContext, eventHandle) is not EventHandleContext model)
        {
            return;
        }
        if (isSet)
        {
            model.Set();
        }
        else
        {
            model.Reset();
        }
    }

    /// <summary>Null if Fray does not model the handle.</summary>
    internal static WaitHandleContext? GetModel(RunContext runContext, WaitHandle waitHandle) =>
        Registrations.TryGetValue(waitHandle, out var registration) &&
        // Somebody can put another handle in its place, that of a process for example.
        registration.SafeWaitHandle == waitHandle.SafeWaitHandle
            ? runContext.GetWaitHandleContext(waitHandle, registration.CreateModel)
            : null;

    /// <summary>
    /// The models of the handles, after a scheduling point. Null if the real
    /// ones have to be used: outside of Fray, for handles that are not modeled,
    /// and for invalid arguments, to get the same exception as without Fray.
    /// </summary>
    internal static WaitHandleContext[]? Use(params WaitHandle[] waitHandles)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null || waitHandles is not { Length: > 0 and <= MaxWaitHandles } || waitHandles.Contains(null))
        {
            return null;
        }
        var models = waitHandles.Select(waitHandle => GetModel(runContext, waitHandle)).OfType<WaitHandleContext>()
            .ToArray();
        if (models.Length == 0)
        {
            return null;
        }
        if (models.Length < waitHandles.Length)
        {
            throw new NotSupportedException(
                "Fray: cannot wait for handles that rewritten code has created together with others, " +
                "such as SemaphoreSlim.AvailableWaitHandle.");
        }
        runContext.BeforeHandleOperation(models);
        return waitHandles.Any(waitHandle => waitHandle.SafeWaitHandle.IsClosed) ? null : models;
    }

    // -----------------------------------------------------------------
    // WaitOne
    // -----------------------------------------------------------------

    public static bool WaitOne(WaitHandle waitHandle) =>
        Use(waitHandle) is { } models ? WaitForAll(models, Timeout.Infinite) : waitHandle.WaitOne();

    public static bool WaitOne(WaitHandle waitHandle, int millisecondsTimeout) =>
        Use(waitHandle) is { } models
            ? WaitForAll(models, millisecondsTimeout)
            : waitHandle.WaitOne(millisecondsTimeout);

    public static bool WaitOne(WaitHandle waitHandle, TimeSpan timeout) =>
        Use(waitHandle) is { } models ? WaitForAll(models, timeout.ToMilliseconds()) : waitHandle.WaitOne(timeout);

    public static bool WaitOne(WaitHandle waitHandle, int millisecondsTimeout, bool exitContext) =>
        Use(waitHandle) is { } models
            ? WaitForAll(models, millisecondsTimeout)
            : waitHandle.WaitOne(millisecondsTimeout, exitContext);

    public static bool WaitOne(WaitHandle waitHandle, TimeSpan timeout, bool exitContext) =>
        Use(waitHandle) is { } models
            ? WaitForAll(models, timeout.ToMilliseconds())
            : waitHandle.WaitOne(timeout, exitContext);

    // -----------------------------------------------------------------
    // WaitAll
    // -----------------------------------------------------------------

    public static bool WaitAll(WaitHandle[] waitHandles) => WaitAll(waitHandles, Timeout.Infinite);

    public static bool WaitAll(WaitHandle[] waitHandles, TimeSpan timeout) =>
        WaitAll(waitHandles, timeout.ToMilliseconds());

    public static bool WaitAll(WaitHandle[] waitHandles, int millisecondsTimeout, bool exitContext) =>
        WaitAll(waitHandles, millisecondsTimeout);

    public static bool WaitAll(WaitHandle[] waitHandles, TimeSpan timeout, bool exitContext) =>
        WaitAll(waitHandles, timeout.ToMilliseconds());

    public static bool WaitAll(WaitHandle[] waitHandles, int millisecondsTimeout)
    {
        var isValid = waitHandles?.Distinct().Count() == waitHandles?.Length;
        return isValid && Use(waitHandles!) is { } models
            ? WaitForAll(models, millisecondsTimeout)
            : WaitHandle.WaitAll(waitHandles!, millisecondsTimeout);
    }

    private static bool WaitForAll(WaitHandleContext[] models, int millisecondsTimeout)
    {
        var wait = FrayRuntime.ControlledContext()!.WaitForHandles(models, all: true, millisecondsTimeout);
        return wait is { TookAbandonedMutex: true } ? throw new AbandonedMutexException() : wait != null;
    }

    // -----------------------------------------------------------------
    // WaitAny
    // -----------------------------------------------------------------

    public static int WaitAny(WaitHandle[] waitHandles) => WaitAny(waitHandles, Timeout.Infinite);

    public static int WaitAny(WaitHandle[] waitHandles, TimeSpan timeout) =>
        WaitAny(waitHandles, timeout.ToMilliseconds());

    public static int WaitAny(WaitHandle[] waitHandles, int millisecondsTimeout, bool exitContext) =>
        WaitAny(waitHandles, millisecondsTimeout);

    public static int WaitAny(WaitHandle[] waitHandles, TimeSpan timeout, bool exitContext) =>
        WaitAny(waitHandles, timeout.ToMilliseconds());

    public static int WaitAny(WaitHandle[] waitHandles, int millisecondsTimeout)
    {
        if (Use(waitHandles) is not { } models)
        {
            return WaitHandle.WaitAny(waitHandles, millisecondsTimeout);
        }
        var wait = FrayRuntime.ControlledContext()!.WaitForHandles(models, all: false, millisecondsTimeout);
        if (wait == null)
        {
            return WaitHandle.WaitTimeout;
        }
        return wait.TookAbandonedMutex
            ? throw new AbandonedMutexException(wait.Index, waitHandles[wait.Index])
            : wait.Index;
    }

    // -----------------------------------------------------------------
    // SignalAndWait
    // -----------------------------------------------------------------

    public static bool SignalAndWait(WaitHandle toSignal, WaitHandle toWaitOn) =>
        SignalAndWait(toSignal, toWaitOn, Timeout.Infinite, exitContext: false);

    public static bool SignalAndWait(WaitHandle toSignal, WaitHandle toWaitOn, TimeSpan timeout, bool exitContext) =>
        SignalAndWait(toSignal, toWaitOn, timeout.ToMilliseconds(), exitContext);

    public static bool SignalAndWait(WaitHandle toSignal, WaitHandle toWaitOn, int millisecondsTimeout,
        bool exitContext)
    {
        if (millisecondsTimeout < Timeout.Infinite || Use(toSignal, toWaitOn) is not [var signaled, var awaited])
        {
            return WaitHandle.SignalAndWait(toSignal, toWaitOn, millisecondsTimeout, exitContext);
        }
        var thread = FrayRuntime.CurrentThreadContext!;
        thread.CheckInterrupt();
        switch (signaled)
        {
            case MutexContext mutex when mutex.IsHeldBy(thread):
                mutex.Release();
                break;
            case MutexContext:
                // Throws: nobody owns the real mutex.
                return WaitHandle.SignalAndWait(toSignal, toWaitOn, millisecondsTimeout, exitContext);
            case EventHandleContext eventHandle:
                eventHandle.Set();
                break;
            case SemaphoreHandleContext semaphore when semaphore.Release(1) == null:
                throw new InvalidOperationException(
                    "The WaitHandle cannot be signaled because it would exceed its maximum count.");
        }
        return WaitForAll(new[] { awaited }, millisecondsTimeout);
    }
}
