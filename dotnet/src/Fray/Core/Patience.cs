namespace Fray.Core;

/// <summary>What a deadline is for.</summary>
internal enum DeadlineKind
{
    /// <summary>Something else may not happen in time.</summary>
    Timeout,

    /// <summary>Somebody wants to wait until then.</summary>
    Pause,

    /// <summary>Loops run until then.</summary>
    EndOfLoops,
}

/// <summary>How many steps others can do until time passes, although they still work.</summary>
/// <param name="Pause">For a thread that sleeps, or for a timer.</param>
/// <param name="EndOfLoops">For a cancellation token or a clock that loops look at again and again.</param>
/// <param name="Timeout">
/// For a timeout, but only if it keeps one of the others from coming to its end. They may still be working on
/// what the timeout is for.
/// </param>
public sealed record StepLimits(int Pause, int EndOfLoops, int Timeout)
{
    internal int For(DeadlineKind kind) => kind switch
    {
        DeadlineKind.Pause => Pause,
        DeadlineKind.EndOfLoops => EndOfLoops,
        _ => Timeout,
    };

    /// <summary>
    /// What counts from now on because they have not stopped working by then. No matter how often this happens, all
    /// of them together are not many more.
    /// </summary>
    internal StepLimits Lower(DeadlineKind kind, int min)
    {
        var limit = Math.Max(Math.Min(min, For(kind)), For(kind) / 4);
        return kind switch
        {
            DeadlineKind.Pause => this with { Pause = limit },
            DeadlineKind.EndOfLoops => this with { EndOfLoops = limit },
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
        Steps = new StepLimits(steps, steps, steps + steps / 5);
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
    public StepLimits Steps { get; private set; }

    public void Renew() => Milliseconds = MaxMilliseconds;

    public void Lose() => Milliseconds = Math.Max(MinMilliseconds, Milliseconds / 2);

    public void LoseSteps(DeadlineKind kind) => Steps = Steps.Lower(kind, MinSteps);
}
