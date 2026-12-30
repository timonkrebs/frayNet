using System.Diagnostics.CodeAnalysis;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>Knows where the code of a method can go on, and which parts of it are repeated.</summary>
internal sealed class ControlFlow
{
    private readonly Instruction[] _instructions;
    private readonly List<Handler> _handlers;

    /// <summary>The calls of methods that always throw an exception.</summary>
    private readonly HashSet<Instruction> _failures;
    private readonly Dictionary<Instruction, int> _positions = new();
    private readonly List<Loop> _loops = new();

    /// <summary>
    /// The instructions between the start of the loop and the last one that goes back there, as far as they belong to
    /// it: compilers do not mix them with others.
    /// </summary>
    public sealed record Loop(HashSet<Instruction> Code, int Length);

    /// <summary>What the method does if there is an exception between two places.</summary>
    private sealed record Handler(int TryStart, int TryEnd, Instruction Start);

    /// <summary>A way out of a loop.</summary>
    /// <param name="IsFailure">Whether there is an exception at the end of it.</param>
    public sealed record Exit(Instruction From, Instruction To, bool IsFailure);

    public ControlFlow(MethodBody body)
    {
        _instructions = body.Instructions.ToArray();
        for (var i = 0; i < _instructions.Length; i++)
        {
            _positions[_instructions[i]] = i;
        }
        _handlers = body.ExceptionHandlers
            .Where(handler => handler.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter)
            .Select(handler => new Handler(_positions[handler.TryStart], _positions[handler.TryEnd], handler.HandlerStart))
            .ToList();
        _failures = _instructions.Where(NeverReturns).ToHashSet();
        var lastJumps = new Dictionary<int, List<int>>();
        for (var i = 0; i < _instructions.Length; i++)
        {
            var targets = TargetsOf(_instructions[i]).Select(target => _positions[target]);
            foreach (var target in targets.Where(target => target <= i).Distinct())
            {
                if (!lastJumps.TryGetValue(target, out var jumps))
                {
                    lastJumps[target] = jumps = new List<int>();
                }
                jumps.Add(i);
            }
        }
        foreach (var (start, jumps) in lastJumps)
        {
            var end = jumps[^1];
            bool IsInside(Instruction instruction) => _positions[instruction] >= start && _positions[instruction] <= end;
            // It can begin anew after an exception.
            IEnumerable<Instruction> Next(Instruction instruction) =>
                Successors(instruction).Concat(HandlersOf(instruction)).Where(IsInside);
            var code = Reach(new[] { _instructions[start] }, Next);
            var predecessors = code.SelectMany(from => Next(from).Select(to => (from, to)))
                .ToLookup(edge => edge.to, edge => edge.from);
            code.IntersectWith(Reach(jumps.Select(jump => _instructions[jump]).Where(code.Contains), i => predecessors[i]));
            if (code.Count > 0)
            {
                _loops.Add(new Loop(code, end - start));
            }
        }
        _loops.Sort((one, other) => one.Length.CompareTo(other.Length));
    }

    public Loop? InnermostLoopAround(Instruction instruction) => _loops.Find(loop => loop.Code.Contains(instruction));

    /// <summary>Where the code can leave the loop, unless there is an exception.</summary>
    public List<Exit> ExitsOf(Loop loop) => loop.Code
        .SelectMany(from => Successors(from).Where(to => !loop.Code.Contains(to)).Select(to => (from, to)))
        .Where(edge => !IsAwait(edge.to))
        .Select(edge => new Exit(edge.from, edge.to, IsFailure(edge.to)))
        .ToList();

    /// <summary>Where the method goes on if an exception ends the loop.</summary>
    public IEnumerable<Instruction> HandlersOf(Loop loop) =>
        loop.Code.SelectMany(HandlersOf).Distinct().Where(start => !loop.Code.Contains(start));

    private IEnumerable<Instruction> HandlersOf(Instruction instruction) => _handlers
        .Where(handler => _positions[instruction] >= handler.TryStart && _positions[instruction] < handler.TryEnd)
        .Select(handler => handler.Start);

    /// <summary>All places that the code can reach after the instruction, unless it passes a barrier before.</summary>
    public HashSet<Instruction> ReachableAfter(Instruction instruction, Func<Instruction, bool> isBarrier) =>
        ReachableFrom(Successors(instruction), isBarrier);

    /// <summary>The same including the instructions themselves.</summary>
    public HashSet<Instruction> ReachableFrom(IEnumerable<Instruction> instructions, Func<Instruction, bool> isBarrier) =>
        Reach(instructions, next => isBarrier(next) ? Enumerable.Empty<Instruction>() : Successors(next));

    /// <summary>All places that the method can reach although it never gets directly from one instruction to the other.</summary>
    public HashSet<Instruction> ReachableWithout(Instruction from, Instruction to) =>
        Reach(_handlers.Select(handler => handler.Start).Append(_instructions[0]),
            next => next == from ? Successors(next).Where(target => target != to) : Successors(next));

    /// <summary>The method only returns there until the task that it waits for has completed.</summary>
    private bool IsAwait(Instruction start) =>
        Reach(new[] { start }, i => IsSuspension(i) ? Enumerable.Empty<Instruction>() : Successors(i).Take(1)).Any(IsSuspension);

    private static bool IsSuspension(Instruction instruction) => instruction is
    {
        OpCode.FlowControl: FlowControl.Call,
        Operand: MethodReference { Name: "AwaitUnsafeOnCompleted" or "AwaitOnCompleted" },
    };

    private bool IsFailure(Instruction start)
    {
        var code = Reach(new[] { start }, Successors);
        var ends = code.Where(i => !Successors(i).Any()).ToList();
        return ends.Count > 0 && ends.TrueForAll(i => i.OpCode.FlowControl == FlowControl.Throw || _failures.Contains(i)) &&
            // It must not begin anew somewhere else, either.
            !code.Any(i => TargetsOf(i).Any(target => _positions[target] <= _positions[i]));
    }

    private static HashSet<Instruction> Reach(IEnumerable<Instruction> starts, Func<Instruction, IEnumerable<Instruction>> next)
    {
        var reached = new HashSet<Instruction>();
        var pending = new Stack<Instruction>(starts);
        while (pending.TryPop(out var instruction))
        {
            if (reached.Add(instruction))
            {
                foreach (var successor in next(instruction))
                {
                    pending.Push(successor);
                }
            }
        }
        return reached;
    }

    /// <summary>
    /// Such as <c>Assert.Fail()</c>. In an async method, <c>throw;</c> becomes such a call as well.
    /// </summary>
    private static bool NeverReturns(Instruction instruction) =>
        instruction.OpCode.Code is Code.Call or Code.Callvirt &&
        instruction.Operand is MethodReference { ReturnType.MetadataType: MetadataType.Void } method &&
        method.TryResolve() is { } definition &&
        definition.CustomAttributes.Any(a => a.AttributeType.FullName == typeof(DoesNotReturnAttribute).FullName);

    /// <summary>Where the code can go on, unless there is an exception.</summary>
    private IEnumerable<Instruction> Successors(Instruction instruction)
    {
        if (_failures.Contains(instruction))
        {
            yield break;
        }
        if (instruction.OpCode.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw) &&
            instruction.Next != null)
        {
            yield return instruction.Next;
        }
        foreach (var target in TargetsOf(instruction))
        {
            yield return target;
        }
    }

    public static IEnumerable<Instruction> TargetsOf(Instruction instruction) => instruction.Operand switch
    {
        Instruction target => new[] { target },
        Instruction[] targets => targets,
        _ => Array.Empty<Instruction>(),
    };
}
