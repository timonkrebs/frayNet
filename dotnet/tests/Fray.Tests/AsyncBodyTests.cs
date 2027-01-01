using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Async code that <see cref="FrayTestRunner"/> waits for in every iteration.</summary>
public class AsyncBodyTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly Type _targets;

    public AsyncBodyTests(RewrittenAssemblyFixture fixture) =>
        _targets = fixture.Assembly.GetType("Fray.TargetCode.AsyncTargets")!;

    private Func<Task> Target(string method) => _targets.GetMethod(method)!.CreateDelegate<Func<Task>>();

    [Fact]
    public void FindsAndReplaysBugs()
    {
        var directory = Directory.CreateTempSubdirectory("fray-async-").FullName;
        try
        {
            var result = FrayTestRunner.Run(Target("LosesAnUpdateAsync"),
                new FrayConfiguration { Iterations = 300, Seed = 42, ReportDirectory = directory });
            var replay = FrayTestRunner.Run(Target("LosesAnUpdateAsync"), FrayConfiguration.Replay(result.ReportPath!));

            Assert.Equal("Lost update: counter is 1, expected 2.", result.BugFound?.Message);
            Assert.Equal(result.BugFound?.Message, replay.BugFound?.Message);
            Assert.True(replay.ReplayDivergence == null, replay.ReplayDivergence);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void WaitsInEveryIteration()
    {
        var target = Target("LosesNothingAsync");
        var tasks = new List<Task>();
        var result = FrayTestRunner.Run(() =>
        {
            tasks.Add(target());
            return tasks[^1];
        }, new FrayConfiguration { Iterations = 200, Seed = 42 });

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(200, tasks.Count);
        Assert.All(tasks, task => Assert.Equal(TaskStatus.RanToCompletion, task.Status));
    }

    [Theory]
    [InlineData("at once", typeof(InvalidOperationException))]
    [InlineData("canceled", typeof(TaskCanceledException))]
    [InlineData("twice", typeof(InvalidOperationException))]
    [InlineData("never", typeof(DeadlockException))]
    public void FailsLikeItsTask(string how, Type type)
    {
        var target = _targets.GetMethod("EndsAsync")!.CreateDelegate<Func<string, Task>>();

        Assert.IsType(type, FrayTestRunner.Run(() => target(how)).BugFound);
    }

    [Fact]
    public void DoesNotNeedATask()
    {
        var target = _targets.GetMethod("EndsAsync")!.CreateDelegate<Func<string, Task>>();

        FrayTestRunner.Run(() => target("without a task")).ThrowIfBugFound();
    }
}
