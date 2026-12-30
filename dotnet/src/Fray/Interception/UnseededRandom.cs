namespace Fray.Interception;

/// <summary>Stands in for a <see cref="Random"/> that was created without a seed. See <see cref="RandomNumbers"/>.</summary>
internal class UnseededRandom : Random
{
    private readonly Random _original;

    /// <param name="original">For code that Fray does not control.</param>
    public UnseededRandom(Random original) : base(Seed: 0) => _original = original;

    private Random Numbers => RandomNumbers.Of(this) ?? _original;

    public override int Next() => Numbers.Next();

    public override int Next(int maxValue) => Numbers.Next(maxValue);

    public override int Next(int minValue, int maxValue) => Numbers.Next(minValue, maxValue);

    public override long NextInt64() => Numbers.NextInt64();

    public override long NextInt64(long maxValue) => Numbers.NextInt64(maxValue);

    public override long NextInt64(long minValue, long maxValue) => Numbers.NextInt64(minValue, maxValue);

    public override float NextSingle() => Numbers.NextSingle();

    public override double NextDouble() => Numbers.NextDouble();

    public override void NextBytes(byte[] buffer) => Numbers.NextBytes(buffer);

    public override void NextBytes(Span<byte> buffer) => Numbers.NextBytes(buffer);

    /// <summary>What methods of a newer version of .NET would use.</summary>
    protected override double Sample() => Numbers.NextDouble();
}

/// <summary>Stands in for <see cref="Random.Shared"/>, which all threads may use at the same time.</summary>
internal sealed class SharedRandom : UnseededRandom
{
    public static readonly SharedRandom Instance = new();

    private SharedRandom() : base(Random.Shared)
    {
    }
}
