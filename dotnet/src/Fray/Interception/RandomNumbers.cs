using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Random numbers for code that does not choose a seed. They depend on what Fray draws and
/// records for every iteration, so a replay gets the same ones again.
/// </summary>
internal static class RandomNumbers
{
    /// <summary>
    /// Null if the numbers have to come from .NET. A static constructor, for example, only runs once
    /// in a process: if it took a recorded number, the others would no longer fit in a replay.
    /// </summary>
    internal static RunContext? CurrentRun =>
        FrayRuntime.ContextOfCallback() is { } runContext && FrayRuntime.CurrentThreadContext!.StaticConstructorDepth == 0
            ? runContext
            : null;

    /// <summary>For everything that all threads share, such as <see cref="Random.Shared"/>.</summary>
    internal static Random? Shared => CurrentRun == null ? null : SharedRandom.Instance;

    /// <summary>
    /// What <paramref name="source"/> gets its numbers from in this iteration. It may have been there
    /// before, for example in a static field, and still has to begin anew.
    /// </summary>
    internal static Random? Of(object source)
    {
        using var call = RunContext.BeginCall();
        return CurrentRun is { } runContext
            ? runContext.StateOf(source, () => new Random(runContext.Randomness.NextInt()))
            : null;
    }
}
