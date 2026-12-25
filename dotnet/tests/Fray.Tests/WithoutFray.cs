using System.Runtime.ExceptionServices;
using Xunit;

namespace Fray.Tests;

/// <summary>Runs rewritten code outside of Fray, where it has to behave the same.</summary>
internal static class WithoutFray
{
    /// <param name="target">Runs on a thread of its own. Otherwise, whatever it awaits
    /// continues on the threads of xUnit, which may all be busy with other tests.</param>
    public static void Run(Action target)
    {
        Exception? exception = null;
        var thread = new Thread(() => exception = Record.Exception(target)) { IsBackground = true };
        thread.Start();
        // There is no watchdog here, and .NET 11.0.1 itself rarely misses that a token is canceled.
        Assert.True(thread.Join(TimeSpan.FromMinutes(2)), "It did not finish outside of Fray.");
        if (exception != null)
        {
            ExceptionDispatchInfo.Throw(exception);
        }
    }
}
