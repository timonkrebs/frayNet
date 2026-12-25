namespace Fray.Core;

/// <summary>
/// Thrown into controlled threads to unwind them once the current execution
/// should stop (a bug was found, or the main thread exited and the
/// configuration requests aborting the remaining threads).
///
/// Mirrors <c>org.pastalab.fray.runtime.TargetTerminateException</c>.
/// </summary>
public class TargetTerminateException : Exception
{
    public TargetTerminateException() : base("Fray terminated the execution of this thread.") { }

    public TargetTerminateException(string message) : base(message) { }
}

/// <summary>All controlled threads are blocked and none can make progress.</summary>
public sealed class DeadlockException : TargetTerminateException
{
    public DeadlockException() : base("Deadlock detected: all threads are blocked.") { }
}

/// <summary>The execution exceeded <see cref="FrayConfiguration.MaxScheduledSteps"/>.</summary>
public sealed class LivenessException : TargetTerminateException
{
    public LivenessException(int maxScheduledSteps) : base(
        $"The iteration did not finish within {maxScheduledSteps} scheduling steps: it is stuck in an endless " +
        "loop, waits for something that Fray does not control, or needs a higher MaxScheduledSteps.") { }
}

/// <summary>
/// Two threads use a collection, or something like a <c>StringBuilder</c> or a stream, at the
/// same time that does not support this (see <see cref="FrayConfiguration.AllowCollectionRaces"/>).
/// </summary>
public sealed class CollectionRaceException : Exception
{
    internal CollectionRaceException(string message, string stackTrace) : base(message) => StackTrace = stackTrace;

    /// <summary>Where the second thread is. The report also shows where the first one is.</summary>
    public override string StackTrace { get; }
}

/// <summary>
/// Code of the test ran on threads that Fray does not control (see
/// <see cref="FrayConfiguration.AllowUncontrolledThreads"/>).
/// </summary>
public sealed class UncontrolledThreadException : Exception
{
    public UncontrolledThreadException(string message) : base(message) { }
}

/// <summary>An internal invariant of the Fray engine was violated.</summary>
public sealed class FrayInternalException : Exception
{
    public FrayInternalException(string message) : base(message) { }
}
