using System.Diagnostics.CodeAnalysis;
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
    internal static bool RegisterEventOf(object owner, WaitHandle eventHandle, Func<RunContext, bool> isSet)
    {
        if (!EventsOfOthers.TryAdd(owner, eventHandle))
        {
            return false;
        }
        Register(eventHandle, runContext => new EventHandleContext(eventHandle, autoReset: false, isSet(runContext),
            isCancellation: owner is CancellationTokenSource));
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
        using var call = RunContext.BeginCall();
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
            throw UncontrolledCode.Reject(
                "Fray: cannot wait for handles that rewritten code has created together with others, " +
                "such as SemaphoreSlim.AvailableWaitHandle.");
        }
        runContext.BeforeHandleOperation(models);
        return waitHandles.Any(waitHandle => waitHandle.SafeWaitHandle.IsClosed) ? null : models;
    }

    /// <summary>The same for a wait for several handles, which not every operating system allows.</summary>
    /// <param name="maxInApartment">How many handles a single-threaded apartment of Windows can wait for.</param>
    private static WaitHandleContext[]? UseTogether(WaitHandle[] waitHandles, int maxInApartment)
    {
        if (waitHandles?.Length > maxInApartment && IsInSingleThreadedApartment)
        {
            return null;
        }
        var models = Use(waitHandles!);
        if (models?.Length > 1 && !OperatingSystem.IsWindows() && models.Any(model => model is MutexContext { IsNamed: true }))
        {
            CheckInterruptBeforeRefusal();
            throw new PlatformNotSupportedException("Wait operations on multiple wait handles including " +
                "a named synchronization primitive are not supported on this platform.");
        }
        return models;
    }

    /// <summary>
    /// If certain handles cannot be waited for together, the operating system or the platform layer of
    /// .NET says so, and an interrupt comes first. Since .NET 11, there is no such layer.
    /// </summary>
    private static void CheckInterruptBeforeRefusal()
    {
        if (OperatingSystem.IsWindows() || Environment.Version.Major < 11)
        {
            FrayRuntime.CurrentThreadContext!.CheckInterrupt();
        }
    }

    internal static bool IsInSingleThreadedApartment =>
        OperatingSystem.IsWindows() && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;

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
        if (UseTogether(waitHandles, maxInApartment: 1) is not { } models)
        {
            return WaitHandle.WaitAll(waitHandles, millisecondsTimeout);
        }
        if (models.Distinct().Count() == models.Length)
        {
            return WaitForAll(models, millisecondsTimeout);
        }
        CheckInterruptBeforeRefusal();
        return waitHandles.Distinct().Count() < waitHandles.Length
            ? WaitHandle.WaitAll(waitHandles, millisecondsTimeout) // Throws.
            // Two instances for a mutex with a name. That is what Windows has to say about it.
            : throw new ArgumentException();
    }

    private static bool WaitForAll(WaitHandleContext[] models, int millisecondsTimeout, bool ignoresInterrupts = false)
    {
        var wait = FrayRuntime.ControlledContext()!.WaitForHandles(models, all: true, millisecondsTimeout,
            ignoresInterrupts);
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
        if (UseTogether(waitHandles, maxInApartment: MaxWaitHandles - 1) is not { } models)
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
        // Only .NET 11 allows this in every kind of apartment.
        if (millisecondsTimeout < Timeout.Infinite || (Environment.Version.Major < 11 && IsInSingleThreadedApartment) ||
            !TrySignal(toSignal, toWaitOn, out var awaited))
        {
            return WaitHandle.SignalAndWait(toSignal, toWaitOn, millisecondsTimeout, exitContext);
        }
        // Since .NET 11, Windows signals and waits in one go, and nothing else can end that.
        return WaitForAll(new[] { awaited }, millisecondsTimeout,
            ignoresInterrupts: Environment.Version.Major >= 11 && OperatingSystem.IsWindows());
    }

    /// <summary>Returns false if the real handles have to be used (see <see cref="Use"/>).</summary>
    private static bool TrySignal(WaitHandle toSignal, WaitHandle toWaitOn, [NotNullWhen(true)] out WaitHandleContext? awaited)
    {
        using var call = RunContext.BeginCall();
        awaited = null;
        if (Use(toSignal, toWaitOn) is not [var signaled, var other])
        {
            return false;
        }
        var thread = FrayRuntime.CurrentThreadContext!;
        thread.CheckInterrupt();
        switch (signaled)
        {
            case MutexContext mutex when mutex.IsHeldBy(thread):
                mutex.Release();
                break;
            case MutexContext { IsAbandoned: true } when OperatingSystem.IsWindows():
                // Windows returns the same as if this was the mutex to wait for.
                throw new AbandonedMutexException();
            case MutexContext mutex:
                using (var free = ControlledMutex.CreateFree(mutex))
                {
                    WaitHandle.SignalAndWait(free, toWaitOn, 0, exitContext: false); // Throws.
                }
                break;
            case EventHandleContext eventHandle:
                eventHandle.Set();
                break;
            case SemaphoreHandleContext semaphore when semaphore.Release(1) == null:
                throw new InvalidOperationException(
                    "The WaitHandle cannot be signaled because it would exceed its maximum count.");
        }
        awaited = other;
        return true;
    }
}
