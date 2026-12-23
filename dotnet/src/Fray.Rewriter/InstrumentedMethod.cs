using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>What the parts of the instrumentation know about a method, and how they add calls of hooks to it.</summary>
internal sealed class InstrumentedMethod
{
    private readonly MethodBody _body;
    private readonly Dictionary<(string Type, int Number), VariableDefinition> _variables = new();

    /// <param name="method">Must not contain macros such as <c>ldloc.0</c>.</param>
    public InstrumentedMethod(MethodDefinition method, Redirections redirections)
    {
        _body = method.Body;
        Redirections = redirections;
        Module = method.Module;
        Inserter = new CodeInserter(_body);
        Operands = new Operands(method);
        PrivateData = new PrivateData(_body, Operands);
    }

    public ModuleDefinition Module { get; }

    public Redirections Redirections { get; }

    public CodeInserter Inserter { get; }

    public ILProcessor Il => Inserter.Il;

    public Operands Operands { get; }

    public PrivateData PrivateData { get; }

    public Instruction CallTo(Type hooks, string name) =>
        Il.Create(OpCodes.Call, Redirections.FindHelper(hooks, name, Module));

    public VariableDefinition GetVariable(TypeReference type, int number)
    {
        type = type.WithoutModifiers();
        // Type parameters of a class and of its method can have the same name.
        var name = type.ContainsGenericParameter
            ? $"{type.FullName} {_variables.Count}"
            : $"{type.FullName} {type.Scope}";
        if (!_variables.TryGetValue((name, number), out var variable))
        {
            _variables[(name, number)] = variable = new VariableDefinition(type);
            _body.Variables.Add(variable);
            _body.InitLocals = true;
        }
        return variable;
    }

    /// <summary>
    /// Inserts code that finds itself below the topmost operands: they are stored in
    /// variables, which the code can use, and restored afterwards.
    /// </summary>
    public void InsertBelow(Instruction instruction, IReadOnlyList<TypeReference> above,
        Func<VariableDefinition[], IEnumerable<Instruction>> code)
    {
        var stored = above.Select(GetVariable).ToArray();
        Inserter.InsertBefore(instruction, Enumerable.Reverse(stored)
            // The index of an array can be an int, too.
            .SelectMany(v => v.VariableType == Module.TypeSystem.IntPtr
                ? new[] { Il.Create(OpCodes.Conv_I), Il.Create(OpCodes.Stloc, v) }
                : new[] { Il.Create(OpCodes.Stloc, v) })
            .Concat(code(stored))
            .Concat(stored.Select(v => Il.Create(OpCodes.Ldloc, v)))
            .ToArray());
    }
}
