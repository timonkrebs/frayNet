using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="ReaderWriterLockSlim"/>, used by
/// the IL rewriter. The lock is free when an execution uses it for the first
/// time. As in .NET, new readers wait behind a writer that waits.
/// </summary>
[Replaces(typeof(ReaderWriterLockSlim))]
public static class ControlledReaderWriterLockSlim
{
    private enum Mode
    {
        Read,
        UpgradeableRead,
        Write,
    }

    /// <summary>What a single thread does with the lock.</summary>
    private sealed class User
    {
        /// <summary>
        /// Only this thread uses it, so it never blocks. It knows what the thread
        /// holds and rejects what .NET does not allow a thread that holds it.
        /// </summary>
        public required ReaderWriterLockSlim Holds { get; init; }

        public required ThreadContext Thread { get; init; }

        /// <summary>Set while the thread is blocked, or has been woken but does not have the lock yet.</summary>
        public Mode? WaitsFor { get; set; }

        public bool IsInside => Holds.IsReadLockHeld || Holds.IsUpgradeableReadLockHeld || Holds.IsWriteLockHeld;

        public void Enter(Mode mode)
        {
            switch (mode)
            {
                case Mode.Read:
                    Holds.EnterReadLock();
                    break;
                case Mode.UpgradeableRead:
                    Holds.EnterUpgradeableReadLock();
                    break;
                default:
                    Holds.EnterWriteLock();
                    break;
            }
        }

        public void Exit(Mode mode)
        {
            switch (mode)
            {
                case Mode.Read:
                    Holds.ExitReadLock();
                    break;
                case Mode.UpgradeableRead:
                    Holds.ExitUpgradeableReadLock();
                    break;
                default:
                    Holds.ExitWriteLock();
                    break;
            }
        }
    }

    private sealed class Model : Acquirable
    {
        private readonly LockRecursionPolicy _recursionPolicy;
        private readonly Dictionary<ThreadContext, User> _users = new();
        private readonly HashSet<User> _readers = new();
        private User? _upgradeableReader;
        private User? _writer;

        public Model(ReaderWriterLockSlim rwLock)
            : base(new ResourceInfo(ObjectIds.Of(rwLock), ResourceType.ReaderWriterLock)) =>
            _recursionPolicy = rwLock.RecursionPolicy;

        public int ReaderCount => _readers.Count;

        /// <summary>The calling thread.</summary>
        public User Current
        {
            get
            {
                var thread = FrayRuntime.CurrentThreadContext!;
                if (!_users.TryGetValue(thread, out var user))
                {
                    user = new User { Holds = new ReaderWriterLockSlim(_recursionPolicy), Thread = thread };
                    _users.Add(thread, user);
                }
                return user;
            }
        }

        /// <summary>The number of threads that wait for this.</summary>
        public int CountWaiting(Mode mode) => _users.Values.Count(user => user.WaitsFor == mode);

        public bool HasWaiting => _users.Values.Any(user => user.WaitsFor != null);

        public bool HasWaitingUpgrade => _upgradeableReader?.WaitsFor == Mode.Write;

        private bool CanEnter(User user, Mode mode) => mode switch
        {
            Mode.Write when _upgradeableReader == user => _readers.All(reader => reader == user),
            Mode.Write => _writer == null && _upgradeableReader == null && _readers.Count == 0,
            _ => _writer == null && (mode == Mode.Read || _upgradeableReader == null) &&
                _users.Values.All(other => other.WaitsFor != Mode.Write),
        };

        public bool HasToWait(User user, Mode mode, bool wasInside)
        {
            // A thread that is already inside only has to wait for an upgrade.
            var isUpgrade = mode == Mode.Write && _writer != user;
            return (!wasInside || isUpgrade) && !CanEnter(user, mode);
        }

        public bool TryEnter(User user, Mode mode, bool wasInside)
        {
            if (HasToWait(user, mode, wasInside))
            {
                user.WaitsFor = mode;
                return false;
            }
            user.WaitsFor = null;
            switch (mode)
            {
                case Mode.Read:
                    _readers.Add(user);
                    break;
                case Mode.UpgradeableRead:
                    _upgradeableReader = user;
                    break;
                default:
                    _writer = user;
                    break;
            }
            user.Thread.AcquiredResources.Add(this);
            return true;
        }

        /// <summary>To be called after the user has left the lock, at least once, or has given up waiting for it.</summary>
        public void Update(RunContext runContext, User user)
        {
            if (!user.Holds.IsReadLockHeld)
            {
                _readers.Remove(user);
            }
            if (!user.Holds.IsUpgradeableReadLockHeld && _upgradeableReader == user)
            {
                _upgradeableReader = null;
            }
            if (!user.Holds.IsWriteLockHeld && _writer == user)
            {
                _writer = null;
            }
            if (!user.IsInside)
            {
                user.Thread.AcquiredResources.Remove(this);
            }
            foreach (var waiting in _users.Values)
            {
                if (waiting.WaitsFor is { } mode && CanEnter(waiting, mode))
                {
                    runContext.Wake(waiting.Thread);
                }
            }
        }
    }

    private static Model GetModel(RunContext runContext, ReaderWriterLockSlim rwLock) =>
        runContext.StateOf(rwLock, () => new Model(rwLock));

    // -----------------------------------------------------------------
    // Enter
    // -----------------------------------------------------------------

    public static void EnterReadLock(ReaderWriterLockSlim rwLock) => TryEnterReadLock(rwLock, Timeout.Infinite);

    public static bool TryEnterReadLock(ReaderWriterLockSlim rwLock, TimeSpan timeout) =>
        TryEnterReadLock(rwLock, timeout.ToMilliseconds());

    public static bool TryEnterReadLock(ReaderWriterLockSlim rwLock, int millisecondsTimeout) =>
        FrayRuntime.ControlledContext() is { } runContext
            ? Enter(runContext, rwLock, Mode.Read, millisecondsTimeout)
            : rwLock.TryEnterReadLock(millisecondsTimeout);

    public static void EnterUpgradeableReadLock(ReaderWriterLockSlim rwLock) =>
        TryEnterUpgradeableReadLock(rwLock, Timeout.Infinite);

    public static bool TryEnterUpgradeableReadLock(ReaderWriterLockSlim rwLock, TimeSpan timeout) =>
        TryEnterUpgradeableReadLock(rwLock, timeout.ToMilliseconds());

    public static bool TryEnterUpgradeableReadLock(ReaderWriterLockSlim rwLock, int millisecondsTimeout) =>
        FrayRuntime.ControlledContext() is { } runContext
            ? Enter(runContext, rwLock, Mode.UpgradeableRead, millisecondsTimeout)
            : rwLock.TryEnterUpgradeableReadLock(millisecondsTimeout);

    public static void EnterWriteLock(ReaderWriterLockSlim rwLock) => TryEnterWriteLock(rwLock, Timeout.Infinite);

    public static bool TryEnterWriteLock(ReaderWriterLockSlim rwLock, TimeSpan timeout) =>
        TryEnterWriteLock(rwLock, timeout.ToMilliseconds());

    public static bool TryEnterWriteLock(ReaderWriterLockSlim rwLock, int millisecondsTimeout) =>
        FrayRuntime.ControlledContext() is { } runContext
            ? Enter(runContext, rwLock, Mode.Write, millisecondsTimeout)
            : rwLock.TryEnterWriteLock(millisecondsTimeout);

    private static bool Enter(RunContext runContext, ReaderWriterLockSlim rwLock, Mode mode, int millisecondsTimeout)
    {
        using var call = RunContext.BeginCall();
        using var limit = runContext.LimitWait(millisecondsTimeout);
        runContext.BeforeObjectOperation(rwLock, MemoryOpType.MemoryWrite);
        ThrowIfDisposed(rwLock);
        var model = GetModel(runContext, rwLock);
        var user = model.Current;
        var wasInside = user.IsInside;
        // Throws if the thread must not do this because of what it already holds.
        user.Enter(mode);
        var hasEntered = false;
        try
        {
            if (millisecondsTimeout != 0 && model.HasToWait(user, mode, wasInside))
            {
                // .NET tries again for a moment before it counts the thread among those that wait.
                // Until then, somebody can dispose the lock.
                runContext.BeforeObjectOperation(rwLock, MemoryOpType.MemoryWrite);
            }
            hasEntered = runContext.WaitUntil(rwLock, ResourceType.ReaderWriterLock,
                () => model.TryEnter(user, mode, wasInside), limit.Deadline);
        }
        finally
        {
            if (!hasEntered)
            {
                user.Exit(mode);
                user.WaitsFor = null;
                // Readers do not have to wait for this writer anymore.
                model.Update(runContext, user);
            }
        }
        return hasEntered;
    }

    private static void ThrowIfDisposed(ReaderWriterLockSlim rwLock)
    {
        if (rwLock.TryEnterReadLock(0))
        {
            rwLock.ExitReadLock();
        }
    }

    private static bool IsDisposed(ReaderWriterLockSlim rwLock)
    {
        try
        {
            ThrowIfDisposed(rwLock);
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    // -----------------------------------------------------------------
    // Exit
    // -----------------------------------------------------------------

    public static void ExitReadLock(ReaderWriterLockSlim rwLock)
    {
        if (!Exit(rwLock, Mode.Read))
        {
            rwLock.ExitReadLock();
        }
    }

    public static void ExitUpgradeableReadLock(ReaderWriterLockSlim rwLock)
    {
        if (!Exit(rwLock, Mode.UpgradeableRead))
        {
            rwLock.ExitUpgradeableReadLock();
        }
    }

    public static void ExitWriteLock(ReaderWriterLockSlim rwLock)
    {
        if (!Exit(rwLock, Mode.Write))
        {
            rwLock.ExitWriteLock();
        }
    }

    /// <summary>Returns false if the thread uses the real lock.</summary>
    private static bool Exit(ReaderWriterLockSlim rwLock, Mode mode)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return false;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(rwLock, MemoryOpType.MemoryWrite);
        var model = GetModel(runContext, rwLock);
        // Throws if the thread does not hold the lock.
        model.Current.Exit(mode);
        model.Update(runContext, model.Current);
        return true;
    }

    // -----------------------------------------------------------------
    // Dispose
    // -----------------------------------------------------------------

    public static void Dispose(ReaderWriterLockSlim rwLock)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            rwLock.Dispose();
            return;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(rwLock, MemoryOpType.MemoryWrite);
        if (IsDisposed(rwLock))
        {
            return;
        }
        var model = GetModel(runContext, rwLock);
        if (model.HasWaiting)
        {
            // Throws. .NET has the same exception for this as for a thread that is still inside.
            using var used = new ReaderWriterLockSlim();
            used.EnterReadLock();
            try
            {
                used.Dispose();
            }
            finally
            {
                used.ExitReadLock();
            }
        }
        // Throws if the thread is still inside.
        model.Current.Holds.Dispose();
        rwLock.Dispose();
    }

    // -----------------------------------------------------------------
    // What the calling thread holds
    // -----------------------------------------------------------------

    public static bool GetIsReadLockHeld(ReaderWriterLockSlim rwLock) => HeldBy(rwLock).IsReadLockHeld;

    public static bool GetIsUpgradeableReadLockHeld(ReaderWriterLockSlim rwLock) =>
        HeldBy(rwLock).IsUpgradeableReadLockHeld;

    public static bool GetIsWriteLockHeld(ReaderWriterLockSlim rwLock) => HeldBy(rwLock).IsWriteLockHeld;

    public static int GetRecursiveReadCount(ReaderWriterLockSlim rwLock) => HeldBy(rwLock).RecursiveReadCount;

    public static int GetRecursiveUpgradeCount(ReaderWriterLockSlim rwLock) => HeldBy(rwLock).RecursiveUpgradeCount;

    public static int GetRecursiveWriteCount(ReaderWriterLockSlim rwLock) => HeldBy(rwLock).RecursiveWriteCount;

    private static ReaderWriterLockSlim HeldBy(ReaderWriterLockSlim rwLock)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return rwLock;
        }
        using var call = RunContext.BeginCall();
        return GetModel(runContext, rwLock).Current.Holds;
    }

    // -----------------------------------------------------------------
    // What others do
    // -----------------------------------------------------------------

    public static int GetCurrentReadCount(ReaderWriterLockSlim rwLock) =>
        Count(rwLock, model => model.ReaderCount) ?? rwLock.CurrentReadCount;

    public static int GetWaitingReadCount(ReaderWriterLockSlim rwLock) =>
        Count(rwLock, model => model.CountWaiting(Mode.Read)) ?? rwLock.WaitingReadCount;

    public static int GetWaitingUpgradeCount(ReaderWriterLockSlim rwLock) =>
        Count(rwLock, model => model.CountWaiting(Mode.UpgradeableRead)) ?? rwLock.WaitingUpgradeCount;

    public static int GetWaitingWriteCount(ReaderWriterLockSlim rwLock) =>
        Count(rwLock, model => model.CountWaiting(Mode.Write) -
            // Older versions of .NET leave out the thread that waits for an upgrade.
            (model.HasWaitingUpgrade && Environment.Version.Major < 10 ? 1 : 0)) ?? rwLock.WaitingWriteCount;

    /// <summary>Returns null if the thread uses the real lock.</summary>
    private static int? Count(ReaderWriterLockSlim rwLock, Func<Model, int> count)
    {
        if (FrayRuntime.ControlledContext() is not { } runContext)
        {
            return null;
        }
        using var call = RunContext.BeginCall();
        runContext.BeforeObjectOperation(rwLock, MemoryOpType.MemoryRead);
        // A loop may wait for any number.
        runContext.Polled(false);
        return count(GetModel(runContext, rwLock));
    }
}
