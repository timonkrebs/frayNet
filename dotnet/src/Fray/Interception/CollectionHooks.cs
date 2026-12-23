using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Scheduling-point hooks inserted by the IL rewriter before calls to the methods of
/// .NET collections, and to others that read the collections they get. Fray executes
/// such a call in one step. In reality, others can get in the way of those that are
/// not thread-safe, which <see cref="Core.RunContext"/> finds out about here.
/// </summary>
public static class CollectionHooks
{
    /// <param name="collection">Also an object that belongs to a collection, such as <c>Dictionary.Keys</c>.</param>
    /// <param name="use">What the method does with it.</param>
    /// <param name="method">For reports. A dot at the beginning stands for a method of the collection itself.</param>
    /// <param name="isVirtual">
    /// Whether a class of the test may have replaced the method, or one that does the work
    /// for it. Then, the hooks in there find out what it really does.
    /// </param>
    public static void OnCall(object? collection, CollectionUse use, string method, bool isVirtual) =>
        Announce(collection, use, null, method, isVirtual, goesOn: false);

    /// <summary>Before an indexer assigns the value that belongs to a key.</summary>
    public static void OnSetValue(object? collection, object? key, string method, bool isVirtual) =>
        Announce(collection, CollectionUse.SetItem, key, method, isVirtual, goesOn: false);

    /// <summary>Before <c>MoveNext</c>, also if the enumerator belongs to a LINQ query.</summary>
    public static void OnMoveNext(object? enumerator) =>
        Announce(enumerator, CollectionUse.Read, null, "." + nameof(IEnumerator<int>.MoveNext), isVirtual: false, goesOn: true);

    private static void Announce(object? collection, CollectionUse use, object? key, string method, bool isVirtual, bool goesOn)
    {
        if (collection == null || FrayRuntime.ControlledContext() is not { } runContext)
        {
            return;
        }
        var type = CollectionType.Of(collection);
        if (use == CollectionUse.Peek && type.IsQuery)
        {
            use = CollectionUse.Read;
        }
        foreach (var target in CollectionType.Behind(collection, goesOn))
        {
            runContext.CollectionOperation(
                new CollectionOperation(target, collection, use, key, method, runsOwnCode: isVirtual && type.HasOwnCodeFor(use)));
        }
    }
}
