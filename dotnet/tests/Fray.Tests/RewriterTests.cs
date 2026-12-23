using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Fray.Core;
using Fray.Rewriter;
using Xunit;

namespace Fray.Tests;

/// <summary>
/// Rewrites the plain (Fray-free) <c>Fray.TargetCode</c> assembly once and
/// loads it for all rewriter tests.
/// </summary>
public sealed class RewrittenAssemblyFixture
{
    public Assembly Assembly { get; }
    public RewriteResult Result { get; }

    /// <summary>Has fewer scheduling points: memory accesses are not instrumented.</summary>
    public Assembly CallsOnlyAssembly { get; }

    public RewrittenAssemblyFixture()
    {
        Result = Rewrite("Fray.TargetCode.Rewritten", instrumentMemoryAccesses: true);
        Assembly = Assembly.LoadFrom(Result.OutputPath);
        CallsOnlyAssembly = Assembly.LoadFrom(
            Rewrite("Fray.TargetCode.CallsOnly", instrumentMemoryAccesses: false).OutputPath);
    }

    private static RewriteResult Rewrite(string assemblyName, bool instrumentMemoryAccesses)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"fray-rewrite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return AssemblyRewriter.Rewrite(new RewriterOptions
        {
            InputPath = Path.Combine(AppContext.BaseDirectory, "Fray.TargetCode.dll"),
            OutputPath = Path.Combine(directory, $"{assemblyName}.dll"),
            NewAssemblyName = assemblyName,
            InstrumentMemoryAccesses = instrumentMemoryAccesses,
        });
    }
}

public class RewriterTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public RewriterTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string methodName) => Target("Fray.TargetCode.PlainTargets", methodName);

    private Action Target(string typeName, string methodName) =>
        Target(_fixture.Assembly, typeName, methodName);

    private static Action Target(Assembly assembly, string typeName, string methodName) =>
        (Action)assembly.GetType(typeName)!.GetMethod(methodName)!.CreateDelegate(typeof(Action));

    private Action TaskTarget(string methodName) => Target("Fray.TargetCode.TaskTargets", methodName);

    private Action AsyncTarget(string methodName) => Target("Fray.TargetCode.AsyncTargets", methodName);

    [Fact]
    public void RewritesCallsAndFields()
    {
        Assert.True(_fixture.Result.RedirectedCalls > 0, "no calls were redirected");
        Assert.True(_fixture.Result.InstrumentedMemoryAccesses > 0, "no memory accesses were instrumented");
    }

    [Fact]
    public void TheRuntimeDoesNotOptimizeRewrittenCode()
    {
        // Matters for release builds. Optimized code has other stack traces.
        Assert.True(_fixture.Assembly.GetCustomAttribute<DebuggableAttribute>()!.IsJITOptimizerDisabled);
    }

    [Fact]
    public void RecognizesCodeByItsOwnCallsOnly()
    {
        var result = FrayTestRunner.Run(Target("IncrementsWithinDotNet"), new FrayConfiguration
        {
            Scheduler = SchedulerKind.Fifo,
            Iterations = 2,
            TrackTimelineCoverage = true,
        });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(1, result.CoveredTimelines);
    }

    [Theory]
    [InlineData("Fray.TargetCode.SlimTargets", "MethodGroups")]
    [InlineData("Fray.TargetCode.AsyncTargets", "AsyncConfiguredDelay")]
    public void ControlsLessCommonWaysToCallAnApi(string typeName, string methodName)
    {
        var result = FrayTestRunner.Run(Target(typeName, methodName), new FrayConfiguration
        {
            Iterations = 200,
            Seed = 7,
            IterationTimeoutMs = 5_000,
        });
        Assert.True(result.BugFound == null, result.BugFound?.ToString());
    }

    /// <summary>Loads the assembly once more, so that its static constructors have not run yet.</summary>
    private Action FreshTarget(string methodName) => Target(
        new AssemblyLoadContext(methodName).LoadFromAssemblyPath(_fixture.Result.OutputPath),
        "Fray.TargetCode.HardeningTargets", methodName);

    [Fact]
    public void StaticConstructorsDoNotHang()
    {
        for (var seed = 0; seed < 20; seed++)
        {
            var result = FrayTestRunner.Run(FreshTarget("StaticConstructorRace"), new FrayConfiguration
            {
                Iterations = 1,
                Seed = seed,
                IterationTimeoutMs = 5_000,
            });
            Assert.True(result.BugFound == null, $"Seed {seed}: {result.BugFound}");
        }
    }

    [Fact]
    public void ScheduleDoesNotDependOnWhetherAStaticConstructorAlreadyRan()
    {
        var target = FreshTarget("FailureAfterStaticConstructor");
        var directory = Directory.CreateTempSubdirectory("fray-static-constructor-").FullName;
        try
        {
            FrayConfiguration Configure() => new() { Iterations = 1, Seed = 3, IterationTimeoutMs = 5_000 };
            var first = Configure();
            first.ReportDirectory = Path.Combine(directory, "first");
            Assert.Contains("after the static constructor", FrayTestRunner.Run(target, first).BugFound?.Message);
            var second = Configure();
            second.ReportDirectory = Path.Combine(directory, "second");
            Assert.Contains("after the static constructor", FrayTestRunner.Run(target, second).BugFound?.Message);

            string Schedule(string run) => File.ReadAllText(
                Directory.GetFiles(Path.Combine(directory, run), "recording.json", SearchOption.AllDirectories).Single());
            Assert.Equal(Schedule("first"), Schedule("second"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void FindsLostUpdateInPlainThreadCode()
    {
        var result = FrayTestRunner.Run(Target("LostUpdate"), new FrayConfiguration
        {
            Iterations = 500,
            Seed = 42,
        });

        Assert.NotNull(result.BugFound);
        Assert.IsType<InvalidOperationException>(result.BugFound);
        Assert.Contains("Lost update", result.BugFound!.Message);
    }

    [Fact]
    public void PlainLockStatementPreventsTheRace()
    {
        var result = FrayTestRunner.Run(Target("LockedUpdate"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void FindsDeadlockInPlainNestedLocks()
    {
        var result = FrayTestRunner.Run(Target("DeadlockProne"), new FrayConfiguration
        {
            Iterations = 1000,
            Seed = 3,
        });

        Assert.NotNull(result.BugFound);
        Assert.IsType<DeadlockException>(result.BugFound);
    }

    [Fact]
    public void PlainMonitorWaitPulseWorks()
    {
        var result = FrayTestRunner.Run(Target("WaitAndPulse"), new FrayConfiguration
        {
            Iterations = 150,
            Seed = 17,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void PlainInterlockedHasNoRace()
    {
        var result = FrayTestRunner.Run(Target("InterlockedUpdate"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void RewrittenAssemblyStillRunsUncontrolled()
    {
        // Outside a Fray run all shims fall through to the real primitives.
        Target("LockedUpdate")();
        Target("InterlockedUpdate")();
    }

    [Fact]
    public void FindsLostUpdateInPlainTaskCode()
    {
        var result = FrayTestRunner.Run(TaskTarget("TaskLostUpdate"), new FrayConfiguration
        {
            Iterations = 500,
            Seed = 42,
        });

        Assert.NotNull(result.BugFound);
        Assert.Contains("Lost update", result.BugFound!.Message);
    }

    [Fact]
    public void PlainTaskWithLockHasNoRace()
    {
        var result = FrayTestRunner.Run(TaskTarget("TaskLockedUpdate"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void PlainTaskResultsAreJoinedDeterministically()
    {
        var result = FrayTestRunner.Run(TaskTarget("TaskResults"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void PlainTaskFaultSurfacesAsAggregateException()
    {
        var result = FrayTestRunner.Run(TaskTarget("TaskFaultObservation"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void SpinningOnTaskIsCompletedMakesProgress()
    {
        var result = FrayTestRunner.Run(TaskTarget("TaskSpinOnIsCompleted"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void PlainTaskDelayDoesNotConsumeWallClockTime()
    {
        var result = FrayTestRunner.Run(TaskTarget("TaskDelayCompletes"), new FrayConfiguration
        {
            Iterations = 20,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.True(result.ElapsedMilliseconds < 30_000, "Controlled Task.Delay took wall-clock time.");
    }

    [Fact]
    public void PlainContinuationChainComputes()
    {
        var result = FrayTestRunner.Run(TaskTarget("ContinuationChain"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void FindsLostUpdateBetweenContinuations()
    {
        var result = FrayTestRunner.Run(TaskTarget("ContinuationLostUpdate"), new FrayConfiguration
        {
            Iterations = 500,
            Seed = 42,
        });

        Assert.NotNull(result.BugFound);
        Assert.Contains("Lost update", result.BugFound!.Message);
    }

    [Fact]
    public void FindsLostUpdateAcrossAwait()
    {
        var result = FrayTestRunner.Run(AsyncTarget("AsyncLostUpdate"), new FrayConfiguration
        {
            Iterations = 500,
            Seed = 42,
        });

        Assert.NotNull(result.BugFound);
        Assert.Contains("Lost update", result.BugFound!.Message);
    }

    [Fact]
    public void AsyncMethodsWithLockHaveNoRace()
    {
        var result = FrayTestRunner.Run(AsyncTarget("AsyncLockedUpdate"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void AsyncTaskCompositionComputesDeterministically()
    {
        var result = FrayTestRunner.Run(AsyncTarget("AsyncTaskComposition"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void TaskCompletionSourceHandshakeWorksUnderControl()
    {
        var result = FrayTestRunner.Run(AsyncTarget("AsyncTcsHandshake"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void AsyncFaultSurfacesAsAggregateException()
    {
        var result = FrayTestRunner.Run(AsyncTarget("AsyncFaultObservation"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

#if NET9_0_OR_GREATER
    [Theory]
    [InlineData("WaitsForAList")]
    [InlineData("WaitsForAListWithAToken")]
    public void WaitsForAListOfTasks(string method)
    {
        var result = FrayTestRunner.Run(TaskTarget(method), new FrayConfiguration
        {
            Iterations = 200,
            Seed = 7,
        });
        Assert.True(result.BugFound == null, result.BugFound?.ToString());
    }
#endif

    [Fact]
    public void AwaitedWhenAllJoinsAllTasks()
    {
        var result = FrayTestRunner.Run(AsyncTarget("AsyncWhenAll"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 7,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void FindsLostUpdateAcrossValueTaskAwait()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.ValueTaskTargets", "ValueTaskLostUpdate"),
            new FrayConfiguration
            {
                Iterations = 500,
                Seed = 42,
            });

        Assert.NotNull(result.BugFound);
        Assert.Contains("Lost update", result.BugFound!.Message);
    }

    [Fact]
    public void ValueTaskCompositionComputesDeterministically()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.ValueTaskTargets", "ValueTaskComposition"),
            new FrayConfiguration
            {
                Iterations = 100,
                Seed = 7,
            });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void ValueTaskChainMixesSuspendedAndCompletedAwaits()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.ValueTaskTargets", "ValueTaskChain"),
            new FrayConfiguration
            {
                Iterations = 100,
                Seed = 7,
            });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void PlainSemaphoreSlimMutexHasNoRace()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.SlimTargets", "SemaphoreSlimMutex"),
            new FrayConfiguration { Iterations = 100, Seed = 7 });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void FindsOverParallelismInPlainSemaphoreSlim()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.SlimTargets", "SemaphoreSlimTooWide"),
            new FrayConfiguration { Iterations = 500, Seed = 41 });

        Assert.NotNull(result.BugFound);
        Assert.Contains("Two threads inside", result.BugFound!.Message);
    }

    [Fact]
    public void PlainResetEventOrdersPublication()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.SlimTargets", "ResetEventPublication"),
            new FrayConfiguration { Iterations = 150, Seed = 17 });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void AsyncVoidSuspensionIsRejectedLoudly()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.SlimTargets", "AsyncVoidUsage"),
            new FrayConfiguration { Iterations = 5, Seed = 1 });

        Assert.NotNull(result.BugFound);
        Assert.IsType<NotSupportedException>(result.BugFound);
        Assert.Contains("async void", result.BugFound!.Message);
    }

    [Fact]
    public void ExceptionUnwindingThroughPlainLockReleasesIt()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.HardeningTargets", "ExceptionInsideLockReleasesIt"),
            new FrayConfiguration { Iterations = 200, Seed = 7 });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Theory]
    [InlineData("BackgroundConsumerOutlivesTheTest", true)]
    [InlineData("BackgroundConsumerOutlivesTheTest", false)]
    [InlineData("EventHandlingThreadOutlivesTheTest", true)]
    [InlineData("EventHandlingThreadOutlivesTheTest", false)]
    public void PlainBackgroundThreadMayOutliveTheTest(string target, bool instrumentMemoryAccesses)
    {
        var assembly = instrumentMemoryAccesses ? _fixture.Assembly : _fixture.CallsOnlyAssembly;
        for (var seed = 0; seed < 5; seed++)
        {
            var result = FrayTestRunner.Run(
                Target(assembly, "Fray.TargetCode.HardeningTargets", target),
                new FrayConfiguration { Iterations = 100, Seed = seed, IterationTimeoutMs = 10_000 });

            Assert.True(result.BugFound == null, result.ErrorReport);
        }
    }

    [Fact]
    public void ReportsExceptionWhoseMessageIsRewrittenCode()
    {
        var result = FrayTestRunner.Run(
            Target("Fray.TargetCode.HardeningTargets", "WorkerThrowsExceptionWithComputedMessage"),
            new FrayConfiguration { Iterations = 1, Seed = 1 });

        Assert.NotNull(result.BugFound);
        Assert.Contains("Error code 42", result.ErrorReport);
    }

    [Fact]
    public void InterruptWakesPlainLockStatement()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.HardeningTargets", "InterruptWakesLockStatement"),
            new FrayConfiguration { Iterations = 200, Seed = 11 });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>Also the main thread, one of the pool, and one that has not been started yet.</summary>
    [Fact]
    public void InterruptReachesEveryThread()
    {
        var target = Target("Fray.TargetCode.HardeningTargets", "InterruptReachesEveryThread");
        var result = FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 200, Seed = 11 });
        Assert.True(result.BugFound == null, result.ErrorReport);

        WithoutFray.Run(target);
    }

    [Fact]
    public void PlainTimedJoinTimesOutDeterministically()
    {
        var result = FrayTestRunner.Run(Target("Fray.TargetCode.HardeningTargets", "TimedJoinTimesOutThenSucceeds"),
            new FrayConfiguration { Iterations = 100, Seed = 13, AllowSpuriousWakeups = false });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void RewrittenLostUpdateReplaysToTheSameBug()
    {
        var reportDirectory = Path.Combine(Path.GetTempPath(), $"fray-report-{Guid.NewGuid():N}");
        try
        {
            var exploration = FrayTestRunner.Run(Target("LostUpdate"), new FrayConfiguration
            {
                Iterations = 500,
                Seed = 1234,
                ReportDirectory = reportDirectory,
            });
            Assert.NotNull(exploration.BugFound);
            Assert.NotNull(exploration.ReportPath);

            var replay = FrayTestRunner.Run(Target("LostUpdate"), FrayConfiguration.Replay(exploration.ReportPath!));

            Assert.NotNull(replay.BugFound);
            Assert.Equal(exploration.BugFound!.Message, replay.BugFound!.Message);
            Assert.True(replay.ReplayDivergence == null, replay.ReplayDivergence);
        }
        finally
        {
            if (Directory.Exists(reportDirectory))
            {
                Directory.Delete(reportDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ReportsShowTheRightLine()
    {
        const string targets = "Fray.TargetCode.HardeningTargets";
        var result = FrayTestRunner.Run(Target(targets, "EndlessLoop"), new FrayConfiguration
        {
            Iterations = 1,
            MaxScheduledSteps = 100,
            ReportLivelocks = true,
        });
        Assert.IsType<LivenessException>(result.BugFound);
        var line = _fixture.Assembly.GetType(targets)!.GetProperty("LineOfTheLoop")!.GetValue(null);
        Assert.Contains($"HardeningTargets.cs:line {line}", result.BugFound.StackTrace);
    }
}
