using System.Runtime.ExceptionServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Fray ends a thread with an exception. Code that treats it like any other, for example
/// in a loop that logs all of them and goes on, would keep the thread alive forever. The
/// same goes for whoever calls async methods in a loop, but never looks at their tasks,
/// which is where the compiler puts the exceptions.
/// </summary>
public static class CatchHooks
{
    /// <summary>
    /// Called at the start of each handler in rewritten code that catches any exception
    /// and does not just throw it again.
    /// </summary>
    public static void OnCatch(object exception)
    {
        if (exception is TargetTerminateException termination)
        {
            ExceptionDispatchInfo.Throw(termination);
        }
    }
}
