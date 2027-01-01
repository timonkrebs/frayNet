using Fray.Core;

namespace Fray.Interception;

/// <summary>Stands in for a <see cref="Random"/> that was created without a seed. See <see cref="RandomNumbers"/>.</summary>
internal class UnseededRandom : Random
{
    private readonly Random _original;

    /// <param name="original">For code that Fray does not control.</param>
    public UnseededRandom(Random original) : base(Seed: 0) => _original = original;

    private Random Numbers => RandomNumbers.Of(this) ?? _original;

    public override int Next() => Draw(static numbers => numbers.Next());

    public override int Next(int maxValue) => Draw(numbers => numbers.Next(maxValue));

    public override int Next(int minValue, int maxValue) => Draw(numbers => numbers.Next(minValue, maxValue));

    public override long NextInt64() => Draw(static numbers => numbers.NextInt64());

    public override long NextInt64(long maxValue) => Draw(numbers => numbers.NextInt64(maxValue));

    public override long NextInt64(long minValue, long maxValue) => Draw(numbers => numbers.NextInt64(minValue, maxValue));

    public override float NextSingle() => Draw(static numbers => numbers.NextSingle());

    public override double NextDouble() => Draw(static numbers => numbers.NextDouble());

    public override void NextBytes(byte[] buffer) => Draw(numbers =>
    {
        numbers.NextBytes(buffer);
        return buffer;
    });

    public override void NextBytes(Span<byte> buffer)
    {
        using var call = RunContext.BeginCall();
        Numbers.NextBytes(buffer);
    }

    /// <summary>What methods of a newer version of .NET would use.</summary>
    protected override double Sample() => NextDouble();

    /// <summary>What generates the numbers is not made for several threads, so others do not go on in the middle of it.</summary>
    private T Draw<T>(Func<Random, T> draw)
    {
        using var call = RunContext.BeginCall();
        return draw(Numbers);
    }
}

/// <summary>Stands in for <see cref="Random.Shared"/>, which all threads may use at the same time.</summary>
internal sealed class SharedRandom : UnseededRandom
{
    public static readonly SharedRandom Instance = new();

    private SharedRandom() : base(Random.Shared)
    {
    }
}
