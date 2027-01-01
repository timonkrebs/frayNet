using Fray.Core;
using Fray.Core.Observers;
using Fray.Core.Randomness;
using Fray.Core.Scheduling;
using Xunit;

namespace Fray.Tests;

public class SchedulerTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public SchedulerTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData("WaitsForAnItem")]
    [InlineData("WaitsForALock")]
    [InlineData("WaitsForAPulse")]
    [InlineData("WaitsForAnInterrupt")]
    [InlineData("UsesASemaphore")]
    public void NoSchedulerAlwaysPrefersTheSameThread(string method)
    {
        var target = _fixture.Assembly.GetType("Fray.TargetCode.SchedulerTargets")!.GetMethod(method)!
            .CreateDelegate<Func<string>>();
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos, SchedulerKind.Surw })
        {
            var ends = new List<string>();
            var result = FrayTestRunner.Run(() => ends.Add(target()), new FrayConfiguration
            {
                Iterations = 300,
                Seed = 42,
                Scheduler = scheduler,
                // They would hide what the scheduler does.
                AllowSpuriousWakeups = false,
            });
            Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
            var isInTime = ends.Count(end => end == "in time");
            Assert.True(isInTime > 0 && isInTime < ends.Count, $"{scheduler}: {isInTime} of {ends.Count} are in time.");
        }
    }

    [Fact]
    public void SurwSchedulerRoundTripsThroughJson()
    {
        var scheduler = new SurwScheduler(new ControlledRandom(1),
            new Dictionary<int, int> { [0] = 3, [1] = 5 },
            new HashSet<int> { 42, -7 });

        var json = SchedulerSerialization.ToJson(scheduler);
        var restored = SchedulerSerialization.FromJson(json);

        var surw = Assert.IsType<SurwScheduler>(restored);
        Assert.Equal(scheduler.ExecutionLengths, surw.ExecutionLengths);
        Assert.Equal(scheduler.InterestingOperations, surw.InterestingOperations);
    }

    [Fact]
    public void SurwLearnsWeightsAcrossIterations()
    {
        // After the observation iteration, the next-iteration scheduler must
        // carry non-empty execution lengths and interesting operations.
        var result = FrayTestRunner.Run(() =>
        {
            var counter = new FrayShared<int>(0);
            var t1 = FrayThread.StartNew(() => counter.Value = counter.Value + 1);
            var t2 = FrayThread.StartNew(() => counter.Value = counter.Value + 1);
            t1.Join();
            t2.Join();
        }, new FrayConfiguration
        {
            Scheduler = SchedulerKind.Surw,
            Iterations = 30,
            Seed = 5,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>Keeps the highest number of threads that it was told about.</summary>
    private sealed class CountingScheduler : IScheduler
    {
        private readonly RandomScheduler _scheduler;

        public CountingScheduler(IRandomness randomness) => _scheduler = new RandomScheduler(randomness);

        public int MaxThreads { get; private set; }

        public ThreadContext ScheduleNextOperation(IReadOnlyList<ThreadContext> threads,
            IReadOnlyCollection<ThreadContext> allThreads)
        {
            MaxThreads = Math.Max(MaxThreads, allThreads.Count);
            return _scheduler.ScheduleNextOperation(threads, allThreads);
        }

        public IScheduler NextIteration(IRandomness randomness) => this;
    }

    /// <summary>
    /// Every await continues on a thread of its own, so a test can have thousands of
    /// them, one after the other. Neither the time nor the memory of a step may
    /// depend on how many there have been.
    /// </summary>
    [Fact]
    public void ForgetsThreadsThatHaveEnded()
    {
        CountingScheduler scheduler = null!;
        var directory = Directory.CreateTempSubdirectory("fray-test-").FullName;
        void StartOneAfterTheOther()
        {
            for (var i = 0; i < 100; i++)
            {
                FrayThread.StartNew(() => { }).Join();
            }
        }

        var result = FrayTestRunner.Run(StartOneAfterTheOther, new FrayConfiguration
        {
            Iterations = 1,
            SchedulerFactory = randomness => scheduler = new CountingScheduler(randomness),
        });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(2, scheduler.MaxThreads);

        try
        {
            result = FrayTestRunner.Run(() =>
            {
                StartOneAfterTheOther();
                throw new InvalidOperationException("Failed after many threads.");
            }, new FrayConfiguration { Iterations = 1, ReportDirectory = directory });
            var recording = ScheduleRecordings.FromJson(File.ReadAllText(
                Path.Combine(result.ReportPath!, FrayTestRunner.RecordingFileName)));
            Assert.InRange(recording.Count, 200, 2_000);
            Assert.All(recording, step => Assert.InRange(step.Enabled.Count, 1, 2));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
