using System.Diagnostics.CodeAnalysis;
using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="Mutex"/>, used by the IL
/// rewriter. Under Fray, mutexes with a name only have it in the model, where
/// all of the same name are one. The real ones do not, so that they are neither
/// visible to other processes nor left behind for the next iteration. One that
/// exists outside of the test can be opened, but is free in the model.
/// </summary>
[Replaces(typeof(Mutex))]
public static class ControlledMutex
{
    public static Mutex Create() => Create(initiallyOwned: false, name: null, out _);

    public static Mutex Create(bool initiallyOwned) => Create(initiallyOwned, name: null, out _);

    public static Mutex Create(bool initiallyOwned, string? name) => Create(initiallyOwned, name, out _);

    public static Mutex Create(bool initiallyOwned, string? name, out bool createdNew)
    {
        var fullName = GetFullName(name);
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return Register(new Mutex(initiallyOwned, name, out createdNew), fullName);
        }
        Mutex? existing = null;
        createdNew = fullName == null ||
            !(Exists(runContext, fullName) || Mutex.TryOpenExisting(name!, out existing));
        existing?.Dispose();
        return CreateModeled(runContext, fullName, initiallyOwned && createdNew);
    }

    public static Mutex OpenExisting(string name)
    {
        var fullName = GetFullName(name);
        return FrayRuntime.ControlledContext() is { } runContext && Exists(runContext, fullName)
            ? CreateModeled(runContext, fullName, initiallyOwned: false)
            : Register(Mutex.OpenExisting(name), fullName);
    }

    public static bool TryOpenExisting(string name, [NotNullWhen(true)] out Mutex? result)
    {
        var fullName = GetFullName(name);
        if (FrayRuntime.ControlledContext() is { } runContext && Exists(runContext, fullName))
        {
            result = CreateModeled(runContext, fullName, initiallyOwned: false);
        }
        else if (Mutex.TryOpenExisting(name, out result))
        {
            Register(result, fullName);
        }
        return result != null;
    }

#if NET10_0_OR_GREATER
    public static Mutex Create(string? name, NamedWaitHandleOptions options) =>
        Create(initiallyOwned: false, name, options, out _);

    public static Mutex Create(bool initiallyOwned, string? name, NamedWaitHandleOptions options) =>
        Create(initiallyOwned, name, options, out _);

    public static Mutex Create(bool initiallyOwned, string? name, NamedWaitHandleOptions options, out bool createdNew)
    {
        var fullName = GetFullName(name, options);
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return Register(new Mutex(initiallyOwned, name, options, out createdNew), fullName);
        }
        Mutex? existing = null;
        createdNew = fullName == null ||
            !(Exists(runContext, fullName) || Mutex.TryOpenExisting(name!, options, out existing));
        existing?.Dispose();
        return CreateModeled(runContext, fullName, initiallyOwned && createdNew);
    }

    public static Mutex OpenExisting(string name, NamedWaitHandleOptions options)
    {
        var fullName = GetFullName(name, options);
        return FrayRuntime.ControlledContext() is { } runContext && Exists(runContext, fullName)
            ? CreateModeled(runContext, fullName, initiallyOwned: false)
            : Register(Mutex.OpenExisting(name, options), fullName);
    }

    public static bool TryOpenExisting(string name, NamedWaitHandleOptions options,
        [NotNullWhen(true)] out Mutex? result)
    {
        var fullName = GetFullName(name, options);
        if (FrayRuntime.ControlledContext() is { } runContext && Exists(runContext, fullName))
        {
            result = CreateModeled(runContext, fullName, initiallyOwned: false);
        }
        else if (Mutex.TryOpenExisting(name, options, out result))
        {
            Register(result, fullName);
        }
        return result != null;
    }

    private static string? GetFullName(string? name, NamedWaitHandleOptions options) =>
        GetFullName(name, options.CurrentUserOnly, options.CurrentSessionOnly);
#endif

    public static void ReleaseMutex(Mutex mutex)
    {
        if (ControlledWaitHandle.Use(mutex) is [MutexContext model] &&
            model.IsHeldBy(FrayRuntime.CurrentThreadContext!))
        {
            model.Release();
            return;
        }
        // Throws under Fray: nobody owns the real mutex.
        mutex.ReleaseMutex();
    }

    private static Mutex Register(Mutex mutex, string? fullName) =>
        ControlledWaitHandle.Register(mutex, runContext =>
            fullName == null ? new MutexContext(mutex) : runContext.GetNamedMutex(fullName, mutex));

    private static Mutex CreateModeled(RunContext runContext, string? fullName, bool initiallyOwned)
    {
        var mutex = Register(new Mutex(), fullName);
        var model = ControlledWaitHandle.GetModel(runContext, mutex)!;
        if (initiallyOwned)
        {
            model.Take(FrayRuntime.CurrentThreadContext!);
        }
        return mutex;
    }

    /// <summary>
    /// Whether the execution already uses a mutex with this name. This is a
    /// scheduling point, because other threads can create or close one.
    /// </summary>
    private static bool Exists(RunContext runContext, string? fullName)
    {
        if (fullName == null)
        {
            return false;
        }
        runContext.Yield();
        return runContext.NamedMutexExists(fullName);
    }

    /// <summary>Different for mutexes that have the same name, but not the same scope. Null without a name.</summary>
    private static string? GetFullName(string? name, bool currentUserOnly = false, bool currentSessionOnly = true)
    {
        const string session = @"Local\";
        const string machine = @"Global\";
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        // Without a prefix, the options decide.
        if (!name.StartsWith(session, StringComparison.Ordinal) && !name.StartsWith(machine, StringComparison.Ordinal))
        {
            name = (currentSessionOnly ? session : machine) + name;
        }
        return currentUserOnly ? $"{name} of the current user" : name;
    }
}
