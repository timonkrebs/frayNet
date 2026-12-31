using System.Diagnostics;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// Knows which fields of a module get a value in more than one place. While a thread waits in a loop, others may still
/// change them, as with <c>_latestProgress = DateTime.UtcNow</c>. Most fields are only set in the beginning.
/// </summary>
internal sealed class ChangingFields
{
    private readonly ModuleDefinition _module;
    private Dictionary<string, int>? _writes;

    /// <param name="module">Must not have been rewritten yet.</param>
    public ChangingFields(ModuleDefinition module) => _module = module;

    private bool Contains(FieldReference field)
    {
        _writes ??= CountWrites();
        return _writes.GetValueOrDefault(KeyOf(field)) > 1;
    }

    /// <summary>Whether such a field decides what the instruction pushes, which loads it or calls a method that does.</summary>
    public bool DecideOn(Instruction instruction) => instruction.Operand switch
    {
        FieldReference field => Contains(field),
        MethodReference method => method.DeclaringType.Scope == _module && method.TryResolve() is { } definition &&
            definition.HasCode() && definition.Body.Instructions.Any(i => i.OpCode.Code is
                Code.Ldfld or Code.Ldsfld or Code.Ldflda or Code.Ldsflda && Contains((FieldReference)i.Operand)),
        _ => false,
    };

    private Dictionary<string, int> CountWrites()
    {
        var writes = new Dictionary<string, int>();
        foreach (var instruction in _module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasCode())
            .SelectMany(method => method.Body.Instructions))
        {
            if (FindWrittenField(instruction) is { } field)
            {
                var key = KeyOf(field);
                writes[key] = writes.GetValueOrDefault(key) + 1;
            }
        }
        return writes;
    }

    private static FieldReference? FindWrittenField(Instruction instruction) => instruction.OpCode.Code switch
    {
        // One that does not run yet gets its value when it starts.
        Code.Stfld or Code.Stsfld => IsNewStopwatch(instruction.Previous) ? null : (FieldReference)instruction.Operand,
        Code.Callvirt or Code.Call when StartsStopwatch(instruction) => FindLoadedField(instruction.Previous),
        // As in Interlocked.Exchange(ref _latestProgress, Environment.TickCount64)
        Code.Ldflda or Code.Ldsflda when !IsRead(instruction.Next) &&
            ((FieldReference)instruction.Operand).FieldType.WithoutModifiers().IsPrimitive => (FieldReference)instruction.Operand,
        _ => null,
    };

    private static FieldReference? FindLoadedField(Instruction? instruction) =>
        instruction?.OpCode.Code is Code.Ldfld or Code.Ldsfld ? (FieldReference)instruction.Operand : null;

    /// <summary>Whether an existing stopwatch runs from then on, maybe from the beginning.</summary>
    public static bool StartsStopwatch(Instruction instruction) =>
        instruction.Operand is MethodReference { Name: nameof(Stopwatch.Start) or nameof(Stopwatch.Restart) } method &&
        IsOfStopwatch(method);

    private static bool IsNewStopwatch(Instruction? instruction) =>
        instruction?.OpCode.Code == Code.Newobj && IsOfStopwatch((MethodReference)instruction.Operand);

    private static bool IsOfStopwatch(MethodReference method) =>
        method.DeclaringType.FullName == typeof(Stopwatch).FullName;

    /// <summary>Such as <c>Volatile.Read(ref _latestProgress)</c>.</summary>
    public static bool IsRead(Instruction? instruction) =>
        instruction?.Operand is MethodReference { Name: "Read", DeclaringType.Namespace: "System.Threading" };

    private static string KeyOf(FieldReference field) => $"{field.DeclaringType.GetElementType().FullName}::{field.Name}";
}
