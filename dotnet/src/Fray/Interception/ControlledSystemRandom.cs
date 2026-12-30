namespace Fray.Interception;

/// <summary>Replacements for the members of <see cref="Random"/> that do not have a seed, used by the IL rewriter.</summary>
[Replaces(typeof(Random))]
public static class ControlledSystemRandom
{
    public static Random Create() => new UnseededRandom(new Random());

    public static Random GetShared() => SharedRandom.Instance;
}
