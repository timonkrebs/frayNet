namespace Fray.TargetLibrary;

/// <summary>Has public fields, which the code of another project accesses directly.</summary>
public sealed class Statistics
{
    public static int Total;
    public static readonly Dictionary<int, string> Names = new();

    private readonly int[] _history = new int[3];

    public int Count;
    public Extremes Extremes;

    public static int Sum(IEnumerable<int> numbers) => numbers.Sum();

    public static int Sum(int[] numbers) => numbers.Sum();

    /// <summary>In contrast to the methods of .NET with this name, it does not return a copy.</summary>
    public int[] ToArray() => _history;
}

/// <summary>Everybody can use the object before the constructor of a derived class has run.</summary>
public class Registered
{
    public static Registered? Last;

    public Registered() => Last = this;
}

public struct Extremes
{
    public int Smallest;
    public int Largest;
}
