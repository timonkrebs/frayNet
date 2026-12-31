using Fray.Core.Randomness;

namespace Fray.Core;

/// <summary>Why somebody waits for a time to come, or why time itself waits.</summary>
internal enum WaitKind
{
    /// <summary>Something else may not happen in time.</summary>
    Timeout,

    /// <summary>Somebody wants to wait until then.</summary>
    Pause,

    /// <summary>
    /// Fray cannot tell which of both it is. Loops look at the token that is canceled then, for example, or the
    /// timer was put off before.
    /// </summary>
    Unclear,

    /// <summary>Code still does something because time has passed before.</summary>
    Reaction,
}

/// <summary>How many steps others can do until time passes, although they still work.</summary>
/// <param name="Pause">For a thread that sleeps, or for a timer.</param>
/// <param name="Unclear">For anything that may be a pause or a timeout, and for clocks that are looked at again and again.</param>
/// <param name="Timeout">
/// For a timeout, but only if it keeps one of the others from coming to its end. They may still be working on
/// what the timeout is for.
/// </param>
/// <param name="Reaction">For all together who do something because time has passed.</param>
/// <param name="Turn">For a thread that could run, but does not get its turn. After that, it does.</param>
public sealed record StepLimits(int Pause, int Unclear, int Timeout, int Reaction, int Turn)
{
    internal int For(WaitKind kind) => kind switch
    {
        WaitKind.Pause => Pause,
        WaitKind.Unclear => Unclear,
        WaitKind.Reaction => Reaction,
        _ => Timeout,
    };

    /// <summary>
    /// What counts from now on because they have not stopped working by then. No matter how often this happens, all
    /// of them together are not many more.
    /// </summary>
    internal StepLimits Lower(WaitKind kind, int min)
    {
        var limit = Math.Max(Math.Min(min, For(kind)), For(kind) / 4);
        return kind switch
        {
            WaitKind.Pause => this with { Pause = limit },
            WaitKind.Unclear => this with { Unclear = limit },
            WaitKind.Reaction => this with { Reaction = limit },
            _ => this with { Timeout = limit },
        };
    }
}

/// <summary>
/// How long an execution waits for what may never happen. If that was in vain, the next ones of the same run
/// are less patient.
/// </summary>
internal sealed class Patience
{
    private const double MaxMilliseconds = 50;
    private const double MinMilliseconds = 5;

    /// <summary>
    /// Some tests sleep to give others the time to finish. This goes well in reality, no matter how
    /// much these have to do.
    /// </summary>
    private const int MaxSteps = 50_000;
    private const int MinSteps = 1000;

    public Patience(FrayConfiguration config)
    {
        // An execution that has too many steps does not get to its end.
        var steps = config.MaxScheduledSteps >= 1 ? Math.Min(MaxSteps, config.MaxScheduledSteps / 2) : MaxSteps;
        Steps = new StepLimits(steps, steps, steps + steps / 5, steps / 5, steps / 5);
    }

    /// <summary>
    /// For all the tasks together that may not matter to an execution, such as a server that waits for
    /// its clients.
    /// </summary>
    public double Milliseconds { get; private set; } = MaxMilliseconds;

    /// <summary>
    /// Time does not pass while threads work. But maybe they never stop until the time has come for
    /// another one to tell them to.
    /// </summary>
    private StepLimits Steps { get; set; }

    /// <summary>What counts for the next execution. A replay waits for as long as the original.</summary>
    public StepLimits LimitsFor(IRandomness randomness) =>
        randomness is ControlledRandom recording ? recording.Limits ??= Steps : Steps;

    public void Renew() => Milliseconds = MaxMilliseconds;

    public void Lose() => Milliseconds = Math.Max(MinMilliseconds, Milliseconds / 2);

    public void LoseSteps(WaitKind kind) => Steps = Steps.Lower(kind, MinSteps);
}
