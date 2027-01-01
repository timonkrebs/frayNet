namespace Fray.Core;

/// <summary>
/// How long to wait for something that may never happen because somebody else has to do something first. If that was in
/// vain, it is less the next time.
/// </summary>
internal sealed class LearnedPatience
{
    /// <summary>After it has been worth it again and again, it takes more than one exception until it is less.</summary>
    private const double Reserve = 32;

    private readonly double _minMs;
    private readonly double _factor;
    private double _milliseconds;

    /// <param name="factor">How much one case counts.</param>
    public LearnedPatience(double maxMs, double minMs, double factor = 4)
    {
        MaxMilliseconds = _milliseconds = maxMs;
        _minMs = minMs;
        _factor = factor;
    }

    public double MaxMilliseconds { get; }

    public double Milliseconds => Math.Min(MaxMilliseconds, _milliseconds);

    /// <summary>Whether the latest time was in vain.</summary>
    public bool HasLost => _milliseconds < MaxMilliseconds;

    public void Lose() => _milliseconds = Math.Max(_minMs, _milliseconds / _factor);

    /// <summary>
    /// It was worth it, or at least it looked like that. In contrast to <see cref="Renew()"/>, this is not more than one case
    /// among others.
    /// </summary>
    public void Win() => _milliseconds = Math.Min(Reserve * MaxMilliseconds, _milliseconds * _factor);

    public void Renew() => _milliseconds = MaxMilliseconds;

    /// <summary>The same if it only takes so long.</summary>
    public void Renew(double milliseconds) =>
        _milliseconds = Math.Min(MaxMilliseconds, Math.Max(Milliseconds, 4 * milliseconds));
}
