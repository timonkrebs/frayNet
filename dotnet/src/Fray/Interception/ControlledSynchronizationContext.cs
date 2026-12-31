namespace Fray.Interception;

/// <summary>Replacement for <see cref="SynchronizationContext.Post"/>, used by the IL rewriter.</summary>
[Replaces(typeof(SynchronizationContext))]
public static class ControlledSynchronizationContext
{
    public static void Post(SynchronizationContext context, SendOrPostCallback d, object? state)
    {
        // Every other context decides itself where the callback runs.
        if (new Action<SendOrPostCallback, object?>(context.Post).Method.DeclaringType == typeof(SynchronizationContext))
        {
            BasePost(context, d, state);
        }
        else
        {
            LibraryCode.Call(context.Post, d, state);
        }
    }

    /// <summary>For <c>base.Post()</c>. It uses the thread pool, as in .NET.</summary>
    public static void BasePost(SynchronizationContext context, SendOrPostCallback d, object? state) =>
        ControlledThreadPool.QueueUserWorkItem(_ => LibraryCode.Call(d.Invoke, state));
}
