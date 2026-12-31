namespace Fray.Rewriter;

/// <summary>What it means for a test that Fray does not control an API.</summary>
public enum UncontrolledApiKind
{
    /// <summary>
    /// The call can block the thread for real or run code on a thread Fray does
    /// not know: the test can take long, fail for no reason or miss bugs.
    /// </summary>
    Unsupported,

    /// <summary>
    /// The call works, but Fray never switches threads there: bugs around it
    /// can be missed, and it takes long to notice that a loop waits for another thread.
    /// </summary>
    NoSchedulingPoint,
}

/// <summary>A concurrency API that an assembly uses although Fray does not control it.</summary>
public sealed record UncontrolledApi
{
    public required UncontrolledApiKind Kind { get; init; }

    /// <summary>The type, such as <c>System.Threading.Timer</c>, or a language feature such as <c>async void</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The members in use; parameter types are given where Fray controls other overloads.</summary>
    public required IReadOnlyList<string> Members { get; init; }

    /// <summary>In how many places the members are used.</summary>
    public required int Count { get; init; }

    /// <summary>The first place, as <c>file(line)</c>; null without debug symbols.</summary>
    public required string? Location { get; init; }

    /// <summary>The method that contains the first place.</summary>
    public required string Caller { get; init; }
}
