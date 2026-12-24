using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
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

    internal static void OnSuspension(object iterator) => Suspended.TryAdd(iterator, iterator);

    public static void SetResult(ref ManualResetValueTaskSourceCore<bool> promise, bool result, object iterator)
    {
        BeforeCompletion(iterator);
        promise.SetResult(result);
    }

    public static void SetException(ref ManualResetValueTaskSourceCore<bool> promise, Exception exception, object iterator)
    {
        if (exception is TargetTerminateException)
        {
            // Fray is ending this thread, not just the iterator.
            ExceptionDispatchInfo.Throw(exception);
        }
        BeforeCompletion(iterator);
        promise.SetException(exception);
    }

    /// <summary>Others may notice that there is no item yet, even after the last operation of the iterator.</summary>
    private static void BeforeCompletion(object iterator)
    {
        if (Suspended.Remove(iterator))
        {
            FrayRuntime.ControlledContext()?.BeforeObjectOperation(iterator, MemoryOpType.MemoryWrite);
        }
    }
}
