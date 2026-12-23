using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Scheduling-point hooks inserted by the IL rewriter before accesses to fields
/// and array elements, the wrapper-free equivalent of <see cref="FrayShared{T}"/>.
/// The resource identity combines the object with a stable hash of the field name
/// or with the index, mirroring the JVM implementation's <c>fieldOperation</c> and
/// <c>arrayOperation</c>.
/// </summary>
public static class MemoryHooks
{
    /// <summary>
    /// What a reference points to cannot be identified, because the garbage collector
    /// moves it around. So these accesses conservatively share one resource.
    /// </summary>
    internal const int AnyReference = 0;

    public static void OnFieldRead(object? target, int fieldId) => OnAccess(target, fieldId, MemoryOpType.MemoryRead);

    public static void OnFieldWrite(object? target, int fieldId) => OnAccess(target, fieldId, MemoryOpType.MemoryWrite);

    public static void OnStaticFieldRead(int fieldId) =>
        FrayRuntime.ControlledContext()?.MemoryOperation(fieldId, MemoryOpType.MemoryRead);

    public static void OnStaticFieldWrite(int fieldId) =>
        FrayRuntime.ControlledContext()?.MemoryOperation(fieldId, MemoryOpType.MemoryWrite);

    public static void OnElementRead(object? array, nint index) => OnAccess(array, (int)index, MemoryOpType.MemoryRead);

    public static void OnElementWrite(object? array, nint index) => OnAccess(array, (int)index, MemoryOpType.MemoryWrite);

    /// <param name="location">Any type: the rewritten code passes whatever reference or pointer it is about to use.</param>
    public static void OnReferenceRead(ref byte location) => OnAccess(ref location, MemoryOpType.MemoryRead);

    /// <inheritdoc cref="OnReferenceRead"/>
    public static void OnReferenceWrite(ref byte location) => OnAccess(ref location, MemoryOpType.MemoryWrite);

    private static void OnAccess(object? target, int part, MemoryOpType type)
    {
        if (target == null)
        {
            return; // Let the actual access throw NullReferenceException.
        }
        FrayRuntime.ControlledContext()?.MemoryOperation(Combine(ObjectIds.Of(target), part), type);
    }

    private static void OnAccess(ref byte location, MemoryOpType type)
    {
        if (FrayRuntime.ControlledContext() is { } runContext && !OwnStack.Contains(ref location))
        {
            runContext.MemoryOperation(AnyReference, type);
        }
    }

    private static int Combine(int objectHash, int part) => 31 * (31 + objectHash) + part;

    /// <summary>Stable (process-independent) hash for field identities.</summary>
    public static int StableHash(string value)
    {
        unchecked
        {
            var hash = (int)2166136261;
            foreach (var c in value)
            {
                hash = (hash ^ c) * 16777619;
            }
            return hash;
        }
    }
}
