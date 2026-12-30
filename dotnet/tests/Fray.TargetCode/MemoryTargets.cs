using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fray.TargetLibrary;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code whose threads share more than the fields of an object: elements of arrays, for example.</summary>
public static class MemoryTargets
{
    private enum Level : byte
    {
    }

    private struct Point
    {
        public int X;
        public Inner Inner;

        public int Y { get; set; }

        public void Move() => X++;

        public void Reset() => X = 0;
    }

    private struct Inner
    {
        public byte Flag;
        public long Value;
        public int? Maybe;

        public void Grow() => Maybe = Maybe.GetValueOrDefault() + 1;
    }

    [InlineArray(3)]
    private struct Buffer
    {
        private int _first;
    }

    private class Box<T>
    {
        public T Value = default!;
        public T[] Values = new T[2];
        public (int Version, T Content) Entry;

        public T Property { get; set; } = default!;

        public void Update(Func<T, T> update) => Value = update(Value);

        public void UpdateElement(int index, Func<T, T> update) => Values[index] = update(Values[index]);

        public ref T At(int index) => ref Values[index];
    }

    private sealed class NumberBox : Box<int>
    {
    }

    private sealed class Closed
    {
        private int _number;

        public int Number => _number;

        private void Grow() => _number++;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_number")]
    private static extern ref int NumberOf(Closed closed);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Grow")]
    private static extern void Grow(Closed closed);

    private sealed unsafe class Data
    {
        public readonly sbyte[] SBytes = new sbyte[3];
        public readonly byte[] Bytes = new byte[3];
        public readonly short[] Shorts = new short[3];
        public readonly ushort[] UShorts = new ushort[3];
        public readonly int[] Ints = new int[3];
        public readonly long[] Longs = new long[3];
        public readonly nint[] NInts = new nint[3];
        public readonly float[] Floats = new float[3];
        public readonly double[] Doubles = new double[3];
        public readonly decimal[] Decimals = new decimal[3];
        public readonly char[] Chars = new char[3];
        public readonly bool[] Bools = new bool[3];
        public readonly Level[] Levels = new Level[3];
        public readonly string[] Strings = { "", "", "" };
        public readonly int?[] Nullables = new int?[3];
        public readonly int[][] Jagged = { new int[1], new int[3] };
        public readonly int[,] Grid = new int[2, 3];
        public readonly long[,,] Cube = new long[2, 2, 2];
        public readonly Point[] Points = new Point[3];
        public readonly (int, int)[] Tuples = new (int, int)[3];
        public readonly List<int[]> List = new() { new int[3] };
        public readonly Memory<int> Memory = new int[3];
        public readonly Box<int> Box = new();
        public readonly Box<string> Text = new() { Value = "" };
        public readonly NumberBox Derived = new();
        public readonly Closed Closed = new();
        public readonly StrongBox<int> StrongBox = new();
        public readonly Statistics Statistics = new();
        public readonly int* Native = (int*)NativeMemory.AllocZeroed(3, sizeof(int));
        public Point Point;
        public Range Range = new(1, 3);
        public Buffer Buffer;
        public (int Count, string Name) Tuple;
        public int? Maybe;
        public int Number;
        public volatile int VolatileNumber;

        ~Data() => NativeMemory.Free(Native);
    }

    /// <summary>Gets a number that no other object should have.</summary>
    private sealed class Numbered
    {
        public static int Last;

        public readonly int Number = ++Last;
    }

    private static Point _staticPoint;
    private static int[] _staticArray = new int[3];

    private static void Increment(ref int number) => number++;

    private static void Set(out int number, int value) => number = value;

    private static void IncrementFirst(Span<int> numbers) => numbers[0]++;

    /// <summary>Reads something and writes it again. Where that happens is all that differs.</summary>
    private static unsafe void Increment(Data data, string place)
    {
        switch (place)
        {
            case "sbyte[]": data.SBytes[1]++; break;
            case "byte[]": data.Bytes[1]++; break;
            case "short[]": data.Shorts[1]++; break;
            case "ushort[]": data.UShorts[1]++; break;
            case "int[]": data.Ints[1]++; break;
            case "long[]": data.Longs[1]++; break;
            case "nint[]": data.NInts[1]++; break;
            case "float[]": data.Floats[1]++; break;
            case "double[]": data.Doubles[1]++; break;
            case "decimal[]": data.Decimals[1]++; break;
            case "char[]": data.Chars[1]++; break;
            case "enum[]": data.Levels[1]++; break;
            case "string[]": data.Strings[1] += "x"; break;
            case "int?[]": data.Nullables[1] = data.Nullables[1].GetValueOrDefault() + 1; break;
            case "read and written on its own":
                var old = data.Ints[1];
                data.Ints[1] = old + 1;
                break;
            case "int[][]": data.Jagged[1][1]++; break;
            case "int[,]": data.Grid[1, 2]++; break;
            case "long[,,]": data.Cube[1, 0, 1] = data.Cube[1, 0, 1] + 1; break;
            case "array in a list": data.List[0][1]++; break;
            case "static array": _staticArray[1]++; break;
            case "struct in an array": data.Points[1].X++; break;
            case "struct in a struct in an array": data.Points[1].Inner.Value++; break;
            case "whole struct in an array":
                var point = data.Points[1];
                point.X++;
                data.Points[1] = point;
                break;
            case "tuple in an array": data.Tuples[1].Item2++; break;
            case "struct": data.Point.X++; break;
            case "struct in a struct": data.Point.Inner.Value++; break;
            case "static struct": _staticPoint.X++; break;
            case "property of a struct": data.Point.Y++; break;
            case "method of a struct": data.Point.Move(); break;
            case "nullable in a method of a struct": data.Point.Inner.Grow(); break;
            case "whole struct": data.Point = data.Point with { X = data.Point.X + 1 }; break;
            case "tuple": data.Tuple.Count++; break;
            case "nullable": data.Maybe = data.Maybe.GetValueOrDefault() + 1; break;
            case "inline array": data.Buffer[1]++; break;
            case "field of a generic class": data.Box.Update(x => x + 1); break;
            case "text in a generic class": data.Text.Update(x => x + "x"); break;
            case "array in a generic class": data.Box.UpdateElement(1, x => x + 1); break;
            case "tuple in a generic class": data.Box.Entry.Content++; break;
            case "whole array in a generic class": data.Box.Values = new[] { 0, data.Box.Values[1] + 1 }; break;
            case "whole tuple in a generic class": data.Box.Entry = (0, data.Box.Entry.Content + 1); break;
            case "property of a generic class": data.Box.Property++; break;
            case "derived from a generic class": data.Derived.Value++; break;
            case "ref parameter": Increment(ref data.Number); break;
            case "ref parameter for an element": Increment(ref data.Ints[1]); break;
            case "ref result": data.Box.At(1)++; break;
            case "ref variable":
                ref var element = ref data.Ints[1];
                element++;
                break;
            case "out parameter": Set(out data.Number, data.Number + 1); break;
            case "Span": IncrementFirst(data.Ints); break;
            case "Memory": data.Memory.Span[1]++; break;
            case "pointer": data.Native[1]++; break;
            case "pinned array":
                fixed (int* first = data.Ints)
                {
                    first[1]++;
                }
                break;
            case "volatile": data.VolatileNumber++; break;
            case "Volatile": Volatile.Write(ref data.Number, Volatile.Read(ref data.Number) + 1); break;
            case "Volatile for an element": Volatile.Write(ref data.Longs[1], Volatile.Read(ref data.Longs[1]) + 1); break;
            case "Volatile for a string": Volatile.Write(ref data.Strings[1], Volatile.Read(ref data.Strings[1]) + "x"); break;
            case "passed to .NET": int.TryParse($"{data.Ints[1] + 1}", out data.Ints[1]); break;
            case "private field": NumberOf(data.Closed)++; break;
            case "private method": Grow(data.Closed); break;
            case "static field in a constructor": Expect(new Numbered().Number > 0, place); break;
            case "class of .NET": data.StrongBox.Value++; break;
            case "class of another project": data.Statistics.Count++; break;
            case "static field of another project": Statistics.Total++; break;
            case "struct of another project": data.Statistics.Extremes.Largest++; break;
            case "class of another project, passed to .NET":
                int.TryParse($"{data.Statistics.Count + 1}", out data.Statistics.Count);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(place), place, null);
        }
    }

    private static unsafe double Count(Data data) =>
        data.SBytes[1] + data.Bytes[1] + data.Shorts[1] + data.UShorts[1] + data.Ints[1] + data.Longs[1] +
        data.NInts[1] + data.Floats[1] + data.Doubles[1] + (double)data.Decimals[1] + data.Chars[1] +
        (byte)data.Levels[1] + data.Strings[1].Length + (data.Nullables[1] ?? 0) + data.Jagged[1][1] +
        data.Grid[1, 2] + data.Cube[1, 0, 1] + data.List[0][1] + _staticArray[1] + data.Points[1].X +
        data.Points[1].Inner.Value + data.Tuples[1].Item2 + data.Point.X + data.Point.Y + data.Point.Inner.Value +
        (data.Point.Inner.Maybe ?? 0) + _staticPoint.X + data.Tuple.Count + (data.Maybe ?? 0) + data.Buffer[1] +
        data.Box.Value + data.Text.Value.Length + data.Box.Values[1] + data.Box.Entry.Content + data.Box.Property +
        data.Derived.Value + data.Number + data.Ints[0] + data.Memory.Span[1] + data.Native[1] + data.VolatileNumber +
        data.Closed.Number + Numbered.Last + data.StrongBox.Value + data.Statistics.Count + Statistics.Total + data.Statistics.Extremes.Largest;

    private static Data Reset()
    {
        _staticPoint = default;
        _staticArray = new int[3];
        Numbered.Last = 0;
        Statistics.Total = 0;
        return new Data();
    }

    public static void Unlocked(string place)
    {
        var data = Reset();
        Both(() => Increment(data, place));
        var count = Count(data);
        Expect(count == 2, $"Lost update: {count}");
    }

    public static void Locked(string place)
    {
        var data = Reset();
        Both(() =>
        {
            lock (data)
            {
                Increment(data, place);
            }
        });
        var count = Count(data);
        Expect(count == 2, $"Lost update despite the lock: {count}");
    }

    /// <summary>One of the threads looks at something twice. Reading has to be a scheduling point, too.</summary>
    public static void OnlyReads(string place)
    {
        var data = Reset();
        var (before, after) = (false, false);
        bool Read() => place switch
        {
            "bool[]" => data.Bools[1],
            "struct in an array" => data.Points[1].Inner.Flag != 0,
            "method of .NET" => data.Point.Inner.Maybe.HasValue,
            // Reads both ends of the range, although it can only be replaced as a whole.
            "readonly struct" => data.Range.Length != 2,
            _ => throw new ArgumentOutOfRangeException(nameof(place), place, null),
        };
        var reader = new Thread(() =>
        {
            before = Read();
            after = Read();
        });
        var writer = new Thread(() =>
        {
            data.Bools[1] = true;
            data.Points[1].Inner.Flag = 1;
            data.Point.Inner.Maybe = 5;
            data.Range = new Range(5, 7);
        });
        reader.Start();
        writer.Start();
        reader.Join();
        writer.Join();
        Expect(before == after, "It has changed in between.");
    }

    private sealed class Registry
    {
        private readonly Dictionary<int, string> _names = new();

        public void Register(int id, string name)
        {
            if (!_names.ContainsKey(id))
            {
                _names.Add(id, name);
            }
        }
    }

    /// <summary>The field is readonly, but what it refers to is not.</summary>
    public static void ChecksBeforeItAdds()
    {
        var registry = new Registry();
        Both(() => registry.Register(1, "x"));
    }

    public static void WritesEveryElementOnce()
    {
        var squares = new int[4];
        var threads = Enumerable.Range(0, 4).Select(i => new Thread(() => squares[i] = i * i)).ToArray();
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }
        Expect(squares.SequenceEqual(new[] { 0, 1, 4, 9 }), string.Join(", ", squares));
    }

    /// <summary>The threads share many elements, and use each of them somewhere else in the code.</summary>
    /// <param name="onIncrement">Gets the number of the thread.</param>
    public static void IncrementsManyElements(Action<int> onIncrement)
    {
        var counters = new int[24];
        var increments = new Action[]
        {
            () => counters[0]++, () => counters[1]++, () => counters[2]++, () => counters[3]++, () => counters[4]++,
            () => counters[5]++, () => counters[6]++, () => counters[7]++, () => counters[8]++, () => counters[9]++,
            () => counters[10]++, () => counters[11]++, () => counters[12]++, () => counters[13]++, () => counters[14]++,
            () => counters[15]++, () => counters[16]++, () => counters[17]++, () => counters[18]++, () => counters[19]++,
            () => counters[20]++, () => counters[21]++, () => counters[22]++, () => counters[23]++,
        };
        var threads = Enumerable.Range(0, 2).Select(i => new Thread(() =>
        {
            foreach (var increment in increments)
            {
                increment();
                onIncrement(i);
            }
        })).ToArray();
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }
    }

    // -----------------------------------------------------------------
    // Data of a single thread
    // -----------------------------------------------------------------

    private static readonly Point Unit = new() { X = 1, Inner = new Inner { Value = 2 } };

    private readonly struct Range
    {
        public readonly int Start;
        public readonly int End;

        public Range(int start, int end) => (Start, End) = (start, end);

        public int Length => End - Start;
    }

    private sealed class Table
    {
        private readonly int[] _squares = new int[10];
        private readonly int[] _cubes;
        private readonly int[,] _grid;
        private Point _origin;

        public Table()
        {
            _origin.X = 1;
            _origin.Inner = new Inner { Value = _origin.X };
            for (var i = 0; i < _squares.Length; i++)
            {
                _squares[i] = i * i;
            }
            var cubes = new int[10];
            for (var i = 0; i < cubes.Length; i++)
            {
                cubes[i] = i * _squares[i];
            }
            _cubes = cubes;
            _grid = new int[2, 2];
            _grid[1, 1] = _cubes[9];
        }
    }

    private static int Sum(ReadOnlySpan<int> numbers)
    {
        var sum = 0;
        for (var i = 0; i < numbers.Length; i++)
        {
            sum += numbers[i];
        }
        return sum;
    }

    public static void UsesPrivateData(string kind)
    {
        switch (kind)
        {
            case "array":
                var numbers = new int[100];
                for (var i = 0; i < numbers.Length; i++)
                {
                    numbers[i] = i;
                    numbers[i]++;
                }
                foreach (var number in numbers)
                {
                    Expect(number > 0, "array");
                }
                break;
            case "array with several dimensions":
                var grid = new int[10, 10];
                for (var i = 0; i < 100; i++)
                {
                    grid[i / 10, i % 10] += i;
                }
                Expect(grid[9, 9] == 99, "grid");
                break;
            case "array of LINQ":
                var copy = Enumerable.Range(0, 100).ToArray();
                for (var i = 0; i < copy.Length; i++)
                {
                    copy[i] *= 2;
                }
                Expect(copy[99] == 198, "copy");
                break;
            case "array of a method of .NET":
                var parts = "a,b,c".Split(',');
                for (var i = 1; i < parts.Length; i++)
                {
                    parts[0] += parts[i];
                }
                Expect(parts[0] == "abc", "parts");
                break;
            case "new array":
                Expect(Enumerable.SequenceEqual(new[] { kind.Length, kind.Length + 1 }, new[] { 9, 10 }), "new array");
                break;
            case "struct":
                var point = new Point { X = 1, Y = 2 };
                for (var i = 0; i < 100; i++)
                {
                    point.Move();
                    point.Inner.Value++;
                    point.Inner.Grow();
                }
                var other = point;
                Expect(other.X == 101 && other.Inner.Value == 100 && other.Inner.Maybe == 100, "struct");
                break;
            case "ref":
                var local = 0;
                ref var alias = ref local;
                for (var i = 0; i < 100; i++)
                {
                    Increment(ref local);
                    alias++;
                }
                Expect(local == 200, "ref");
                break;
            case "stackalloc":
                Span<int> span = stackalloc int[100];
                for (var i = 0; i < span.Length; i++)
                {
                    span[i] = i;
                }
                Expect(Sum(span) == 4950, "stackalloc");
                break;
            case "text":
                var letters = 0;
                foreach (var letter in kind.AsSpan())
                {
                    letters += letter;
                }
                Expect(letters > 0, "text");
                break;
            case "readonly field":
                for (var i = 0; i < 100; i++)
                {
                    Expect(Unit.X + Unit.Inner.Value == 3, "readonly field");
                }
                break;
            case "new struct":
                Expect(new Range(1, 5).Length == 4, "new struct");
                break;
            case "sum":
                for (var i = 0; i < 100; i++)
                {
                    Expect(Math.Max(i + 1, i - 1) == i + 1 && Math.Abs(i - 0.5) < 100, "sum");
                }
                break;
            case "constant of .NET":
                Expect(string.Empty.Length == 0, "constant of .NET");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    public static int Read(int[] numbers, int index) => numbers[index];

    public static int Write(int[] numbers, int index) => numbers[index] = 5;

    public static int Increment(int[] numbers, int index) => numbers[index]++;

    private sealed class Optional<T>
    {
        private T _value;

        public Optional(T value) => _value = value;

        /// <summary>The method is called for the field itself or, if the type is a class, for a copy.</summary>
        public string? Print() => _value?.ToString();
    }

    private sealed class Copy
    {
        public readonly int Value;

        public Copy(Box<int> original) => Value = original.Value;
    }

    private static ref readonly int FirstOf(int[] numbers) => ref numbers[0];

    private static int XOfEither(Point[] points, bool first) => (first ? ref points[0] : ref points[1]).X;

    /// <summary>Nothing but one access concerns memory that other threads might know.</summary>
    public static void AccessesOnce(string kind) =>
        AccessOnce(kind, new int[3], new long[3], new[] { "a", "b" }, new int[2, 2], new Point[2], new Box<Point>());

    private static unsafe void AccessOnce(string kind, int[] numbers, long[] longs, string[] texts, int[,] grid, Point[] points,
        Box<Point> box)
    {
        switch (kind)
        {
            case "read an element": Expect(numbers[1] == 0, kind); break;
            case "write an element": numbers[1] = 5; break;
            case "read a long": Expect(longs[1] == 0, kind); break;
            case "write a long": longs[1] = 5; break;
            case "read an object": Expect(texts[1] == "b", kind); break;
            case "write an object": texts[1] = kind; break;
            case "read from a grid": Expect(grid[1, 1] == 0, kind); break;
            case "write to a grid": grid[1, 1] = 5; break;
            case "read a struct": Expect(points[1] is { X: 0, Y: 0 }, kind); break;
            case "write a struct": points[1] = new Point { X = 5 }; break;
            case "reset a struct": points[1] = default; break;
            case "read from a struct": Expect(points[1].X == 0, kind); break;
            case "write to a struct": points[1].X = 5; break;
            case "read a field": Expect(box.Value is { X: 0, Y: 0 }, kind); break;
            case "write a field": box.Value = new Point { X = 5 }; break;
            case "reset a field": box.Value = default; break;
            case "read a static field": Expect(_staticPoint.X == 0, kind); break;
            case "write a static field": _staticPoint.X = 0; break;
            case "generic value that is not null": Expect(new Optional<int>(5).Print() == "5", kind); break;
            case "generic object that is not null": Expect(new Optional<string>("x").Print() == "x", kind); break;
            case "one of two places": Expect(XOfEither(points, first: false) == 0, kind); break;
            case "one of two places next to a local one":
                var (mine, other) = (0, 0);
                Expect(!Unsafe.AreSame(ref kind.Length > 0 ? ref numbers[0] : ref numbers[1],
                    ref kind.Length > 0 ? ref mine : ref other), kind);
                break;
            case "readonly reference": Expect(FirstOf(numbers).ToString() == "0", kind); break;
            case "class of .NET": Expect(new StrongBox<int>(5).Value == 5, kind); break;
            case "class of another project": Expect(new Statistics().Count == 0, kind); break;
            case "readonly field of another project": Expect(Statistics.Names != null, kind); break;
            case "parameter of a constructor": Expect(new Copy(new Box<int>()) != null, kind); break;
            case "reference to an element": Set(ref numbers[1]); break;
            case "method of a struct": points[1].Reset(); break;
            case "calculated pointer":
                fixed (int* first = numbers)
                {
                    Expect(int.TryParse("5", out first[1]), kind);
                }
                break;
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private static void Set(ref int place) => place = 5;

    private static int _staticNumber = 0;

    /// <summary>The field is the first thing that the block needs, or what follows it.</summary>
    public static void AccessesAFieldAtTheStart(string kind)
    {
        var number = kind.Length;
        switch (kind)
        {
            case "of a try block":
                try
                {
                    number = _staticNumber;
                }
                finally
                {
                    PassOn(kind);
                }
                break;
            case "of a finally block":
                try
                {
                    PassOn(kind);
                }
                finally
                {
                    number = _staticNumber;
                }
                break;
            case "of what follows a finally block":
                try
                {
                    PassOn(kind);
                }
                finally
                {
                    PassOn(kind);
                }
                number = _staticNumber;
                break;
            default:
                switch (kind.Length)
                {
                    case 7: number = 7; break;
                    case 8: number = 8; break;
                    case 9: number = _staticNumber; break;
                    case 10: number = 10; break;
                }
                break;
        }
        Expect(number == 0, kind);
    }

    public static void EntersATryBlockAgainAndAgain(Action enter, Action leave)
    {
        while (true)
        {
            enter();
            try
            {
                if (_staticNumber != 0)
                {
                    return;
                }
            }
            finally
            {
                leave();
            }
        }
    }

    private static int[] ToArray() => new int[3];

    private static void PassOn(object? anything)
    {
    }

    private static void PassOn(ref int[] numbers)
    {
    }

    /// <summary>Other threads might know the array when the method writes to it.</summary>
    public static void PassesAnArrayOn(string kind)
    {
        var numbers = kind.Length > 0 ? ToArray() : null!;
        var own = new int[3];
        // Each case needs a variable of its own: what one of them does would count for all of them.
        switch (kind)
        {
            case "to a method":
                var passed = new int[3];
                PassOn(passed);
                passed[1] = 5;
                break;
            case "by reference":
                var referenced = new int[3];
                PassOn(ref referenced);
                referenced[1] = 5;
                break;
            case "that or another one":
                var maybe = new int[3];
                PassOn(numbers.Length == 3 ? maybe : numbers);
                maybe[1] = 5;
                break;
            case "in another variable":
                var original = new int[3];
                var alias = original;
                PassOn(alias);
                original[1] = 5;
                break;
            case "to a field":
                (_staticNumbers = new int[3])[1] = 5;
                break;
            case "to a field of an object":
                var stored = new int[3];
                new Box<int[]>().Value = stored;
                stored[1] = 5;
                break;
            case "from a method":
                var received = ToArray();
                received[1] = 5;
                break;
            case "from another project":
                var history = new Statistics().ToArray();
                history[1] = 5;
                break;
            case "from there or new":
                var either = numbers.Length == 3 ? numbers : new int[3];
                either[1] = 5;
                break;
            case "from another variable":
                var replaced = new int[3];
                replaced = numbers;
                replaced[1] = 5;
                break;
            case "not at all":
                own[1] = 5;
                break;
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private static int[]? _staticNumbers;

    private class PassesItselfOn
    {
        public int Value;

        public PassesItselfOn()
        {
            PassOn(this);
            Value = 5;
        }
    }

    private sealed class MayPassItselfOn
    {
        public int Value;

        public MayPassItselfOn(bool really)
        {
            PassOn(really ? this : null);
            Value = 5;
        }
    }

    private sealed class PassesItselfOnToAField
    {
        public int Value;

        public PassesItselfOnToAField(Box<object> box)
        {
            box.Value = this;
            Value = 5;
        }
    }

    private sealed class PassesItselfOnWithAnArray
    {
        public readonly int[] Numbers = new int[3];

        public PassesItselfOnWithAnArray()
        {
            PassOn(this);
            Numbers[1] = 5;
        }
    }

    private sealed class PassesItselfOnInALambda
    {
        public readonly Func<int> Get;
        public int Value;

        public PassesItselfOnInALambda()
        {
            Get = () => Value;
            Value = 5;
        }
    }

    private class Base
    {
        protected readonly string Name = "base";
    }

    private sealed class Derived : Base
    {
        public readonly int[] Numbers = { 1, 2, 3 };
        public int Value = 4;

        public Derived() => Value = 5;
    }

    private sealed class CallsAnotherConstructor
    {
        public int Value;

        private CallsAnotherConstructor(int value) => Value = value;

        public CallsAnotherConstructor() : this(4) => Value = 5;
    }

    private sealed class DerivedFromPassesItselfOn : PassesItselfOn
    {
        public int Other = 4;

        public DerivedFromPassesItselfOn() => Other = 5;
    }

    private sealed class DerivedFromAnotherProject : Registered
    {
        public int Value;

        public DerivedFromAnotherProject() => Value = 5;
    }

    private sealed class CallsConstructorThatPassesItOn
    {
        public int Value;

        private CallsConstructorThatPassesItOn(int value) => PassOn(value > 0 ? this : null);

        public CallsConstructorThatPassesItOn() : this(4) => Value = 5;
    }

    private sealed class DerivedFromDotNet : List<int>
    {
        public int Value;

        public DerivedFromDotNet() => Value = 5;
    }

    private sealed class PassesItsArrayOn
    {
        private readonly int[] _numbers = new int[3];

        public PassesItsArrayOn()
        {
            PassOn(_numbers);
            _numbers[1] = 5;
        }
    }

    private sealed class PassesItsArrayOnByReference
    {
        private int[] _numbers = new int[3];

        public PassesItsArrayOnByReference()
        {
            PassOn(ref _numbers);
            _numbers[1] = 5;
        }
    }

    private sealed class GetsItsArray
    {
        private readonly int[] _numbers;

        public GetsItsArray(int[] numbers)
        {
            _numbers = numbers;
            _numbers[1] = 5;
        }
    }

    private class GetsItsArrayFromAnotherConstructor
    {
        protected readonly int[] Numbers;

        protected GetsItsArrayFromAnotherConstructor(int[] numbers) => Numbers = numbers;

        public GetsItsArrayFromAnotherConstructor() : this(ToArray()) => Numbers[1] = 5;
    }

    private sealed class GetsItsArrayFromItsBaseClass : GetsItsArrayFromAnotherConstructor
    {
        public GetsItsArrayFromItsBaseClass() : base(ToArray()) => Numbers[1] = 5;
    }

    /// <summary>Other threads might know the object, or its array, when the constructor writes to it.</summary>
    public static void ConstructsAnObject(string kind) => PassOn(kind switch
    {
        "passes itself on" => new PassesItselfOn(),
        "may pass itself on" => new MayPassItselfOn(kind.Length > 0),
        "passes itself on to a field" => new PassesItselfOnToAField(new Box<object>()),
        "passes itself on with an array" => new PassesItselfOnWithAnArray(),
        "passes itself on in a lambda" => new PassesItselfOnInALambda(),
        "is derived" => new Derived(),
        "is derived from a class of .NET" => new DerivedFromDotNet(),
        "is derived from a class that passes it on" => new DerivedFromPassesItselfOn(),
        "is derived from a class of another project" => new DerivedFromAnotherProject(),
        "calls another constructor" => new CallsAnotherConstructor(),
        "calls another constructor that passes it on" => new CallsConstructorThatPassesItOn(),
        "passes its array on" => new PassesItsArrayOn(),
        "passes its array on by reference" => new PassesItsArrayOnByReference(),
        "gets its array" => new GetsItsArray(ToArray()),
        "gets its array from another constructor" => new GetsItsArrayFromAnotherConstructor(),
        "gets its array from its base class" => new GetsItsArrayFromItsBaseClass(),
        "keeps everything to itself" => new Table(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    });

    private sealed class StartsAThread
    {
        private readonly Thread _thread;
        private int _count;

        public StartsAThread()
        {
            _thread = new Thread(() => _count++);
            _thread.Start();
            _count++;
            _thread.Join();
        }

        public int Count => _count;
    }

    private abstract class Worker
    {
        protected Worker()
        {
            Thread = new Thread(Run);
            Thread.Start();
        }

        protected Thread Thread { get; }

        protected abstract void Run();
    }

    private sealed class Counter : Worker
    {
        private int _count;

        public Counter()
        {
            _count++;
            Thread.Join();
        }

        public int Count => _count;

        protected override void Run() => _count++;
    }

    public static void CountsInAConstructor(string kind)
    {
        var count = kind == "of a base class" ? new Counter().Count : new StartsAThread().Count;
        Expect(count == 2, $"Lost update: {count}");
    }

    /// <summary>The compiler turns the variables into fields, so that they survive the <c>await</c>.</summary>
    public static void KeepsAStructDuringAnAwait(string kind, bool update)
    {
        static async Task UpdateInLocalFunction(bool update)
        {
            var point = new Point();
            await Task.Yield();
            if (update)
            {
                point.X++;
                point.Inner.Value += 2;
            }
            Expect(point.X * 2 == point.Inner.Value, "Not updated.");
        }

        Func<bool, Task> run = kind switch
        {
            "method" => UpdateAfterAwait,
            "local function" => UpdateInLocalFunction,
            "lambda" => async update =>
            {
                var point = new Point();
                await Task.Yield();
                if (update)
                {
                    point.X++;
                    point.Inner.Value += 2;
                }
                Expect(point.X * 2 == point.Inner.Value, "Not updated.");
            },
            _ => async update =>
            {
                var point = new Point();
                await Task.Yield();
                if (update)
                {
                    point.X++;
                    point.Inner.Value += 2;
                }
                Expect(point.X * 2 == point.Inner.Value, kind);
            },
        };
        run(update).Wait();
    }

    private static async Task UpdateAfterAwait(bool update)
    {
        var number = 0;
        var point = new Point();
        await Task.Yield();
        if (update)
        {
            point.X++;
            point.Inner.Value += 2;
            number++;
        }
        Expect(point.X >= number, "Not updated.");
    }
}
