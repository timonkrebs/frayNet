using System.Collections.Concurrent;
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
    public static Mutex Create() => Create(initiallyOwned: false);

    public static Mutex Create(bool initiallyOwned) => Create(initiallyOwned, name: null);

    public static Mutex Create(bool initiallyOwned, string? name) => Create(initiallyOwned, name, out _);

    public static Mutex Create(bool initiallyOwned, string? name, out bool createdNew) =>
        Create(initiallyOwned, new MutexName(name), out createdNew);

    public static Mutex OpenExisting(string name) => OpenExisting(new MutexName(name));

    public static bool TryOpenExisting(string name, [NotNullWhen(true)] out Mutex? result) =>
        TryOpenExisting(new MutexName(name), out result);

#if NET10_0_OR_GREATER
    public static Mutex Create(string? name, NamedWaitHandleOptions options) =>
        Create(initiallyOwned: false, name, options);

    public static Mutex Create(bool initiallyOwned, string? name, NamedWaitHandleOptions options) =>
        Create(initiallyOwned, name, options, out _);

    public static Mutex Create(bool initiallyOwned, string? name, NamedWaitHandleOptions options, out bool createdNew) =>
        Create(initiallyOwned, new MutexName(name, options), out createdNew);

    public static Mutex OpenExisting(string name, NamedWaitHandleOptions options) =>
        OpenExisting(new MutexName(name, options));

    public static bool TryOpenExisting(string name, NamedWaitHandleOptions options,
        [NotNullWhen(true)] out Mutex? result) => TryOpenExisting(new MutexName(name, options), out result);
#endif

    public static void ReleaseMutex(Mutex mutex)
    {
        using var call = RunContext.BeginCall();
        if (ControlledWaitHandle.Use(mutex) is not [MutexContext model])
        {
            mutex.ReleaseMutex();
        }
        else if (model.IsHeldBy(FrayRuntime.CurrentThreadContext!))
        {
            model.Release();
        }
        // Windows does not mind if the last owner has ended without doing so.
        else if (!OperatingSystem.IsWindows() || !model.IsAbandoned)
        {
            using var free = CreateFree(model);
            free.ReleaseMutex();
        }
    }

    /// <summary>A real mutex of the same kind that nobody owns, to get the same exception as without Fray.</summary>
    internal static Mutex CreateFree(MutexContext model) =>
        model.IsNamed ? new Mutex(false, $"fray-{Guid.NewGuid()}") : new Mutex();

    private static Mutex Create(bool initiallyOwned, MutexName name, out bool createdNew)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return Register(name.Create(initiallyOwned, out createdNew), name);
        }
        using var call = RunContext.BeginCall();
        createdNew = !name.ExistsElsewhere();
        if (Find(runContext, name) is { } existing)
        {
            name.CheckAccess(existing);
            createdNew = false;
        }
        return CreateModeled(runContext, name, initiallyOwned && createdNew);
    }

    private static Mutex OpenExisting(MutexName name)
    {
        using var call = RunContext.BeginCall();
        if (TryOpenExisting(name, out var result))
        {
            return result;
        }
        if (name.Key != null && FrayRuntime.ControlledContext()?.FindNamedMutex(name.Key) is { } existing)
        {
            name.CheckAccess(existing);
        }
        // Throws, unless there is one by now.
        return Register(name.OpenExisting(), name);
    }

    private static bool TryOpenExisting(MutexName name, [NotNullWhen(true)] out Mutex? result)
    {
        using var call = RunContext.BeginCall();
        // Throws if the name is not valid.
        name.TryOpenExisting(out result);
        if (FrayRuntime.ControlledContext() is { } runContext && Find(runContext, name) is { } existing)
        {
            result?.Dispose();
            result = name.CanOpen(existing) ? CreateModeled(runContext, name, initiallyOwned: false) : null;
        }
        else if (result != null)
        {
            Register(result, name);
        }
        return result != null;
    }

    private static Mutex Register(Mutex mutex, MutexName name) =>
        ControlledWaitHandle.Register(mutex, runContext => name.Key == null
            ? new MutexContext(mutex)
            : runContext.GetNamedMutex(name.Key, name.CurrentUserOnly, mutex));

    private static Mutex CreateModeled(RunContext runContext, MutexName name, bool initiallyOwned)
    {
        var mutex = Register(new Mutex(), name);
        var model = ControlledWaitHandle.GetModel(runContext, mutex)!;
        if (initiallyOwned)
        {
            model.Take(FrayRuntime.CurrentThreadContext!);
        }
        return mutex;
    }

    /// <summary>
    /// The mutex of that name that the execution already uses, if there is one. This is a
    /// scheduling point, because other threads can create or close it.
    /// </summary>
    private static MutexContext? Find(RunContext runContext, MutexName name)
    {
        if (name.Key == null)
        {
            return null;
        }
        runContext.Yield();
        return runContext.FindNamedMutex(name.Key);
    }

    /// <summary>The name of a mutex, if it has one, and since .NET 10 also who can use it.</summary>
    private sealed class MutexName
    {
        private const string Session = @"Local\";
        private const string Machine = @"Global\";

        /// <summary>Some tests use a new name in every iteration.</summary>
        private const int MaxValidNames = 1000;

        private static readonly ConcurrentDictionary<string, bool> ValidNames = new();

        private readonly string? _name;

        public MutexName(string? name)
            // Without options, this depends on the operating system.
            : this(name, currentUserOnly: !OperatingSystem.IsWindows(), currentSessionOnly: true)
        {
        }

        private MutexName(string? name, bool currentUserOnly, bool currentSessionOnly)
        {
            _name = name;
            CurrentUserOnly = currentUserOnly;
            if (string.IsNullOrEmpty(name))
            {
                return;
            }
            Key = name.StartsWith(Session, StringComparison.Ordinal) || name.StartsWith(Machine, StringComparison.Ordinal)
                ? name
                : (currentSessionOnly ? Session : Machine) + name;
            if (currentUserOnly && !OperatingSystem.IsWindows())
            {
                Key += " of the current user";
            }
        }

        /// <summary>Different for mutexes that have the same name, but are not the same one. Null without a name.</summary>
        public string? Key { get; }

        public bool CurrentUserOnly { get; }

#if NET10_0_OR_GREATER
        private readonly NamedWaitHandleOptions? _options;

        public MutexName(string? name, NamedWaitHandleOptions options)
            : this(name, options.CurrentUserOnly, options.CurrentSessionOnly) => _options = options;

        public Mutex Create(bool initiallyOwned, out bool createdNew) => _options is { } options
            ? new Mutex(initiallyOwned, _name, options, out createdNew)
            : new Mutex(initiallyOwned, _name, out createdNew);

        public Mutex OpenExisting() =>
            _options is { } options ? Mutex.OpenExisting(_name!, options) : Mutex.OpenExisting(_name!);

        public bool TryOpenExisting(out Mutex? result) => _options is { } options
            ? Mutex.TryOpenExisting(_name!, options, out result)
            : Mutex.TryOpenExisting(_name!, out result);
#else
        public Mutex Create(bool initiallyOwned, out bool createdNew) => new(initiallyOwned, _name, out createdNew);

        public Mutex OpenExisting() => Mutex.OpenExisting(_name!);

        public bool TryOpenExisting(out Mutex? result) => Mutex.TryOpenExisting(_name!, out result);
#endif

        /// <summary>Whether another process uses such a mutex, for example. Throws if the name is not valid.</summary>
        public bool ExistsElsewhere()
        {
            if (Key == null)
            {
                return false;
            }
            if (ValidNames.ContainsKey(_name!))
            {
                TryOpenExisting(out var existing);
                existing?.Dispose();
                return existing != null;
            }
            // Just to open one is allowed with any name.
            using var mutex = Create(initiallyOwned: false, out var createdNew);
            if (ValidNames.Count < MaxValidNames)
            {
                ValidNames.TryAdd(_name!, true);
            }
            return !createdNew;
        }

        /// <summary>On Windows, those of the current user and those of everybody are not different ones.</summary>
        public bool CanOpen(MutexContext existing) => !CurrentUserOnly || existing.IsForCurrentUserOnly;

        public void CheckAccess(MutexContext existing)
        {
            if (!CanOpen(existing))
            {
                throw new WaitHandleCannotBeOpenedException(
                    $"An object with the specified name '{_name}' exists and can't be opened because it's not " +
                    "compatible with the specified option 'CurrentUserOnly = true'.");
            }
        }
    }
}
