using System.Runtime.CompilerServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="Lazy{T}"/>, used by the IL rewriter.
/// .NET creates the value. Fray waits in the model while another thread does so, and
/// adds the scheduling points.
/// </summary>
[Replaces(typeof(Lazy<>))]
public static class ControlledLazy
{
    /// <summary>A thread that creates the value locks this object in the model.</summary>
    private sealed class Entry<T>
    {
        private readonly Func<object, Lazy<T>> _create;

        public Entry(LazyThreadSafetyMode mode, Func<object, Lazy<T>> create)
        {
            Mode = mode;
            _create = create;
            Current = create(this);
        }

        public LazyThreadSafetyMode Mode { get; }

        /// <summary>The object of the test, unless it was <see cref="Reset"/>.</summary>
        public Lazy<T> Current { get; private set; }

        public void Reset() => Current = _create(this);
    }

    private static readonly ConditionalWeakTable<object, object> Entries = new();

    public static Lazy<T> Create<T>() => Create<T>(LazyThreadSafetyMode.ExecutionAndPublication);

    public static Lazy<T> Create<T>(bool isThreadSafe) => Create<T>(ModeOf(isThreadSafe));

    public static Lazy<T> Create<T>(LazyThreadSafetyMode mode) => Track(mode, _ => new Lazy<T>(mode));

    public static Lazy<T> Create<T>(Func<T> valueFactory) =>
        Create(valueFactory, LazyThreadSafetyMode.ExecutionAndPublication);

    public static Lazy<T> Create<T>(Func<T> valueFactory, bool isThreadSafe) =>
        Create(valueFactory, ModeOf(isThreadSafe));

    public static Lazy<T> Create<T>(Func<T> valueFactory, LazyThreadSafetyMode mode) =>
        Track(mode, resource => new Lazy<T>(valueFactory == null ? null! : () =>
        {
            var value = LibraryCode.Call(valueFactory);
            // Others may notice that it is not there yet.
            FrayRuntime.ControlledContext()?.BeforeObjectOperation(resource, MemoryOpType.MemoryWrite);
            return value;
        }, mode));

    private static LazyThreadSafetyMode ModeOf(bool isThreadSafe) =>
        isThreadSafe ? LazyThreadSafetyMode.ExecutionAndPublication : LazyThreadSafetyMode.None;

    private static Lazy<T> Track<T>(LazyThreadSafetyMode mode, Func<object, Lazy<T>> create)
    {
        var entry = new Entry<T>(mode, create);
        Entries.Add(entry.Current, entry);
        return entry.Current;
    }

    /// <summary>Code that was not rewritten may have created the object. It is most likely thread-safe.</summary>
    private static Entry<T> EntryOf<T>(Lazy<T> lazy) => (Entry<T>)Entries.GetValue(lazy,
        _ => new Entry<T>(LazyThreadSafetyMode.ExecutionAndPublication, _ => lazy));

    public static bool GetIsValueCreated<T>(Lazy<T> lazy)
    {
        using var call = RunContext.BeginCall();
        var entry = EntryOf(lazy);
        if (FrayRuntime.ControlledContext() is not { } runContext || entry.Current.IsValueCreated)
        {
            return entry.Current.IsValueCreated;
        }
        runContext.BeforeObjectOperation(entry, MemoryOpType.MemoryRead);
        return runContext.Polled(entry.Current.IsValueCreated);
    }

    public static T GetValue<T>(Lazy<T> lazy)
    {
        var entry = EntryOf(lazy);
        if (FrayRuntime.ControlledContext() is not { } runContext || IsCreatedAlready(entry))
        {
            return entry.Current.Value;
        }
        if (entry.Mode != LazyThreadSafetyMode.ExecutionAndPublication)
        {
            runContext.BeforeObjectOperation(entry, MemoryOpType.MemoryWrite);
            return CreateValue(runContext, entry);
        }
        runContext.MonitorEnter(entry);
        try
        {
            return CreateValue(runContext, entry);
        }
        finally
        {
            runContext.MonitorExit(entry);
        }
    }

    private static bool IsCreatedAlready<T>(Entry<T> entry)
    {
        using var call = RunContext.BeginCall();
        return entry.Current.IsValueCreated;
    }

    private static T CreateValue<T>(RunContext runContext, Entry<T> entry)
    {
        try
        {
            return entry.Current.Value;
        }
        finally
        {
            // Fray may have ended the thread while it created the value. .NET keeps
            // the exception, but the next iteration may use the same object.
            if (runContext.IsWindingDown)
            {
                entry.Reset();
            }
        }
    }
}
