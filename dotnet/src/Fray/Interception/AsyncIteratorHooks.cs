using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Called by the IL rewriter where an async iterator has an item or ends: it completes
/// the value task that <c>MoveNextAsync()</c> or <c>DisposeAsync()</c> has returned.
/// </summary>
public static class AsyncIteratorHooks
{
    /// <summary>Those whose caller already has the value task and may look at it.</summary>
    private static readonly ConditionalWeakTable<object, object> Suspended = new();

    internal static void OnSuspension(RunContext runContext, object iterator)
    {
        if (Suspended.TryAdd(iterator, iterator))
        {
            runContext.ForeignTasks.AddOwn(iterator);
        }
    }

    internal static bool IsSuspended(object iterator) => Suspended.TryGetValue(iterator, out _);

    public static void SetResult(ref ManualResetValueTaskSourceCore<bool> promise, bool result, object iterator)
    {
        BeforeCompletion(iterator, hasEnded: !result);
        promise.SetResult(result);
    }

    public static void SetException(ref ManualResetValueTaskSourceCore<bool> promise, Exception exception, object iterator)
    {
        BeforeCompletion(iterator, hasEnded: true);
        promise.SetException(exception);
    }

    private static void BeforeCompletion(object iterator, bool hasEnded)
    {
        // Others may notice that there is no item yet, even after the last operation of the iterator.
        if (Suspended.Remove(iterator) || hasEnded)
        {
            OnSharedUse(iterator);
        }
    }

    /// <summary>
    /// Every loop over the same async iterator gets an object of its own, with one exception: once a
    /// loop is at the end, but not over yet, the compiler already uses its object for the next loop
    /// that the thread starts that has created the iterator.
    /// </summary>
    internal static void OnSharedUse(object iterator) =>
        FrayRuntime.ControlledContext()?.BeforeObjectOperation(iterator, MemoryOpType.MemoryWrite);
}
