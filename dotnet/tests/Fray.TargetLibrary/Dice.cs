namespace Fray.TargetLibrary;

/// <summary>Uses random numbers, but Fray does not control it.</summary>
public static class Dice
{
    public static int Roll(Random random) => random.Next(1, 7);

    /// <summary>Rolls on a thread of its own, and returns once that is done.</summary>
    public static int RollElsewhere(Random random)
    {
        var result = 0;
        var thread = new Thread(() => result = Roll(random));
        thread.Start();
        thread.Join();
        return result;
    }

    /// <summary>Like a container for dependencies.</summary>
    public static T Create<T>() => Activator.CreateInstance<T>();
}
