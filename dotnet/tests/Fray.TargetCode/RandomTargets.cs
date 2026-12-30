using System.Security.Cryptography;
using Fray.TargetLibrary;

namespace Fray.TargetCode;

/// <summary>Code that depends on random numbers without a seed.</summary>
public static class RandomTargets
{
    private static readonly Random InField = new();
    private static readonly Random SharedInField = Random.Shared;
    private static readonly LockedRandom DerivedInField = new();
    private static readonly HalfRandom DerivedWithSampleInField = new();
    private static readonly Random CreatedByLibraryInField = Dice.Create<Random>();

    /// <summary>Whoever repeats an iteration in another process draws these again, but not in the same one.</summary>
    private static readonly int[] DrawnOnce =
    {
        Random.Shared.Next(), new Random().Next(), InField.Next(), DerivedInField.Next(10), Guid.NewGuid().GetHashCode(),
        RandomNumberGenerator.GetInt32(10), CreatedByLibraryInField.Next(),
    };

    [ThreadStatic] private static Random? _ofThread;

    private sealed class LockedRandom : Random
    {
        public override int Next(int maxValue)
        {
            lock (this)
            {
                return base.Next(maxValue);
            }
        }
    }

    private sealed class RandomWithSeed : Random
    {
        public RandomWithSeed() : base(5)
        {
        }
    }

    /// <summary>All of its numbers are from the lower half.</summary>
    private sealed class HalfRandom : Random
    {
        protected override double Sample() => base.Sample() / 2;
    }

    // -----------------------------------------------------------------
    // Numbers that decide what happens
    // -----------------------------------------------------------------

    /// <summary>Three random numbers from 0 to 3.</summary>
    private static int[] Draw(string source)
    {
        switch (source)
        {
            case "new Random()":
                var random = new Random();
                return Few(() => random.Next(4));
            case "a static field":
                return Few(() => InField.Next(4));
            case "Random.Shared":
                return Few(() => Random.Shared.Next(4));
            case "Random.Shared in a static field":
                return Few(() => SharedInField.Next(4));
            case "a derived class":
                var derived = new LockedRandom();
                return Few(() => derived.Next(4));
            case "a derived class in a static field":
                return Few(() => DerivedInField.Next(4));
            case "a derived class with its own Sample":
                return Few(() => DerivedWithSampleInField.Next(8));
            case "one per thread":
                _ofThread ??= new Random();
                return Few(() => _ofThread.Next(4));
            case "a library that gets the object":
                return Few(() => Dice.Roll(InField) / 2);
            case "a library that gets Random.Shared":
                return Few(() => Dice.Roll(Random.Shared) / 2);
            case "a library that creates the object":
                var created = Dice.Create<Random>();
                return Few(() => created.Next(4));
            case "a library that has created the object":
                return Few(() => CreatedByLibraryInField.Next(4));
            case "Guid.NewGuid":
                return Few(() => Guid.NewGuid().GetHashCode() & 3);
            case "the order of Guids":
                return Enumerable.Range(0, 4).OrderBy(_ => Guid.NewGuid()).Take(3).ToArray();
            case "a Guid as a seed":
                var seeded = new Random(Guid.NewGuid().GetHashCode());
                return Few(() => seeded.Next(4));
            case "RandomNumberGenerator":
                return Few(() => RandomNumberGenerator.GetInt32(4));
            case "delegates":
                Func<int, int> next = Random.Shared.Next;
                Func<int, int> generate = RandomNumberGenerator.GetInt32;
                Func<Guid> create = Guid.NewGuid;
                return new[] { next(4), generate(4), create().GetHashCode() & 3 };
            case "RandomNumberGenerator.Create":
                using (var generator = RandomNumberGenerator.Create())
                {
                    var bytes = new byte[3];
                    generator.GetBytes(bytes);
                    return bytes.Select(b => b & 3).ToArray();
                }
#if NET10_0_OR_GREATER
            case "Guid.CreateVersion7":
                return Few(() => Guid.CreateVersion7().GetHashCode() & 3);
            case "the order of Guids of version 7":
                var first = Guid.CreateVersion7();
                return Few(() => Guid.CreateVersion7().CompareTo(first) + 1);
            case "Shuffle":
                return Enumerable.Range(0, 4).Shuffle().Take(3).ToArray();
            case "Shuffle of an async stream":
                return Enumerable.Range(0, 4).ToAsyncEnumerable().Shuffle().Take(3).ToArrayAsync().AsTask().Result;
#endif
            default:
                throw new ArgumentException(source);
        }

        int[] Few(Func<int> draw) => new[] { draw(), draw(), draw() };
    }

    /// <summary>What the threads do depends on the numbers. They can lose something of it.</summary>
    public static void DependsOn(string source)
    {
        var numbers = new int[2][];
        var sum = 0;
        var threads = Enumerable.Range(0, 2).Select(i => new Thread(() =>
        {
            lock (numbers)
            {
                numbers[i] = Draw(source);
            }
            foreach (var number in numbers[i])
            {
                for (var n = 0; n < number; n++)
                {
                    sum++;
                }
            }
        })).ToArray();
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }
        if (sum != numbers.Sum(n => n.Sum()))
        {
            throw new InvalidOperationException($"{sum} is not the sum of {Describe(numbers[0])}, {Describe(numbers[1])}.");
        }
    }

    public static string Draws(string source) => $"{Describe(Draw(source))}, {Describe(Draw(source))}, {Describe(Draw(source))}";

    private static string Describe(IEnumerable<int> numbers) => string.Join(", ", numbers);

    /// <summary>In a static field, random numbers are the same as long as the process exists.</summary>
    public static string DrewOnce() => Describe(DrawnOnce);

    // -----------------------------------------------------------------
    // All methods
    // -----------------------------------------------------------------

    private static Random Create(string kind) => kind switch
    {
        "new Random()" => new Random(),
        "Random.Shared" => Random.Shared,
        "a derived class" => new HalfRandom(),
        "a library" => Dice.Create<Random>(),
        _ => throw new ArgumentException(kind),
    };

    public static IEnumerable<object> CallsAllMethodsOfRandom(string kind)
    {
        var random = Create(kind);
        yield return random.Next();
        yield return random.Next(1_000_000);
        yield return random.Next(-1_000_000, 1_000_000);
        yield return random.NextInt64();
        yield return random.NextInt64(1L << 40);
        yield return random.NextInt64(-1L << 40, 1L << 40);
        yield return random.NextSingle();
        yield return random.NextDouble();
        var bytes = new byte[8];
        random.NextBytes(bytes);
        yield return BitConverter.ToInt64(bytes);
        random.NextBytes(bytes.AsSpan());
        yield return BitConverter.ToInt64(bytes);
        var letters = "abcdefghijklmnopqrstuvwxyz".ToCharArray();
        random.Shuffle(letters);
        yield return new string(letters);
        random.Shuffle(letters.AsSpan());
        yield return new string(letters);
        yield return new string(random.GetItems(letters, 10));
        yield return new string(random.GetItems<char>("abcdefghijklmnopqrstuvwxyz", 10));
        random.GetItems("ABCDEFGHIJKLMNOPQRSTUVWXYZ", letters.AsSpan());
        yield return new string(letters);
#if NET10_0_OR_GREATER
        yield return random.GetString("abcdefghijklmnopqrstuvwxyz", 10);
        yield return random.GetHexString(10);
        random.GetHexString(letters, lowercase: true);
        yield return new string(letters);
#endif
#if NET11_0_OR_GREATER
        yield return random.NextInteger<int>();
        yield return random.NextInteger<long>(1L << 40);
        yield return random.NextInteger<UInt128>(UInt128.One, UInt128.MaxValue);
        yield return random.NextBinaryFloat<double>();
#endif
    }

    /// <summary>All of them have the seed 5.</summary>
    public static int[] DrawsWithSeed() => new[]
    {
        new Random(5).Next(), new RandomWithSeed().Next(), Dice.CreateWithSeed(5).Next(), Dice.CreateLoaded(5).Next(),
    };

    public static int[] DrawsFromLowerHalf()
    {
        var random = new HalfRandom();
        return new[]
        {
            random.Next(100), DerivedWithSampleInField.Next(0, 100), (int)(100 * random.NextDouble()),
            (int)(100 * DerivedWithSampleInField.NextSingle()), Dice.Roll(DerivedWithSampleInField) * 10,
        };
    }

    public static IEnumerable<object> CallsAllMethodsOfRandomNumberGenerator()
    {
        yield return RandomNumberGenerator.GetInt32(1_000_000);
        yield return RandomNumberGenerator.GetInt32(-1_000_000, 1_000_000);
        yield return Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var bytes = new byte[8];
        RandomNumberGenerator.Fill(bytes);
        yield return Convert.ToHexString(bytes);
        var letters = "abcdefghijklmnopqrstuvwxyz".ToCharArray();
        RandomNumberGenerator.Shuffle(letters.AsSpan());
        yield return new string(letters);
        yield return new string(RandomNumberGenerator.GetItems<char>("abcdefghijklmnopqrstuvwxyz", 10));
        RandomNumberGenerator.GetItems("ABCDEFGHIJKLMNOPQRSTUVWXYZ", letters.AsSpan());
        yield return new string(letters);
        yield return RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz", 10);
        yield return RandomNumberGenerator.GetHexString(9);
        RandomNumberGenerator.GetHexString(letters, lowercase: true);
        yield return new string(letters);
        using var generator = RandomNumberGenerator.Create();
        generator.GetBytes(bytes);
        yield return Convert.ToHexString(bytes);
        generator.GetBytes(bytes, 2, 4);
        yield return Convert.ToHexString(bytes);
        generator.GetBytes(bytes.AsSpan());
        yield return Convert.ToHexString(bytes);
        generator.GetNonZeroBytes(bytes);
        yield return Convert.ToHexString(bytes);
        generator.GetNonZeroBytes(bytes.AsSpan());
        yield return Convert.ToHexString(bytes);
    }

    // -----------------------------------------------------------------
    // Guids
    // -----------------------------------------------------------------

    public static Guid[] CreatesGuids(int count) => Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();

#if NET10_0_OR_GREATER
    /// <summary>The first and the last one are from different times.</summary>
    public static Guid[] CreatesGuidsOfVersion7(int count)
    {
        var guids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            guids.Add(Guid.CreateVersion7());
        }
        Thread.Sleep(1_000);
        guids.Add(Guid.CreateVersion7());
        return guids.ToArray();
    }

    public static Guid CreatesGuidOfVersion7(DateTimeOffset time) => Guid.CreateVersion7(time);

    // -----------------------------------------------------------------
    // Shuffle
    // -----------------------------------------------------------------

    /// <summary>It only looks at the elements when somebody asks for them, and finds a new order every time.</summary>
    public static string[] ShufflesAgain()
    {
        var elements = new List<int> { 1, 2, 3, 4, 5, 6, 7 };
        var shuffled = elements.Shuffle();
        elements.Add(8);
        elements.Add(9);
        return new[]
        {
            Describe(shuffled), Describe(shuffled), Describe(shuffled.Take(9)), Describe(shuffled.OrderBy(element => element)),
            Describe(elements.ToAsyncEnumerable().Shuffle().ToArrayAsync().AsTask().Result),
        };
    }
#endif

    // -----------------------------------------------------------------
    // Threads that Fray does not control
    // -----------------------------------------------------------------

    /// <summary>The library has a thread of its own.</summary>
    public static int[] RollsElsewhere() => new[]
    {
        Dice.RollElsewhere(Random.Shared), Dice.RollElsewhere(new Random()), Dice.RollElsewhere(new HalfRandom()),
        Dice.RollElsewhere(InField),
    };

    /// <summary>The numbers of a static field after somebody else has used it.</summary>
    public static int[] DrawsFromField(int count) => Enumerable.Range(0, count).Select(_ => InField.Next()).ToArray();
}
