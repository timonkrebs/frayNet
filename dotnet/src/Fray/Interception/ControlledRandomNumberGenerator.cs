using System.Security.Cryptography;

namespace Fray.Interception;

/// <summary>
/// Replacements for the static methods of <see cref="RandomNumberGenerator"/>, used by the IL rewriter.
/// .NET still checks the arguments.
/// </summary>
[Replaces(typeof(RandomNumberGenerator))]
public static class ControlledRandomNumberGenerator
{
    public static RandomNumberGenerator Create() => new Generator(RandomNumberGenerator.Create());

    public static void Fill(Span<byte> data)
    {
        RandomNumberGenerator.Fill(data);
        RandomNumbers.Shared?.NextBytes(data);
    }

    public static byte[] GetBytes(int count)
    {
        var data = RandomNumberGenerator.GetBytes(count);
        RandomNumbers.Shared?.NextBytes(data);
        return data;
    }

    public static int GetInt32(int toExclusive)
    {
        var original = RandomNumberGenerator.GetInt32(toExclusive);
        return RandomNumbers.Shared?.Next(toExclusive) ?? original;
    }

    public static int GetInt32(int fromInclusive, int toExclusive)
    {
        var original = RandomNumberGenerator.GetInt32(fromInclusive, toExclusive);
        return RandomNumbers.Shared?.Next(fromInclusive, toExclusive) ?? original;
    }

    public static T[] GetItems<T>(ReadOnlySpan<T> choices, int length)
    {
        var items = RandomNumberGenerator.GetItems(choices, length);
        RandomNumbers.Shared?.GetItems(choices, items);
        return items;
    }

    public static void GetItems<T>(ReadOnlySpan<T> choices, Span<T> destination)
    {
        RandomNumberGenerator.GetItems(choices, destination);
        RandomNumbers.Shared?.GetItems(choices, destination);
    }

    public static string GetString(ReadOnlySpan<char> choices, int length)
    {
        var original = RandomNumberGenerator.GetString(choices, length);
        return RandomNumbers.Shared is { } random ? new string(random.GetItems(choices, length)) : original;
    }

    public static string GetHexString(int stringLength, bool lowercase)
    {
        var original = RandomNumberGenerator.GetHexString(stringLength, lowercase);
        return RandomNumbers.Shared is { } random ? new string(random.GetItems(HexDigits(lowercase), stringLength)) : original;
    }

    public static void GetHexString(Span<char> destination, bool lowercase)
    {
        RandomNumberGenerator.GetHexString(destination, lowercase);
        RandomNumbers.Shared?.GetItems(HexDigits(lowercase), destination);
    }

    private static ReadOnlySpan<char> HexDigits(bool lowercase) => lowercase ? "0123456789abcdef" : "0123456789ABCDEF";

    public static void Shuffle<T>(Span<T> values)
    {
        if (RandomNumbers.Shared is { } random)
        {
            random.Shuffle(values);
            return;
        }
        RandomNumberGenerator.Shuffle(values);
    }

    /// <summary>Also if the test passes it to a library.</summary>
    private sealed class Generator : RandomNumberGenerator
    {
        private readonly RandomNumberGenerator _original;

        public Generator(RandomNumberGenerator original) => _original = original;

        public override void GetBytes(byte[] data)
        {
            _original.GetBytes(data);
            RandomNumbers.Shared?.NextBytes(data);
        }

        public override void GetBytes(byte[] data, int offset, int count)
        {
            _original.GetBytes(data, offset, count);
            RandomNumbers.Shared?.NextBytes(data.AsSpan(offset, count));
        }

        public override void GetBytes(Span<byte> data)
        {
            _original.GetBytes(data);
            RandomNumbers.Shared?.NextBytes(data);
        }

        public override void GetNonZeroBytes(byte[] data)
        {
            _original.GetNonZeroBytes(data);
            RepeatNonZeroBytes(data);
        }

        public override void GetNonZeroBytes(Span<byte> data)
        {
            _original.GetNonZeroBytes(data);
            RepeatNonZeroBytes(data);
        }

        private static void RepeatNonZeroBytes(Span<byte> data)
        {
            if (RandomNumbers.Shared is { } random)
            {
                foreach (ref var value in data)
                {
                    value = (byte)random.Next(1, 256);
                }
            }
        }
    }
}
