using System.Runtime.CompilerServices;

namespace Fray.Core;

/// <summary>
/// Recognizes data on the stack of the calling thread, such as its local
/// variables. References can point there, but no other thread uses it.
/// </summary>
internal static class OwnStack
{
    [ThreadStatic] private static nuint _start;

    /// <summary>
    /// Has to be called by the method that is about to run the code of the test,
    /// with one of its own variables: the stack grows towards lower addresses.
    /// </summary>
    public static void StartsBelow(ref byte local) => _start = AddressOf(ref local);

    public static bool Contains(ref byte location)
    {
        byte local = 0;
        var address = AddressOf(ref location);
        return address < _start && address > AddressOf(ref local);
    }

    private static nuint AddressOf(ref byte location) =>
        (nuint)Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref location);
}
