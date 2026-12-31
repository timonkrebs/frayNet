namespace Fray.Core;

/// <summary>
/// How long to wait for something that may never happen because somebody else has to do something first. If that was in
/// vain, it is less the next time.
/// </summary>
internal sealed class LearnedPatience
{
    private readonly double _minMs;

    public LearnedPatience(double maxMs, double minMs)
    {
        MaxMilliseconds = Milliseconds = maxMs;
        _minMs = minMs;
    }

    public double MaxMilliseconds { get; }

    public double Milliseconds { get; private set; }

    /// <summary>Whether the latest time was in vain.</summary>
    public bool HasLost => Milliseconds < MaxMilliseconds;

    public void Lose() => Milliseconds = Math.Max(_minMs, Milliseconds / 4);

    public void Renew() => Milliseconds = MaxMilliseconds;

    /// <summary>The same if it only takes so long.</summary>
    public void Renew(double milliseconds) =>
        Milliseconds = Math.Min(MaxMilliseconds, Math.Max(Milliseconds, 4 * milliseconds));
}
