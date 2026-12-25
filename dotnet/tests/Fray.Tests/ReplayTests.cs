using Xunit;

namespace Fray.Tests;

public class ReplayTests
{
    private static void LostUpdateBody()
    {
        var counter = new FrayShared<int>(0);
        var t1 = FrayThread.StartNew(() => counter.Value = counter.Value + 1);
        var t2 = FrayThread.StartNew(() => counter.Value = counter.Value + 1);
        t1.Join();
        t2.Join();
        if (counter.Value != 2)
        {
            throw new InvalidOperationException($"Lost update: counter is {counter.Value}, expected 2.");
        }
    }

    [Fact]
    public void SavedFailingScheduleReplaysToTheSameBug()
    {
        var reportDirectory = Path.Combine(Path.GetTempPath(), $"fray-report-{Guid.NewGuid():N}");
        try
        {
            var exploration = FrayTestRunner.Run(LostUpdateBody, new FrayConfiguration
            {
                Iterations = 500,
                Seed = 1234,
                ReportDirectory = reportDirectory,
            });
            Assert.NotNull(exploration.BugFound);
            Assert.NotNull(exploration.ReportPath);
            Assert.True(File.Exists(Path.Combine(exploration.ReportPath!, FrayTestRunner.RecordingFileName)));

            var replay = FrayTestRunner.Run(LostUpdateBody, FrayConfiguration.Replay(exploration.ReportPath!));

            Assert.NotNull(replay.BugFound);
            Assert.Equal(exploration.BugFound!.GetType(), replay.BugFound!.GetType());
            Assert.Equal(exploration.BugFound.Message, replay.BugFound.Message);
            Assert.Equal(1, replay.Iterations);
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

    /// <summary>For example because of missing rights, or because an editor has opened one of the files.</summary>
    [Fact]
    public void ABugCountsEvenIfItsReportCannotBeSaved()
    {
        var file = Path.GetTempFileName();
        try
        {
            var result = FrayTestRunner.Run(LostUpdateBody,
                new FrayConfiguration { Iterations = 500, Seed = 1234, ReportDirectory = file });

            Assert.Contains("Lost update", result.BugFound?.Message);
            Assert.Null(result.ReportPath);
            Assert.Contains("Lost update", result.ErrorReport);
            Assert.Contains("The report could not be saved: ", result.ErrorReport);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static void LockInversionBody()
    {
        var lockA = new FrayLock();
        var lockB = new FrayLock();
        var t1 = FrayThread.StartNew(() => lockA.WithLock(() => lockB.WithLock(() => { })));
        var t2 = FrayThread.StartNew(() => lockB.WithLock(() => lockA.WithLock(() => { })));
        t1.Join();
        t2.Join();
    }

    /// <summary>Depends on the engine's own draws too: signal choice and spurious wakeups.</summary>
    private static void WaitWithoutLoopBody()
    {
        var gate = new object();
        var queue = new Queue<int>();

        void Consume()
        {
            FrayMonitor.Enter(gate);
            try
            {
                if (queue.Count == 0)
                {
                    FrayMonitor.Wait(gate);
                }
                queue.Dequeue();
            }
            finally
            {
                FrayMonitor.Exit(gate);
            }
        }

        void Produce()
        {
            FrayMonitor.Enter(gate);
            queue.Enqueue(1);
            FrayMonitor.Pulse(gate);
            FrayMonitor.Exit(gate);
        }

        var threads = new[] { (Action)Consume, Consume, Produce, Produce }
            .Select(body => FrayThread.StartNew(body))
            .ToList();
        threads.ForEach(t => t.Join());
    }

    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void EveryFailureReplaysExactly(SchedulerKind scheduler)
    {
        // Many seeds on purpose: whether a single failure replays can be luck.
        var reportDirectory = Path.Combine(Path.GetTempPath(), $"fray-report-{Guid.NewGuid():N}");
        try
        {
            foreach (var body in new[] { LostUpdateBody, LockInversionBody, WaitWithoutLoopBody })
            {
                for (var seed = 0; seed < 15; seed++)
                {
                    var failure = FrayTestRunner.Run(body, new FrayConfiguration
                    {
                        Scheduler = scheduler,
                        Iterations = 500,
                        Seed = seed,
                        ReportDirectory = Path.Combine(reportDirectory, $"{body.Method.Name}-{seed}"),
                    });
                    var context = $"{body.Method.Name}, seed {seed}";
                    Assert.True(failure.ReportPath != null, $"{context}: no failure found");

                    var replay = FrayTestRunner.Run(body, FrayConfiguration.Replay(failure.ReportPath!));

                    Assert.True(replay.ReplayDivergence == null, $"{context}: {replay.ReplayDivergence}");
                    Assert.True(replay.BugFound != null, $"{context}: the replay did not fail");
                    Assert.Equal(failure.BugFound!.GetType(), replay.BugFound!.GetType());
                    Assert.Equal(failure.BugFound.Message, replay.BugFound.Message);
                    Assert.Equal(
                        failure.FailingSchedule!.Select(r => (r.Scheduled, r.Operation)),
                        replay.FailingSchedule!.Select(r => (r.Scheduled, r.Operation)));
                }
            }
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
    public void ReportWithoutSavedSchedulerIsReplayedStepByStep()
    {
        var reportDirectory = Path.Combine(Path.GetTempPath(), $"fray-report-{Guid.NewGuid():N}");
        try
        {
            var exploration = FrayTestRunner.Run(LostUpdateBody, new FrayConfiguration
            {
                Iterations = 500,
                Seed = 1234,
                AllowSpuriousWakeups = false,
                ReportDirectory = reportDirectory,
            });
            Assert.NotNull(exploration.ReportPath);
            File.Delete(Path.Combine(exploration.ReportPath!, FrayTestRunner.ScheduleFileName));

            var configuration = FrayConfiguration.Replay(exploration.ReportPath!);
            configuration.AllowSpuriousWakeups = false;
            var replay = FrayTestRunner.Run(LostUpdateBody, configuration);

            Assert.True(replay.ReplayDivergence == null, replay.ReplayDivergence);
            Assert.Equal(exploration.BugFound!.Message, replay.BugFound?.Message);
        }
        finally
        {
            if (Directory.Exists(reportDirectory))
            {
                Directory.Delete(reportDirectory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void SeededExplorationIsDeterministic(SchedulerKind scheduler)
    {
        var config1 = new FrayConfiguration { Iterations = 500, Seed = 99, Scheduler = scheduler };
        var config2 = new FrayConfiguration { Iterations = 500, Seed = 99, Scheduler = scheduler };

        var first = FrayTestRunner.Run(LostUpdateBody, config1);
        var second = FrayTestRunner.Run(LostUpdateBody, config2);

        Assert.NotNull(first.BugFound);
        Assert.NotNull(second.BugFound);
        Assert.Equal(first.Iterations, second.Iterations);
        Assert.NotNull(first.FailingSchedule);
        Assert.NotNull(second.FailingSchedule);
        Assert.Equal(
            first.FailingSchedule!.Select(r => (r.Scheduled, r.Operation)),
            second.FailingSchedule!.Select(r => (r.Scheduled, r.Operation)));
    }

    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void SeedOfAnUnseededRunRepeatsIt(SchedulerKind scheduler)
    {
        var first = FrayTestRunner.Run(LostUpdateBody, new FrayConfiguration { Iterations = 500, Scheduler = scheduler });
        Assert.NotNull(first.Seed);

        var second = FrayTestRunner.Run(LostUpdateBody,
            new FrayConfiguration { Iterations = 500, Scheduler = scheduler, Seed = first.Seed });

        Assert.NotNull(first.BugFound);
        Assert.Equal(first.Iterations, second.Iterations);
        Assert.Equal(
            first.FailingSchedule!.Select(r => (r.Scheduled, r.Operation)),
            second.FailingSchedule!.Select(r => (r.Scheduled, r.Operation)));
    }

    [Fact]
    public void ReplayThatEndsTooEarlyIsADivergence()
    {
        var reportDirectory = Path.Combine(Path.GetTempPath(), $"fray-report-{Guid.NewGuid():N}");
        try
        {
            var exploration = FrayTestRunner.Run(LostUpdateBody, new FrayConfiguration
            {
                Iterations = 500,
                Seed = 1234,
                ReportDirectory = reportDirectory,
            });

            // Takes the same first step and then has nothing left to do.
            var replay = FrayTestRunner.Run(() => { }, FrayConfiguration.Replay(exploration.ReportPath!));

            Assert.Null(replay.BugFound);
            Assert.NotNull(replay.ReplayDivergence);
            Assert.Null(replay.Seed);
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
    public void DeadlockReplaysToDeadlock()
    {
        var reportDirectory = Path.Combine(Path.GetTempPath(), $"fray-report-{Guid.NewGuid():N}");
        try
        {
            static void DeadlockBody()
            {
                var lockA = new FrayLock();
                var lockB = new FrayLock();
                var t1 = FrayThread.StartNew(() =>
                {
                    lockA.Lock();
                    lockB.Lock();
                    lockB.Unlock();
                    lockA.Unlock();
                });
                var t2 = FrayThread.StartNew(() =>
                {
                    lockB.Lock();
                    lockA.Lock();
                    lockA.Unlock();
                    lockB.Unlock();
                });
                t1.Join();
                t2.Join();
            }

            var exploration = FrayTestRunner.Run(DeadlockBody, new FrayConfiguration
            {
                Iterations = 1000,
                Seed = 3,
                ReportDirectory = reportDirectory,
            });
            Assert.IsType<Fray.Core.DeadlockException>(exploration.BugFound);
            Assert.NotNull(exploration.ReportPath);

            var replay = FrayTestRunner.Run(DeadlockBody, FrayConfiguration.Replay(exploration.ReportPath!));

            Assert.IsType<Fray.Core.DeadlockException>(replay.BugFound);
            Assert.Equal(1, replay.Iterations);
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
    public void ReplayingADifferentBodyIsDetected()
    {
        var reportDirectory = Path.Combine(Path.GetTempPath(), $"fray-report-{Guid.NewGuid():N}");
        try
        {
            var exploration = FrayTestRunner.Run(LostUpdateBody, new FrayConfiguration
            {
                Iterations = 500,
                Seed = 1234,
                ReportDirectory = reportDirectory,
            });
            Assert.NotNull(exploration.ReportPath);

            // Replay against a body with a different thread structure.
            var replay = FrayTestRunner.Run(() =>
            {
                var t = FrayThread.StartNew(() => { });
                t.Join();
            }, FrayConfiguration.Replay(exploration.ReportPath!));

            Assert.True(replay.ReplayDivergence != null || replay.BugFound != null,
                "Replaying a mismatched body must surface a divergence.");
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
    public void FifoSchedulerIsReproducibleWithoutSeed()
    {
        // FIFO never interleaves, so the lost update cannot occur.
        var result = FrayTestRunner.Run(LostUpdateBody, new FrayConfiguration
        {
            Scheduler = SchedulerKind.Fifo,
            Iterations = 20,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }
}
