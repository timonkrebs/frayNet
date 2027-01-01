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
        from type in new[]
        {
            typeof(LifecycleTests), typeof(AsyncDisposableTests), typeof(AsynchronousConstructionTests), typeof(ReturnTypeTests),
            typeof(TheoryTests),
        }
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
    [InlineData(nameof(CleanUpTests.AnotherThreadKeepsTheLock), "Deadlock", false)]
    [InlineData(nameof(CleanUpTests.Loops), "500 scheduling steps", false)]
    [InlineData(nameof(CleanUpTests.AnotherThreadLoops), "500 scheduling steps", false)]
    [InlineData(nameof(CleanUpTests.AnotherThreadLoopsWithPct), "500 scheduling steps", false)]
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
    public void CleansUpNoMatterWhereTheTestIsCutOff()
    {
        var tests = XunitRun.Of(typeof(CutOffTests)).Tests;

        Assert.Equal(CutOffTests.StepLimit, tests.Count);
        Assert.All(tests, test => Assert.True(test.Steps is ["Dispose"], $"{test}"));
        Assert.Contains(tests, test => test.HasFailed);
        Assert.Contains(tests, test => !test.HasFailed);
    }

    [Fact]
    public void CleansUpToTheEndIfAThreadDoesNotStop()
    {
        var test = XunitRun.Of(typeof(CleanUpWaitsForAThreadTests)).Test;

        Assert.True(test.HasFailed && test.Failures[0].Contains("Deadlock"), $"{test}");
        Assert.Equal(["Dispose"], test.Steps);
    }

    [Fact]
    public void DoesNotDisposeOfAnEarlierInstance()
    {
        var test = XunitRun.Of(typeof(ConstructorFailsTests)).Test;

        Assert.True(test.HasFailed && test.Failures[0].Contains(CleanUpTests.Failure), $"{test}");
        Assert.Equal(["constructor", "test", "DisposeAsync", "Dispose", "constructor"], test.Steps);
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

    [Theory]
    [InlineData(nameof(ValueTaskTests.ReturnsAValueTask))]
    [InlineData(nameof(ValueTaskTests.ReturnsAValueTaskWithAResult))]
    [InlineData(nameof(ValueTaskTests.ReturnsTheValueTaskOfAnObject))]
    public void WaitsForValueTasks(string method)
    {
        var test = XunitRun.Of(typeof(ValueTaskTests), method).Test;

        Assert.True(test.HasFailed && test.Failures[0].Contains(CleanUpTests.Failure), $"{test}");
    }

    /// <summary>Creating the row that an iteration needs also creates the other ones.</summary>
    [Fact]
    public void EveryIterationDisposesOfItsOwnRows()
    {
        var run = XunitRun.Of(typeof(DisposableRowTests), nameof(DisposableRowTests.HasItsOwnObject));

        string[] disposal = ["resource 1 disposed", "resource 2 disposed"];
        AssertSteps(run, ["test  with resource 1", .. disposal], ["test  with resource 2", .. disposal]);
        // The objects that xUnit has got.
        Assert.Equal(disposal, run.OtherSteps);
    }

    [Fact]
    public void DoesNotDisposeOfWhatAllIterationsShare()
    {
        var run = XunitRun.Of(typeof(DisposableRowTests), nameof(DisposableRowTests.SharesAnObject));

        AssertSteps(run, ["test 1 with resource 0"], ["test 2 with resource 0"]);
        var expected = XunitRun.Of(typeof(DisposableRowTests), nameof(DisposableRowTests.SharesAnObject), withFray: false);
        Assert.Equal(expected.OtherSteps, run.OtherSteps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryIterationDisposesOfItsCopy(bool preEnumerate)
    {
        var run = XunitRun.Of(typeof(DisposableRowTests), nameof(DisposableRowTests.HasItsOwnCopy), preEnumerate: preEnumerate);

        AssertSteps(run, preEnumerate ? ["test  with resource 3"] : ["test  with resource 3", "resource 4 disposed"],
            ["test  with resource 4", "resource 4 disposed"]);
    }

    /// <param name="run">A class whose tests have two iterations.</param>
    /// <param name="steps">What every test does in each of them.</param>
    private static void AssertSteps(XunitRun run, params string[][] steps)
    {
        var report = string.Join("\n", run.Tests);
        Assert.True(run.Tests.Count == steps.Length && !run.Tests.Exists(test => test.HasFailed), report);
        Assert.True(run.Tests.Zip(steps).All(pair => pair.First.Steps.SequenceEqual(pair.Second.Concat(pair.Second))), report);
    }

    [Fact]
    public void FailsIfARowDisappears()
    {
        var run = XunitRun.Of(typeof(UnstableRowTests));

        Assert.Equal(2, run.Tests.Count);
        for (var i = 0; i < 2; i++)
        {
            Assert.True(run.Tests[i].HasFailed && run.Tests[i].Failures[0].Contains($"There was no row {i + 1}"), $"{run.Tests[i]}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyReplaysTheRowThatWasRecorded(bool preEnumerate)
    {
        const string reports = ReportingTheoryTests.Reports;
        XunitRun Run(string method) => XunitRun.Of(typeof(ReportingTheoryTests), method, preEnumerate: preEnumerate);
        try
        {
            var failures = Run(nameof(ReportingTheoryTests.SavesItsFailure)).Tests;
            string FolderOf(int row) => $"{typeof(ReportingTheoryTests)}.{nameof(ReportingTheoryTests.SavesItsFailure)}-row{row}";
            Assert.Equal(new[] { 1, 2, 3 }.Select(FolderOf), Directory.GetDirectories(reports).Select(Path.GetFileName).Order());
            for (var row = 1; row <= 3; row++)
            {
                Assert.Contains(Path.GetFullPath(Path.Combine(reports, FolderOf(row), "recording_0")), ((ITestFailed)failures[row - 1].Result).Messages[0]);
            }

            // Usually, it is the same method.
            Directory.Move(Path.Combine(reports, FolderOf(2)), Path.Combine(reports,
                FolderOf(2).Replace(nameof(ReportingTheoryTests.SavesItsFailure), nameof(ReportingTheoryTests.ReplaysOneRow))));
            var replays = Run(nameof(ReportingTheoryTests.ReplaysOneRow)).Tests;
            Assert.Contains("2 is wrong.", replays[1].Failures[0]);
            foreach (var other in new[] { replays[0], replays[2] })
            {
                Assert.Contains("-row2", Assert.IsAssignableFrom<ITestSkipped>(other.Result).Reason);
            }

            Directory.Move(Path.Combine(reports, FolderOf(3), "recording_0"), Path.Combine(reports, "another name"));
            Assert.All(Run(nameof(ReportingTheoryTests.ReplaysEveryRow)).Tests,
                (test, row) => Assert.Contains($"{row + 1} is wrong.", test.Failures[0]));
        }
        finally
        {
            if (Directory.Exists(reports))
            {
                Directory.Delete(reports, recursive: true);
            }
        }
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
