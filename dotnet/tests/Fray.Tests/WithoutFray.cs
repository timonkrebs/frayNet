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
        // There is no watchdog here.
        Assert.True(thread.Join(TimeSpan.FromMinutes(2)), "It did not finish outside of Fray.");
        if (exception != null)
        {
            ExceptionDispatchInfo.Throw(exception);
        }
    }

    /// <summary>
    /// For code that depends on whether a thread waits. Nobody can tell for sure that it does, so the
    /// code gets a time in milliseconds after which it assumes that. If it fails, it can try again with
    /// more patience. That also helps if threads have to be on time and the machine has too much to do.
    /// </summary>
    public static void Run(Action<int> target)
    {
        for (var patience = 20; ; patience *= 10)
        {
            try
            {
                Run(() => target(patience));
                return;
            }
            catch (Exception) when (patience < 1_000)
            {
            }
        }
    }

    /// <summary>For code that gives up after some time, although it hardly takes any if the machine has not too much to do.</summary>
    public static void RunWithTimeouts(Action target) => Run((int _) => target());

    /// <summary>
    /// The code gets a method that returns once a thread waits. If a token is canceled right before,
    /// .NET 11.0.1 can miss it: an event, and whatever is built on it, like a task or a countdown, then
    /// keeps on waiting.
    /// </summary>
    public static void Run(Action<Action<Thread>> target) => Run(patience => target(thread =>
    {
        SpinWait.SpinUntil(() => thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin));
        // Before it really waits, it may already have slept for a moment.
        Thread.Sleep(patience);
    }));
}
