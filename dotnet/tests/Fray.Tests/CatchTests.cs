using System.Reflection;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that catches every exception. Fray also ends a thread with one.</summary>
public class CatchTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public CatchTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(_fixture.Assembly, method);

    private static TDelegate Target<TDelegate>(Assembly assembly, string method) where TDelegate : Delegate =>
        assembly.GetType("Fray.TargetCode.CatchTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    [Fact]
    public void EveryHandlerWorks()
    {
        var target = Target("EveryHandlerWorks");
        var result = FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 10, Seed = 42 });
        Assert.True(result.BugFound == null, result.ErrorReport);

        WithoutFray.Run(target);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WorkersStopAtTheEndOfTheTest(bool controlsMemory)
    {
        var target = Target<Action>(controlsMemory ? _fixture.Assembly : _fixture.CallsOnlyAssembly, "WorkersNeverStop");
        for (var seed = 0; seed < 5; seed++)
        {
            var result = FrayTestRunner.Run(target,
                new FrayConfiguration { Iterations = 50, Seed = seed, IterationTimeoutMs = 10_000 });

            Assert.True(result.BugFound == null, result.ErrorReport);
            Assert.Equal(0, result.AbortedIterations);
        }
    }

    private sealed class Resource : IAsyncDisposable
    {
        public int CleanUps;

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref CleanUps);
            return default;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WorkersCleanUpAtTheEndOfTheTest(bool controlsMemory)
    {
        var target = Target<Action<IAsyncDisposable>>(
            controlsMemory ? _fixture.Assembly : _fixture.CallsOnlyAssembly, "WorkersCleanUp");
        var resource = new Resource();

        var result = FrayTestRunner.Run(() => target(resource), new FrayConfiguration { Iterations = 100, Seed = 42 });

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(500, resource.CleanUps);
    }

    [Theory]
    [InlineData("WaitsForeverWhateverHappens", typeof(DeadlockException), 5)]
    [InlineData("LoopsForeverWhateverHappens", typeof(LivenessException), 101)]
    public void TheTestItselfStopsAsWell(string method, Type bug, int maxSteps)
    {
        var steps = 0;
        var result = FrayTestRunner.Run(() =>
        {
            var run = FrayRuntime.CurrentThreadContext!.RunContext;
            try
            {
                Target(method)();
            }
            finally
            {
                steps = run.Step;
            }
        }, new FrayConfiguration
        {
            Iterations = 1, MaxScheduledSteps = 100, ReportLivelocks = true, IterationTimeoutMs = 10_000,
        });

        Assert.Equal(bug, result.BugFound?.GetType());
        Assert.InRange(steps, 1, maxSteps);
    }
}
