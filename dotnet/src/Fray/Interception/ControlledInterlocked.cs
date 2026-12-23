using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Replacements for <see cref="Interlocked"/> used by the IL rewriter: each
/// operation is a single scheduling point followed by the real atomic op.
/// The address of a <c>ref</c> argument cannot be hashed, so all interlocked
/// operations conservatively share one race resource.
/// </summary>
[Replaces(typeof(Interlocked))]
public static class ControlledInterlocked
{
    private const int InterlockedResource = 0;

    internal static void Hook(MemoryOpType type = MemoryOpType.MemoryWrite) =>
        FrayRuntime.ControlledContext()?.MemoryOperation(InterlockedResource, type);

    private static ref T Before<T>(ref T location, MemoryOpType type = MemoryOpType.MemoryWrite)
    {
        Hook(type);
        return ref location;
    }

    public static long Read(ref long location) => Interlocked.Read(ref Before(ref location, MemoryOpType.MemoryRead));

    public static ulong Read(ref ulong location) => Interlocked.Read(ref Before(ref location, MemoryOpType.MemoryRead));

    public static int Increment(ref int location) => Interlocked.Increment(ref Before(ref location));

    public static long Increment(ref long location) => Interlocked.Increment(ref Before(ref location));

    public static uint Increment(ref uint location) => Interlocked.Increment(ref Before(ref location));

    public static ulong Increment(ref ulong location) => Interlocked.Increment(ref Before(ref location));

    public static int Decrement(ref int location) => Interlocked.Decrement(ref Before(ref location));

    public static long Decrement(ref long location) => Interlocked.Decrement(ref Before(ref location));

    public static uint Decrement(ref uint location) => Interlocked.Decrement(ref Before(ref location));

    public static ulong Decrement(ref ulong location) => Interlocked.Decrement(ref Before(ref location));

    public static int Add(ref int location, int value) => Interlocked.Add(ref Before(ref location), value);

    public static long Add(ref long location, long value) => Interlocked.Add(ref Before(ref location), value);

    public static uint Add(ref uint location, uint value) => Interlocked.Add(ref Before(ref location), value);

    public static ulong Add(ref ulong location, ulong value) => Interlocked.Add(ref Before(ref location), value);

    public static int And(ref int location, int value) => Interlocked.And(ref Before(ref location), value);

    public static long And(ref long location, long value) => Interlocked.And(ref Before(ref location), value);

    public static uint And(ref uint location, uint value) => Interlocked.And(ref Before(ref location), value);

    public static ulong And(ref ulong location, ulong value) => Interlocked.And(ref Before(ref location), value);

    public static int Or(ref int location, int value) => Interlocked.Or(ref Before(ref location), value);

    public static long Or(ref long location, long value) => Interlocked.Or(ref Before(ref location), value);

    public static uint Or(ref uint location, uint value) => Interlocked.Or(ref Before(ref location), value);

    public static ulong Or(ref ulong location, ulong value) => Interlocked.Or(ref Before(ref location), value);

    public static int Exchange(ref int location, int value) => Interlocked.Exchange(ref Before(ref location), value);

    public static long Exchange(ref long location, long value) => Interlocked.Exchange(ref Before(ref location), value);

    public static uint Exchange(ref uint location, uint value) => Interlocked.Exchange(ref Before(ref location), value);

    public static ulong Exchange(ref ulong location, ulong value) =>
        Interlocked.Exchange(ref Before(ref location), value);

    public static nint Exchange(ref nint location, nint value) => Interlocked.Exchange(ref Before(ref location), value);

    public static nuint Exchange(ref nuint location, nuint value) =>
        Interlocked.Exchange(ref Before(ref location), value);

    public static float Exchange(ref float location, float value) =>
        Interlocked.Exchange(ref Before(ref location), value);

    public static double Exchange(ref double location, double value) =>
        Interlocked.Exchange(ref Before(ref location), value);

    public static object? Exchange(ref object? location, object? value) =>
        Interlocked.Exchange(ref Before(ref location), value);

    public static int CompareExchange(ref int location, int value, int comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static long CompareExchange(ref long location, long value, long comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static uint CompareExchange(ref uint location, uint value, uint comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static ulong CompareExchange(ref ulong location, ulong value, ulong comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static nint CompareExchange(ref nint location, nint value, nint comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static nuint CompareExchange(ref nuint location, nuint value, nuint comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static float CompareExchange(ref float location, float value, float comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static double CompareExchange(ref double location, double value, double comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static object? CompareExchange(ref object? location, object? value, object? comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

#if NET9_0_OR_GREATER
    public static sbyte Exchange(ref sbyte location, sbyte value) =>
        Interlocked.Exchange(ref Before(ref location), value);

    public static byte Exchange(ref byte location, byte value) => Interlocked.Exchange(ref Before(ref location), value);

    public static short Exchange(ref short location, short value) =>
        Interlocked.Exchange(ref Before(ref location), value);

    public static ushort Exchange(ref ushort location, ushort value) =>
        Interlocked.Exchange(ref Before(ref location), value);

    public static sbyte CompareExchange(ref sbyte location, sbyte value, sbyte comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static byte CompareExchange(ref byte location, byte value, byte comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static short CompareExchange(ref short location, short value, short comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static ushort CompareExchange(ref ushort location, ushort value, ushort comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);

    public static T Exchange<T>(ref T location, T value) => Interlocked.Exchange(ref Before(ref location), value);

    public static T CompareExchange<T>(ref T location, T value, T comparand) =>
        Interlocked.CompareExchange(ref Before(ref location), value, comparand);
#else
    public static T Exchange<T>(ref T location, T value) => ForAnyType<T>.Exchange(ref Before(ref location), value);

    public static T CompareExchange<T>(ref T location, T value, T comparand) =>
        ForAnyType<T>.CompareExchange(ref Before(ref location), value, comparand);

    /// <summary>
    /// .NET 8 only takes classes, and so does the compiler here. But .NET 9 takes
    /// more, and uses the same build of Fray.
    /// </summary>
    private static class ForAnyType<T>
    {
        public delegate T ExchangeMethod(ref T location, T value);

        public delegate T CompareExchangeMethod(ref T location, T value, T comparand);

        public static readonly ExchangeMethod Exchange =
            Find(nameof(Interlocked.Exchange)).CreateDelegate<ExchangeMethod>();

        public static readonly CompareExchangeMethod CompareExchange =
            Find(nameof(Interlocked.CompareExchange)).CreateDelegate<CompareExchangeMethod>();

        private static System.Reflection.MethodInfo Find(string name) =>
            typeof(Interlocked).GetMethods().Single(method => method.Name == name && method.IsGenericMethod)
                .MakeGenericMethod(typeof(T));
    }
#endif
}
