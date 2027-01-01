using Fray.XunitTargets;
using Xunit;
using Xunit.Abstractions;

namespace Fray.Tests;

/// <summary>
/// In every iteration, a test does the same as if xUnit ran it without Fray: with an instance and arguments of its own.
/// </summary>
public class XunitTests
{
    private const int Iterations = 3;

    public static IEnumerable<object[]> Methods =>
        from type in new[] { typeof(LifecycleTests), typeof(AsyncDisposableTests), typeof(AsynchronousConstructionTests), typeof(TheoryTests) }
        from method in type.GetMethods()
        where method.IsDefined(typeof(FactAttribute), inherit: false)
        from preEnumerate in method.IsDefined(typeof(TheoryAttribute), inherit: false) ? new[] { true, false } : [true]
        from serialize in new[] { true, false }
        select new object[] { type, method.Name, preEnumerate, serialize };

    [Theory]
    [MemberData(nameof(Methods))]
    public void DoesTheSameAsXunit(Type type, string method, bool preEnumerate, bool serialize) =>
        Compare(type, method, preEnumerate, serialize);

    [Theory]
    [InlineData(nameof(LifecycleTests.Synchronous))]
    [InlineData(nameof(LifecycleTests.Asynchronous))]
    [InlineData(nameof(LifecycleTests.AsynchronousWithResult))]
    [InlineData(nameof(LifecycleTests.Static))]
    public void DoesTheSameAsXunitNoMatterWhatFails(string method)
    {
        var steps = XunitRun.Of(typeof(LifecycleTests), method, withFray: false).Test.Steps;
        Assert.Equal(steps.Count, steps.Distinct().Count());
        foreach (var step in steps)
        {
            Compare(typeof(LifecycleTests), method, failing: step);
        }
    }

    [Theory]
    [InlineData(nameof(CleanUpTests.Fails), CleanUpTests.Failure, true)]
    [InlineData(nameof(CleanUpTests.FailsInAnotherTask), CleanUpTests.Failure, true)]
    [InlineData(nameof(CleanUpTests.AnotherThreadFails), CleanUpTests.Failure, false)]
    [InlineData(nameof(CleanUpTests.WaitsForever), "Deadlock", false)]
    [InlineData(nameof(CleanUpTests.WaitsForeverAsynchronously), "Deadlock", false)]
    [InlineData(nameof(CleanUpTests.OthersWaitForever), "Deadlock", false)]
    [InlineData(nameof(CleanUpTests.Loops), "500 scheduling steps", false)]
    [InlineData(nameof(CleanUpTests.AnotherThreadLoops), "500 scheduling steps", false)]
    public void CleansUpAfterEveryFailure(string method, string message, bool othersGoOn)
    {
        for (var i = 0; i < 30; i++)
        {
            var test = XunitRun.Of(typeof(CleanUpTests), method).Test;

            Assert.True(test.HasFailed && test.Failures[0].Contains(message), $"{test}");
            var steps = new[] { "One second later: True", "DisposeAsync", "The worker has stopped.", "Dispose" };
            Assert.True(test.Steps.SequenceEqual(steps.Where(step => othersGoOn || !step.Contains("worker"))), $"{test}");
        }
    }

    [Fact]
    public void GoesOnWithTheNextStepIfTheCleanUpWaitsForever()
    {
        var test = XunitRun.Of(typeof(CleanUpWaitsForeverTests)).Test;

        Assert.True(test.HasFailed && test.Failures[0].Contains("Deadlock"), $"{test}");
        Assert.Equal(["DisposeAsync begins", "Dispose"], test.Steps);
    }

    [Theory]
    [InlineData(nameof(CleanUpFailsTests.UsesAfterDisposal), CleanUpTests.Failure)]
    [InlineData(nameof(CleanUpFailsTests.WaitsForeverAtTheEnd), "Deadlock")]
    public void FindsBugsInTheCleanUp(string method, string message)
    {
        var test = XunitRun.Of(typeof(CleanUpFailsTests), method).Test;

        Assert.True(test.HasFailed && test.Failures[0].Contains(message), $"{test}");
        Assert.Equal("Dispose", test.Steps[^1]);
    }

    private static void Compare(Type type, string method, bool preEnumerate = true, bool serialize = false, string? failing = null)
    {
        var expected = XunitRun.Of(type, method, withFray: false, preEnumerate, serialize, failing);
        var actual = XunitRun.Of(type, method, withFray: true, preEnumerate, serialize, failing);

        Assert.Equal(expected.Tests.Select(t => t.Name), actual.Tests.Select(t => t.Name));
        Assert.Equal(expected.OtherSteps, actual.OtherSteps);
        foreach (var (expectedTest, actualTest) in expected.Tests.Zip(actual.Tests))
        {
            var report = $"xUnit: {expectedTest}\nFray: {actualTest}";
            Assert.True(expectedTest.Result.GetType() == actualTest.Result.GetType(), report);
            // The first failure ends the exploration.
            var iterations = expectedTest.HasFailed ? 1 : Iterations;
            Assert.True(actualTest.Steps.SequenceEqual(Enumerable.Repeat(expectedTest.Steps, iterations).SelectMany(s => s)), report);
            Assert.True(expectedTest.Result.Output == actualTest.Result.Output, report);
            if (expectedTest.HasFailed)
            {
                Assert.True(expectedTest.Failures[0] == actualTest.Failures[0], report);
            }
        }
    }
}
