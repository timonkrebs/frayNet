using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the methods of <see cref="LazyInitializer"/>, used by the IL
/// rewriter. .NET initializes the target. Fray adds the scheduling points and, where
/// there is a lock, takes it in the model first.
/// </summary>
[Replaces(typeof(LazyInitializer))]
public static class ControlledLazyInitializer
{
    // -----------------------------------------------------------------
    // Without a lock: several threads can create a value, one of them wins
    // -----------------------------------------------------------------

    public static T EnsureInitialized<T>(ref T? target) where T : class =>
        EnsureInitialized(ref target, () =>
        {
            T? value = null;
            return LazyInitializer.EnsureInitialized(ref value);
        });

    public static T EnsureInitialized<T>(ref T? target, Func<T> valueFactory) where T : class
    {
        using var call = RunContext.BeginCall();
        ControlledInterlocked.Hook();
        return LazyInitializer.EnsureInitialized(ref target, Observable(valueFactory));
    }

    /// <summary>Others may notice that the value exists but is not in its place yet.</summary>
    private static Func<T> Observable<T>(Func<T> valueFactory) => () =>
    {
        var value = LibraryCode.Call(valueFactory);
        ControlledInterlocked.Hook();
        return value;
    };

    // -----------------------------------------------------------------
    // With a lock
    // -----------------------------------------------------------------

    public static T EnsureInitialized<T>(ref T target, ref bool initialized, ref object? syncLock)
    {
        using var modelLock = LockUnless(ref initialized, ref syncLock);
        return LazyInitializer.EnsureInitialized(ref target!, ref initialized, ref syncLock);
    }

    public static T EnsureInitialized<T>(ref T target, ref bool initialized, ref object? syncLock,
        Func<T> valueFactory)
    {
        using var modelLock = LockUnless(ref initialized, ref syncLock);
        return LazyInitializer.EnsureInitialized(ref target!, ref initialized, ref syncLock,
            Observable(valueFactory));
    }

    public static T EnsureInitialized<T>(ref T? target, ref object? syncLock, Func<T> valueFactory) where T : class
    {
        using var modelLock = LockUnlessSet(ref target, ref syncLock);
        return LazyInitializer.EnsureInitialized(ref target, ref syncLock, Observable(valueFactory));
    }

    private static ModelLock LockUnless(ref bool isInitialized, ref object? syncLock)
    {
        using var call = RunContext.BeginCall();
        ControlledInterlocked.Hook();
        return new ModelLock(Volatile.Read(ref isInitialized), ref syncLock);
    }

    private static ModelLock LockUnlessSet<T>(ref T? target, ref object? syncLock) where T : class
    {
        using var call = RunContext.BeginCall();
        ControlledInterlocked.Hook();
        return new ModelLock(Volatile.Read(ref target) != null, ref syncLock);
    }

    /// <summary>If the target is not initialized yet, .NET takes the lock and creates it if necessary.</summary>
    private readonly struct ModelLock : IDisposable
    {
        private readonly RunContext? _runContext;
        private readonly object? _syncLock;

        public ModelLock(bool isInitialized, ref object? syncLock)
        {
            _runContext = isInitialized ? null : FrayRuntime.ControlledContext();
            if (_runContext != null)
            {
                _syncLock = syncLock ??= new object();
                _runContext.MonitorEnter(_syncLock);
            }
        }

        public void Dispose() => _runContext?.MonitorExit(_syncLock!);
    }
}
