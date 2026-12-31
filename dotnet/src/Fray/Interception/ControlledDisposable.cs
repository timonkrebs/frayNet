using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Fray.Interception;

/// <summary>
/// Replacement for <see cref="IDisposable.Dispose"/>, used by the IL rewriter. A using
/// block, for example, calls the method of the interface, not that of the class.
/// </summary>
[Replaces(typeof(IDisposable))]
public static class ControlledDisposable
{
    public static void Dispose(IDisposable disposable)
    {
        switch (disposable)
        {
            case Timer timer:
                ControlledTimer.Dispose(timer);
                break;
            case CancellationTokenSource source:
                ControlledCancellationTokenSource.Dispose(source);
                break;
            case CancellationTokenRegistration registration:
                ControlledCancellationTokenRegistration.Dispose(ref registration);
                break;
            case Barrier barrier:
                ControlledBarrier.Dispose(barrier);
                break;
            case ReaderWriterLockSlim rwLock:
                ControlledReaderWriterLockSlim.Dispose(rwLock);
                break;
            case Component component:
                ControlledComponent.Dispose(component);
                break;
            default:
                LibraryCode.Dispose(disposable);
                break;
        }
    }
}

/// <summary>Replacement for <see cref="IAsyncDisposable.DisposeAsync"/>, used by the IL rewriter.</summary>
[Replaces(typeof(IAsyncDisposable))]
public static class ControlledAsyncDisposable
{
    public static ValueTask DisposeAsync(IAsyncDisposable disposable)
    {
        switch (disposable)
        {
            case Timer timer:
                return ControlledTimer.DisposeAsync(timer);
            case CancellationTokenRegistration registration:
                return ControlledCancellationTokenRegistration.DisposeAsync(ref registration);
            case IAsyncStateMachine:
                AsyncIteratorHooks.OnSharedUse(disposable);
                break;
        }
        return TaskHooks.OnValueTask(LibraryCode.DisposeAsync(disposable));
    }
}

/// <summary>
/// Replacement for <see cref="ConfiguredAsyncDisposable.DisposeAsync"/>, used by the IL
/// rewriter: the end of <c>await using (x.ConfigureAwait(false))</c>.
/// </summary>
[Replaces(typeof(ConfiguredAsyncDisposable))]
public static class ControlledConfiguredAsyncDisposable
{
    public static ConfiguredValueTaskAwaitable DisposeAsync(ref ConfiguredAsyncDisposable disposable)
    {
        var end = ControlledAsyncDisposable.DisposeAsync(Source(ref disposable));
        return ControlledValueTask.ConfigureAwait(ref end, ContinueOnCapturedContext(ref disposable));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_source")]
    private static extern ref IAsyncDisposable Source(ref ConfiguredAsyncDisposable disposable);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_continueOnCapturedContext")]
    private static extern ref bool ContinueOnCapturedContext(ref ConfiguredAsyncDisposable disposable);
}
