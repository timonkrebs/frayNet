using System.Collections;
using Fray.Xunit;
using Xunit;
using Xunit.Abstractions;

namespace Fray.XunitTargets;

public class TheoryTests
{
    [FrayTheory(Iterations = 3), InlineData(1, "a"), InlineData(2, null), InlineData(3, "c", Skip = "Skipped.")]
    public void SimpleValues(int number, string? text) => Journal.Add($"{number} {text}");

    [FrayTheory(Iterations = 3), InlineData(1, 2, "3", "4"), InlineData(1)]
    public void ConvertsValues(long number, double other = 5, params string[] others) =>
        Journal.Add($"{number} {other} {string.Join('+', others)}");

    [FrayTheory(Iterations = 3), InlineData("8d8e9a5c-6e53-4b0c-a7e5-5d5f0c1b2a3d", "2027-01-02", 2, "text")]
    public void ConvertsToOtherTypes(Guid id, DateTime date, DayOfWeek day, Wrapped wrapped) =>
        Journal.Add($"{id} {date:O} {day} {wrapped.Text}");

    [FrayTheory(Iterations = 3), InlineData(1), InlineData("a")]
    public void Generic<T>(T value) => Journal.Add($"{typeof(T).Name} {value}");

    [FrayTheory(Iterations = 3), InlineData(new[] { 3, 1, 2 }), InlineData(new int[0])]
    public void CanChangeAnArray(int[] numbers)
    {
        Journal.Add(string.Join(" ", numbers));
        Array.Sort(numbers);
        Journal.Add(string.Join(" ", numbers));
    }

    [FrayTheory(Iterations = 3), MemberData(nameof(SerializableRows))]
    public void CanChangeASerializableObject(Counter counter, int expected)
    {
        Journal.Add($"{counter.Value} {expected}");
        counter.Value++;
    }

    public static TheoryData<Counter, int> SerializableRows => new()
    {
        { new Counter { Value = 1 }, 1 },
        { new Counter { Value = 2 }, 2 },
    };

    [FrayTheory(Iterations = 3), MemberData(nameof(Queues)), MemberData(nameof(MoreQueues), 2), ClassData(typeof(OtherQueues))]
    public void CanChangeAnyObject(Queue<int> queue, string name)
    {
        Journal.Add($"{name}: {string.Join(" ", queue)}");
        queue.Enqueue(1);
    }

    public static IEnumerable<object[]> Queues()
    {
        yield return [new Queue<int>(), "empty"];
        yield return [new Queue<int>([5]), "one"];
    }

    public static TheoryData<Queue<int>, string> MoreQueues(int count) => new()
    {
        { new Queue<int>(Enumerable.Range(0, count)), $"{count}" },
    };

    private class OtherQueues : IEnumerable<object[]>
    {
        public IEnumerator<object[]> GetEnumerator()
        {
            yield return [new Queue<int>([6]), "six"];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [FrayTheory(Iterations = 3), MemberData(nameof(Types))]
    public void ValuesThatNobodyCanChange(Type type, object? value) => Journal.Add($"{type.Name} {value}");

    public static IEnumerable<object?[]> Types => [[typeof(int), 1], [typeof(decimal), 1.5m], [typeof(string), null]];

    [FrayTheory(Iterations = 3), InlineData(1, 2), InlineData(1)]
    public void TooManyOrTooFewValues(int number) => Journal.Add($"{number}");

    [FrayTheory(Iterations = 3)]
    public void NoValues(int number) => Journal.Add($"{number}");

    [FrayTheory(Iterations = 3, Skip = "Skipped."), InlineData(1)]
    public void Skipped(int number) => Journal.Add($"{number}");

    [FrayTheory(Iterations = 3), MemberData(nameof(BrokenRows))]
    public void RowsThatCannotBeRead(int number) => Journal.Add($"{number}");

    public static IEnumerable<object[]> BrokenRows => throw new InvalidOperationException("There are no rows.");

    public sealed record Wrapped(string Text)
    {
        public static implicit operator Wrapped(string text) => new(text);
    }

    public sealed class Counter : IXunitSerializable
    {
        public int Value { get; set; }

        public void Deserialize(IXunitSerializationInfo info) => Value = info.GetValue<int>("Value");

        public void Serialize(IXunitSerializationInfo info) => info.AddValue("Value", Value);

        public override string ToString() => "counter";
    }
}

/// <summary>xUnit disposes of the data after a theory.</summary>
public class DisposableRowTests
{
    [FrayTheory(Iterations = 2), MemberData(nameof(NewRows))]
    public void HasItsOwnObject(Resource resource) => Use(resource);

    public static IEnumerable<object[]> NewRows() => [[new Resource(1)], [new Resource(2)]];

    [FrayTheory(Iterations = 2), MemberData(nameof(SharedRows))]
    public void SharesAnObject(Resource resource, int number) => Use(resource, number);

    public static IEnumerable<object[]> SharedRows { get; } = CreateSharedRows();

    private static IEnumerable<object[]> CreateSharedRows()
    {
        var shared = new Resource(0);
        return [[shared, 1], [shared, 2]];
    }

    [FrayTheory(Iterations = 2), InlineData(3)]
    [MemberData(nameof(SerializableRows))]
    public void HasItsOwnCopy(SerializableResource resource) => Use(resource);

    public static IEnumerable<object[]> SerializableRows() => [[new SerializableResource { Number = 4 }]];

    private static void Use(Resource resource, int? number = null)
    {
        if (resource.IsDisposed)
        {
            throw new ObjectDisposedException($"{resource}");
        }
        Journal.Add($"test {number} with {resource}");
    }

    public class Resource(int number) : IDisposable
    {
        public int Number { get; set; } = number;

        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            IsDisposed = true;
            Journal.Add($"{this} disposed");
        }

        public override string ToString() => $"resource {Number}";
    }

    public sealed class SerializableResource() : Resource(0), IXunitSerializable
    {
        public void Deserialize(IXunitSerializationInfo info) => Number = info.GetValue<int>("Number");

        public void Serialize(IXunitSerializationInfo info) => info.AddValue("Number", Number);

        public static implicit operator SerializableResource(int number) => new() { Number = number };
    }
}

public class UnstableRowTests
{
    private static int _count;

    [FrayTheory(Iterations = 3), MemberData(nameof(FewerEachTime))]
    public void RowsDisappear(Queue<int> queue) => Journal.Add($"{queue.Peek()}");

    public static IEnumerable<object[]> FewerEachTime()
    {
        _count++;
        return Enumerable.Range(_count, Math.Max(0, 4 - _count)).Select(number => new object[] { new Queue<int>([number]) });
    }
}

public class ReportingTheoryTests
{
    /// <summary>Relative to the working directory of the test process.</summary>
    public const string Reports = "fraytheory-reports";

    [FrayTheory(Iterations = 1, ReportDirectory = Reports), InlineData(1), InlineData(2), InlineData(3)]
    public void SavesItsFailure(int number) => throw new InvalidOperationException($"{number} is wrong.");

    [FrayTheory(Replay = $"{Reports}/Fray.XunitTargets.{nameof(ReportingTheoryTests)}.{nameof(ReplaysOneRow)}-row2/recording_0")]
    [InlineData(1), InlineData(2), InlineData(3)]
    public void ReplaysOneRow(int number) => SavesItsFailure(number);

    /// <summary>Somebody has renamed or moved the recording.</summary>
    [FrayTheory(Replay = $"{Reports}/another name"), InlineData(1), InlineData(2)]
    public void ReplaysEveryRow(int number) => SavesItsFailure(number);
}
