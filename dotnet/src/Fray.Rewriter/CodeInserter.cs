using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>Inserts code into a method so that it runs as a part of the instructions that follow it.</summary>
internal sealed class CodeInserter
{
    private readonly MethodBody _body;
    private readonly IDictionary<Instruction, SequencePoint> _sequencePoints;
    private readonly Dictionary<Instruction, Instruction> _newStarts = new();

    public CodeInserter(MethodBody body)
    {
        _body = body;
        _sequencePoints = body.Method.DebugInformation.GetSequencePointMapping();
        Il = body.GetILProcessor();
    }

    public ILProcessor Il { get; }

    /// <summary>Branches still skip the code until <see cref="Complete"/> is called.</summary>
    public void InsertBefore(Instruction instruction, params Instruction[] code)
    {
        // Prefixes (volatile., constrained.) must stay glued to their instruction.
        while (instruction.Previous is { OpCode.OpCodeType: OpCodeType.Prefix } prefix)
        {
            instruction = prefix;
        }
        foreach (var inserted in code)
        {
            Il.InsertBefore(instruction, inserted);
        }
        if (_newStarts.TryAdd(instruction, code[0]) && _sequencePoints.TryGetValue(instruction, out var point))
        {
            // Otherwise, stack traces would show the line of the statement before.
            var points = _body.Method.DebugInformation.SequencePoints;
            points[points.IndexOf(point)] = new SequencePoint(code[0], point.Document)
            {
                StartLine = point.StartLine,
                StartColumn = point.StartColumn,
                EndLine = point.EndLine,
                EndColumn = point.EndColumn,
            };
        }
    }

    /// <summary>Inserts code that only runs right after <paramref name="instruction"/>, not if a branch leads there.</summary>
    public void InsertAfter(Instruction instruction, params Instruction[] code)
    {
        foreach (var inserted in code)
        {
            Il.InsertAfter(instruction, inserted);
            instruction = inserted;
        }
    }

    /// <summary>
    /// Retargets branches and exception-handler boundaries that point to an
    /// instruction with inserted code (exclusive region ends keep excluding it).
    /// </summary>
    public void Complete()
    {
        foreach (var instruction in _body.Instructions)
        {
            if (instruction.Operand is Instruction target)
            {
                instruction.Operand = StartOf(target);
            }
            else if (instruction.Operand is Instruction[] targets)
            {
                for (var i = 0; i < targets.Length; i++)
                {
                    targets[i] = StartOf(targets[i]);
                }
            }
        }
        foreach (var handler in _body.ExceptionHandlers)
        {
            handler.TryStart = StartOf(handler.TryStart);
            handler.TryEnd = StartOf(handler.TryEnd);
            handler.HandlerStart = StartOf(handler.HandlerStart);
            handler.HandlerEnd = handler.HandlerEnd == null ? null : StartOf(handler.HandlerEnd);
            handler.FilterStart = handler.FilterStart == null ? null : StartOf(handler.FilterStart);
        }
        _newStarts.Clear();
    }

    private Instruction StartOf(Instruction instruction) => _newStarts.GetValueOrDefault(instruction, instruction);
}
