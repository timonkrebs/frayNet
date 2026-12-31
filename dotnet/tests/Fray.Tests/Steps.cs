using Fray.Core;
using Xunit;

namespace Fray.Tests;

internal static class Steps
{
    /// <summary>Counts the scheduling points of <paramref name="action"/>, but not those of <paramref name="prepare"/>.</summary>
    public static int Count(Action action, Action? prepare = null)
    {
        var steps = 0;
        var result = FrayTestRunner.Run(() =>
        {
            prepare?.Invoke();
            var run = FrayRuntime.CurrentThreadContext!.RunContext;
            var before = run.Step;
            action();
            steps = run.Step - before;
        }, new FrayConfiguration { Iterations = 1 });
        Assert.True(result.BugFound == null, result.ErrorReport);
        return steps;
    }

    /// <summary>Counts them for every execution. Each has to come to its end.</summary>
    public static IReadOnlyList<int> CountEach(Action target, FrayConfiguration configuration)
    {
        var steps = new List<int>();
        var result = FrayTestRunner.Run(() =>
        {
            target();
            steps.Add(FrayRuntime.CurrentThreadContext!.RunContext.Step);
        }, configuration);
        Assert.True(result.BugFound == null, $"{configuration.Scheduler}: {result.ErrorReport}");
        Assert.True(result.AbortedIterations == 0,
            $"{configuration.Scheduler}: {result.AbortedIterations} executions were cut off.");
        return steps;
    }
}
