using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>
/// Harness robustness: livelocks abort cleanly, explore mode keeps going,
/// ignored exceptions stay ignored, and the engine survives thread fan-out.
/// </summary>
public class RobustnessTests
{
    [Fact]
    public void LivelockAbortsIterationsWithoutHanging()
    {
        var result = FrayTestRunner.Run(() =>
        {
            while (true)
            {
                FrayThread.Yield();
            }
        }, new FrayConfiguration { Iterations = 3, Seed = 7, MaxScheduledSteps = 300 });

        // Only counted: the loop may be a correct one that needs more steps.
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(3, result.Iterations);
        Assert.Equal(3, result.AbortedIterations);
        Assert.True(result.ElapsedMilliseconds < 30_000, "Livelock handling consumed wall time.");
    }

    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Fifo)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void StepLimitIsNotADeadlockForThoseWhoWait(SchedulerKind scheduler)
    {
        // Correct, but the worker needs more steps than allowed. The threads
        // that wait for it must neither count as deadlocked nor hang.
        var result = FrayTestRunner.Run(() =>
        {
            var gate = new object();
            var latch = new FrayCountdownEvent(1);
            var semaphore = new FraySemaphore(0);
            var done = new FrayShared<bool>(false);
            void WaitForMonitor()
            {
                FrayMonitor.Enter(gate);
                while (!done.Value)
                {
                    FrayMonitor.Wait(gate);
                }
                FrayMonitor.Exit(gate);
            }
            var waiters = new Action[] { WaitForMonitor, latch.Wait, () => semaphore.Acquire() }
                .Select(wait => FrayThread.StartNew(wait))
                .ToList();
            var signaled = false;
            FrayThread.StartNew(() =>
            {
                for (var i = 0; i < 1_000; i++)
                {
                    FrayThread.Yield();
                }
                FrayMonitor.Enter(gate);
                done.Value = true;
                FrayMonitor.PulseAll(gate);
                FrayMonitor.Exit(gate);
                signaled = true;
                latch.Signal();
                semaphore.Release();
            });
            latch.Wait();
            // Fails if the wait was only cut off, which is not a finding either.
            Assert.True(signaled);
            waiters.ForEach(t => t.Join());
        }, new FrayConfiguration
        {
            Iterations = 20,
            Seed = 7,
            Scheduler = scheduler,
            MaxScheduledSteps = 300,
            IterationTimeoutMs = 10_000,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(20, result.AbortedIterations);
    }

    [Fact]
    public void LivelockIsReportedOnRequest()
    {
        static void SpinForever()
        {
            while (true)
            {
                FrayThread.Yield();
            }
        }

        var result = FrayTestRunner.Run(() => FrayThread.StartNew(SpinForever).Join(), new FrayConfiguration
        {
            Iterations = 3,
            Seed = 7,
            MaxScheduledSteps = 300,
            ReportLivelocks = true,
        });

        Assert.IsType<LivenessException>(result.BugFound);
        Assert.Equal(1, result.Iterations);
        Assert.Equal(0, result.AbortedIterations);
        Assert.Contains(nameof(SpinForever), result.ErrorReport);
        Assert.Equal(300, result.FailingSchedule!.Count);
    }

    [Fact]
    public void LoopThatWaitsForATimeoutIsNotReportedAsLivelock()
    {
        // In reality the loop ends as soon as the other thread wakes up.
        var result = FrayTestRunner.Run(() =>
        {
            var done = new FrayShared<bool>(false);
            FrayThread.StartNew(() =>
            {
                FrayThread.Sleep(1);
                done.Value = true;
            });
            while (!done.Value)
            {
            }
        }, new FrayConfiguration { Iterations = 3, Seed = 7, MaxScheduledSteps = 300, ReportLivelocks = true });

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(3, result.AbortedIterations);
    }

    [Fact]
    public void SpinningChildLivelockAbortsCleanly()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var t = FrayThread.StartNew(() =>
            {
                while (true)
                {
                    FrayThread.Yield();
                }
            });
            t.Join();
        }, new FrayConfiguration { Iterations = 3, Seed = 7, MaxScheduledSteps = 300 });

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(3, result.Iterations);
        Assert.Equal(3, result.AbortedIterations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void RunWithoutIterationsIsRejected(int iterations)
    {
        // It would pass without ever executing the test body.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FrayTestRunner.Run(() => { }, new FrayConfiguration { Iterations = iterations }));
    }

    [Fact]
    public void NestedRunIsRejectedInsteadOfHanging()
    {
        var result = FrayTestRunner.Run(() => FrayTestRunner.Run(() => { }),
            new FrayConfiguration { Iterations = 1, IterationTimeoutMs = 10_000 });

        Assert.IsType<InvalidOperationException>(result.BugFound);
    }

    [Fact]
    public void SecondStartIsRejectedAndLeavesTheThreadUsable()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var neverSignaled = new FrayCountdownEvent(1);
            var thread = FrayThread.StartNew(() =>
            {
                try
                {
                    neverSignaled.Wait();
                }
                catch (ThreadInterruptedException)
                {
                    // Expected: the only way out.
                }
            });

            Assert.Throws<ThreadStateException>(thread.Start);

            // Must still reach the thread that was started first.
            thread.Interrupt();
            thread.Join();
        }, new FrayConfiguration { Iterations = 50, Seed = 1 });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void StepLimitIsNotReportedAsTheExceptionItLeadsTo()
    {
        static void SpinAndWrapFailures()
        {
            try
            {
                while (true)
                {
                    FrayThread.Yield();
                }
            }
            catch (Exception e)
            {
                throw new ApplicationException("Wrapped.", e);
            }
        }

        var result = FrayTestRunner.Run(() =>
        {
            FrayThread.StartNew(SpinAndWrapFailures);
            SpinAndWrapFailures();
        }, new FrayConfiguration { Iterations = 3, Seed = 7, MaxScheduledSteps = 300 });

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(3, result.Iterations);
        Assert.Equal(3, result.AbortedIterations);
    }

    [Fact]
    public void SleepingOnTheRealClockIsNotADeadlock()
    {
        // The system clock is coarse: right after a sleep it may not have
        // reached the deadline yet.
        var result = FrayTestRunner.Run(() => FrayThread.Sleep(5), new FrayConfiguration
        {
            Iterations = 60,
            Seed = 1,
            IgnoreTimedBlock = false,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void TheTestRunsInTheApartmentOfItsCaller()
    {
        // Code of a user interface needs a single-threaded one, which exists on Windows only.
        foreach (var state in OperatingSystem.IsWindows()
                     ? new[] { ApartmentState.STA, ApartmentState.MTA }
                     : new[] { ApartmentState.Unknown })
        {
            ApartmentState? stateOfTest = null;
            FrayResult? result = null;
            var caller = new Thread(() => result = FrayTestRunner.Run(
                () => stateOfTest = Thread.CurrentThread.GetApartmentState(), new FrayConfiguration { Iterations = 1 }));
            caller.TrySetApartmentState(state);
            caller.Start();
            caller.Join();
            Assert.True(result!.BugFound == null, result.ErrorReport);
            Assert.Equal(state, stateOfTest);
        }
    }

    [Fact]
    public void ExploreModeRunsAllIterationsAndKeepsFirstBug()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var counter = new FrayShared<int>(0);
            var t1 = FrayThread.StartNew(() => counter.Value = counter.Value + 1);
            var t2 = FrayThread.StartNew(() => counter.Value = counter.Value + 1);
            t1.Join();
            t2.Join();
            if (counter.Value != 2)
            {
                throw new InvalidOperationException("Lost update");
            }
        }, new FrayConfiguration { Iterations = 25, Seed = 42, ExploreMode = true });

        Assert.NotNull(result.BugFound);
        Assert.Contains("Lost update", result.BugFound!.Message);
        Assert.Equal(25, result.Iterations);
    }

    [Fact]
    public void IgnoredUnhandledExceptionsAreNotBugs()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var t = FrayThread.StartNew(() => throw new InvalidOperationException("ignored"));
            t.Join();
        }, new FrayConfiguration { Iterations = 20, Seed = 7, IgnoreUnhandledExceptions = true });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void UnhandledChildExceptionIsABugByDefault()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var t = FrayThread.StartNew(() => throw new InvalidOperationException("child-boom"));
            t.Join();
        }, new FrayConfiguration { Iterations = 5, Seed = 7 });

        Assert.NotNull(result.BugFound);
        Assert.Contains("child-boom", result.BugFound!.Message);
    }

    [Fact]
    public void ManyThreadsFindTheLostUpdate()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var counter = new FrayShared<int>(0);
            var threads = new FrayThread[6];
            for (var i = 0; i < threads.Length; i++)
            {
                threads[i] = FrayThread.StartNew(() => counter.Value = counter.Value + 1);
            }
            foreach (var thread in threads)
            {
                thread.Join();
            }
            if (counter.Value != threads.Length)
            {
                throw new InvalidOperationException($"Lost update: {counter.Value} of {threads.Length}");
            }
        }, new FrayConfiguration { Iterations = 200, Seed = 42 });

        Assert.NotNull(result.BugFound);
        Assert.Contains("Lost update", result.BugFound!.Message);
    }

    [Fact]
    public void ManyThreadsWithLockStayConsistent()
    {
        var result = FrayTestRunner.Run(() =>
        {
            var counter = new FrayShared<int>(0);
            var mutex = new FrayLock();
            var threads = new FrayThread[6];
            for (var i = 0; i < threads.Length; i++)
            {
                threads[i] = FrayThread.StartNew(() =>
                {
                    for (var j = 0; j < 2; j++)
                    {
                        mutex.WithLock(() => counter.Value = counter.Value + 1);
                    }
                });
            }
            foreach (var thread in threads)
            {
                thread.Join();
            }
            Assert.Equal(12, counter.Value);
        }, new FrayConfiguration { Iterations = 60, Seed = 42 });

        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void DeadlockException_IsTargetTerminate_SoUserCatchAllDoesNotMaskIt()
    {
        // A user catch (Exception) around a deadlocking acquire swallows the
        // unwind, but the bug stays reported.
        var result = FrayTestRunner.Run(() =>
        {
            var lockA = new FrayLock();
            var lockB = new FrayLock();
            var t1 = FrayThread.StartNew(() =>
            {
                try
                {
                    lockA.Lock();
                    lockB.Lock();
                    lockB.Unlock();
                    lockA.Unlock();
                }
                catch (Exception)
                {
                    // Swallow everything.
                }
            });
            var t2 = FrayThread.StartNew(() =>
            {
                try
                {
                    lockB.Lock();
                    lockA.Lock();
                    lockA.Unlock();
                    lockB.Unlock();
                }
                catch (Exception)
                {
                }
            });
            t1.Join();
            t2.Join();
        }, new FrayConfiguration { Iterations = 1000, Seed = 3 });

        Assert.IsType<DeadlockException>(result.BugFound);
    }
}
