using System.Reflection;
using Xunit.Sdk;

namespace Fray.XunitTargets;

/// <summary>What the tests have done, one step after the other.</summary>
public static class Journal
{
    private static readonly List<string> Steps = new();

    /// <summary>A step that fails.</summary>
    public static string? Failing { get; set; }

    public static void Add(string step)
    {
        lock (Steps)
        {
            Steps.Add(step);
        }
        if (step == Failing)
        {
            throw new InvalidOperationException($"{step} has failed.");
        }
    }

    public static string[] TakeAll()
    {
        lock (Steps)
        {
            var steps = Steps.ToArray();
            Steps.Clear();
            return steps;
        }
    }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public class RecordsAttribute : BeforeAfterTestAttribute
{
    private readonly string _name;

    public RecordsAttribute(string name) => _name = name;

    public override void Before(MethodInfo methodUnderTest) => Journal.Add($"Before {_name} of {methodUnderTest.Name}");

    public override void After(MethodInfo methodUnderTest) => Journal.Add($"After {_name} of {methodUnderTest.Name}");
}
