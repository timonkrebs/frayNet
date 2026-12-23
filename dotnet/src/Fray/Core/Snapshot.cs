using System.Runtime.InteropServices;

namespace Fray.Core;

/// <summary>
/// Copies a list for the report of a timeout. If the test is only slow, its threads
/// are still running then and may change the list in the meantime.
/// </summary>
internal static class Snapshot
{
    public static List<T> Of<T>(List<T> list) where T : class =>
        // An entry is null for a moment while it is added or removed.
        CollectionsMarshal.AsSpan(list).ToArray().Where(entry => entry != null).ToList();
}
