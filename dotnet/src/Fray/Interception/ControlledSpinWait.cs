using System.Runtime.CompilerServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="SpinWait"/> that wait, used by the IL rewriter. Whoever calls them
/// has nothing to do until another thread has done something, or until some time has passed.
/// </summary>
[Replaces(typeof(SpinWait))]
public static class ControlledSpinWait
{
    /// <summary>From then on, .NET lets other threads run.</summary>
    private const int YieldThreshold = 10;

    /// <summary>From then on, it sleeps for a millisecond every time.</summary>
    private const int DefaultSleepThreshold = 20;

    /// <summary>Between the two, it sleeps for no time in every fifth round in which it does not only spin.</summary>
    private const int RoundsPerSleep = 10;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_count")]
    private static extern ref int CountOf(ref SpinWait spinner);

    public static void SpinOnce(ref SpinWait spinner)
    {
        if (FrayRuntime.ControlledContext() is { } runContext)
        {
            SpinOnce(runContext, ref spinner, DefaultSleepThreshold);
        }
        else
        {
            spinner.SpinOnce();
        }
    }

    public static void SpinOnce(ref SpinWait spinner, int sleep1Threshold)
    {
        if (sleep1Threshold >= Timeout.Infinite && FrayRuntime.ControlledContext() is { } runContext)
        {
            SpinOnce(runContext, ref spinner, sleep1Threshold);
        }
        else
        {
            spinner.SpinOnce(sleep1Threshold);
        }
    }

    private static void SpinOnce(RunContext runContext, ref SpinWait spinner, int sleepThreshold)
    {
        ref var count = ref CountOf(ref spinner);
        var neverSleeps = sleepThreshold == Timeout.Infinite;
        var isSlow = count >= Math.Max(neverSleeps ? DefaultSleepThreshold : sleepThreshold, YieldThreshold);
        // It is too fast for a millisecond at first. Lock-free code does not get any further than that. Without the sleep,
        // .NET does not get any faster.
        Pause(runContext, isSlow ? 1 : 0, count, sleeps: isSlow && !neverSleeps);
        count = count == int.MaxValue ? YieldThreshold : count + 1;
    }

    /// <param name="runContext">The execution.</param>
    /// <param name="milliseconds">How much time passes.</param>
    /// <param name="count">How many rounds there were before this one.</param>
    /// <param name="sleeps">Whether it sleeps for a millisecond.</param>
    private static void Pause(RunContext runContext, int milliseconds, int count, bool sleeps)
    {
        using var call = RunContext.BeginCall();
        runContext.Yield(milliseconds);
        // An interrupt ends the sleep, but not the rest.
        if (sleeps || (count >= YieldThreshold && (count - YieldThreshold) % RoundsPerSleep == RoundsPerSleep - 2))
        {
            FrayRuntime.CurrentThreadContext!.CheckInterrupt();
        }
    }

    public static void SpinUntil(Func<bool> condition) => SpinUntil(condition, Timeout.Infinite);

    public static bool SpinUntil(Func<bool> condition, TimeSpan timeout) =>
        (long)timeout.TotalMilliseconds is >= Timeout.Infinite and <= int.MaxValue and var milliseconds
            ? SpinUntil(condition, (int)milliseconds)
            : SpinWait.SpinUntil(condition, timeout); // Throws.

    public static bool SpinUntil(Func<bool> condition, int millisecondsTimeout)
    {
        if (condition == null || millisecondsTimeout < Timeout.Infinite ||
            FrayRuntime.ControlledContext() is not { } runContext)
        {
            return SpinWait.SpinUntil(condition!, millisecondsTimeout);
        }
        if (millisecondsTimeout == 0)
        {
            return runContext.Polled(LibraryCode.Call(condition));
        }
        try
        {
            return SpinUntil(runContext, condition, millisecondsTimeout);
        }
        finally
        {
            runContext.StopPolling();
        }
    }

    private static bool SpinUntil(RunContext runContext, Func<bool> condition, int millisecondsTimeout)
    {
        using var limit = runContext.LimitWait(millisecondsTimeout);
        long waited = 0;
        for (var round = 1; !LibraryCode.Call(condition); round++)
        {
            var time = round > DefaultSleepThreshold ? Clock.PollTimeOf(round - DefaultSleepThreshold) : 0;
            Pause(runContext, time, round - 1, sleeps: round > DefaultSleepThreshold);
            waited += runContext.CanTimePass ? 0 : time;
            if (runContext.HasPassed(limit.Deadline) || (waited > millisecondsTimeout && millisecondsTimeout >= 0))
            {
                // Like .NET, even if the condition is true by now.
                return false;
            }
        }
        return true;
    }
}
