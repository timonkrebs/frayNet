using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Fray.Xunit;

/// <summary>
/// Returns the arguments for the next iteration, which must not see what the last one has done to them.
/// </summary>
/// <param name="toDispose">Gets what has to be disposed of at the end of the iteration.</param>
internal delegate object?[] DataRowSource(List<IDisposable> toDispose);

internal static class DataRow
{
    public static DataRowSource Copy(object?[] row)
    {
        if (row.All(IsImmutable))
        {
            return _ => row;
        }
        var serialized = SerializationHelper.Serialize(row);
        return toDispose =>
        {
            var copy = SerializationHelper.Deserialize<object?[]>(serialized);
            toDispose.AddRange(copy.OfType<IDisposable>());
            return copy;
        };
    }

    /// <summary>For data that cannot be serialized: gets it once more.</summary>
    /// <param name="testMethod">The test.</param>
    /// <param name="rowNumber">Which row it is, beginning with 1.</param>
    /// <param name="known">
    /// What was in any of the rows before. If it is there again, it is for all iterations, and xUnit disposes of it
    /// in the end.
    /// </param>
    /// <param name="diagnosticMessageSink">For xUnit.</param>
    public static DataRowSource GetAgain(ITestMethod testMethod, int rowNumber, IReadOnlySet<object> known,
        IMessageSink diagnosticMessageSink) => toDispose =>
    {
        var rows = new List<object?[]>();
        foreach (var row in GetAll(testMethod, diagnosticMessageSink))
        {
            rows.Add(row);
            // The other rows were only created for this iteration as well.
            toDispose.AddRange(row.OfType<IDisposable>().Where(value => !known.Contains(value)));
        }
        return rows.ElementAtOrDefault(rowNumber - 1) ?? throw new InvalidOperationException(
            $"There was no row {rowNumber} when Fray got the data of the test once more. It does that for every " +
            "iteration, because the test could have changed the data. Return the same rows each time, or only pass " +
            "values that the test cannot change, such as numbers and strings.");
    };

    private static IEnumerable<object?[]> GetAll(ITestMethod testMethod, IMessageSink diagnosticMessageSink) =>
        from attribute in testMethod.Method.GetCustomAttributes(typeof(DataAttribute))
        let discovererAttribute = attribute.GetCustomAttributes(typeof(DataDiscovererAttribute)).First()
        let discoverer = ExtensibilityPointFactory.GetDataDiscoverer(diagnosticMessageSink, discovererAttribute)
        from row in discoverer.GetData(attribute, testMethod.Method)
        select row;

    public static bool IsImmutable(object? value) =>
        value is null or string or decimal or DateTime or DateTimeOffset or TimeSpan or Guid or Type ||
        value.GetType() is { IsPrimitive: true } or { IsEnum: true };

    /// <summary>What xUnit does with a row before it calls the test.</summary>
    public static object?[] Convert(MethodInfo testMethod, object?[] row)
    {
        var parameterTypes = testMethod.GetParameters().Select(p => p.ParameterType).ToArray();
        return Reflector.ConvertArguments(testMethod.ResolveMethodArguments(row), parameterTypes);
    }
}
