using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Fray.Xunit;

/// <summary>
/// The arguments of a test. Each of these functions returns those for the next iteration, which must not see what the last
/// one has done to them.
/// </summary>
internal static class DataRow
{
    public static Func<object?[]> Copy(object?[] row)
    {
        if (row.All(IsImmutable))
        {
            return () => row;
        }
        var serialized = SerializationHelper.Serialize(row);
        return () => SerializationHelper.Deserialize<object?[]>(serialized);
    }

    /// <summary>For data that cannot be serialized: gets it once more.</summary>
    public static Func<object?[]> GetAgain(ITestMethod testMethod, int rowNumber, IMessageSink diagnosticMessageSink) =>
        () => GetAll(testMethod, diagnosticMessageSink).ElementAtOrDefault(rowNumber - 1) ??
            throw new InvalidOperationException(
                $"There was no row {rowNumber} when Fray got the data of the test once more. It does that for every " +
                "iteration, because the test could have changed the data. Return the same rows each time, or only pass " +
                "values that the test cannot change, such as numbers and strings.");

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
