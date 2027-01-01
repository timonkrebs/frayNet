using System.Reflection;
using System.Runtime.CompilerServices;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// For each <see cref="Random"/> without a seed that <see cref="UnseededRandom"/> cannot stand in for:
/// an object of a derived class, or one that a library has created, such as a container for
/// dependencies. It gets a recorded seed before the code of the test uses it in an iteration.
/// </summary>
public static class RandomHooks
{
    private static readonly ConditionalWeakTable<Random, object?> Unseeded = new();

    /// <summary>What generates the numbers. Its class tells whether there is a seed.</summary>
    private static readonly FieldInfo? Implementation =
        typeof(Random).GetField("_impl", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>The constructor of a derived class has not chosen a seed.</summary>
    public static void OnCreated(Random random)
    {
        Unseeded.AddOrUpdate(random, null);
        OnUse(random);
    }

    internal static void OnUse(Random random)
    {
        using var call = RunContext.BeginCall();
        if (random is not UnseededRandom && RandomNumbers.CurrentRun is { } runContext && IsUnseeded(random))
        {
            runContext.StateOf(random, () =>
            {
                Initialize(random, runContext.Randomness.NextInt());
                return random;
            });
        }
    }

    private static bool IsUnseeded(Random random)
    {
        if (!Unseeded.TryGetValue(random, out _))
        {
            if (Implementation?.GetValue(random)?.GetType().Name != "XoshiroImpl")
            {
                return false;
            }
            Unseeded.AddOrUpdate(random, null); // It will look different as soon as it has a seed.
        }
        return true;
    }

    /// <summary>Runs the constructor once more, which gives the object a new state.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = ".ctor")]
    private static extern void Initialize(Random random, int seed);
}
