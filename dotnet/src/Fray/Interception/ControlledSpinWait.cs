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
            // Without the sleep, .NET does not get any faster.
            SpinOnce(runContext, ref spinner, sleep1Threshold == Timeout.Infinite ? DefaultSleepThreshold : sleep1Threshold);
        }
        else
        {
            spinner.SpinOnce(sleep1Threshold);
        }
    }

    private static void SpinOnce(RunContext runContext, ref SpinWait spinner, int sleepThreshold)
    {
        ref var count = ref CountOf(ref spinner);
        // It is too fast for a millisecond at first. Lock-free code does not get any further than that.
        runContext.Yield(count >= Math.Max(sleepThreshold, YieldThreshold) ? 1 : 0);
        count = count == int.MaxValue ? YieldThreshold : count + 1;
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
        using var limit = runContext.LimitWait(millisecondsTimeout);
        for (var round = 1; !condition(); round++)
        {
            if (millisecondsTimeout == 0)
            {
                return false;
            }
            runContext.Yield(round > DefaultSleepThreshold ? Clock.PollTimeOf(round - DefaultSleepThreshold) : 0);
            if (runContext.HasPassed(limit.Deadline))
            {
                // Like .NET, even if the condition is true by now.
                return false;
            }
        }
        return true;
    }
}
