namespace Fray.Rewriter;

/// <summary>For how long a method uses an object that it gets.</summary>
internal enum Lifetime
{
    /// <summary>It might keep it.</summary>
    Unknown,

    /// <summary>Until it returns.</summary>
    Call,

    /// <summary>As long as somebody uses its result, such as an enumerator, a LINQ query or a <c>StreamReader</c>.</summary>
    Result,
}
