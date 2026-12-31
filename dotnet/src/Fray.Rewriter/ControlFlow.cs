using System.Diagnostics.CodeAnalysis;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>Knows where the code of a method can go on, and which parts of it are repeated.</summary>
internal sealed class ControlFlow
{
    private readonly Instruction[] _instructions;
    private readonly List<Handler> _handlers;

    /// <summary>Where the method and all of its handlers begin. The code gets there in a way that is not known.</summary>
    private readonly List<Instruction> _entries;

    /// <summary>The code that runs before an exception leaves a block, and also if there is none.</summary>
    private readonly List<(int Start, int End)> _cleanups;

    /// <summary>The calls of methods that always throw an exception.</summary>
    private readonly HashSet<Instruction> _failures;
    private readonly Dictionary<Instruction, int> _positions = new();
    private readonly List<Loop> _loops = new();

    /// <summary>
    /// The instructions between the start of the loop and the last one that goes back there, as far as they belong to
    /// it: compilers do not mix them with others.
    /// </summary>
    public sealed record Loop(HashSet<Instruction> Code, int Start, int End)
    {
        public int Length => End - Start;
    }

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
        _entries = body.ExceptionHandlers.SelectMany(handler => new[] { handler.FilterStart, handler.HandlerStart })
            .OfType<Instruction>().Append(_instructions[0]).ToList();
        _cleanups = body.ExceptionHandlers
            .Where(handler => handler.HandlerType is ExceptionHandlerType.Finally or ExceptionHandlerType.Fault)
            .Select(handler => (_positions[handler.HandlerStart],
                handler.HandlerEnd == null ? _instructions.Length : _positions[handler.HandlerEnd]))
            .ToList();
        _failures = _instructions.Where(NeverReturns).ToHashSet();
        FindLoops();
    }

    private void FindLoops()
    {
        var jumpsTo = new SortedDictionary<int, List<int>>();
        for (var i = 0; i < _instructions.Length; i++)
        {
            var targets = TargetsOf(_instructions[i]).Select(target => _positions[target]);
            foreach (var target in targets.Where(target => target <= i).Distinct())
            {
                if (!jumpsTo.TryGetValue(target, out var jumps))
                {
                    jumpsTo[target] = jumps = new List<int>();
                }
                jumps.Add(i);
            }
        }
        var regions = new List<(int Start, int End)>();
        foreach (var (first, jumps) in jumpsTo)
        {
            var end = jumps[^1];
            // If the body begins with another loop, the compiler goes right back to the condition of that one.
            var start = regions.Where(other => other.End >= first && other.End < end).Select(other => other.Start)
                .Append(first).Min();
            regions.Add((start, end));
            bool IsInside(Instruction instruction) => _positions[instruction] >= start && _positions[instruction] <= end;
            // It can begin anew after an exception.
            IEnumerable<Instruction> Next(Instruction instruction) =>
                Successors(instruction).Concat(HandlersOf(instruction)).Where(IsInside);
            var code = Reach(new[] { _instructions[first] }, Next);
            var predecessors = code.SelectMany(from => Next(from).Select(to => (from, to)))
                .ToLookup(edge => edge.to, edge => edge.from);
            code.IntersectWith(Reach(jumps.Select(jump => _instructions[jump]).Where(code.Contains), i => predecessors[i]));
            if (code.Count > 0)
            {
                _loops.Add(new Loop(code, start, end));
            }
        }
        _loops.Sort((one, other) => one.Length.CompareTo(other.Length));
    }

    public Loop? InnermostLoopAround(Instruction instruction) => _loops.Find(loop => loop.Code.Contains(instruction));

    /// <summary>All instructions from the start of the loop to its end, or of the whole method if there is none.</summary>
    public ArraySegment<Instruction> RegionOf(Loop? loop) => loop == null
        ? _instructions
        : new ArraySegment<Instruction>(_instructions, loop.Start, loop.Length + 1);

    /// <summary>Whether it is in a <c>finally</c> block that the other one is not in. Nothing is known about what comes after that.</summary>
    public bool IsInCleanupWithout(Instruction instruction, Instruction other) => _cleanups.Exists(cleanup =>
        IsIn(instruction, cleanup) && !IsIn(other, cleanup));

    private bool IsIn(Instruction instruction, (int Start, int End) part) =>
        _positions[instruction] >= part.Start && _positions[instruction] < part.End;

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
        Reach(_entries, next => next == from ? Successors(next).Where(target => target != to) : Successors(next));

    /// <summary>The method only returns there until the task that it waits for has completed.</summary>
    private bool IsAwait(Instruction start) =>
        // It has just asked whether the task has. Further on, it may wait for another one.
        Reach(new[] { start }, i => IsSuspension(i) || IsCallOf(i, "get_IsCompleted")
            ? Enumerable.Empty<Instruction>()
            : Successors(i).Take(1)).Any(IsSuspension);

    private static bool IsSuspension(Instruction instruction) =>
        IsCallOf(instruction, "AwaitUnsafeOnCompleted") || IsCallOf(instruction, "AwaitOnCompleted");

    private static bool IsCallOf(Instruction instruction, string name) =>
        instruction.OpCode.FlowControl == FlowControl.Call && instruction.Operand is MethodReference method && method.Name == name;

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
