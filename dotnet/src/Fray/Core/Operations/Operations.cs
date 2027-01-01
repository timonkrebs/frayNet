using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Fray.Core.Contexts;
using Fray.Interception;

namespace Fray.Core.Operations;

/// <summary>
/// The pending operation of a controlled thread. The scheduler consults the
/// pending operation of each enabled thread to decide which one runs next.
///
/// Mirrors the <c>org.pastalab.fray.core.concurrency.operations</c> hierarchy.
/// </summary>
public abstract class Operation
{
    /// <summary>The lock that the thread is about to take, if it is free.</summary>
    internal virtual int? Lock => null;

    public override string ToString() => GetType().Name;
}

/// <summary>An operation that can never participate in a data race.</summary>
public abstract class NonRacingOperation : Operation { }

/// <summary>
/// An operation that may race with operations of other threads on the same
/// resource. Used by partial-order aware schedulers such as POS.
/// </summary>
public abstract class RacingOperation : Operation
{
    /// <summary>
    /// When set (timeline coverage), racing operations carry a stable hash of
    /// their originating call site so behaviors can be compared across
    /// iterations. Mirrors <c>resolveRacingOperationStackTraceHash</c>.
    /// </summary>
    internal static volatile bool ResolveStackTraceHashes;

    public int Resource { get; }
    public MemoryOpType Type { get; }
    public int StackTraceHash { get; }

    protected RacingOperation(int resource, MemoryOpType type)
    {
        Resource = resource;
        Type = type;
        StackTraceHash = ResolveStackTraceHashes ? ComputeStackTraceHash() : 0;
    }

    public abstract bool IsRacing(Operation op);

    public override string ToString() => $"{base.ToString()}@{Resource}:{Type}";

    private static int ComputeStackTraceHash()
    {
        var frames = new StackTrace(fNeedFileInfo: false).GetFrames()
            .Where(frame => frame.GetMethod()?.DeclaringType is { } type && type.Assembly != typeof(RacingOperation).Assembly)
            .ToList();
        // The runtime optimizes code while it runs, so that the same place can look
        // different or be missing the next time. Rewritten code and debug builds stay as they are.
        var reliableFrames = frames.Where(frame => !IsOptimized(frame.GetMethod()!.DeclaringType!.Assembly)).ToList();
        unchecked
        {
            var hash = (int)2166136261;
            foreach (var frame in (reliableFrames.Count > 0 ? reliableFrames : frames).Take(2))
            {
                var method = frame.GetMethod()!;
                foreach (var c in $"{method.DeclaringType!.FullName}.{method.Name}:{frame.GetILOffset()}")
                {
                    hash = (hash ^ c) * 16777619;
                }
            }
            return hash;
        }
    }

    private static readonly ConditionalWeakTable<Assembly, object> OptimizedAssemblies = new();

    private static bool IsOptimized(Assembly assembly) => (bool)OptimizedAssemblies.GetValue(assembly,
        static a => a.GetCustomAttribute<DebuggableAttribute>() is not { IsJITOptimizerDisabled: true });
}

/// <summary>The thread is executing regular (non-synchronizing) code.</summary>
public sealed class RunningOperation : NonRacingOperation { }

/// <summary>The thread has been created but not scheduled for the first time yet.</summary>
public sealed class ThreadStartOperation : NonRacingOperation
{
    public int ParentIndex { get; }

    /// <summary>
    /// Whether the thread starts with a task. This matters to others, in contrast
    /// to the start of a thread: they can cancel the task until then.
    /// </summary>
    public bool StartsTask { get; internal set; }

    public ThreadStartOperation(int parentIndex) => ParentIndex = parentIndex;
}

/// <summary>The thread was unblocked and will resume its interrupted primitive.</summary>
public sealed class ThreadResumeOperation : NonRacingOperation
{
    public bool NoTimeout { get; }

    internal override int? Lock { get; }

    public ThreadResumeOperation(bool noTimeout) => NoTimeout = noTimeout;

    /// <summary>The thread has waited for this lock, or has to take it back.</summary>
    internal ThreadResumeOperation(bool noTimeout, LockContext @lock) : this(noTimeout) => Lock = @lock.ResourceInfo.Id;
}

/// <summary>A read or write to controlled shared memory.</summary>
public sealed class MemoryOperation : RacingOperation
{
    public MemoryOperation(int resource, MemoryOpType type) : base(resource, type) { }

    public override bool IsRacing(Operation op) =>
        op is MemoryOperation other &&
        other.Resource == Resource &&
        (Type == MemoryOpType.MemoryWrite || other.Type == MemoryOpType.MemoryWrite);
}

/// <summary>An operation that .NET does not support at the same time as some others.</summary>
internal interface IUnsafeOperation
{
    /// <summary>For reports.</summary>
    string Method { get; }

    /// <summary>Whether the result can be one that is not possible in any order.</summary>
    bool ConflictsWith(IUnsafeOperation other);

    /// <summary>What the two threads do, although they must not.</summary>
    string DescribeConflictWith(IUnsafeOperation other);

    /// <summary>What can happen then.</summary>
    string Consequences { get; }
}

/// <summary>What a method does with a collection.</summary>
public enum CollectionUse
{
    /// <summary>Others may change the collection meanwhile. Such as <c>Count</c>, which reads a single field.</summary>
    Peek,

    Read,

    /// <summary>Assigns an element through the indexer, which does not affect the others.</summary>
    SetItem,

    Write,
}

/// <summary>The thread is about to use a collection of .NET.</summary>
internal sealed class CollectionOperation : RacingOperation, IUnsafeOperation
{
    private readonly object _collection;
    private readonly CollectionType _type;
    private readonly object _used;
    private readonly CollectionUse _use;
    private readonly object? _key;
    private readonly bool _isThreadSafe;
    private readonly string _method;

    /// <param name="collection">The object that contains the elements.</param>
    /// <param name="used">What leads to it, such as an enumerator. Usually the same object.</param>
    /// <param name="use">What the method does with it.</param>
    /// <param name="key">Of the element that the indexer of a dictionary assigns.</param>
    /// <param name="method">For reports. A dot at the beginning stands for a method of <paramref name="used"/>.</param>
    /// <param name="runsOwnCode">Whether the method belongs to the test, which might use a lock.</param>
    public CollectionOperation(object collection, object used, CollectionUse use, object? key, string method, bool runsOwnCode)
        : base(ObjectIds.Of(collection),
            use is CollectionUse.Peek or CollectionUse.Read ? MemoryOpType.MemoryRead : MemoryOpType.MemoryWrite)
    {
        _collection = collection;
        _type = CollectionType.Of(collection);
        _used = used;
        _use = use;
        _key = key;
        _isThreadSafe = runsOwnCode || _type.IsThreadSafe;
        _method = method;
    }

    private Type UsedType => _used.GetType();

    public string Method
    {
        get
        {
            if (!_method.StartsWith('.'))
            {
                return _method;
            }
            // The classes of LINQ queries are internal, and differ between versions of .NET.
            var contract = UsedType.Namespace != "System.Linq" ? null
                : UsedType.GetInterfaces().FirstOrDefault(type =>
                    type.Name == (_method == ".MoveNext" ? typeof(IEnumerator<>) : typeof(IEnumerable<>)).Name);
            return TypeNames.Of(contract ?? UsedType) + _method;
        }
    }

    /// <summary>Whether it also affects other elements, which depends on what the collection contains by now.</summary>
    private bool ChangesCollection => _use == CollectionUse.Write ||
        (_use == CollectionUse.SetItem && !_type.IsList && !(_type.IsDictionary && ContainsKey()));

    public override bool IsRacing(Operation op) =>
        op is CollectionOperation other && other._collection == _collection &&
        (Type == MemoryOpType.MemoryWrite || other.Type == MemoryOpType.MemoryWrite);

    public bool ConflictsWith(IUnsafeOperation operation)
    {
        if (operation is not CollectionOperation other || other._collection != _collection ||
            _isThreadSafe || other._isThreadSafe || _use == CollectionUse.Peek || other._use == CollectionUse.Peek)
        {
            return false;
        }
        // These support readers besides a single writer.
        return _collection is Hashtable or BitArray
            ? ChangesCollection && other.ChangesCollection
            : ChangesCollection || other.ChangesCollection;
    }

    public string DescribeConflictWith(IUnsafeOperation operation)
    {
        // The other one can use an enumerator or a LINQ query, for example.
        var type = (ChangesCollection ? this : (CollectionOperation)operation).UsedType;
        return $"Two threads use the same {TypeNames.Of(type)} at the same time, although it is not thread-safe";
    }

    public string Consequences => "elements can get lost, and this call or a later one can fail or never return";

    private bool ContainsKey()
    {
        // The test may have its own comparer.
        using var engineScope = FrayRuntime.EnterEngine();
        try
        {
            return _key != null && _used is IDictionary dictionary && dictionary.Contains(_key);
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>The parts of an object that is not thread-safe, such as a stream.</summary>
[Flags]
internal enum ObjectParts
{
    None = 0,

    /// <summary>Its data or text. A connection writes there, but reads somewhere else.</summary>
    Content = 1,

    /// <summary>Where it goes on.</summary>
    Position = 2,

    /// <summary>Where the content is. That changes when it grows.</summary>
    Memory = 4,

    All = Content | Position | Memory,
}

/// <summary>What a method does with an object that is not thread-safe, unlike with a collection.</summary>
/// <param name="IsWrite">Whether it matters to others if this comes first.</param>
/// <param name="Needs">What nobody else may change until it returns.</param>
/// <param name="Changes">What nobody else may even look at until it returns.</param>
/// <param name="TakesTurns">Whether it waits for other methods with this property.</param>
internal readonly record struct ObjectUse(bool IsWrite, ObjectParts Needs = ObjectParts.None,
    ObjectParts Changes = ObjectParts.None, bool TakesTurns = false)
{
    public bool ConflictsWith(ObjectUse other) =>
        !(TakesTurns && other.TakesTurns) &&
        ((Changes & (other.Needs | other.Changes)) | (other.Changes & Needs)) != ObjectParts.None;
}

/// <summary>The thread is about to use a <c>StringBuilder</c>, a <c>Random</c> or a stream, for example.</summary>
internal sealed class UnsafeObjectOperation : RacingOperation, IUnsafeOperation
{
    private readonly object _object;
    private readonly object _used;
    private readonly ObjectUse _use;

    /// <param name="obj">The object that the method reads or changes in the end.</param>
    /// <param name="used">What leads to it, such as a <c>BinaryWriter</c>. Usually the same object.</param>
    /// <param name="use">What happens to it.</param>
    /// <param name="method">For reports.</param>
    public UnsafeObjectOperation(object obj, object used, ObjectUse use, string method)
        : base(ObjectIds.Of(obj), use.IsWrite ? MemoryOpType.MemoryWrite : MemoryOpType.MemoryRead)
    {
        _object = obj;
        _used = used;
        _use = use;
        Method = method;
    }

    public string Method { get; }

    public override bool IsRacing(Operation op) =>
        op is UnsafeObjectOperation other && other._object == _object &&
        (Type == MemoryOpType.MemoryWrite || other.Type == MemoryOpType.MemoryWrite);

    public bool ConflictsWith(IUnsafeOperation operation) =>
        operation is UnsafeObjectOperation other && other._object == _object && _use.ConflictsWith(other._use);

    public string DescribeConflictWith(IUnsafeOperation operation)
    {
        // Two threads that share a StringWriter do not know its StringBuilder.
        var used = UnsafeObjectType.ChainOf(((UnsafeObjectOperation)operation)._used).ToList();
        var shared = UnsafeObjectType.ChainOf(_used).FirstOrDefault(obj => used.Any(other => ReferenceEquals(obj, other))) ?? _object;
        return $"Two threads use the same {TypeNames.Of(shared.GetType())} at the same time, although it is not thread-safe";
    }

    public string Consequences => UnsafeObjectType.ConsequencesOf(_object);
}

/// <summary>The thread is about to acquire a lock.</summary>
public sealed class LockLockOperation : RacingOperation
{
    public string Name { get; }

    public LockLockOperation(object lockObject)
        : base(ObjectIds.Of(lockObject), MemoryOpType.MemoryWrite)
    {
        Name = lockObject.GetType().Name;
    }

    internal override int? Lock => Resource;

    public override bool IsRacing(Operation op) =>
        op is LockLockOperation other && other.Resource == Resource;

    public override string ToString() => $"{GetType().Name}@{Name}:{Type}";
}

/// <summary>The thread is about to wait on a monitor / condition / latch.</summary>
public sealed class ObjectWaitOperation : RacingOperation
{
    public ObjectWaitOperation(int resource) : base(resource, MemoryOpType.MemoryWrite) { }

    public override bool IsRacing(Operation op) =>
        op is ObjectWaitOperation other && other.Resource == Resource;
}

/// <summary>The thread is about to look at or to change something else that threads wait for, such as a task.</summary>
internal class ObjectOperation : RacingOperation
{
    private readonly int[] _otherResources;

    /// <param name="obj">The object.</param>
    /// <param name="type">What happens to it.</param>
    /// <param name="others">Other objects to which the same happens in the same step.</param>
    public ObjectOperation(object obj, MemoryOpType type, params object[] others) : base(ObjectIds.Of(obj), type) =>
        _otherResources = others.Length == 0 ? Array.Empty<int>() : Array.ConvertAll(others, ObjectIds.Of);

    private bool Affects(int resource) => Resource == resource || Array.IndexOf(_otherResources, resource) >= 0;

    public override bool IsRacing(Operation op) =>
        op is ObjectOperation other &&
        (other.Affects(Resource) || (_otherResources.Length > 0 && Array.Exists(_otherResources, other.Affects))) &&
        (Type == MemoryOpType.MemoryWrite || other.Type == MemoryOpType.MemoryWrite);
}

/// <summary>The thread is about to read from a channel that relies on there being a single reader.</summary>
internal sealed class SingleReaderOperation : ObjectOperation, IUnsafeOperation
{
    private readonly object _channel;
    private readonly Type _reader;
    private readonly string _method;

    public SingleReaderOperation(object channel, MemoryOpType type, Type reader, string method) : base(channel, type)
    {
        _channel = channel;
        _reader = reader;
        _method = method;
    }

    public string Method => $"{TypeNames.Of(_reader)}.{_method}";

    public bool ConflictsWith(IUnsafeOperation other) =>
        other is SingleReaderOperation reader && reader._channel == _channel;

    public string DescribeConflictWith(IUnsafeOperation other) =>
        "Two threads read from the same channel at the same time, although it was created with SingleReader = true";

    public string Consequences => "elements can get lost, and this call or a later one can fail or never return";
}

/// <summary>The thread is about to use wait handles, such as a mutex or an event.</summary>
internal sealed class HandleOperation : RacingOperation
{
    private readonly int[] _handles;

    public HandleOperation(IReadOnlyList<WaitHandleContext> handles)
        : base(handles[0].ResourceInfo.Id, MemoryOpType.MemoryWrite) =>
        _handles = handles.Select(handle => handle.ResourceInfo.Id).ToArray();

    public override bool IsRacing(Operation op) =>
        op is HandleOperation other && other._handles.Intersect(_handles).Any();
}

/// <summary>
/// Base class for the pending operation of a blocked thread. Knows how to
/// unblock the thread (timeout, interrupt, forced wakeup, resource available).
/// </summary>
public abstract class BlockedOperation : NonRacingOperation
{
    public const long NotTimed = -1;

    public virtual ResourceInfo ResourceInfo { get; }
    public long BlockedUntil { get; }

    protected BlockedOperation(ResourceInfo resourceInfo, long blockedUntil)
    {
        ResourceInfo = resourceInfo;
        BlockedUntil = blockedUntil;
    }

    public bool IsTimed => BlockedUntil != NotTimed;

    /// <summary>Whether the thread waits for the deadline, and not for something that should happen before.</summary>
    internal virtual bool IsPause => ResourceInfo.Type == ResourceType.Sleep;

    /// <summary>Whether the thread can go on as soon as nobody else has a certain lock.</summary>
    internal virtual bool IsForLock => ResourceInfo.Type is ResourceType.Lock or ResourceType.ReaderWriterLock;

    /// <summary>Unblocks the given thread that is blocked on this operation.</summary>
    public abstract void Unblock(ThreadContext thread, InterruptionType type);
}

/// <summary>Blocked acquiring a lock, semaphore, or similar acquirable resource.</summary>
public sealed class LockBlocked : BlockedOperation
{
    private readonly IInterruptibleContext _context;

    public LockBlocked(long blockedUntil, Acquirable acquirable)
        : base(acquirable.ResourceInfo, blockedUntil)
    {
        _context = (IInterruptibleContext)acquirable;
    }

    public override void Unblock(ThreadContext thread, InterruptionType type) =>
        _context.UnblockThread(thread, type);
}

/// <summary>Blocked in a monitor wait (<see cref="Fray.FrayMonitor"/>).</summary>
public sealed class ObjectWaitBlocked : BlockedOperation
{
    public ObjectNotifyContext ObjectContext { get; }

    public ObjectWaitBlocked(ObjectNotifyContext objectContext, long blockedUntil)
        : base(new ResourceInfo(objectContext.LockContext.ResourceInfo.Id, ResourceType.Condition), blockedUntil)
    {
        ObjectContext = objectContext;
    }

    public override void Unblock(ThreadContext thread, InterruptionType type) =>
        ObjectContext.UnblockThread(thread, type);
}

/// <summary>Woken from a monitor wait, but still waiting to reacquire the lock.</summary>
public sealed class ObjectWakeBlocked : BlockedOperation
{
    public ObjectNotifyContext ObjectContext { get; }
    public bool NoTimeout { get; }

    internal override bool IsForLock => true;

    internal override int? Lock => ObjectContext.LockContext.ResourceInfo.Id;

    public ObjectWakeBlocked(ObjectNotifyContext objectContext, bool noTimeout)
        : base(new ResourceInfo(objectContext.LockContext.ResourceInfo.Id, ResourceType.Condition), NotTimed)
    {
        ObjectContext = objectContext;
        NoTimeout = noTimeout;
    }

    public override void Unblock(ThreadContext thread, InterruptionType type)
    {
        // Only a forced wakeup (deadlock recovery / wind-down) may resume the
        // thread before the lock is reacquirable; the resume path retries.
        if (type == InterruptionType.Force)
        {
            ObjectContext.LockContext.WakingThreads.Remove(thread.Index);
            thread.PendingOperation = new ThreadResumeOperation(NoTimeout, ObjectContext.LockContext);
            thread.State = FrayThreadState.Runnable;
        }
    }
}

/// <summary>Blocked in a condition await (<see cref="Fray.FrayCondition"/>).</summary>
public sealed class ConditionAwaitBlocked : BlockedOperation
{
    public ConditionSignalContext ConditionContext { get; }
    public bool CanInterrupt { get; }

    public ConditionAwaitBlocked(ConditionSignalContext conditionContext, bool canInterrupt, long blockedUntil)
        : base(new ResourceInfo(conditionContext.ResourceId, ResourceType.Condition), blockedUntil)
    {
        ConditionContext = conditionContext;
        CanInterrupt = canInterrupt;
    }

    public override void Unblock(ThreadContext thread, InterruptionType type) =>
        ConditionContext.UnblockThread(thread, type);
}

/// <summary>Woken from a condition await, but still waiting to reacquire the lock.</summary>
public sealed class ConditionWakeBlocked : BlockedOperation
{
    public ConditionSignalContext ConditionContext { get; }
    public bool NoTimeout { get; }

    internal override bool IsForLock => true;

    internal override int? Lock => ConditionContext.LockContext.ResourceInfo.Id;

    public ConditionWakeBlocked(ConditionSignalContext conditionContext, bool noTimeout)
        : base(new ResourceInfo(conditionContext.ResourceId, ResourceType.Condition), NotTimed)
    {
        ConditionContext = conditionContext;
        NoTimeout = noTimeout;
    }

    public override void Unblock(ThreadContext thread, InterruptionType type)
    {
        if (type == InterruptionType.Force)
        {
            ConditionContext.LockContext.WakingThreads.Remove(thread.Index);
            thread.PendingOperation = new ThreadResumeOperation(NoTimeout, ConditionContext.LockContext);
            thread.State = FrayThreadState.Runnable;
        }
    }
}

/// <summary>Blocked in a wait for handles, such as a mutex or an event.</summary>
internal sealed class HandleWaitBlocked : BlockedOperation
{
    private readonly HandleWait _wait;

    public override ResourceInfo ResourceInfo => _wait.ResourceInfo;

    internal override bool IsPause => _wait.IsPause;

    public HandleWaitBlocked(HandleWait wait, long blockedUntil) : base(wait.ResourceInfo, blockedUntil) =>
        _wait = wait;

    public override void Unblock(ThreadContext thread, InterruptionType type)
    {
        if (type != InterruptionType.Interrupt || !_wait.IgnoresInterrupts)
        {
            _wait.Resume(noTimeout: type != InterruptionType.Timeout);
        }
    }
}

/// <summary>Blocked in code that Fray does not know, such as that of a library (see <see cref="Absences"/>).</summary>
internal sealed class LibraryWaitBlocked : BlockedOperation
{
    public LibraryWaitBlocked() : base(new ResourceInfo(0, ResourceType.Unknown), NotTimed) { }

    /// <summary>Most likely, it waits for that.</summary>
    internal override bool IsForLock => true;

    public override void Unblock(ThreadContext thread, InterruptionType type)
    {
        // Only its own code can come back.
    }
}

/// <summary>Blocked in <see cref="RunContext.WaitUntil"/>.</summary>
internal sealed class WaitBlocked : BlockedOperation
{
    private readonly ObjectOperation _retry;
    private readonly Interrupts _interrupts;

    public object Resource { get; }

    public WaitBlocked(object resource, ResourceType type, long blockedUntil, Interrupts interrupts)
        : base(new ResourceInfo(ObjectIds.Of(resource), type), blockedUntil)
    {
        Resource = resource;
        _interrupts = interrupts;
        _retry = new ObjectOperation(resource, MemoryOpType.MemoryWrite);
    }

    public override void Unblock(ThreadContext thread, InterruptionType type)
    {
        if (type == InterruptionType.Interrupt && _interrupts == Interrupts.None)
        {
            return;
        }
        // Another thread may still be faster.
        thread.PendingOperation = _retry;
        thread.State = FrayThreadState.Runnable;
    }
}
