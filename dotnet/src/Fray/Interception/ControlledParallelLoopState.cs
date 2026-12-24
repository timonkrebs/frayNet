using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="ParallelLoopState"/>, used by the IL
/// rewriter (see <see cref="ParallelLoop.State"/>).
/// </summary>
[Replaces(typeof(ParallelLoopState))]
public static class ControlledParallelLoopState
{
    /// <summary>Null if .NET runs the loop. Otherwise this is a scheduling point.</summary>
    private static ParallelLoop.State? BeforeReading(ParallelLoopState loopState)
    {
        var state = ParallelLoop.State.Of(loopState);
        state?.Loop.BeforeOperation(MemoryOpType.MemoryRead);
        return state;
    }

    /// <summary>A body may ask until the answer changes.</summary>
    private static bool Polled(bool answer) => FrayRuntime.ControlledContext()?.Polled(answer) ?? answer;

    public static bool GetShouldExitCurrentIteration(ParallelLoopState loopState) =>
        BeforeReading(loopState) is { } state
            ? Polled(state.Loop.HasEndedBefore(state.Iteration))
            : loopState.ShouldExitCurrentIteration;

    public static bool GetIsStopped(ParallelLoopState loopState) =>
        BeforeReading(loopState) is { } state ? Polled(state.Loop.IsStopped) : loopState.IsStopped;

    public static bool GetIsExceptional(ParallelLoopState loopState) =>
        BeforeReading(loopState) is { } state ? Polled(state.Loop.HasFailed) : loopState.IsExceptional;

    public static long? GetLowestBreakIteration(ParallelLoopState loopState)
    {
        if (BeforeReading(loopState) is not { } state)
        {
            return loopState.LowestBreakIteration;
        }
        Polled(state.Loop.LowestBreakIteration != null);
        return state.Loop.LowestBreakIteration;
    }

    public static void Stop(ParallelLoopState loopState)
    {
        if (ParallelLoop.State.Of(loopState) is { } state)
        {
            state.Loop.Stop();
        }
        else
        {
            loopState.Stop();
        }
    }

    public static void Break(ParallelLoopState loopState)
    {
        if (ParallelLoop.State.Of(loopState) is { } state)
        {
            state.Loop.Break(state.Iteration);
        }
        else
        {
            loopState.Break();
        }
    }
}
