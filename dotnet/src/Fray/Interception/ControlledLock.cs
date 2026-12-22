#if NET9_0_OR_GREATER
using System.Runtime.CompilerServices;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Replacements for <see cref="Lock"/>, used by the IL rewriter. The C#
/// <c>lock</c> statement on a <see cref="Lock"/> compiles to
/// <c>var scope = l.EnterScope(); try { ... } finally { scope.Dispose(); }</c>.
/// </summary>
[Replaces(typeof(Lock), typeof(Lock.Scope))]
public static class ControlledLock
{
    /// <summary>
    /// What stands for a lock in the model. It is not the lock itself, because
    /// <see cref="Monitor.Enter(object)"/> with a <see cref="Lock"/> does not exclude
    /// the threads that use it properly: a mistake Fray should find.
    /// </summary>
    private sealed class Model
    {
    }

    private static readonly ConditionalWeakTable<Lock, Model> Models = new();

    private static Model ModelOf(Lock @lock) => Models.GetValue(@lock, _ => new Model());

    public static void Enter(Lock @lock)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            @lock.Enter();
            return;
        }
        runContext.LockLock(ModelOf(@lock), canInterrupt: true);
    }

    public static bool TryEnter(Lock @lock)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return @lock.TryEnter();
        }
        return runContext.LockTryLock(ModelOf(@lock), canInterrupt: false, BlockedOperation.NotTimed);
    }

    public static bool TryEnter(Lock @lock, int millisecondsTimeout)
    {
        if (millisecondsTimeout == Timeout.Infinite)
        {
            Enter(@lock);
            return true;
        }
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return @lock.TryEnter(millisecondsTimeout);
        }
        return runContext.LockTryLock(ModelOf(@lock), canInterrupt: true, runContext.DeadlineFor(millisecondsTimeout));
    }

    public static bool TryEnter(Lock @lock, TimeSpan timeout) => TryEnter(@lock, timeout.ToMilliseconds());

    public static void Exit(Lock @lock)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            @lock.Exit();
            return;
        }
        runContext.LockUnlock(ModelOf(@lock));
    }

    public static bool GetIsHeldByCurrentThread(Lock @lock)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return @lock.IsHeldByCurrentThread;
        }
        return runContext.LockIsHeld(ModelOf(@lock));
    }

    public static Lock.Scope EnterScope(Lock @lock)
    {
        var runContext = FrayRuntime.ControlledContext();
        if (runContext == null)
        {
            return @lock.EnterScope();
        }
        runContext.LockLock(ModelOf(@lock), canInterrupt: true);
        var scope = default(Lock.Scope);
        LockOf(ref scope) = @lock;
        return scope;
    }

    public static void Dispose(ref Lock.Scope scope)
    {
        // Leaving a scope again does nothing.
        if (LockOf(ref scope) is { } @lock)
        {
            LockOf(ref scope) = null;
            // Not scope.Dispose(), which relies on having entered the lock: a
            // leftover thread may get here after the run, without holding it.
            Exit(@lock);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lockObj")]
    private static extern ref Lock? LockOf(ref Lock.Scope scope);
}
#endif
