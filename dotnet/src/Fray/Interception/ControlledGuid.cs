using System.Runtime.InteropServices;

namespace Fray.Interception;

/// <summary>
/// Replacements for the methods of <see cref="Guid"/> that use random numbers, used by the IL rewriter.
/// A replay does not get the same ones again: tests use them as names of files or databases, for example,
/// which may still be there. But their order and their hash codes are the same, because both can decide what
/// happens, as in <c>OrderBy(_ => Guid.NewGuid())</c> or <c>new Random(Guid.NewGuid().GetHashCode())</c>.
/// </summary>
[Replaces(typeof(Guid))]
public static class ControlledGuid
{
    private const int Size = 16;

    /// <summary>How many values there are for the two bytes that decide about the order.</summary>
    private const int PrefixCount = 1 << 16;

    public static Guid NewGuid()
    {
        var original = Guid.NewGuid();
        if (RandomNumbers.CurrentRun is not { } runContext)
        {
            return original;
        }
        var random = RandomNumbers.Shared!;
        var prefixes = runContext.StateOf(typeof(Guid), () => new HashSet<int>());
        int prefix;
        do
        {
            prefix = random.Next(PrefixCount);
        }
        while (!prefixes.Add(prefix) && prefixes.Count < PrefixCount / 2);
        // The others that belong to the first eight digits stay unique.
        Span<byte> bytes = stackalloc byte[Size];
        original.TryWriteBytes(bytes);
        BitConverter.TryWriteBytes(bytes[2..], (ushort)prefix);
        return Randomize(bytes, kept: 4, random);
    }

#if NET9_0_OR_GREATER
    /// <summary>The time comes first in it. It passes like everywhere else in the test.</summary>
    public static Guid CreateVersion7()
    {
        if (RandomNumbers.CurrentRun is not { } runContext)
        {
            return Guid.CreateVersion7();
        }
        var start = runContext.StateOf<object>(typeof(ControlledGuid), () => DateTimeOffset.UtcNow.AddMilliseconds(-runContext.Now));
        return CreateVersion7(((DateTimeOffset)start).AddMilliseconds(runContext.Now));
    }

    public static Guid CreateVersion7(DateTimeOffset timestamp)
    {
        var original = Guid.CreateVersion7(timestamp);
        if (RandomNumbers.Shared is not { } random)
        {
            return original;
        }
        Span<byte> bytes = stackalloc byte[Size];
        original.TryWriteBytes(bytes);
        return Randomize(bytes, kept: 6, random);
    }
#endif

    /// <param name="original">Its version and variant do not change either.</param>
    /// <param name="kept">How many bytes at the beginning do not change.</param>
    /// <param name="random">Provides the others.</param>
    private static Guid Randomize(ReadOnlySpan<byte> original, int kept, Random random)
    {
        Span<byte> bytes = stackalloc byte[Size];
        random.NextBytes(bytes);
        original[..kept].CopyTo(bytes);
        bytes[7] = (byte)((original[7] & 0xF0) | (bytes[7] & 0x0F));
        bytes[8] = (byte)((original[8] & 0xC0) | (bytes[8] & 0x3F));
        original[10..12].CopyTo(bytes[10..]);
        // The hash code is a combination of all four parts. What is unique must not make a difference.
        var parts = MemoryMarshal.Cast<byte, int>(bytes);
        parts[3] ^= parts[0] ^ parts[1] ^ parts[2];
        return new Guid(bytes);
    }
}
